using System.Diagnostics;
using Concentus;
using static Skyreach.Platform.Windows.LocalVoiceProcessor;

namespace Skyreach.Platform.Windows;

/// <summary>One approved uplink. RTP advances at 48 kHz regardless of packet size.
/// Translate its clock to the local WASAPI QPC scale, never to the jitter buffer's playback time.</summary>
internal sealed class PhoneMicBuffer : IDisposable
{
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private const long Delay = 80 * Ms;
    /// <summary>The most that the time of the echo reference moves per second of sound. Two sample clocks differ less than this.</summary>
    internal const long MaxDrift = Ms / 4;
    private readonly Lock _gate = new();
    private readonly SortedDictionary<long, byte[]> _pending = [];
    private readonly float[] _decoded = new float[Rate * 120 / 1000];
    private readonly IOpusDecoder _decoder = OpusCodecFactory.CreateDecoder(Rate, 1);
    private uint _source, _origin;
    private long _position, _clock, _earliest = long.MaxValue, _lastArrival, _captured;
    private int _offset, _length, _observations;
    private long _missing, _pendingGap;
    internal long GapMs => _missing * 1000 / Rate;
    private bool _initialized, _playing;
    internal static long Now => (long)(Stopwatch.GetTimestamp() * (1e7 / Stopwatch.Frequency));
    private static long Ticks(long frames) => frames * TimeSpan.TicksPerSecond / Rate;

    // Do not queue old speech while Windows is opening the audio endpoints.
    private volatile bool _open;
    public void Open() => _open = true;
    public void Receive(uint source, uint timestamp, byte[] payload)
    {
        if (_open) Insert(source, timestamp, payload, Now);
    }

    public void Dispose()
    {
        _open = false;
        _decoder.Dispose();
    }

    internal void Insert(uint source, uint timestamp, byte[] payload, long arrival)
    {
        if (payload.Length is 0 or > 1275) return;
        lock (_gate)
        {
            if (!_initialized)
            {
                _initialized = true;
                _origin = timestamp;
                _source = source;
                // A typical packet holds 20 ms. Leave codec, network and room delay
                // for the adaptive filter, keeping the reference slightly ahead.
                _clock = arrival - 20 * Ms;
            }
            if (_source != source) return;
            var index = _position + unchecked((int)(timestamp - (_origin + (uint)_position)));
            if (index < _position && !_playing && index >= -Frame * 4) _position = index;
            if (index < _position || index > _position + Rate / 2 || _pending.Count >= 48 ||
                !_pending.TryAdd(index, payload)) return;
            _lastArrival = arrival;

            // Estimate drift from the lower envelope, not from late packets.
            _earliest = Math.Min(_earliest, arrival - Ticks(index) - 20 * Ms);
            // The first packet is often late. Nothing has been read yet, so settle at once.
            if (!_playing) _clock = _captured = _earliest;
            if (++_observations >= 50)
            {
                _clock += Math.Clamp(_earliest - _clock, -Ms / 2, Ms / 2);
                // The playout deadline has to follow the network. To the echo filter each such step is a
                // speaker that moved, so the capture time follows only the drift of the two sample clocks.
                _captured += Math.Clamp(_earliest - _captured, -MaxDrift, MaxDrift);
                _observations = 0;
                _earliest = long.MaxValue;
            }
        }
    }

    // One callback per 10 ms, with a bounded catch-up after scheduler stalls.
    public void Drain(long now, LocalAudioDevices.Packet send)
    {
        Span<float> frame = stackalloc float[Frame];
        for (int i = 0; i < 8; i++)
        {
            long time;
            lock (_gate)
            {
                var due = _clock + Ticks(_position);
                time = _captured + Ticks(_position);
                if (!_initialized || now < due + Delay || now - _lastArrival > 250 * Ms) return;
                if (now - due > 450 * Ms) throw new IOException("iPhone audio stalled.");
                _playing = true;
                int filled = 0;
                while (filled < Frame)
                {
                    if (_offset >= _length)
                    {
                        while (_pending.Count != 0 && _pending.First().Key < _position) _pending.Remove(_pending.First().Key);
                        if (!_pending.Remove(_position, out var payload))
                        {
                            int gap = _pending.Count == 0 ? Frame - filled :
                                (int)Math.Min(Frame - filled, _pending.First().Key - _position);
                            frame.Slice(filled, gap).Clear();
                            _pendingGap += gap;
                            filled += gap;
                            _position += gap;
                            continue;
                        }
                        _offset = 0;
                        _length = _decoder.Decode(payload, _decoded, _decoded.Length, false);
                        if (_length <= 0) throw new IOException("Invalid iPhone audio.");
                        // Only count inserted silence bounded by packets, never the final drain.
                        _missing += _pendingGap;
                        _pendingGap = 0;
                    }
                    int count = Math.Min(_length - _offset, Frame - filled);
                    _decoded.AsSpan(_offset, count).CopyTo(frame[filled..]);
                    _offset += count;
                    _position += count;
                    filled += count;
                }
            }
            send(time, frame);
        }
    }
}

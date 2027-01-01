using System.Diagnostics;
using Concentus;
using Concentus.Structs;
using static Skyreach.Platform.Windows.LocalVoiceProcessor;

namespace Skyreach.Platform.Windows;

/// <summary>One approved uplink. RTP advances at 48 kHz regardless of packet size.
/// Translate its clock to the local WASAPI QPC scale, never to the jitter buffer's playback time.</summary>
internal sealed class PhoneMicBuffer : IDisposable
{
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private const int Minimum = 80, Maximum = 160;
    internal const long MaxDrift = Ms / 4;
    private readonly Lock _gate = new();
    private readonly record struct Packet(uint Source, uint Timestamp, byte[] Payload, long Arrival, int Samples);
    private readonly SortedDictionary<long, Packet> _pending = [];
    private readonly float[] _decoded = new float[Rate * 120 / 1000];
    private readonly IOpusDecoder _decoder = OpusCodecFactory.CreateDecoder(Rate, 1);
    private uint _source, _origin;
    private long _position, _clock, _earliest, _lastArrival, _captured, _lastCapture;
    private int _offset, _length, _observations, _queued, _peakQueue;
    private long _missing, _pendingGap, _concealed, _late, _resets, _bad, _stale;
    private Packet? _candidate;
    private bool _initialized, _playing, _disposed;
    private int _delay = Minimum * 48, _target = Minimum;
    private long _quietSince;
    internal int TargetMs { get { lock (_gate) return _target; } }
    internal long GapMs => _missing * 1000 / Rate;
    internal long Resets => _resets;
    internal int StretchSamples { get; private set; }
    internal static long Now => Stopwatch.GetElapsedTime(0).Ticks;
    private static long Ticks(long frames) => frames * TimeSpan.TicksPerSecond / Rate;

    public string Diagnostics
    {
        get
        {
            lock (_gate)
                return $"target_ms={_target} delay_ms={_delay / 48} queued_ms={(_queued + _length - _offset) / 48} peak_queue_ms={_peakQueue / 48} " +
                    $"packets={_pending.Count} gap_ms={GapMs} plc_ms={_concealed / 48} late={_late} stale={_stale} invalid={_bad} resets={_resets}";
        }
    }

    // Do not queue old speech while Windows is opening the audio endpoints.
    private long _opened;
    public void Open() => Volatile.Write(ref _opened, Now);
    public void Receive(uint source, uint timestamp, byte[] payload, long arrival)
    {
        var opened = Volatile.Read(ref _opened);
        if (opened == 0 || arrival < opened) return;
        if (Now - arrival > 250 * Ms) { Interlocked.Increment(ref _stale); return; }
        Insert(source, timestamp, payload, arrival);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            Volatile.Write(ref _opened, 0);
            _disposed = true;
            _decoder.Dispose();
        }
    }

    private void Restart(Packet packet)
    {
        if (_initialized) _resets++;
        _initialized = true;
        _playing = false;
        _candidate = null;
        _pending.Clear();
        _queued = _length = _offset = _observations = 0;
        _position = _pendingGap = 0;
        _earliest = long.MaxValue;
        _origin = packet.Timestamp;
        _source = packet.Source;
        _quietSince = packet.Arrival;
        _decoder.ResetState();
        Enqueue(0, packet);
    }

    internal void Insert(uint source, uint timestamp, byte[] payload, long arrival)
    {
        if (payload.Length is 0 or > 1275) return;
        int samples = OpusPacketInfo.GetNumSamples(payload, Rate);
        if (samples <= 0) { Interlocked.Increment(ref _bad); return; }
        var packet = new Packet(source, timestamp, payload, arrival, samples);
        lock (_gate)
        {
            if (_disposed) return;
            if (!_initialized) { Restart(packet); return; }
            long index = _position + unchecked((int)(timestamp - (_origin + (uint)_position)));
            if (source == _source && index < _position && !_playing && index >= -Frame * 4) _position = index;

            // Require two consecutive packets on a new timeline. A stray old packet, including
            // one from the previous SSRC, must never displace the live stream.
            if (source != _source || index > _position + Rate / 2 ||
                index < _position && (index < _position - Rate / 2 || arrival - _lastArrival > 250 * Ms))
            {
                if (_candidate is { } prior && prior.Source == source &&
                    timestamp == unchecked(prior.Timestamp + (uint)prior.Samples) &&
                    arrival - prior.Arrival is >= 0 and < 250 * Ms)
                {
                    Restart(prior);
                    Enqueue(prior.Samples, packet);
                }
                else _candidate = packet;
                return;
            }
            _candidate = null;
            if (_pending.ContainsKey(index)) return;
            if (index < _position) _late++;
            if (_playing) Adapt(arrival, arrival - _clock - Ticks(index));
            if (index < _position) return;
            if (arrival - _lastArrival > 250 * Ms || arrival - _clock - Ticks(_position) > 450 * Ms)
            {
                Restart(packet);
                return;
            }
            if (_pending.Count < 48) Enqueue(index, packet);
            else _stale++;
        }
    }

    private void Adapt(long arrival, long transit)
    {
        // Keep 10 ms spare. Shrink only after five seconds with at least 30 ms to spare.
        if (transit >= (_target - 10) * Ms)
        {
            _target = Math.Min(Maximum, _target + 20);
            _quietSince = arrival;
        }
        else if (transit >= (_target - 30) * Ms) _quietSince = arrival;
        else if (_target > Minimum && arrival - _quietSince >= 5000 * Ms)
        {
            _target -= 10;
            _quietSince = arrival;
        }
    }

    private void Enqueue(long index, Packet packet)
    {
        _pending.Add(index, packet);
        _queued += packet.Samples;
        _peakQueue = Math.Max(_peakQueue, _queued + _length - _offset);
        _lastArrival = packet.Arrival;
        _earliest = Math.Min(_earliest, packet.Arrival - Ticks(index + packet.Samples));
        if (!_playing)
        {
            _clock = _earliest;
            _captured = _lastCapture == 0 ? _earliest : Math.Max(_earliest, _lastCapture + 10 * Ms - Ticks(_position));
        }
        if (++_observations >= 50)
        {
            _clock += Math.Clamp(_earliest - _clock, -Ms / 2, Ms / 2);
            _captured += Math.Clamp(_earliest - _captured, -MaxDrift, MaxDrift);
            _observations = 0;
            _earliest = long.MaxValue;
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
                if (!_initialized || now - _lastArrival > 250 * Ms) return;
                var due = _clock + Ticks(_position);
                if (now < due + Ticks(_delay)) return;
                if (now - due > 450 * Ms)
                {
                    if (_pending.Count > 0) Restart(_pending.Last().Value);
                    return;
                }
                _playing = true;
                time = _lastCapture = _captured + Ticks(_position);
                // Slew by at most 1.67% on growth and 0.42% on release. The cable
                // receives the same extra samples, without moving the AEC timestamps.
                StretchSamples = Math.Clamp(_target * 48 - _delay, -2, 8);
                _delay += StretchSamples;
                Fill(frame);
            }
            send(time, frame);
        }
    }

    private void Fill(Span<float> frame)
    {
        while (!frame.IsEmpty)
        {
            if (_offset == _length)
            {
                while (_pending.Count > 0 && _pending.First().Key < _position)
                {
                    var old = _pending.First();
                    _pending.Remove(old.Key);
                    _queued -= old.Value.Samples;
                }
                _length = _offset = 0;
                if (_pending.Remove(_position, out var packet))
                {
                    _queued -= packet.Samples;
                    try { _length = _decoder.Decode(packet.Payload, _decoded, _decoded.Length, false); }
                    catch (OpusException) { _bad++; }
                }
                if (_length <= 0)
                {
                    _length = 0;
                    int gap = _pending.Count == 0 ? frame.Length : (int)Math.Min(frame.Length, _pending.First().Key - _position);
                    var missing = frame[..gap];
                    missing.Clear();
                    // Opus PLC takes multiples of 2.5 ms. Bound extrapolation to avoid
                    // turning a stopped mic into a long synthetic utterance.
                    if (_pendingGap < 60 * 48 && gap % 120 == 0)
                    {
                        if (_decoder.Decode([], _decoded, gap, false) == gap)
                        {
                            _decoded.AsSpan(0, gap).CopyTo(missing);
                            _concealed += gap;
                        }
                    }
                    _pendingGap += gap;
                    _position += gap;
                    frame = frame[gap..];
                    continue;
                }
                // Count holes bounded by real packets, never a final drain.
                _missing += _pendingGap;
                _pendingGap = 0;
            }
            int count = Math.Min(_length - _offset, frame.Length);
            _decoded.AsSpan(_offset, count).CopyTo(frame);
            _offset += count;
            _position += count;
            frame = frame[count..];
        }
    }
}

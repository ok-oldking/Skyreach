using Concentus.Structs;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Phone;

/// <summary>One direction of one connection. Keep counters only, never audio or individual timestamps in logs.</summary>
internal sealed class PhoneAudioStats(string direction)
{
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private readonly Lock _gate = new();
    private long _start, _last, _bytes, _samples, _packets, _stereo, _invalid, _maxGap, _maxDispatch;
    private uint _source, _timestamp;
    private long _maxQueue;
    private double _jitter;
    private long _lastCallback;

    // The event worker may still be queued when the virtual mic times out.
    public void Arrived(long time) => Volatile.Write(ref _lastCallback, time);

    public void Add(uint source, uint timestamp, ReadOnlySpan<byte> opus, long time,
        long dispatch = 0, int queuedMs = 0, bool first = false)
    {
        lock (_gate)
        {
            if (opus.IsEmpty || opus.Length > 1275) { _invalid++; return; }
            int samples = OpusPacketInfo.GetNumSamples(opus, 48_000);
            if (samples <= 0) { _invalid++; return; }
            if (_packets == 0) _start = time;
            if (_last != 0 && _source == source && !first)
            {
                var gap = time - _last;
                _maxGap = Math.Max(_maxGap, gap);
                // RTP transit variation, including reordering. Exclude deliberate TTS pauses.
                var change = Math.Abs((double)gap / Ms - unchecked((int)(timestamp - _timestamp)) / 48.0);
                _jitter += (change - _jitter) / 16;
            }
            else _jitter = 0;
            (_last, _source, _timestamp) = (time, source, timestamp);
            _maxDispatch = Math.Max(_maxDispatch, dispatch);
            _maxQueue = Math.Max(_maxQueue, queuedMs);
            _bytes += opus.Length;
            _samples += samples;
            _packets++;
            if (OpusPacketInfo.GetNumEncodedChannels(opus) == 2) _stereo++;
            if (time - _start >= TimeSpan.TicksPerSecond * 10) Report();
        }
    }

    internal string Summary
    {
        get
        {
            lock (_gate)
                return FormattableString.Invariant($"Phone Opus {direction} packets={_packets} mono={_packets - _stereo} stereo={_stereo} invalid={_invalid} payload_bytes={_bytes} audio_ms={_samples / 48} span_ms={(_last - _start) / Ms} max_gap_ms={_maxGap / Ms} jitter_ms={_jitter:F1} max_dispatch_ms={_maxDispatch / Ms} max_mix_queue_ms={_maxQueue}");
        }
    }

    internal string Timing(long now)
    {
        static long Age(long now, long time) => time == 0 ? -1 : Math.Max(0, now - time) / Ms;
        lock (_gate)
            return $"callback_age_ms={Age(now, Volatile.Read(ref _lastCallback))} processed_packet_age_ms={Age(now, _last)}";
    }

    public void Report(long? stoppedAt = null)
    {
        lock (_gate)
        {
            if (_packets == 0 && _invalid == 0)
            {
                if (stoppedAt is long end) Log.Info($"Phone Opus {direction} {Timing(end)}");
                return;
            }
            Log.Info(stoppedAt is long now ? $"{Summary} {Timing(now)}" : Summary);
            _bytes = _samples = _packets = _stereo = _invalid = _maxGap = _maxDispatch = _maxQueue = 0;
        }
    }
}

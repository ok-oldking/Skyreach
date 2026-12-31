using Skyreach.Core.Phone;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.Platform.Windows;

/// <summary>One direct phone track, decoded at 16 kHz. Only the hybrid route opens PC loopback.</summary>
internal sealed class PhoneVoice(PhoneAudioOutput output, Action<float[]> deliver,
    Func<SpeakerTimeline, bool>? speakers = null) : IPhoneVoice
{
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private readonly Queue<(long Time, float[] Frame)> _rendered = [];
    private DirectVoice? _voice;
    private IAudioOutput? _local;
    private uint _source, _next;
    private long _end, _earliest, _window, _arrivalOffset;

    public bool CancelsEcho => _voice?.CancelsEcho == true;
    public string Route => _local == null ? "phone-phone" : "phone-pc";
    public string EchoDiagnostics => $"rtp_late_ms={_arrivalOffset / Ms} {_voice?.Diagnostics}";

    public bool SpeakersOnly => _voice?.SpeakersOnly == true;

    public Func<SpeakerCheck>? Recheck(double seconds) => _voice?.Recheck(seconds);

    public void Add(DecodedAudio block)
    {
        var local = output.Local;
        var duration = block.Samples.Length * TimeSpan.TicksPerSecond / 16_000;
        var expected = _end + duration;
        // The decoder has already reordered RTP and filled small losses. A remaining
        // timestamp jump (including DTX) starts a new timeline, never replay a gap.
        if (_voice == null || _local != local || block.Source != _source || block.Timestamp != _next ||
            Math.Abs(block.Arrival - expected) > 250 * Ms)
        {
            if (block.Source == _source) _voice?.Finish(drainReference: false);
            Close();
            _local = local;
            _source = block.Source;
            _window = _end = block.Arrival;
            _earliest = long.MaxValue;
            if (local == null) output.Rendered += OnRendered;
            var reference = speakers;
            if (local == null) reference = ReadPhone;
            else if (local is not WindowsAudioOutput) reference ??= _ => false;
            _voice = new DirectVoice(16_000, false, false, deliver, reference, local as WindowsAudioOutput, hybrid: local != null);
        }
        else
        {
            // Settle on the earliest arrival until the PC filter starts. After that,
            // a shorter network queue must not make AEC reread past loopback audio.
            // Keep RTP time even between words, when the filter retains its delay.
            bool followRtp = local != null && _voice.ReferenceStarted;
            _end = followRtp ? expected : Math.Min(expected, block.Arrival);
            _earliest = Math.Min(_earliest, block.Arrival - _end);
            if (_end - _window >= TimeSpan.TicksPerSecond)
            {
                // As in PhoneMicBuffer, a live reference only follows the drift between the two sample clocks.
                var limit = followRtp ? PhoneMicBuffer.MaxDrift : Ms / 2;
                _end += Math.Clamp(_earliest, -limit, limit);
                _window = _end;
                _earliest = long.MaxValue;
            }
        }
        _next = unchecked(block.Timestamp + (uint)block.Samples.Length * 3);
        _arrivalOffset = block.Arrival - _end;
        _voice.Add(block.Samples, _end);
    }

    // The phone sender runs ahead in bursts. Preserve its scheduled render times
    // and copy the reusable mix buffer before the next packet overwrites it.
    internal void OnRendered(long time, float[] frame)
    {
        lock (_rendered)
        {
            if (_rendered.Count == 25) _rendered.Dequeue();
            _rendered.Enqueue((time, (float[])frame.Clone()));
        }
    }

    private bool ReadPhone(SpeakerTimeline timeline)
    {
        lock (_rendered)
            while (_rendered.TryDequeue(out var packet)) timeline.Add(packet.Time, packet.Frame);
        return true;
    }

    public void Finish() => _voice?.Finish();

    private void Close()
    {
        if (_voice == null) return;
        if (_local == null) output.Rendered -= OnRendered;
        lock (_rendered) _rendered.Clear();
        _voice.Dispose();
        _voice = null;
    }

    public void Dispose() => Close();
}

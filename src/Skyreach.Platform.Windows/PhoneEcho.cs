using Skyreach.Core.Phone;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.Platform.Windows;

/// <summary>What was sent to a phone to play, until the echo filter reads it on its own thread.</summary>
internal sealed class PhoneReference
{
    private readonly Queue<(long Time, float[] Frame)> _rendered = [];

    // The phone sender runs ahead in bursts. Preserve its scheduled render times
    // and copy the reusable mix buffer before the next packet overwrites it.
    public void Add(long time, float[] frame)
    {
        lock (_rendered)
        {
            if (_rendered.Count == 25) _rendered.Dequeue();
            _rendered.Enqueue((time, (float[])frame.Clone()));
        }
    }

    public void Read(SpeakerTimeline timeline)
    {
        lock (_rendered)
            while (_rendered.TryDequeue(out var packet)) timeline.Add(packet.Time, packet.Frame);
    }

    public void Clear() { lock (_rendered) _rendered.Clear(); }
}

/// <summary>
/// Takes what the phone plays out of its raw microphone. The virtual microphone turns off the voice processing of the phone, and its other
/// filter only knows the speakers of this PC. Both can be heard at once and arrive at different times, so each has a filter of its own.
/// </summary>
internal sealed class PhoneEcho(Func<IAudioOutput?> remote) : IDisposable
{
    private readonly PhoneReference _rendered = new();
    private PhoneAudioOutput? _output;
    private volatile LocalVoiceProcessor? _processor;

    /// <summary>For tests, which play nothing in real time.</summary>
    internal PhoneReference Rendered => _rendered;
    public bool Active => _processor?.HasReference == true;
    public bool SpeakersOnly => _processor?.SpeakersOnly == true;
    public string? Diagnostics => _processor?.Diagnostics;
    /// <summary>Null while the phone plays nothing, so that the filter for this PC answers.</summary>
    public Func<SpeakerCheck>? Recheck(double seconds) => Active ? _processor?.Recheck(seconds) : null;

    public ReadOnlySpan<float> Process(long time, ReadOnlySpan<float> samples)
    {
        var output = remote() as PhoneAudioOutput;
        if (output != _output)
        {
            Close();
            _output = output;
            if (output != null)
            {
                // The next filter removes noise. Doing it here would hide from that one what the room does.
                _processor = new LocalVoiceProcessor(echo: true, noise: false);
                output.Rendered += _rendered.Add;
            }
        }
        if (_processor is not { } processor) return samples;
        _rendered.Read(processor.Speakers);
        return processor.Process(time, samples);
    }

    private void Close()
    {
        if (_output != null) _output.Rendered -= _rendered.Add;
        _rendered.Clear();
        var processor = _processor;
        _processor = null;
        processor?.Dispose();
    }

    public void Dispose() => Close();
}

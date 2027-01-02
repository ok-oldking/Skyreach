using Skyreach.Core.Platform;
using SoundFlow.Extensions.WebRtc.Apm;

namespace Skyreach.Platform.Windows;

/// <summary>Two WASAPI clocks, in 100 ns QPC units. The loopback stream can stop delivering
/// packets altogether during silence. Never replay a previous turn through a hole in the timeline.</summary>
internal sealed class SpeakerTimeline
{
    /// <summary>The virtual microphone catches up on 450 ms after a stall, and the sound took some time to the phone and back.</summary>
    private const int Capacity = LocalVoiceProcessor.Rate;
    private readonly float[] _samples = new float[Capacity];
    private readonly long[] _positions = new long[Capacity];
    /// <summary>In samples. Timestamps are off by up to 20 us, and a resampled packet by one sample more.</summary>
    private const int Rounding = 4;
    private long _end;
    private long _missing;
    // WASAPI can omit silence. These are timestamp holes, not proof of lost audio.
    internal long GapMs => _missing * 1000 / LocalVoiceProcessor.Rate;
    private float _last;
    public long LatestEnd { get; private set; }

    private static long Position(long ticks) => (long)Math.Round(ticks * (LocalVoiceProcessor.Rate / 1e7));

    public void Add(long time, ReadOnlySpan<float> samples, int rate = LocalVoiceProcessor.Rate)
    {
        var position = Position(time);
        // Packet times are rounded, so adjacent ones can leave out a sample. That is not a pause.
        var missing = position - _end;
        if (_end != 0 && missing > Rounding && samples.Length > 0) _missing += missing;
        if (missing is > 0 and <= Rounding && samples.Length > 0)
            for (int i = 1; i <= missing; i++)
            {
                var slot = (int)((_end + i - 1) % Capacity);
                _positions[slot] = _end + i - 1;
                _samples[slot] = float.Lerp(_last, samples[0], i / (missing + 1f));
            }
        // Keep the render callback allocation-free for 24 kHz TTS as well.
        int length = (int)Math.Round(samples.Length * (double)LocalVoiceProcessor.Rate / rate);
        LatestEnd = time + samples.Length * TimeSpan.TicksPerSecond / rate;
        double step = (samples.Length - 1) / (double)Math.Max(1, length - 1);
        for (int i = 0; i < length; i++)
        {
            var slot = (int)(position % Capacity);
            _positions[slot] = position++;
            if (rate == LocalVoiceProcessor.Rate) _samples[slot] = samples[i];
            else
            {
                var index = i * step;
                var a = (int)index;
                _samples[slot] = float.Lerp(samples[a], samples[Math.Min(a + 1, samples.Length - 1)], (float)(index - a));
            }
        }
        if (samples.Length > 0) (_end, _last) = (position, samples[^1]);
    }

    public int Read(long time, Span<float> destination)
    {
        destination.Clear();
        return Overlay(time, destination);
    }

    // A real loopback packet, including explicit silence, supersedes the
    // provisional render samples. Holes retain the render callback's audio.
    public int Overlay(long time, Span<float> destination)
    {
        var position = Position(time);
        int copied = 0;
        for (var i = 0; i < destination.Length; i++, position++)
        {
            var slot = (int)(position % Capacity);
            if (_positions[slot] != position) continue;
            destination[i] = _samples[slot];
            copied++;
        }
        return copied;
    }
}

/// <summary>Local WebRTC audio processing only. Reverse audio never goes to the output buffer.</summary>
internal sealed class LocalVoiceProcessor : IDisposable
{
    public const int Rate = 48_000;
    public const int Frame = Rate / 100;
    internal const int PhoneLookbackMs = 20;
    private readonly AudioProcessingModule _apm = new();
    private readonly StreamConfig _mono = new(Rate, 1);
    private readonly float[][] _reference = [new float[Frame]], _discard = [new float[Frame]];
    private readonly float[][] _input, _voice;
    private readonly StreamConfig _capture;
    private readonly bool _echo;
    private const int FilterDelayMs = 30;
    private readonly RenderDelay _path = new();
    private long _lastReference, _lastRender;
    private readonly EchoMetrics _metrics = new();
    private readonly ReferenceGain _gain = new();
    private readonly EchoReplay _replay = new();
    private bool _submitted;
    private long _uncovered;
    private readonly NearSpeech _near;
    public string Diagnostics => _metrics.Describe();
    public bool HasReference { get; private set; }
    /// <summary>See <see cref="IMicrophoneStream.SpeakersOnly"/>. Any thread may read this.</summary>
    public bool SpeakersOnly => _near.SpeakersOnly;
    /// <summary>See <see cref="IMicrophoneStream.ReferenceGapMs"/>. Any thread may read this.</summary>
    public long ReferenceGapMs => Volatile.Read(ref _uncovered) * 1000 / Rate;
    public SpeakerTimeline Speakers { get; } = new();

    public LocalVoiceProcessor(int captureRate = Rate, bool echo = true, bool noise = true)
    {
        _echo = echo;
        _capture = new(captureRate, 1);
        _near = new(captureRate / 100 * 100);
        _input = [new float[captureRate / 100]];
        _voice = [new float[captureRate / 100]];
        try
        {
            using var config = new ApmConfig();
            config.SetEchoCanceller(echo, false);
            config.SetHighPassFilter(true);
            config.SetNoiseSuppression(noise, NoiseSuppressionLevel.High);
            Check(_apm.ApplyConfig(config));
            Check(_apm.Initialize());
            if (echo) PrimeEchoFilter();
        }
        catch { Dispose(); throw; }
    }

    // A cold AEC3 can suppress the first near-end syllable when the very first
    // render and capture start together. Exercise both directions in memory
    // before accepting live input. No probe goes to an endpoint or a caller.
    private void PrimeEchoFilter()
    {
        var noise = new Random(17);
        const int lag = FilterDelayMs / 10;
        Span<float> taps = stackalloc float[lag * 160];
        taps.Clear();
        // One second of 16 kHz excitation, followed by 400 ms of
        // silence to drain the render history. This runs at CPU speed.
        const int excite = 100, drain = 40;
        for (int n = 0; n < excite + drain; n++)
        {
            var current = taps.Slice(n % lag * 160, 160);
            for (int i = 0; i < _input[0].Length; i++)
                _input[0][i] = current[i * 160 / _input[0].Length] * 0.4f;
            for (int i = 0; i < current.Length; i++)
                current[i] = n < excite ? (noise.NextSingle() - 0.5f) * 0.1f : 0;
            for (int i = 0; i < Frame; i++)
                _reference[0][i] = current[i / 3];
            Reverse();
            Check(_apm.ProcessStream(_input, _capture, _capture, _voice));
        }
    }

    private void Reverse()
    {
        Check(_apm.ProcessReverseStream(_reference, _mono, _mono, _discard));
        _apm.SetStreamDelayMs(FilterDelayMs);
    }

    private int ReadReference(long time, WindowsAudioOutput? playback, string? endpoint)
    {
        // The submitted samples are from before the volume of Windows and from another clock. Mixed into a frame
        // of loopback they are clicks, louder than the sound itself, that no filter can follow.
        int covered = Speakers.Read(time, _reference[0]);
        _submitted = false;
        if (covered > Frame / 2) return covered;
        _submitted = playback?.ReadRender(endpoint, time, _reference[0]) == true;
        return _submitted ? Speakers.Overlay(time, _reference[0]) : Speakers.Read(time, _reference[0]);
    }

    public ReadOnlySpan<float> Process(long time, ReadOnlySpan<float> mic,
        WindowsAudioOutput? playback = null, string? endpoint = null, bool hybrid = false)
    {
        if (mic.Length != _input[0].Length) throw new ArgumentException("Expected 10 ms of microphone audio.", nameof(mic));
        // A phone packet is already behind playout by capture, encoding and transit.
        // Spend 20 ms of that delay on reading complete WASAPI packets. Reading
        // ahead here alternates between the pre-DAC queue and a later loopback
        // clock on every burst. Keep this measurement clock fixed even when
        // the reference passed to AEC3 needs a different offset.
        int lookback = hybrid ? PhoneLookbackMs : -10;
        int coverage = 0, offset = lookback;
        float gain = 1;
        if (_echo)
        {
            var renderTime = time - TimeSpan.TicksPerMillisecond * lookback;
            int lag;
            if (!hybrid && _path.DelayMs is { } known) lag = known;
            else
            {
                coverage = ReadReference(renderTime, playback, endpoint);
                if (_reference[0].AsSpan().ContainsAnyExcept(0f)) _lastRender = time;
                else if (hybrid && _lastRender != 0 && time - _lastRender > TimeSpan.TicksPerSecond)
                {
                    _path.Reacquire();
                    _lastRender = 0;
                }
                lag = _path.Update(_reference[0], mic, hybrid);
            }
            // A fast phone can have less than 30 ms left after the lookback.
            // Once measured, give that time back to the filter, using at most
            // the current mic frame. Keep the initial lookback until a match.
            if (hybrid && (lag > 0 || _path.DelayMs.HasValue))
                offset = Math.Max(0, lookback + lag - FilterDelayMs);
            else
                offset += Math.Max(0, lag - FilterDelayMs);
            if (offset != lookback || (!hybrid && _path.DelayMs.HasValue))
                coverage = ReadReference(time - offset * TimeSpan.TicksPerMillisecond, playback, endpoint);
            if (!_submitted) Volatile.Write(ref _uncovered, _uncovered + Frame - coverage);
            _replay.Add(mic, _reference[0]);
            _near.Add(mic, _reference[0]);
            gain = _gain.Apply(_reference[0]);
            Reverse();
            if (_reference[0].AsSpan().ContainsAnyExcept(0f)) _lastReference = time;
            HasReference = _lastReference > 0 && time - _lastReference is >= 0 and < 1_500_000;
        }
        mic.CopyTo(_input[0]);
        Check(_apm.ProcessStream(_input, _capture, _capture, _voice));
        // A hardware mute must also silence filter history and AEC comfort noise.
        if (!mic.ContainsAnyExcept(0f)) Array.Clear(_voice[0]);
        if (_echo) _metrics.Add(mic, _voice[0], _reference[0], gain, coverage, _submitted, _lastReference == time,
            _path.DelayMs + lookback, offset, Speakers.LatestEnd == 0 ? null :
                (time + 100_000 - Speakers.LatestEnd) / TimeSpan.TicksPerMillisecond);
        return _voice[0];
    }

    /// <summary>See <see cref="IMicrophoneStream.Recheck"/>. Any thread may call this.</summary>
    public Func<SpeakerCheck>? Recheck(double seconds)
    {
        if (_replay.Last(seconds) is not { } frames) return null;
        return () =>
        {
            var size = frames[0].Mic.Length;
            using var again = new LocalVoiceProcessor(size * 100);
            var voice = new float[frames.Length * size];
            var played = new float[frames.Length * Frame];
            var gain = ReferenceGain.For(frames.Max(frame => frame.Reference.Max(Math.Abs)));
            // The first pass only learns the room. The time between the two signals is already settled.
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < frames.Length; i++)
                {
                    for (int j = 0; j < Frame; j++) again._reference[0][j] = frames[i].Reference[j] * gain;
                    again._reference[0].CopyTo(played, i * Frame);
                    again.Reverse();
                    frames[i].Mic.CopyTo(again._input[0], 0);
                    Check(again._apm.ProcessStream(again._input, again._capture, again._capture, again._voice));
                    again._voice[0].CopyTo(voice, i * size);
                }
            var wanted = Math.Min(frames.Length, (int)Math.Ceiling(seconds * 100));
            return new(WindowsMicrophone.Resample(voice[^(wanted * size)..], size * 100, 16_000),
                WindowsMicrophone.Resample(played[^(wanted * Frame)..], Rate, 16_000));
        };
    }

    private static void Check(ApmError error)
    {
        if (error != ApmError.NoError) throw new InvalidOperationException($"Local microphone processing: {error}");
    }

    public void Dispose()
    {
        _apm.Dispose();
        _mono.Dispose();
        _capture.Dispose();
    }
}

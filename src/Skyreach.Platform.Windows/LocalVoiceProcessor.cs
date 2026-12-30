using SoundFlow.Extensions.WebRtc.Apm;

namespace Skyreach.Platform.Windows;

/// <summary>Two WASAPI clocks, in 100 ns QPC units. The loopback stream can stop delivering
/// packets altogether during silence. Never replay a previous turn through a hole in the timeline.</summary>
internal sealed class SpeakerTimeline
{
    private const int Capacity = LocalVoiceProcessor.Rate / 2;
    private readonly float[] _samples = new float[Capacity];
    private readonly long[] _positions = new long[Capacity];

    private static long Position(long ticks) => (long)Math.Round(ticks * (LocalVoiceProcessor.Rate / 1e7));

    public void Add(long time, ReadOnlySpan<float> samples, int rate = LocalVoiceProcessor.Rate)
    {
        if (rate != LocalVoiceProcessor.Rate)
            samples = WindowsMicrophone.Resample(samples.ToArray(), rate, LocalVoiceProcessor.Rate);
        var position = Position(time);
        foreach (var sample in samples)
        {
            var slot = (int)(position % Capacity);
            _positions[slot] = position++;
            _samples[slot] = sample;
        }
    }

    public void Read(long time, Span<float> destination)
    {
        var position = Position(time);
        for (var i = 0; i < destination.Length; i++, position++)
        {
            var slot = (int)(position % Capacity);
            destination[i] = _positions[slot] == position ? _samples[slot] : 0;
        }
    }
}

/// <summary>Local WebRTC audio processing only. Reverse audio never goes to the output buffer.</summary>
internal sealed class LocalVoiceProcessor : IDisposable
{
    public const int Rate = 48_000;
    public const int Frame = Rate / 100;
    private readonly AudioProcessingModule _apm = new();
    private readonly StreamConfig _mono = new(Rate, 1);
    private readonly float[][] _reference = [new float[Frame]], _discard = [new float[Frame]];
    private readonly float[][] _input, _voice;
    private readonly StreamConfig _capture;
    private readonly bool _echo;
    private long _lastReference;
    public bool HasReference { get; private set; }
    public SpeakerTimeline Speakers { get; } = new();

    public LocalVoiceProcessor(int captureRate = Rate, bool echo = true, bool noise = true)
    {
        _echo = echo;
        _capture = new(captureRate, 1);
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
        }
        catch { Dispose(); throw; }
    }

    public ReadOnlySpan<float> Process(long time, ReadOnlySpan<float> mic)
    {
        if (mic.Length != _input[0].Length) throw new ArgumentException("Expected 10 ms of microphone audio.", nameof(mic));
        // Feed the reference one frame ahead to cover small endpoint timestamp offsets.
        // The adaptive filter tracks the remaining DAC, acoustic and capture delay.
        if (_echo)
        {
            Speakers.Read(time + TimeSpan.TicksPerMillisecond * 10, _reference[0]);
            Check(_apm.ProcessReverseStream(_reference, _mono, _mono, _discard));
            _apm.SetStreamDelayMs(10);
            if (_reference[0].AsSpan().ContainsAnyExcept(0f)) _lastReference = time;
            HasReference = _lastReference > 0 && time - _lastReference is >= 0 and < 1_500_000;
        }
        mic.CopyTo(_input[0]);
        Check(_apm.ProcessStream(_input, _capture, _capture, _voice));
        // A hardware mute must also silence filter history and AEC comfort noise.
        if (!mic.ContainsAnyExcept(0f)) Array.Clear(_voice[0]);
        return _voice[0];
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

using Skyreach.Platform.Windows;
using Xunit.Abstractions;
using static Skyreach.Platform.Windows.LocalVoiceProcessor;

namespace Skyreach.App.Tests;

public sealed class LocalVoiceProcessorTests(ITestOutputHelper log)
{
    [Fact]
    public void ReferenceUsesPacketTimestampsAndGapsAreSilent()
    {
        var line = new SpeakerTimeline();
        var result = new float[Frame * 3];
        line.Add(100_000, [1, 2]);
        line.Add(300_000, [3, 4]);
        line.Read(100_000, result);
        Assert.Equal(1, result[0]);
        Assert.Equal(4, result[Frame * 2 + 1]);
        Assert.All(result.Skip(2).Take(Frame * 2 - 2), x => Assert.Equal(0, x));
        line.Read(5_100_000, result);
        Assert.All(result, x => Assert.Equal(0, x));
    }

    [Fact]
    public void ReverseAudioAloneNeverFeedsTheCable()
    {
        using var apm = new LocalVoiceProcessor();
        var silence = new float[Frame];
        for (int i = 1; i < 120; i++)
        {
            apm.Speakers.Add((i + 1) * 100_000, Speech(i, 197));
            Assert.False(apm.Process(i * 100_000, silence).ContainsAnyExcept(0f));
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void SuppressesNoiseAndDelayedEchoButKeepsNearSpeechDuringPlayback(bool hybrid, bool loseMic, bool loseReference)
    {
        const long origin = TimeSpan.TicksPerSecond; // Leave room for the phone's reference lookback.
        using var apm = new LocalVoiceProcessor();
        using var noiseOnly = new LocalVoiceProcessor(echo: false);
        var random = new Random(900);
        double noise = 0, clean = 0, echo = 0, residual = 0, withoutAec = 0, voice = 0, output = 0;
        var near = new List<float>();
        var mixed = new List<float>();
        for (var i = 1; i < 1100; i++)
        {
            if (i >= 300 && !(loseReference && i is >= 550 and < 556))
                apm.Speakers.Add(origin + (i + 1) * 100_000, Speech(i + 1, 197));
            var far = Speech(i - 4, 197);
            var local = Speech(i, 123);
            var input = new float[Frame];
            for (var j = 0; j < Frame; j++)
                input[j] = i < 305 ? (random.NextSingle() - 0.5f) * 0.015f :
                    0.5f * far[j] + (i >= 800 ? local[j] : 0);
            // A missing phone packet is zero-filled, a missing loopback packet leaves a time hole.
            var missing = loseMic && i is >= 500 and < 504;
            if (missing) Array.Clear(input);
            var result = apm.Process(origin + i * 100_000, input, hybrid: hybrid);
            var control = noiseOnly.Process(origin + i * 100_000, input, hybrid: hybrid);
            if (missing) Assert.False(result.ContainsAnyExcept(0f));
            for (var j = 0; j < Frame; j++)
            {
                if (i is >= 180 and < 300) { noise += input[j] * input[j]; clean += result[j] * result[j]; }
                if (i is >= 620 and < 800)
                {
                    echo += input[j] * input[j];
                    residual += result[j] * result[j];
                    withoutAec += control[j] * control[j];
                }
                if (i >= 900)
                {
                    voice += local[j] * local[j];
                    output += result[j] * result[j];
                    near.Add(local[j]);
                    mixed.Add(result[j]);
                }
            }
        }
        Assert.Equal(loseReference ? 60 : 0, apm.Speakers.GapMs);
        var best = 0d;
        for (var lag = 0; lag < 2 * Frame; lag += 2)
        {
            // Normalize over the same overlapping samples used for the dot product.
            double dot = 0, a = 0, b = 0;
            for (int i = lag; i < mixed.Count; i += 4)
            {
                dot += near[i - lag] * mixed[i];
                a += near[i - lag] * near[i - lag];
                b += mixed[i] * mixed[i];
            }
            best = Math.Max(best, dot / Math.Sqrt(a * b));
        }
        log.WriteLine($"Noise reduction {10 * Math.Log10(noise / clean):F1} dB, echo reduction {10 * Math.Log10(echo / residual):F1} dB, " +
            $"AEC over noise suppression alone {10 * Math.Log10(withoutAec / residual):F1} dB, " +
            $"double-talk level relative to near-only {10 * Math.Log10(output / voice):F1} dB, near correlation {best:F3}");
        Assert.True(residual < withoutAec * 0.1);
        Assert.True(clean < noise * 0.5);
        Assert.True(residual < echo * 0.1);
        Assert.True(output > voice * 0.08 && best > 0.5);
    }

    // Independent, pitch-modulated harmonic signals. No recordings.
    internal static float[] Speech(int frame, int pitch)
    {
        var samples = new float[Frame];
        for (var i = 0; i < Frame; i++)
        {
            double t = (frame * Frame + i) / (double)Rate;
            double phase = pitch * Math.Tau * t + 6 * Math.Sin(t * pitch / 13);
            samples[i] = (float)((0.13 + 0.09 * Math.Cos(t * pitch / 7)) *
                (Math.Sin(phase) + 0.6 * Math.Sin(3 * phase) + 0.25 * Math.Sin(9 * phase)));
        }
        return samples;
    }
}

using NAudio.Wave;
using Skyreach.Core.Phone;
using Skyreach.Core.Voice;
using Skyreach.Platform.Windows;
using Xunit.Abstractions;

namespace Skyreach.App.Tests;

public sealed class PlaybackOnsetTests(ITestOutputHelper log)
{
    private const int Frame = 480;
    private const long Start = 10000000;
    private static long Time(int frame) => Start + frame * 100000L;

    private sealed class Source(float[] samples) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
        private int _index;
        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++) buffer[offset + i] = samples[_index++ % samples.Length];
            return count;
        }
    }

    private static float[] Capture(string route, float[] reply, float[]? speech, bool late, int? delay = null)
    {
        var playback = new WindowsAudioOutput { SelectedDevice = "speakers" };
        using var output = new PhoneAudioOutput { Local = playback };
        var played = new float[1150 * Frame];
        var heard = new List<float>();
        var random = new Random(12);
        int n = 0, delivered = 0;
        bool Reference(SpeakerTimeline timeline)
        {
            // Loopback is timestamped correctly, but arrives in a later callback at each start.
            int age = (n - 100) % 340;
            int lag = late && age is >= 0 and < 40 ? (route == "virtual" ? 9 : 3) : 0;
            int end = n + 1 - lag;
            if (end > delivered)
            {
                timeline.Add(Time(delivered), played.AsSpan(delivered * Frame, (end - delivered) * Frame));
                delivered = end;
            }
            return true;
        }

        using var pc = route == "pc" ? new DirectVoice(48000, true, true, heard.AddRange, Reference, playback) : null;
        using var phone = route == "phone" ? new PhoneVoice(output, heard.AddRange, Reference) : null;
        using var cable = route == "virtual" ? new LocalVoiceProcessor() : null;
        WindowsAudioOutput.Pauser? stream = null;
        var packet = new float[320];
        for (; n < 1150; n++)
        {
            // First utterance, another stream after idle, then resume the latter.
            if (n is 100 or 440) stream = new(new Source(reply), playback, "speakers", () => Time(n));
            playback.Paused = n is >= 180 and < 440 or >= 520 and < 780 or >= 860;
            stream?.Read(played, n * Frame, Frame);
            int capture = cable == null ? n : n - 7;
            if (capture < 0) continue;
            var input = new float[Frame];
            for (int i = 0; i < Frame; i++)
            {
                // Transport, acoustic delay and a second reflection.
                int k = (capture - (delay ?? (pc != null ? 2 : 9))) * Frame + i;
                if (k >= 439) input[i] = played[k] * 0.55f + played[k - 439] * 0.17f;
                input[i] += (random.NextSingle() - 0.5f) * 0.006f;
                int at = (capture - 100) % 340 * Frame + i;
                if (speech != null && capture < 860 && at >= 0 && at < speech.Length) input[i] += speech[at];
            }
            if (pc != null) pc.Add(input, Time(n + 1));
            if (phone != null)
            {
                for (int i = 0; i < 160; i++) packet[n % 2 * 160 + i] = input[i * 3];
                if (n % 2 == 1) phone.Add(new(7, (uint)(n - 1) * Frame, Time(n + 1), packet));
            }
            if (cable != null)
            {
                Reference(cable.Speakers);
                heard.AddRange(cable.Process(Time(capture), input, playback, "speakers").ToArray());
            }
        }
        pc?.Finish();
        phone?.Finish();
        return WindowsMicrophone.Resample(heard.ToArray(), phone == null ? 48000 : 16000, 16000);
    }

    private static List<int> Possible(float[] data, Func<float[], bool> detect)
    {
        var turns = new SpeechTurns();
        var gate = new LevelGate();
        var result = new List<int>();
        for (int i = 0; i + 512 <= data.Length; i += 512)
        {
            var frame = data[i..(i + 512)];
            gate.Add(frame);
            var active = detect(frame) && gate.Passes(LevelGate.Default, turns.Active);
            if (turns.Add(frame, active).Stage == SpeechStage.Possible) result.Add(i / 16);
        }
        return result;
    }

    [Theory]
    [InlineData("pc")]
    [InlineData("phone")]
    [InlineData("virtual")]
    public void FirstLaterAndResumedPlaybackCannotStartATurn(string route)
    {
        var reply = Enumerable.Range(0, 80).SelectMany(n => LocalVoiceProcessorTests.Speech(n, 197)).ToArray();
        static bool Detect(float[] frame) => frame.Max() > 0.08f;
        var control = Possible(Capture(route, reply, null, false), Detect);
        var delayed = Possible(Capture(route, reply, null, true), Detect);
        log.WriteLine($"possible=on time [{string.Join(",", control)}], late [{string.Join(",", delayed)}]");
        Assert.Empty(control);
        Assert.Empty(delayed);
    }

    [SkippableFact]
    public async Task SileroDoesNotHearTheStartOfSynthesizedPlayback()
    {
        Skip.If(!SpeechModels.IsInstalled(SpeechModels.Silero));
        var synth = WindowsVoice.Installed().FirstOrDefault(v => v.Language.StartsWith("en"));
        Skip.If(synth == null);
        var speech = new List<float>();
        await foreach (var samples in synth.SynthesizeAsync("Are you ready for the meeting today?", CancellationToken.None))
            speech.AddRange(samples);
        var audio = WindowsMicrophone.Resample(speech.ToArray(), synth.SampleRate, 48000);
        var reply = audio[Array.FindIndex(audio, x => Math.Abs(x) > 0.02)..];
        speech.Clear();
        await foreach (var samples in synth.SynthesizeAsync("Wait, stop there!", CancellationToken.None))
            speech.AddRange(samples);
        var local = WindowsMicrophone.Resample(speech.ToArray(), synth.SampleRate, 48000);
        var near = local[Array.FindIndex(local, x => Math.Abs(x) > 0.02)..][..(60 * Frame)];
        using var vad = new SileroDetector();
        var counts = new List<(string Route, int Delay, int Echo, int Speech)>();
        foreach (var (route, delay) in new[] { ("pc", 2), ("phone", 9), ("virtual", 9),
                     ("pc", 4), ("phone", 6), ("virtual", 13) })
        {
            vad.Reset();
            var detected = Possible(Capture(route, reply, null, true, delay), vad.IsSpeech);
            log.WriteLine($"possible={route} delay={delay} [{string.Join(",", detected)}]");
            vad.Reset();
            var spoken = Possible(Capture(route, reply, near, true, delay), vad.IsSpeech);
            log.WriteLine($"possible={route} near [{string.Join(",", spoken)}]");
            counts.Add((route, delay, detected.Count, spoken.Count));
            for (int i = 0; i < spoken.Count; i++)
                Assert.InRange(spoken[i] - (1000 + i * 3400), 0, 350);
        }
        Assert.All(counts, count => Assert.Equal((0, 3), (count.Echo, count.Speech)));
    }

    [Theory]
    [InlineData("pc")]
    [InlineData("phone")]
    [InlineData("virtual")]
    public void InterruptionAtTheFirstSampleRetainsItsFirstSyllable(string route)
    {
        var reply = Enumerable.Range(0, 80).SelectMany(n => LocalVoiceProcessorTests.Speech(n, 197)).ToArray();
        var near = Enumerable.Range(0, 60).SelectMany(n => LocalVoiceProcessorTests.Speech(n, 123)).ToArray();
        var captured = Capture(route, reply, near, true);
        var possible = Possible(captured, frame => frame.Max() > 0.08f);
        log.WriteLine($"possible={route} [{string.Join(",", possible)}]");
        Assert.Equal(3, possible.Count);
        for (int i = 0; i < 3; i++)
        {
            var start = 1000 + i * 3400;
            // Correlate just the first 120 ms, allowing for the APM filter delay.
            double best = 0;
            for (int lag = 0; lag < 480; lag++)
            {
                double xy = 0, xx = 0, yy = 0;
                for (int j = 0; j < 1920; j++)
                {
                    var x = near[j * 3];
                    var y = captured[start * 16 + j + lag];
                    xy += x * y;
                    xx += x * x;
                    yy += y * y;
                }
                best = Math.Max(best, xy / Math.Sqrt(xx * yy));
            }
            log.WriteLine($"onset={start} ms correlation={best:F2}");
            Assert.True(best > 0.5);
            Assert.True(LevelGate.Decibels(captured.AsSpan(start * 16, 1920)) > -30);
        }
    }

    [Fact]
    public void FilterStartupNeverPublishesTheProbeAsSpeechOrReference()
    {
        using var processor = new LocalVoiceProcessor();
        var quiet = Enumerable.Repeat(1e-7f, Frame).ToArray();
        for (int i = 0; i < 20; i++)
        {
            var samples = processor.Process(Time(i), quiet);
            Assert.False(processor.HasReference);
            Assert.True(LevelGate.Decibels(samples) < -60);
        }
    }

    [Fact]
    public void RenderTimingFollowsTheAcousticPathAndDoesNotJumpDuringDoubleTalk()
    {
        var path = new RenderDelay();
        var random = new Random(11);
        var signal = Enumerable.Range(0, 100 * Frame).Select(_ => random.NextSingle() - 0.5f).ToArray();
        var mic = new float[160];
        for (int n = 0; n < 100; n++)
        {
            for (int j = 0; j < mic.Length; j++)
                mic[j] = (n >= 11 ? signal[(n - 11) * Frame + j * 3] * 0.4f : 0)
                    + (n >= 50 ? random.NextSingle() - 0.5f : 0);
            path.Update(signal.AsSpan(n * Frame, Frame), mic);
            if (n >= 50) Assert.InRange(path.DelayMs!.Value, 109, 111);
        }
    }

    [Fact]
    public void RealLoopbackOverridesRenderEvenWhenSilentAndEndpointsStayIsolated()
    {
        var playback = new WindowsAudioOutput();
        var source = new Source([0.3f]);
        var stream = new WindowsAudioOutput.Pauser(source, playback, "A", () => Start);
        var read = new float[Frame];
        stream.Read(read, 0, Frame);
        var reference = new float[Frame];
        Assert.False(playback.ReadRender("B", Start, reference));
        Assert.True(playback.ReadRender("A", Start, reference));
        Assert.Equal(read, reference);
        var loopback = new SpeakerTimeline();
        loopback.Add(Start, [0, 0.7f]);
        loopback.Overlay(Start, reference);
        Assert.Equal(0, reference[0]);
        Assert.Equal(0.7f, reference[1]);
        Assert.Equal(0.3f, reference[2]);
    }
}

using Concentus;
using Concentus.Enums;
using Skyreach.Core.Phone;
using Skyreach.Core.Voice;
using Skyreach.Platform.Windows;
using Xunit.Abstractions;

namespace Skyreach.App.Tests;

public sealed class PhoneVoiceTests(ITestOutputHelper log)
{
    private const long Start = 10_000_000;
    private const int Frame = 160;

    [Theory]
    [InlineData(48000, 35)]
    [InlineData(44100, 95)]
    public void DelayedPhoneEchoAndNoiseAreSuppressedButNearSpeechSurvives(int rate, int transport)
    {
        using var output = new PhoneAudioOutput { Local = new WindowsAudioOutput() };
        int sent = 0, render = 0;
        var result = new List<float>();
        var input = new List<float>();
        var near = new List<float>();
        var random = new Random(91);
        static float[] Far(int n) => n >= 200 && n % 120 < 85
            ? LocalVoiceProcessorTests.Speech(n, 197) : new float[480];
        var phone = new PhoneMicrophone(deliver => new PhoneVoice(output, deliver, timeline =>
        {
            while (render < sent)
            {
                var samples = WindowsMicrophone.Resample(Far(render), 48000, rate);
                timeline.Add(Start + render * 100000L, samples, rate);
                render++;
            }
            return true;
        }));
        using var listener = phone.Listen("", result.AddRange, _ => { });
        for (int n = 0; n < 1200; n += 2)
        {
            // 20 ms RTP, including wrap, 100 ppm clock drift and bursty transport.
            int jitter = n % 48 == 0 ? 39 : random.Next(0, 9);
            long arrival = Start + (n + 2) * 100010L + (transport + jitter) * 10000L;
            sent = Math.Max(sent, (int)((arrival - Start) / 100000));
            for (int i = n; i < n + 2; i++)
            {
                var far = Far(i - 3);
                var local = i >= 960 ? LocalVoiceProcessorTests.Speech(i, 123) : new float[480];
                for (int j = 0; j < 480; j += 3)
                {
                    near.Add(local[j]);
                    input.Add(local[j] + 0.45f * far[j] + 0.012f * (random.NextSingle() - 0.5f));
                }
            }
            phone.Feed(new(7, unchecked((uint)(n - 20) * 480), arrival, input.GetRange(n * Frame, 2 * Frame).ToArray()));
        }
        Assert.Equal(1198 * Frame, result.Count);
        double Reduction(int first, int last)
        {
            double Energy(List<float> data) => data.GetRange(first * Frame, (last - first) * Frame).Sum(x => x * x);
            return 10 * Math.Log10(Energy(input) / Energy(result));
        }
        var noise = Reduction(100, 200);
        var echo = Reduction(360, 960);
        double correlation = 0, ratio = 0;
        for (int lag = 0; lag < 2 * Frame; lag++)
        {
            double xy = 0, xx = 0, yy = 0;
            for (int i = 968 * Frame; i < result.Count; i += 4)
            {
                float x = near[i - lag], y = result[i];
                xy += x * y;
                xx += x * x;
                yy += y * y;
            }
            correlation = Math.Max(correlation, xy / Math.Sqrt(xx * yy));
            ratio = 10 * Math.Log10(yy / xx);
        }
        log.WriteLine($"NS {noise:F1} dB, echo {echo:F1} dB, near level {ratio:F1} dB, correlation {correlation:F2}");
        Assert.True(noise > 3 && echo > 10 && ratio > -11 && correlation > 0.5);
        phone.Forget();
    }

    [Fact]
    public void SelectionChangeDropsOldReferenceAndMissingLoopbackKeepsCapture()
    {
        var playback = new WindowsAudioOutput { SelectedDevice = "first" };
        using var output = new PhoneAudioOutput { Local = playback };
        var heard = new List<float>();
        var available = true;
        using var voice = new PhoneVoice(output, heard.AddRange, timeline =>
        {
            if (playback.SelectedDevice == "missing") throw new IOException("No loopback");
            // Hybrid capture reads the speaker packet 20 ms before the first mic frame.
            if (available) timeline.Add(Start - 200000, Enumerable.Repeat(0.1f, 9600).ToArray());
            return true;
        });
        void Send(int index) => voice.Add(new(7, (uint)index * 1440, Start + (index + 1) * 300000L,
            LocalVoiceProcessorTests.Speech(index, 123)));
        Send(0);
        Assert.True(voice.CancelsEcho);
        playback.SelectedDevice = "second";
        available = false;
        Send(1);
        Assert.False(voice.CancelsEcho);
        playback.SelectedDevice = "missing";
        Send(2);
        Send(3);
        Assert.False(voice.CancelsEcho);
        Assert.Contains(heard.Skip(6 * Frame), sample => Math.Abs(sample) > 0.01);
        playback.SelectedDevice = "first";
        available = true;
        Send(4);
        Assert.True(voice.CancelsEcho);
        voice.Finish();
        Assert.Equal(15 * Frame, heard.Count);
    }

    [Fact]
    public void PreRollAndManualTailAreFilteredOnceAndDoNotCrossRoutesOrConnections()
    {
        using var output = new PhoneAudioOutput { Local = new WindowsAudioOutput() };
        int reads = 0;
        var phone = new PhoneMicrophone(deliver => new PhoneVoice(output, deliver, timeline =>
        {
            reads++;
            // First reference available to the fourth processed 10 ms mic frame.
            timeline.Add(Start + 100000, LocalVoiceProcessorTests.Speech(1, 197));
            return true;
        }));
        var onset = LocalVoiceProcessorTests.Speech(0, 123);
        phone.Feed(new(1, 0, Start + 300000, onset));
        var heard = new List<float>();
        using var listener = phone.Listen("", heard.AddRange, _ => { });
        Assert.False(listener.CancelsEcho);
        Assert.Equal(Frame, heard.Count);
        phone.Feed(new(1, 1440, Start + 500000, new float[320]));
        Assert.Contains(heard, x => Math.Abs(x) > 0.01);
        using var single = new LocalVoiceProcessor(16000);
        for (int i = 0; i < 3; i++)
            Assert.Equal(single.Process(Start + i * 100000L, onset.AsSpan(i * Frame, Frame)).ToArray(),
                heard.GetRange(i * Frame, Frame));
        phone.Feed(new(1, 2400, Start + 600000, new float[160]));
        Assert.True(listener.CancelsEcho);
        output.Local = null;
        phone.Feed(new(1, 2880, Start + 900000, new float[480]));
        Assert.False(listener.CancelsEcho);
        int before = reads;
        phone.Feed(new(1, 4320, Start + 1200000, new float[480]));
        Assert.Equal(before, reads);
        phone.Forget();
        phone.Feed(new(2, 0, Start + 1200000, onset));
        using var manual = phone.Start("");
        phone.Feed(new(2, 1440, Start + 1400000, new float[187]));
        var audio = manual.Stop();
        Assert.Equal(667, audio.Length);
        Assert.Contains(audio.Take(3 * Frame), x => Math.Abs(x) > 0.01);
        Assert.False(audio.Take(onset.Length).SequenceEqual(onset));
        phone.Forget();
    }

    [SkippableFact]
    public async Task InstalledSileroHearsTheInterruptionButNotRepeatedSynthesizedReplies()
    {
        Skip.If(!SpeechModels.IsInstalled(SpeechModels.Silero));
        var synth = WindowsVoice.Installed().FirstOrDefault(v => v.Language.StartsWith("en"));
        Skip.If(synth == null);
        async Task<float[]> Speech(string text)
        {
            var data = new List<float>();
            await foreach (var samples in synth.SynthesizeAsync(text, CancellationToken.None)) data.AddRange(samples);
            return WindowsMicrophone.Resample(data.ToArray(), synth.SampleRate, 48000);
        }
        var reply = await Speech("Please check the meeting time.");
        var interruption = await Speech("Wait, I have a question.");
        var raw = new List<float>();
        var pc = new List<float>();
        var remote = new List<float>();
        using var output = new PhoneAudioOutput { Local = new WindowsAudioOutput() };
        var render = new float[480 * 1200];
        for (int i = 100; i < 1100; i += 125)
            Array.Copy(reply, 0, render, i * 480, Math.Min(85 * 480, reply.Length));
        int n = 0, played = 0;
        bool Reference(SpeakerTimeline timeline)
        {
            int count = Math.Min(played * 480, render.Length);
            int start = Math.Max(0, count - 4800);
            timeline.Add(Start + start / 480 * 100000L, render.AsSpan(start, count - start));
            return true;
        }
        using var desktop = new DirectVoice(16000, true, true, pc.AddRange, Reference);
        using var phone = new PhoneVoice(output, remote.AddRange, Reference);
        using var encoder = OpusCodecFactory.CreateEncoder(16000, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        var decoder = new OpusReceiver(16000);
        var packet = new byte[1275];
        for (; n < 1200; n += 2)
        {
            var block = new float[320];
            for (int j = 0; j < block.Length; j++)
            {
                var index = n * 480 + j * 3;
                var local = index - 850 * 480;
                block[j] = 0.4f * render[Math.Max(0, index - 4 * 480)]
                    + (local >= 0 && local < interruption.Length ? interruption[local] : 0);
            }
            raw.AddRange(block);
            var end = Start + (n + 2) * 100000L;
            played = n + 2;
            desktop.Add(block, end);
            played += 6;
            int bytes = encoder.Encode(block, block.Length, packet, packet.Length);
            var received = decoder.Add(new RtpPacket(7, n / 2, 111, packet[..bytes]),
                (uint)n * 480, end + 600000 + n % 7 * 10000);
            phone.Add(Assert.Single(received));
        }
        desktop.Finish();
        phone.Finish();
        using var vad = new SileroDetector();
        (int Echo, int Speech) Count(List<float> data)
        {
            vad.Reset();
            int echo = 0, speech = 0;
            var turns = new SpeechTurns();
            var gate = new LevelGate();
            for (int offset = 0; offset + 512 <= data.Count; offset += 512)
            {
                var frame = data.GetRange(offset, 512).ToArray();
                gate.Add(frame);
                var active = vad.IsSpeech(frame) && gate.Passes(LevelGate.Default, turns.Active);
                if (turns.Add(frame, active).Stage != SpeechStage.Possible) continue;
                if (offset < 850 * Frame) echo++;
                else speech++;
            }
            return (echo, speech);
        }
        var before = Count(raw);
        var after = Count(pc);
        var hybrid = Count(remote);
        log.WriteLine($"Silero Possible (echo, speech) raw={before}, PC={after}, phone={hybrid}");
        Assert.True(before.Echo > 0);
        Assert.Equal((0, 1), after);
        Assert.Equal((0, 1), hybrid);
    }
}

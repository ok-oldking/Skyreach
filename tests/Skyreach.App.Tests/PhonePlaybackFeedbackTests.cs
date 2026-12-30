using Concentus;
using Concentus.Enums;
using NAudio.Wave;
using Skyreach.Core.Phone;
using Skyreach.Core.Voice;
using Skyreach.Platform.Windows;
using Xunit.Abstractions;

namespace Skyreach.App.Tests;

public sealed class PhonePlaybackFeedbackTests(ITestOutputHelper log)
{
    private sealed class Source(float[] samples) : ISampleProvider
    {
        private int _at;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++) buffer[offset + i] = samples[_at++ % samples.Length];
            return count;
        }
    }

    [Fact]
    public void LateLoopbackWaitIsBoundedAndDrainsEveryPhoneSample()
    {
        const long start = 10_000_000;
        var speaker = new WindowsAudioOutput { SelectedDevice = "pc" };
        var stream = new WindowsAudioOutput.Pauser(new Source([0.1f]), speaker, "pc", () => start);
        stream.Read(new float[9600], 0, 9600);
        using var output = new PhoneAudioOutput { Local = speaker };
        var heard = new List<float>();
        bool caughtUp = false;
        using var phone = new PhoneVoice(output, heard.AddRange, timeline =>
        {
            if (caughtUp) timeline.Add(start, new float[9600]);
            return true;
        });
        void Send(int n) => phone.Add(new(7, (uint)n * 960, start + (n + 1) * 200_000L, new float[320]));
        Send(0);
        Send(1);
        Assert.Empty(heard);
        Send(2);
        Send(3);
        Assert.Equal(320, heard.Count); // A stalled loopback cannot hold more than 60 ms.
        caughtUp = true;
        Send(4);
        Assert.Equal(4 * 320, heard.Count);
        phone.Finish();
        Assert.Equal(5 * 320, heard.Count);
    }

    [SkippableTheory]
    [InlineData(0, 2, 3, false)]
    [InlineData(0, 2, 3, true)]
    [InlineData(0, 3, 3, false)]
    [InlineData(0, 3, 3, true)]
    [InlineData(0, 3, 6, false)]
    [InlineData(0, 4, 3, false)]
    // A 60 ms loopback burst can arrive after both the normal capture buffer
    // and the 20 ms lookback. The queued signal leads actual playout by 30 ms.
    [InlineData(0, 15, 6, false)]
    [InlineData(0, 15, 6, true)]
    [InlineData(0, 6, 3, false)]
    [InlineData(0, 15, 3, false)]
    [InlineData(6, 15, 0, false)]
    [InlineData(15, 6, 3, false)]
    [InlineData(0, 6, 3, true)]
    [InlineData(0, 15, 3, true)]
    public async Task OnlyAnInterruptionPausesPlayback(int initial, int delay, int late, bool interrupt)
    {
        Skip.If(!SpeechModels.IsInstalled(SpeechModels.Silero));
        var synth = WindowsVoice.Installed().FirstOrDefault(v => v.Language.StartsWith("en"));
        Skip.If(synth == null);
        var data = new List<float>();
        await foreach (var samples in synth.SynthesizeAsync("Please check the meeting time. Are you ready for the meeting today?", CancellationToken.None))
            data.AddRange(samples);
        var reply = WindowsMicrophone.Resample(data.ToArray(), synth.SampleRate, 48000);
        data.Clear();
        await foreach (var samples in synth.SynthesizeAsync("Wait, stop there!", CancellationToken.None))
            data.AddRange(samples);
        var near = WindowsMicrophone.Resample(data.ToArray(), synth.SampleRate, 16000);
        near = near[Array.FindIndex(near, x => Math.Abs(x) > 0.02)..];
        const int frame = 480;
        static long Time(int n) => 10000000 + n * 100000L;
        var render = new float[1605 * frame];
        int n = 0, delivered = 0, resumes = 0;
        var random = new Random(15);
        var pauses = new List<int>();
        var speaker = new WindowsAudioOutput { SelectedDevice = "pc" };
        var stream = new WindowsAudioOutput.Pauser(new Source(reply), speaker, "pc", () => Time(n));
        using var output = new PhoneAudioOutput { Local = speaker };
        using var vad = new SileroDetector();
        var turns = new SpeechTurns();
        var gate = new LevelGate();
        var utterances = new List<float[]>();
        var pending = new Queue<float>();
        void Listen(float[] samples)
        {
            if (n < 200) return;
            foreach (var x in samples) pending.Enqueue(x);
            while (pending.Count >= 512)
            {
                var chunk = new float[512];
                for (int j = 0; j < chunk.Length; j++) chunk[j] = pending.Dequeue();
                gate.Add(chunk);
                var active = vad.IsSpeech(chunk) && gate.Passes(LevelGate.Default, turns.Active);
                var (stage, audio) = turns.Add(chunk, active);
                if (stage == SpeechStage.Ended) utterances.Add(audio!);
                if (stage == SpeechStage.Possible)
                {
                    speaker.Paused = true;
                    pauses.Add(n * 10);
                }
                if (stage is SpeechStage.Ended or SpeechStage.TooShort)
                {
                    speaker.Paused = false;
                    resumes++;
                }
            }
        }
        bool Reference(SpeakerTimeline timeline)
        {
            int end = Math.Max(delivered, n + 2 - (n % 8 == 0 ? 0 : late));
            timeline.Add(Time(delivered), render.AsSpan(delivered * frame, (end - delivered) * frame));
            delivered = end;
            return true;
        }
        using var phone = new PhoneVoice(output, Listen, Reference);
        using var encoder = OpusCodecFactory.CreateEncoder(16000, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        var decoder = new OpusReceiver(16000);
        var packet = new byte[1275];
        for (; n < 1600; n += 2)
        {
            // An earlier sound on the same endpoint, then idle before speech.
            if (initial > 0 && n is >= 30 and < 90)
                for (int j = 0; j < frame * 2; j++)
                    render[n * frame + j] = (random.NextSingle() - 0.5f) * 0.15f;
            // 30 ms queued for playout. Reference() delivers the resulting
            // loopback in bursts, on its actual presentation clock.
            if (n is >= 240 and < 1300) stream.Read(render, (n + 3) * frame, 2 * frame);
            var block = new float[320];
            for (int j = 0; j < block.Length; j++)
            {
                int k = (n - (n < 180 ? initial : delay)) * frame + j * 3;
                block[j] = (random.NextSingle() - 0.5f) * 0.001f;
                if (k >= 439) block[j] += render[k] * 0.55f + render[k - 439] * 0.17f;
                int at = (n - 480) * 160 + j;
                if (interrupt && at >= 0 && at < near.Length) block[j] += near[at];
            }
            int bytes = encoder.Encode(block, block.Length, packet, packet.Length);
            var arrival = Time(n + 2) + random.Next(150000) + 10L * n;
            phone.Add(Assert.Single(decoder.Add(new RtpPacket(7, n / 2, 111, packet[..bytes]), (uint)n * frame, arrival)));
            if (n == 380 || pauses.LastOrDefault() == n * 10 && n > 0)
                log.WriteLine($"{n * 10} ms {phone.EchoDiagnostics}");
        }
        log.WriteLine($"pauses=[{string.Join(",", pauses)}], resumes={resumes}");
        Assert.Equal(interrupt ? 1 : 0, pauses.Count);
        Assert.Equal(pauses.Count, resumes);
        Assert.Equal(pauses.Count, utterances.Count);
        if (!interrupt) return;
        Assert.InRange(pauses[0], 4800, 5200);
        var captured = Assert.Single(utterances);
        double best = 0;
        for (int lag = 0; lag < 16000; lag++)
        {
            double xx = 0, yy = 0, xy = 0;
            for (int i = 0; i < 1920; i += 4)
            {
                float x = near[i], y = captured[lag + i];
                xx += x * x;
                yy += y * y;
                xy += x * y;
            }
            if (yy > 0) best = Math.Max(best, xy / Math.Sqrt(xx * yy));
        }
        log.WriteLine($"First syllable correlation={best:F2}");
        Assert.True(best > 0.5);
    }
}

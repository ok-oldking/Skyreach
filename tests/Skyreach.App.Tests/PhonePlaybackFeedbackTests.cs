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
    public Task OnlyAnInterruptionPausesPlayback(int initial, int delay, int late, bool interrupt) =>
        CheckPlayback("hybrid", initial, delay, late, interrupt);

    [SkippableTheory]
    [InlineData("pc", 2, false)]
    [InlineData("pc", 2, true)]
    [InlineData("phone", 10, false)]
    [InlineData("phone", 10, true)]
    public Task SameDevicePlayback(string route, int delay, bool interrupt) =>
        CheckPlayback(route, 0, delay, 0, interrupt);

    [SkippableTheory]
    [InlineData("external", 0, false)]
    [InlineData("hybrid", 0, false)]
    [InlineData("external", 15, false)]
    [InlineData("hybrid", 15, false)]
    [InlineData("external", 40, false)]
    [InlineData("hybrid", 40, false)]
    [InlineData("external", 15, true)]
    [InlineData("hybrid", 15, true)]
    [InlineData("external", 40, true)]
    [InlineData("hybrid", 40, true)]
    public Task ShorterPacketDelayDuringPcPlaybackOnlyTriggersOnNearSpeech(string route, int dropMs, bool interrupt) =>
        CheckPlayback(route, 0, 10, 3, interrupt, dropMs);

    private async Task CheckPlayback(string route, int initial, int delay, int late, bool interrupt, int? dropMs = null)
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
        long lastArrival = 0;
        var random = new Random(15);
        var pauses = new List<int>();
        var speaker = new WindowsAudioOutput { SelectedDevice = "pc" };
        var source = new Source(reply);
        var stream = new WindowsAudioOutput.Pauser(source, speaker, "pc", () => Time(n));
        using var output = new PhoneAudioOutput { Local = route == "phone" ? null : speaker };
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
                    output.Paused = true;
                    pauses.Add(n * 10);
                }
                if (stage is SpeechStage.Ended or SpeechStage.TooShort)
                {
                    output.Paused = false;
                    resumes++;
                }
            }
        }
        bool Reference(SpeakerTimeline timeline)
        {
            int now = dropMs == null ? n + 2 : (int)((lastArrival - Time(0)) / 100000);
            int end = Math.Clamp(now - (n % 8 == 0 ? 0 : late), delivered, n + 5);
            timeline.Add(Time(delivered), render.AsSpan(delivered * frame, (end - delivered) * frame));
            delivered = end;
            return true;
        }
        using var pc = route == "pc" ? new DirectVoice(16000, false, false, Listen, Reference, speaker) : null;
        using var phone = pc == null ? new PhoneVoice(output, Listen, Reference) : null;
        using var downlink = route == "phone" ? OpusCodecFactory.CreateEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_AUDIO) : null;
        using var receiver = downlink != null ? OpusCodecFactory.CreateDecoder(48000, 1) : null;
        var mix = new float[frame * 2];
        using var encoder = OpusCodecFactory.CreateEncoder(16000, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        var decoder = new OpusReceiver(16000);
        var packet = new byte[1275];
        for (; n < 1600; n += 2)
        {
            // An earlier sound on the same endpoint, then idle before speech.
            if (initial > 0 && n is >= 30 and < 90)
                for (int j = 0; j < frame * 2; j++)
                    render[n * frame + j] = (random.NextSingle() - 0.5f) * 0.15f;
            if (n is >= 240 and < 1300)
            {
                // PC loopback is delivered in bursts, 30 ms after submission.
                // Another app neither submits a Skyreach reference nor pauses for Free Mic.
                if (route == "external") source.Read(render, (n + 3) * frame, 2 * frame);
                else if (downlink == null) stream.Read(render, (n + 3) * frame, 2 * frame);
                else if (!output.Paused)
                {
                    // The phone gets Opus audio scheduled 60 ms ahead. Only the
                    // original mix is available to the desktop as a reference.
                    source.Read(mix, 0, mix.Length);
                    phone!.OnRendered(Time(n + 6), mix);
                    int length = downlink.Encode(mix, mix.Length, packet, packet.Length);
                    receiver!.Decode(packet.AsSpan(0, length), render.AsSpan((n + 6) * frame, mix.Length), mix.Length, false);
                }
            }
            var block = new float[320];
            for (int j = 0; j < block.Length; j++)
            {
                int k = (n - (n < 180 ? initial : delay)) * frame + j * 3;
                block[j] = (random.NextSingle() - 0.5f) * 0.001f;
                if (k >= 439) block[j] += render[k] * 0.55f + render[k - 439] * 0.17f;
                int at = (n - 480) * 160 + j;
                if (interrupt && at >= 0 && at < near.Length) block[j] += near[at];
            }
            if (pc != null)
            {
                pc.Add(block, Time(n + 2));
                continue;
            }
            int bytes = encoder.Encode(block, block.Length, packet, packet.Length);
            var arrival = Time(n + 2) + random.Next(150000) + 10L * n;
            if (dropMs is { } drop)
            {
                // 100 ms path + 40 ms transport + Opus. Drain the network queue
                // without changing RTP, the acoustic path or packet order.
                int changeAt = interrupt ? 470 : 570;
                arrival += (n < changeAt ? 40 : 40 - drop) * TimeSpan.TicksPerMillisecond;
                lastArrival = arrival = Math.Max(lastArrival, arrival);
            }
            phone!.Add(Assert.Single(decoder.Add(new RtpPacket(7, n / 2, 111, packet[..bytes]), (uint)n * frame, arrival)));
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
        double best = 0, level = double.NegativeInfinity;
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
            if (yy > 0 && xy / Math.Sqrt(xx * yy) > best)
            {
                best = xy / Math.Sqrt(xx * yy);
                level = 10 * Math.Log10(yy / xx);
            }
        }
        log.WriteLine($"First syllable correlation={best:F2}, relative level={level:F1} dB");
        Assert.True(best > 0.5);
        Assert.True(level > -15); // Correlation alone would also pass nearly muted audio.
    }
}

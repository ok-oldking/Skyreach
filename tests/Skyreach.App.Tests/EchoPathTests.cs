using Concentus;
using Concentus.Enums;
using Skyreach.Core.Phone;
using Skyreach.Core.Voice;
using Skyreach.Platform.Windows;
using Xunit.Abstractions;

namespace Skyreach.App.Tests;

/// <summary>Another app plays speech in a room. Each case runs in several rooms, because one lucky room proves nothing.</summary>
public sealed class EchoPathTests(ITestOutputHelper log)
{
    private const int Frame = 480, Seconds = 24, Start = 3;
    private const long Origin = 10_000_000_000, Tick = 100_000;
    private static readonly int[] Rooms = [1, 2, 3, 4, 5, 6];

    /// <param name="Level">The peak of what the PC plays. The speakers make up for it, so the echo stays the same.</param>
    private sealed record Setup(string Route, float Level = 0.5f, float Echo = 0.15f, double ShiftMs = 0, bool Talk = false);

    [SkippableTheory]
    // A player at a low volume, with the speakers turned up.
    [InlineData("direct", 0.015f, 0.15f, 0)]
    [InlineData("virtual", 0.015f, 0.15f, 0)]
    // The network delay changes while something plays.
    [InlineData("virtual", 0.5f, 0.15f, 25)]
    [InlineData("direct", 0.5f, 0.15f, -20)]
    // The filter does not know the room yet when loud speakers start.
    [InlineData("direct", 0.5f, 0.5f, 0)]
    [InlineData("virtual", 0.5f, 0.5f, 0)]
    [InlineData("pc", 0.5f, 0.5f, 0)]
    // Louder in the microphone than on the PC.
    [InlineData("direct", 0.25f, 0.8f, 0)]
    [InlineData("virtual", 0.25f, 0.8f, 0)]
    [InlineData("pc", 0.25f, 0.8f, 0)]
    public async Task SpeechFromThePcAloneStaysOut(string route, float level, float echo, double shiftMs)
    {
        var heard = await RunAsync(new(route, level, echo, shiftMs));
        // One short leak in all of the rooms is possible.
        Assert.InRange(heard.Sum(turns => turns.Count), 0, 1);
    }

    [SkippableTheory]
    [InlineData("direct", 0.5f)]
    [InlineData("virtual", 0.5f)]
    [InlineData("pc", 0.5f)]
    [InlineData("direct", 0.015f)]
    [InlineData("virtual", 0.015f)]
    [InlineData("pc", 0.015f)]
    public async Task APersonIsHeardOverIt(string route, float level)
    {
        var heard = await RunAsync(new(route, level, Talk: true));
        Assert.InRange(heard.Count(turns => turns.Any(at => at is > 13.4 and < 15.5)), Rooms.Length - 1, Rooms.Length);
    }

    [Fact]
    public void OnlyAQuietReferenceIsAmplified()
    {
        var gain = new ReferenceGain();
        float Play(float level, int frames)
        {
            float last = 0;
            for (var i = 0; i < frames; i++)
            {
                var frame = new float[Frame];
                frame[i % Frame] = level;
                var factor = gain.Apply(frame);
                last = frame.Max();
                Assert.Equal(level * factor, last, 5);
                Assert.True(last < 1);
            }
            return last;
        }
        // A normal level stays as it is, also over a short quiet passage.
        Assert.Equal(0.3f, Play(0.3f, 100));
        Assert.Equal(0.01f, Play(0.01f, 900));
        Assert.Equal(0.3f, Play(0.3f, 200));
        // A lasting quiet level comes into range, and a loud one ends that before it clips.
        Assert.Equal(0.5f, Play(0.01f, 2100), 3);
        Assert.Equal(0.8f, Play(0.8f, 1));
        gain = new ReferenceGain();
        Assert.Equal(0.5f, Play(0.01f, 30), 3);
        Assert.Equal(0, Play(0, 5000));
        Assert.Equal(0.5f, Play(0.01f, 1), 3);
    }

    private async Task<List<double>[]> RunAsync(Setup setup)
    {
        Skip.If(!SpeechModels.IsInstalled(SpeechModels.Silero));
        var voices = WindowsVoice.Installed().Where(v => v.Language.StartsWith("en")).ToList();
        Skip.If(voices.Count == 0);
        async Task<float[]> Say(ISystemVoice voice, string text)
        {
            var parts = new List<float>();
            await foreach (var samples in voice.SynthesizeAsync(text, CancellationToken.None)) parts.AddRange(samples);
            var speech = WindowsMicrophone.Resample(parts.ToArray(), voice.SampleRate, 48_000);
            var peak = speech.Max(Math.Abs);
            return Array.ConvertAll(speech, x => x / peak);
        }
        var video = await Say(voices[0], "Hello everyone. Today we are going to look at the price of this new computer. Last year it was more than " +
            "eight thousand, and now it is only two thousand, so what should we do? Many people thought that it would never succeed.");
        var person = await Say(voices[^1], "Please open this file and check it for me");
        var result = await Task.WhenAll(Rooms.Select(room => Task.Run(() => Hear(setup, room, video, person))));
        for (var i = 0; i < result.Length; i++) log.WriteLine($"room {Rooms[i]}: sent speech from [{string.Join(", ", result[i].Select(t => t.ToString("F1")))}] s");
        return result;
    }

    /// <summary>When the turns started that free mic would send.</summary>
    private static List<double> Hear(Setup setup, int room, float[] video, float[] person)
    {
        const int total = Seconds * 48_000;
        var random = new Random(room);
        var played = new float[total];
        for (var i = Start * 48_000; i < total; i++) played[i] = video[(i - Start * 48_000) % video.Length] * setup.Level;
        var microphone = Microphone(setup, random, played, person);

        var now = Origin;
        var delivered = 0;
        bool Speakers(SpeakerTimeline timeline)
        {
            // Packets of 10 ms with the timestamp noise of a real loopback, read a little after they end.
            for (; delivered < total / Frame && Origin + (delivered + 1) * Tick + 40_000 <= now; delivered++)
                timeline.Add(Origin + delivered * Tick + random.Next(-100, 101), played.AsSpan(delivered * Frame, Frame));
            return true;
        }
        using var detector = new SileroDetector();
        var turns = new SpeechTurns();
        var gate = new LevelGate();
        var pending = new List<float>();
        var sent = new List<double>();
        var position = 0;
        var started = 0;
        // As in FreeMic, with the same second pass.
        void Deliver(float[] samples, Func<double, Func<float[]>?> recheck)
        {
            pending.AddRange(samples);
            for (; pending.Count >= SpeechTurns.FrameSize; position += SpeechTurns.FrameSize)
            {
                var frame = pending.GetRange(0, SpeechTurns.FrameSize).ToArray();
                pending.RemoveRange(0, SpeechTurns.FrameSize);
                gate.Add(frame);
                var (stage, audio) = turns.Add(frame, detector.IsSpeech(frame) && gate.Passes(LevelGate.Default, turns.Active));
                if (stage == SpeechStage.Possible) started = position;
                if (stage != SpeechStage.Ended) continue;
                using var second = new SileroDetector();
                if (recheck(audio!.Length / 16_000.0 + 0.3) is not { } again || FreeMic.HasSpeech(again(), second, LevelGate.Default)) sent.Add(started / 16_000.0);
            }
        }
        var speaker = new WindowsAudioOutput { SelectedDevice = "pc" };
        if (setup.Route == "pc")
        {
            DirectVoice pc = null!;
            using var owner = pc = new DirectVoice(48_000, false, false, x => Deliver(WindowsMicrophone.Resample(x, 48_000, 16_000), pc.Recheck), Speakers, speaker);
            for (var i = 0; i < total; i += Frame)
            {
                now = Origin + (i / Frame + 1) * Tick + random.Next(20_000, 50_000);
                pc.Add(microphone.AsSpan(i, Frame).ToArray(), now);
            }
        }
        else
        {
            var packets = Packets(setup, random, microphone);
            if (setup.Route == "direct") Direct(packets);
            else Virtual(packets);
        }
        return sent;

        void Direct(List<(long Arrival, uint Timestamp, byte[] Data)> packets)
        {
            using var phoneOutput = new PhoneAudioOutput { Local = speaker };
            PhoneVoice phone = null!;
            using var owner = phone = new PhoneVoice(phoneOutput, x => Deliver(x, phone.Recheck), Speakers);
            var decoder = new OpusReceiver(16_000);
            foreach (var (arrival, timestamp, data) in packets)
            {
                now = arrival;
                foreach (var block in decoder.Add(new RtpPacket(7, timestamp / 960, 111, data), timestamp, arrival)) phone.Add(block);
            }
        }

        // The loop of the virtual microphone, without the cable.
        void Virtual(List<(long Arrival, uint Timestamp, byte[] Data)> packets)
        {
            using var buffer = new PhoneMicBuffer();
            using var processor = new LocalVoiceProcessor();
            var next = 0;
            for (; now < packets[^1].Arrival + 1_500_000; now += 30_000)
            {
                Speakers(processor.Speakers);
                for (; next < packets.Count && packets[next].Arrival <= now; next++) buffer.Insert(7, packets[next].Timestamp, packets[next].Data, packets[next].Arrival);
                buffer.Drain(now, (time, samples) => Deliver(WindowsMicrophone.Resample(
                    processor.Process(time, samples, speaker, "pc", hybrid: true).ToArray(), 48_000, 16_000), processor.Recheck));
            }
        }
    }

    private static float[] Microphone(Setup setup, Random random, float[] played, float[] person)
    {
        // A direct sound and a decaying tail of 350 ms, 45 ms after the PC played it.
        const int delay = 45 * 48;
        var path = new (int At, float Gain)[300];
        path[0] = (delay, 1);
        for (var i = 1; i < path.Length; i++)
        {
            var at = random.Next(50, 16_800);
            path[i] = (delay + at, (random.NextSingle() - 0.5f) * 0.45f * MathF.Exp(-6.9f * at / 16_800));
        }
        var result = new float[played.Length];
        foreach (var (at, gain) in path)
        {
            var scale = gain * setup.Echo / setup.Level;
            for (var i = Math.Max(at, Start * 48_000); i < result.Length; i++) result[i] += played[i - at] * scale;
        }
        for (var i = 0; i < result.Length; i++) result[i] += (random.NextSingle() - 0.5f) * 0.001f;
        if (setup.Talk) for (var i = 0; i < person.Length; i++) result[14 * 48_000 + i] += person[i] * 0.3f;
        return result;
    }

    private static List<(long Arrival, uint Timestamp, byte[] Data)> Packets(Setup setup, Random random, float[] microphone)
    {
        using var encoder = OpusCodecFactory.CreateEncoder(48_000, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        encoder.Bitrate = 32_000;
        var packets = new List<(long, uint, byte[])>();
        var data = new byte[1275];
        long last = 0;
        for (var i = 0; i < microphone.Length / 960; i++)
        {
            var length = encoder.Encode(microphone.AsSpan(i * 960, 960), 960, data, data.Length);
            // Mostly a few milliseconds of jitter, now and then more.
            var late = 25 - 4 * Math.Log(1 - random.NextDouble()) + (random.Next(40) == 0 ? random.Next(30) : 0);
            if (i > 400) late += setup.ShiftMs;
            last = Math.Max(last + 1000, Origin + (i + 1) * 2 * Tick + (long)(late * TimeSpan.TicksPerMillisecond));
            packets.Add((last, (uint)i * 960, data[..length]));
        }
        return packets;
    }
}

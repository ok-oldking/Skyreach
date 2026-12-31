using Concentus;
using Concentus.Enums;
using Skyreach.Core;
using Skyreach.Core.Phone;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;
using Skyreach.Platform.Windows;
using Xunit.Abstractions;

namespace Skyreach.App.Tests;

/// <summary>Another app plays speech in a room. Each case runs in several rooms, because one lucky room proves nothing.</summary>
public sealed class EchoPathTests(ITestOutputHelper log) : IDisposable
{
    private const int Frame = 480, Seconds = 24;
    private const long Origin = 10_000_000_000, Tick = 100_000;
    private static readonly int[] Rooms = [1, 2, 3, 4, 5, 6];

    /// <param name="Level">The peak of what the PC plays. The speakers make up for it, so the echo stays the same.</param>
    /// <param name="Start">When the sound begins and ends, in seconds after the microphone.</param>
    /// <param name="Leveled">The phone changes its level all the time, as its own voice processing does. No linear filter can follow that.</param>
    private sealed record Setup(string Route, float Level = 0.5f, float Echo = 0.15f, double ShiftMs = 0, bool Talk = false, int Start = 3, double Stop = Seconds, bool Leveled = false);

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
    [InlineData("direct")]
    [InlineData("virtual")]
    [InlineData("pc")]
    public async Task AWordThatPlaysWhenTheMicrophoneOpensStaysOut(string route)
    {
        // The turn is as long as everything heard so far. Without a second pass, it is sent in most of the rooms.
        var heard = await RunAsync(new(route, 0.02f, 0.5f, Start: 0, Stop: 0.6));
        Assert.InRange(heard.Sum(turns => turns.Count), 0, 1);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EchoThatTheFilterCannotFollowIsKnownByItsWords(bool talk)
    {
        Skip.If(!Directory.Exists(Model));
        var heard = await RunAsync(new("direct", Echo: talk ? 0.3f : 0.5f, Talk: talk, Start: talk ? 3 : 0, Leveled: true));
        if (talk) Assert.InRange(heard.Count(turns => turns.Any(at => at is > 11 and < 15.5)), Rooms.Length - 1, Rooms.Length);
        else Assert.InRange(heard.Sum(turns => turns.Count), 0, 1);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WordsFromTheSpeakersAreKnownEvenWithoutAnyFilter(bool leveled)
    {
        Skip.If(!Directory.Exists(Model));
        var video = await SayAsync(Voices()[0], "Last year it was more than eight thousand, and now it is only two thousand, so what should we do?");
        var played = new float[8 * 48_000];
        for (var i = 0; i < Math.Min(played.Length, video.Length); i++) played[i] = video[i] * 0.5f;
        var known = 0;
        foreach (var room in Rooms)
        {
            var microphone = Microphone(new("direct", Echo: 0.05f, Start: 0, Leveled: leveled), new Random(room), played, []);
            // From the middle of a sentence into the middle of another.
            string Part(float[] audio) => Words(WindowsMicrophone.Resample(audio[48_000..(5 * 48_000)], 48_000, 16_000));
            var (heard, source) = (Part(microphone), Part(played));
            log.WriteLine($"room {room}: [{heard}] of [{source}]");
            if (FreeMic.IsOwnSpeech(heard, source)) known++;
        }
        Assert.InRange(known, Rooms.Length - 1, Rooms.Length);
    }

    [Theory]
    // The microphone has just opened, and the caller asks for a little more than there is.
    [InlineData(250, 2.8, true)]
    // The filter started anew during the words, so their beginning is not known.
    [InlineData(250, 3.2, false)]
    [InlineData(1500, 14, true)]
    [InlineData(1500, 15.1, false)]
    public void TheSecondPassNeedsAllOfTheWords(int frames, double seconds, bool known)
    {
        var replay = new EchoReplay();
        for (var i = 0; i < frames; i++) replay.Add(new float[Frame], [0.1f]);
        Assert.Equal(known, replay.Last(seconds) != null);
        for (var i = 0; i < 1500; i++) replay.Add(new float[Frame], [0f]);
        Assert.Null(replay.Last(3));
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

    private static readonly string Model = Path.Combine(AppPaths.DefaultConfigDirectory(AppPaths.AppFolderName), "models", "stt", SpeechModels.XAsr);
    private readonly LocalSpeechRecognizer _recognizer = new() { ModelFolder = Model };
    private string Words(float[] audio) => FreeMic.Normalize(_recognizer.Transcribe(SpeechModels.XAsr, audio));
    public void Dispose() => _recognizer.Dispose();

    private static List<ISystemVoice> Voices()
    {
        var voices = WindowsVoice.Installed().Where(v => v.Language.StartsWith("en")).ToList<ISystemVoice>();
        Skip.If(voices.Count == 0);
        return voices;
    }

    private static async Task<float[]> SayAsync(ISystemVoice voice, string text)
    {
        var parts = new List<float>();
        await foreach (var samples in voice.SynthesizeAsync(text, CancellationToken.None)) parts.AddRange(samples);
        var speech = WindowsMicrophone.Resample(parts.ToArray(), voice.SampleRate, 48_000);
        var peak = speech.Max(Math.Abs);
        return Array.ConvertAll(speech, x => x / peak);
    }

    private async Task<List<double>[]> RunAsync(Setup setup)
    {
        Skip.If(!SpeechModels.IsInstalled(SpeechModels.Silero));
        var voices = Voices();
        var video = await SayAsync(voices[0], "Hello everyone. Today we are going to look at the price of this new computer. Last year it was more than " +
            "eight thousand, and now it is only two thousand, so what should we do? Many people thought that it would never succeed.");
        var person = await SayAsync(voices[^1], "Please open this file and check it for me");
        var result = await Task.WhenAll(Rooms.Select(room => Task.Run(() => Hear(setup, room, video, person))));
        for (var i = 0; i < result.Length; i++) log.WriteLine($"room {Rooms[i]}: sent speech from [{string.Join(", ", result[i].Select(t => t.ToString("F1")))}] s");
        return result;
    }

    /// <summary>When the turns started that free mic would send.</summary>
    private List<double> Hear(Setup setup, int room, float[] video, float[] person)
    {
        const int total = Seconds * 48_000;
        var random = new Random(room);
        var played = new float[total];
        for (var i = setup.Start * 48_000; i < Math.Min(total, setup.Stop * 48_000); i++) played[i] = video[(i - setup.Start * 48_000) % video.Length] * setup.Level;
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
        void Deliver(float[] samples, Func<double, Func<SpeakerCheck>?> recheck)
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
                if (recheck(audio!.Length / 16_000.0 + 0.3) is { } again)
                {
                    var check = again();
                    if (!FreeMic.HasSpeech(check.Voice, second, LevelGate.Default)) continue;
                    if (setup.Leveled)
                    {
                        var (text, left, source) = (Words(audio), Words(check.Voice), Words(check.Played));
                        lock (log) log.WriteLine($"room {room} at {started / 16_000.0:F1}: same={FreeMic.IsOwnSpeech(left, source)} first [{text}] left [{left}] of [{source}]");
                        if (text.Length == 0 || FreeMic.IsOwnSpeech(left.Length == 0 ? text : left, source)) continue;
                    }
                }
                sent.Add(started / 16_000.0);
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
            for (var i = Math.Max(at, setup.Start * 48_000); i < result.Length; i++) result[i] += played[i - at] * scale;
        }
        if (setup.Leveled)
            for (var i = 0; i < result.Length; i++) result[i] = MathF.Tanh(4 * result[i]) / 4 * MathF.Pow(10, 0.4f * MathF.Sin(i * (0.00025f + 0.00003f * random.Next(2))));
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

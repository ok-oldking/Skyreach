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
    /// <param name="Own">Skyreach reads it. Its samples are also known before they play, but louder, from before the volume of Windows.</param>
    /// <param name="Quiet">The second in which the sound goes on after a pause of four.</param>
    /// <param name="At">The second in which the person talks.</param>
    /// <param name="Stall">The thread of the virtual microphone stands still for so many ms, every three seconds.</param>
    /// <param name="Loopback">For how long Windows keeps the sound of the speakers, in ms.</param>
    /// <param name="Leaks">All of the video gets past the first filter and counts as speech that is louder than the speakers.</param>
    /// <param name="Leveled">The phone changes its level all the time, as its own voice processing does. No linear filter can follow that.</param>
    private sealed record Setup(string Route, float Level = 0.5f, float Echo = 0.15f, double ShiftMs = 0, bool Talk = false, int Start = 3, double Stop = Seconds, bool Leveled = false, bool Own = false, double Quiet = 0, float Person = 0.3f, bool Dropouts = false, double At = 14, int Length = Seconds, int Stall = 0, int Loopback = LocalAudioDevices.LoopbackMs, bool Leaks = false);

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
    [InlineData(false, 4)]
    [InlineData(true, 4)]
    // A part of a long turn, which must have no other words in it either.
    [InlineData(false, 14)]
    [InlineData(true, 14)]
    public async Task WordsFromTheSpeakersAreKnownEvenWithoutAnyFilter(bool leveled, int seconds)
    {
        Skip.If(!Directory.Exists(Model));
        var video = await SayAsync(Voices()[0], "Last year it was more than eight thousand, and now it is only two thousand, so what should we do?" +
            (seconds > 4 ? " Many people thought that it would never succeed. Today we are going to look at the price of this new computer and at everything that changed since then." : ""));
        var played = new float[(seconds + 4) * 48_000];
        for (var i = 0; i < Math.Min(played.Length, video.Length); i++) played[i] = video[i] * 0.5f;
        var known = 0;
        foreach (var room in Rooms)
        {
            var microphone = Microphone(new("direct", Echo: 0.05f, Start: 0, Leveled: leveled), new Random(room), played, []);
            // From the middle of a sentence into the middle of another.
            string Part(float[] audio) => Words(WindowsMicrophone.Resample(audio[48_000..((seconds + 1) * 48_000)], 48_000, 16_000));
            var (heard, source) = (Part(microphone), Part(played));
            log.WriteLine($"room {room}: [{heard}] of [{source}]");
            if (FreeMic.IsOwnSpeech(heard, source) && (seconds == 4 || !FreeMic.HasOtherWords(heard, source))) known++;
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

    /// <summary>The same sound, once read by Skyreach and once played by another app. Neither shows a recording or pauses a reply.</summary>
    [SkippableTheory]
    [InlineData("pc", 0.05f, false)]
    [InlineData("pc", 0.5f, false)]
    [InlineData("direct", 0.05f, false)]
    [InlineData("direct", 0.5f, false)]
    [InlineData("direct", 0.5f, true)]
    [InlineData("virtual", 0.05f, false)]
    [InlineData("virtual", 0.5f, false)]
    [InlineData("virtual", 0.5f, true)]
    public async Task TheSpeakersAloneNeverLookLikeARecording(string route, float echo, bool leveled)
    {
        foreach (var own in new[] { true, false })
        {
            var heard = await HearAsync(new(route, 0.15f, echo, Leveled: leveled, Own: own, Quiet: 13));
            Assert.InRange(heard.Sum(result => result.Shown.Count), 0, 1);
        }
    }

    [SkippableTheory]
    [InlineData("pc", 0.15f, 0)]
    [InlineData("pc", 0.5f, 0)]
    [InlineData("direct", 0.15f, 0)]
    [InlineData("direct", 0.5f, 0)]
    [InlineData("virtual", 0.15f, 0)]
    [InlineData("virtual", 0.5f, 0)]
    // The reply goes on shortly before the words.
    [InlineData("pc", 0.15f, 13.8)]
    [InlineData("direct", 0.15f, 13.8)]
    [InlineData("virtual", 0.15f, 13.8)]
    public async Task WordsOverAReplyInterruptItAtOnceAndAreComplete(string route, float echo, double quiet)
    {
        var heard = await HearAsync(new(route, 0.15f, echo, Talk: true, Own: true, Quiet: quiet));
        var prompt = 0;
        foreach (var result in heard)
        {
            var at = result.Shown.FindIndex(time => time is > 14 and < 14.6);
            if (at < 0) continue;
            prompt++;
            // Everything from before the first syllable is still there.
            Assert.InRange(result.From[at], 11.5, 14);
        }
        Assert.InRange(prompt, Rooms.Length - 1, Rooms.Length);
    }

    [SkippableFact]
    public async Task VirtualMicAndLoopbackGapsDoNotInterruptAReplyButTheNextWordsDo()
    {
        var rooms = await HearAsync(new("virtual", 0.15f, Talk: true, Own: true, Dropouts: true));
        foreach (var room in rooms)
        {
            Assert.InRange(Assert.Single(room.Shown), 14, 14.6);
            Assert.InRange(Assert.Single(room.From), 11.5, 14);
            Assert.InRange(Assert.Single(room.Sent), 14, 14.6);
        }
    }

    /// <summary>A video without a pause, in a turn of 4.6 or 24.7 seconds. The phone changes its level, so the filter cannot follow.</summary>
    [SkippableTheory]
    [InlineData("virtual", 2.1, 0, false)]
    [InlineData("virtual", 21.7, 0, true)]
    [InlineData("direct", 21.7, 0, true)]
    [InlineData("virtual", 2.1, 300, false)]
    [InlineData("virtual", 21.7, 300, true)]
    public async Task AVideoOfAnyLengthIsNeverSent(string route, double seconds, int stall, bool leaks)
    {
        Skip.If(!Directory.Exists(Model));
        var heard = await HearAsync(new(route, Echo: 0.5f, Start: 1, Stop: 1 + seconds, Length: (int)seconds + 6, Leveled: true, Stall: stall, Leaks: leaks));
        Assert.InRange(heard.Sum(result => result.Sent.Count), 0, 1);
        // Otherwise this proves nothing about long turns.
        if (leaks) Assert.All(heard, result => Assert.InRange(result.Longest, 24, 25.5));
    }

    [SkippableTheory]
    [InlineData("virtual", 2, 0, true)]
    [InlineData("virtual", 11, 0, false)]
    [InlineData("virtual", 11, 0, true)]
    [InlineData("virtual", 20, 0, true)]
    [InlineData("direct", 11, 0, true)]
    [InlineData("virtual", 11, 300, true)]
    public async Task APersonAnywhereInALongVideoIsHeard(string route, double at, int stall, bool leaks)
    {
        Skip.If(!Directory.Exists(Model));
        var heard = await HearAsync(new(route, Echo: 0.3f, Start: 1, Stop: 23, Length: 29, Talk: true, At: at, Leveled: true, Stall: stall, Leaks: leaks));
        Assert.InRange(heard.Count(result => result.Sent.Zip(result.Until).Any(turn => turn.First < at + 1.5 && turn.Second > at + 1.5) ||
            result.Drafts.Any(start => start > at - 3 && start < at + 1.5)), Rooms.Length - 1, Rooms.Length);
    }

    /// <summary>The thread of the virtual microphone stands still while the phone and the PC go on.</summary>
    [SkippableTheory]
    [InlineData(200)]
    [InlineData(300)]
    [InlineData(400)]
    public async Task AStallDoesNotMakeAPersonOfTheSpeakersAndHidesNone(int stall)
    {
        foreach (var own in new[] { true, false })
        {
            var alone = await HearAsync(new("virtual", Echo: 0.3f, Own: own, Stall: stall));
            Assert.InRange(alone.Sum(result => result.Sent.Count), 0, 1);
            var talk = await HearAsync(new("virtual", 0.15f, Talk: true, Own: own, Stall: stall));
            Assert.InRange(talk.Count(result => result.Shown.Any(time => time is > 11 and < 14.9) &&
                result.Sent.Zip(result.Until).Any(turn => turn.First < 14.9 && turn.Second > 16)), Rooms.Length - 1, Rooms.Length);
        }
    }

    [Fact]
    public void OnlyTimeWithoutTheSpeakersCountsAsAGap()
    {
        using var processor = new LocalVoiceProcessor();
        const long start = 10_000_000;
        for (var i = 0; i < 100; i++)
        {
            if (i is < 40 or >= 60) processor.Speakers.Add(start + i * Tick, [.. Enumerable.Repeat(0.1f, Frame)]);
            processor.Process(start + i * Tick, new float[Frame], hybrid: true);
        }
        // 200 ms, and the 20 ms before the first packet.
        Assert.InRange(processor.ReferenceGapMs, 215, 225);
    }

    [Fact]
    public void ASampleLostToRoundingIsNeitherSilenceNorSoundFromBeforeTheVolume()
    {
        const long start = 10_000_000;
        var output = new WindowsAudioOutput { SelectedDevice = "pc" };
        var submitted = new Submission([.. Enumerable.Repeat(0.1f, 10 * Frame)]);
        new WindowsAudioOutput.Pauser(submitted, output, "pc", () => start).Read(new float[8 * Frame], 0, 8 * Frame);
        using var processor = new LocalVoiceProcessor();
        // The second packet is stamped 20 us late, almost one sample, and the third one is missing.
        processor.Speakers.Add(start, [.. Enumerable.Repeat(0.1f, Frame)]);
        processor.Speakers.Add(start + Tick + 200, [.. Enumerable.Repeat(0.1f, Frame)]);
        var frame = new float[Frame];
        Assert.Equal(Frame, processor.Speakers.Read(start + Tick, frame));
        Assert.All(frame, sample => Assert.Equal(0.1f, sample, 5));
        Assert.InRange(processor.Speakers.Read(start + 2 * Tick, frame), 0, 2);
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

    /// <param name="Sent">When the turns started that free mic would send.</param>
    /// <param name="Shown">When it would show a recording and pause a reply.</param>
    /// <param name="From">Where the audio of each of these turns begins.</param>
    /// <param name="Drafts">When the turns started that wait for the user.</param>
    /// <param name="Until">Where the audio of each sent turn ends.</param>
    /// <param name="Longest">The longest turn in seconds, whatever became of it.</param>
    private sealed record Result(List<double> Sent, List<double> Shown, List<double> From, List<double> Drafts, List<double> Until, double Longest);

    private async Task<List<double>[]> RunAsync(Setup setup) => [.. (await HearAsync(setup)).Select(result => result.Sent)];

    private async Task<Result[]> HearAsync(Setup setup)
    {
        Skip.If(!SpeechModels.IsInstalled(SpeechModels.Silero));
        var voices = Voices();
        var video = await SayAsync(voices[0], "Hello everyone. Today we are going to look at the price of this new computer. Last year it was more than " +
            "eight thousand, and now it is only two thousand, so what should we do? Many people thought that it would never succeed.");
        var person = await SayAsync(voices[^1], "Please open this file and check it for me");
        var result = await Task.WhenAll(Rooms.Select(room => Task.Run(() => Hear(setup, room, video, person))));
        for (var i = 0; i < result.Length; i++) log.WriteLine($"room {Rooms[i]}: longest {result[i].Longest:F1} s, sent speech from [{string.Join(", ", result[i].Sent.Select(t => t.ToString("F1")))}] s, drafts [{string.Join(", ", result[i].Drafts.Select(t => t.ToString("F1")))}] s, shown at [{string.Join(", ", result[i].Shown.Select(t => t.ToString("F2")))}] s");
        return result;
    }

    private Result Hear(Setup setup, int room, float[] video, float[] person)
    {
        var total = setup.Length * 48_000;
        var random = new Random(room);
        var played = new float[total];
        for (var i = setup.Start * 48_000; i < Math.Min(total, setup.Stop * 48_000); i++) played[i] = video[(i - setup.Start * 48_000) % video.Length] * setup.Level;
        if (setup.Quiet > 0) Array.Clear(played, (int)((setup.Quiet - 4) * 48_000), 4 * 48_000);
        var microphone = Microphone(setup, random, played, person);

        var now = Origin;
        var delivered = 0;
        var lastRead = Origin;
        var speaker = new WindowsAudioOutput { SelectedDevice = "pc" };
        var submit = new Submission(played);
        // Before the volume of Windows, which this output device applies ahead of the loopback.
        var stream = new WindowsAudioOutput.Pauser(submit, speaker, "pc", () => Origin + (submit.Frames - 3) * Tick);
        bool Speakers(SpeakerTimeline timeline)
        {
            for (; setup.Own && submit.Frames < total / Frame && Origin + (submit.Frames - 3) * Tick <= now; submit.Frames++) stream.Read(new float[Frame], 0, Frame);
            // What nobody read in time is gone.
            var oldest = now - setup.Loopback * TimeSpan.TicksPerMillisecond;
            if (now - lastRead > 1_000_000) delivered = (int)Math.Max(delivered, (oldest - Origin) / Tick);
            lastRead = now;
            // Packets of 10 ms with the timestamp noise of a real loopback, read a little after they end.
            for (; delivered < total / Frame && Origin + (delivered + 1) * Tick + 40_000 <= now; delivered++)
            {
                var time = Origin + delivered * Tick + random.Next(-200, 201);
                if (setup.Dropouts && delivered is >= 1100 and < 1106) continue; // 60 ms absent from loopback only.
                timeline.Add(time, played.AsSpan(delivered * Frame, Frame));
            }
            return true;
        }
        using var detector = new SileroDetector();
        var turns = new SpeechTurns();
        var gate = new LevelGate();
        var pending = new List<float>();
        var (sent, shown, from, drafts, ends) = (new List<double>(), new List<double>(), new List<double>(), new List<double>(), new List<double>());
        var longest = 0.0;
        using var mic = new FreeMic(new WindowsMicrophone(), speaker, (_, audio) => { lock (_recognizer) return _recognizer.Transcribe(SpeechModels.XAsr, audio); });
        mic.MinLevel = () => LevelGate.Default;
        TurnParts parts = null!;
        var held = false;
        var position = 0;
        var started = 0;
        // As in FreeMic, with the same second pass.
        void Deliver(float[] samples, Func<double, Func<SpeakerCheck>?> recheck, bool speakersOnly)
        {
            pending.AddRange(samples);
            parts ??= new(recheck);
            for (; pending.Count >= SpeechTurns.FrameSize; position += SpeechTurns.FrameSize)
            {
                var frame = pending.GetRange(0, SpeechTurns.FrameSize).ToArray();
                pending.RemoveRange(0, SpeechTurns.FrameSize);
                gate.Add(frame);
                var speech = detector.IsSpeech(frame) && gate.Passes(LevelGate.Default, turns.Active);
                if (setup.Leaks) (speech, speakersOnly) = (position / 16_000.0 is var at && at > setup.Start && at < setup.Stop, false);
                var stage = turns.Advance(frame, speech);
                if (stage == SpeechStage.Possible) (started, held) = (position, true);
                if (held && speech && turns.Active && !speakersOnly)
                {
                    held = false;
                    if (stage != SpeechStage.Possible) turns.KeepLast(24_000);
                    var until = position + SpeechTurns.FrameSize;
                    shown.Add(until / 16_000.0);
                    from.Add((until - turns.Samples) / 16_000.0);
                }
                if (held) turns.KeepLast(160_000);
                else if (turns.Active && stage is SpeechStage.None or SpeechStage.Confirmed) parts.Follow(turns);
                if (stage == SpeechStage.TooShort) { turns.Reset(); parts.Clear(); }
                if (stage != SpeechStage.Ended) continue;
                var checks = parts.Take(turns);
                var audio = turns.Take();
                longest = Math.Max(longest, audio.Length / 16_000.0);
                var words = FreeMic.HeardWords.Other;
                if (!checks.Any(part => part.Recheck == null && part.Speech))
                {
                    var check = new FreeMic.PersonCheck(mic, room, checks, audio);
                    if (!check.FindSpeech()) continue;
                    if (setup.Leveled)
                    {
                        string text;
                        lock (_recognizer) text = Words(audio);
                        words = text.Length == 0 ? FreeMic.HeardWords.Speakers : check.CompareWords("", text);
                        lock (log) log.WriteLine($"room {room} at {started / 16_000.0:F1}: {audio.Length / 16_000.0:F1} s in {checks.Length} parts, held={held}, {words} [{text}]");
                        if (words == FreeMic.HeardWords.Speakers) continue;
                    }
                }
                (words == FreeMic.HeardWords.Unsure && held ? drafts : sent).Add(started / 16_000.0);
                if (words != FreeMic.HeardWords.Unsure || !held) ends.Add((position + SpeechTurns.FrameSize) / 16_000.0);
            }
        }
        if (setup.Route == "pc")
        {
            DirectVoice pc = null!;
            using var owner = pc = new DirectVoice(48_000, false, false, x => Deliver(WindowsMicrophone.Resample(x, 48_000, 16_000), pc.Recheck, pc.SpeakersOnly), Speakers, speaker);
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
        return new(sent, shown, from, drafts, ends, longest);

        void Direct(List<(long Arrival, uint Timestamp, byte[] Data)> packets)
        {
            using var phoneOutput = new PhoneAudioOutput { Local = speaker };
            PhoneVoice phone = null!;
            using var owner = phone = new PhoneVoice(phoneOutput, x => Deliver(x, phone.Recheck, phone.SpeakersOnly), Speakers);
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
            var stalls = 0;
            for (; now < packets[^1].Arrival + 1_500_000; now += 30_000)
            {
                if (setup.Stall > 0 && (now - Origin) / (300 * Tick) > stalls)
                {
                    stalls++;
                    now += setup.Stall * TimeSpan.TicksPerMillisecond;
                }
                Speakers(processor.Speakers);
                for (; next < packets.Count && packets[next].Arrival <= now; next++) buffer.Insert(7, packets[next].Timestamp, packets[next].Data, packets[next].Arrival);
                buffer.Drain(now, (time, samples) => Deliver(WindowsMicrophone.Resample(
                    processor.Process(time, samples, speaker, "pc", hybrid: true).ToArray(), 48_000, 16_000), processor.Recheck, processor.SpeakersOnly));
            }
        }
    }

    private sealed class Submission(float[] played) : NAudio.Wave.ISampleProvider
    {
        public int Frames;
        public NAudio.Wave.WaveFormat WaveFormat { get; } = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48_000, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            for (var i = 0; i < count; i++) buffer[offset + i] = played[Frames * Frame + i] * 3.5f;
            return count;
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
        if (setup.Talk) for (var i = 0; i < person.Length; i++) if ((int)(setup.At * 48_000) + i is var at && at < result.Length) result[at] += person[i] * setup.Person;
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
            if (setup.Dropouts && i is 400 or 401) continue; // Two lost 20 ms uplink packets.
            packets.Add((last, (uint)i * 960, data[..length]));
        }
        return packets;
    }
}

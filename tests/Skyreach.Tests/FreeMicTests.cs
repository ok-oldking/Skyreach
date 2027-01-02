using System.Threading.Channels;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using Skyreach.Core.Phone;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

public class FreeMicTests
{
    [Fact]
    public async Task PhoneAudioFeedsTwoTurnsWithASilentGapThenReturnsToManualRecording()
    {
        var phone = new PhoneMicrophone();
        using var output = new PhoneAudioOutput();
        using var mic = new FreeMic(phone, output, (_, _) => "test input", () => new Device());
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turns = Channel.CreateUnbounded<int>();
        mic.Listening += _ => ready.TrySetResult();
        mic.Accepted += said => turns.Writer.TryWrite(said.Id);
        mic.Start(new FreeMicOptions("Phone", "test", null, false));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        void Feed(int blocks, float value)
        {
            for (var i = 0; i < blocks; i++) phone.Feed(new(1, 0, 0, Enumerable.Repeat(value, SpeechTurns.FrameSize).ToArray()));
        }
        Feed(90, 0);
        for (var i = 0; i < 2; i++) { Feed(30, 0.25f); Feed(105, 0); }
        var first = await turns.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var second = await turns.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(first + 1, second);
        Assert.False(turns.Reader.TryRead(out _));
        mic.Stop();
        phone.Forget();
        using var recording = phone.Start("");
        Feed(1, 0.3f);
        Assert.Equal(SpeechTurns.FrameSize, recording.Stop().Length);
    }

    private sealed class Device : IMicrophone, IMicrophoneStream, IAudioOutput, ISpeechDetector
    {
        public readonly TaskCompletionSource<Action<float[]>> Samples = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action Lost = null!;
        public volatile bool Absent;
        public volatile bool Disposed;
        public bool NoMonitor;
        private volatile bool _speakersOnly;
        public bool SpeakersOnly { get => _speakersOnly; set => _speakersOnly = value; }
        public long? ReferenceGapMs { get; set; }
        public Func<double, Func<SpeakerCheck>?> Again = _ => null;
        public Func<SpeakerCheck>? Recheck(double seconds) => Again(seconds);
        private const string DeviceName = "Synthetic";
        MicrophoneDevice IMicrophoneStream.Device => new("id", DeviceName);
        public bool CancelsEcho { get; set; } = true;
        public string? Route => "test";
        public Action<float[]>? Played;
        private sealed class Follower(Device device) : IDisposable
        {
            public void Dispose() => device.Played = null;
        }
        public IDisposable? Monitor(Action<float[]> played)
        {
            if (NoMonitor) return null;
            Played = played;
            return new Follower(this);
        }
        public IReadOnlyList<string> InputDevices() => Absent ? [] : [DeviceName];
        public IMicrophoneStream Listen(MicrophoneDevice device, Action<float[]> samples, Action<bool> lost) =>
            Listen(device.Name, samples, lost);
        public IMicrophoneRecording Start(string deviceName) => throw new NotSupportedException();
        public IAudioStream Open(int sampleRate) => throw new NotSupportedException();
        public IMicrophoneStream Listen(string deviceName, Action<float[]> samples, Action<bool> lost)
        {
            if (Absent && deviceName == DeviceName) throw new MicrophoneDisconnectedException();
            Lost = () => lost(false);
            Samples.SetResult(samples);
            return this;
        }
        private Action? _onFrame;
        public Task AfterSamples(int samples)
        {
            var frames = samples / SpeechTurns.FrameSize;
            var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _onFrame = () => { if (--frames == 0) heard.TrySetResult(); };
            return heard.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        public bool IsSpeech(float[] frame)
        {
            _onFrame?.Invoke();
            return frame.Max() > 0.1f;
        }
        public void Reset() { }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task NamedInputAlreadyMissingAtStartupNeverOpensTheDefault()
    {
        var device = new Device { Absent = true };
        using var test = new Session(device);
        var missing = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Mic.Disconnected += name => missing.TrySetResult(name);
        test.Mic.Start(new FreeMicOptions("Synthetic", null, null, false));
        Assert.Equal("Synthetic", await missing.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(device.Samples.Task.IsCompleted);
        device.Absent = false;
        await device.Samples.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class Session : IDisposable
    {
        public readonly Device Device;
        public readonly FreeMic Mic;
        public string Transcript = "Where is the exit?";
        public float[]? Recognized;
        public Func<float[], string?>? Other;
        public Exception? Failure;
        private readonly Channel<string> _events = Channel.CreateUnbounded<string>();
        public Utterance? Last;
        private Action<float[]> _send = null!;

        public Session(Device device)
        {
            Device = device;
            Mic = new FreeMic(device, device, (_, audio) =>
            {
                if (Other?.Invoke(audio) is { } other) return other;
                Recognized = audio;
                return Failure == null ? Transcript : throw Failure;
            }, () => device);
            void Add(string text) => _events.Writer.TryWrite(text);
            Mic.Possible += id => Add($"possible {id}");
            Mic.Confirmed += id => Add($"confirmed {id}");
            Mic.Ended += id => Add($"ended {id}");
            Mic.Accepted += said => { Last = said; Add($"accepted {said.Id}{(said.CutOff ? " cut" : "")}{(said.Unchecked ? " unchecked" : "")}"); };
            Mic.Rejected += (id, reason) => Add($"rejected {id} {reason}".Trim());
            Mic.Failed += message => Add("failed " + message);
        }

        public async Task StartAsync(string? model = null, string? check = null, bool headphones = false, bool drafts = true)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Mic.Listening += _ => ready.TrySetResult();
            Mic.Start(new FreeMicOptions("", model, check, headphones, drafts));
            _send = await Device.Samples.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // In uneven blocks, as a device delivers them.
        public void Play(double seconds, bool speech, float volume = 0.3f)
        {
            var samples = Enumerable.Range(0, (int)(seconds * 16_000)).Select(i => speech ? volume * MathF.Sin(0.15f * i) : 0).ToArray();
            foreach (var block in samples.Chunk(seconds > 10 ? 7777 : 777)) _send(block);
        }

        /// <summary>The speakers play one sound while the microphone hears another, or the same a little later.</summary>
        public void PlayOver(float[] speakers, float[] microphone)
        {
            for (var at = 0; at < microphone.Length; at += 800)
            {
                // Nothing arrives from silent speakers, while the end of their sound is still on its way.
                if (at < speakers.Length) Device.Played!(speakers[at..Math.Min(at + 800, speakers.Length)]);
                _send(microphone[at..Math.Min(at + 800, microphone.Length)]);
            }
        }

        public async Task ExpectAsync(params string[] expected)
        {
            // A minute of sound takes five seconds on an idle computer. This only ends a test that hangs.
            foreach (var text in expected)
                Assert.Equal(text, await _events.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)));
        }

        public void ExpectNothing() => Assert.False(_events.Reader.TryRead(out var text), text);
        public void Dispose() => Mic.Dispose();
    }

    [Fact]
    public async Task SpeechIsSentInOrderAndClicksCostNothing()
    {
        using var test = new Session(new Device());
        await test.StartAsync();
        test.Play(2.2, false);
        test.Play(0.08, true);
        test.Play(2.2, false);
        for (var id = 1; id <= 2; id++)
        {
            test.Play(1.5, true);
            // A pause to think does not end the sentence.
            test.Play(1.2, false);
            test.Play(0.5, true);
            test.Play(2.2, false);
            await test.ExpectAsync($"possible {id}", $"confirmed {id}", $"ended {id}", $"accepted {id}");
            Assert.NotNull(test.Last!.OggOpus);
            Assert.Equal("", test.Last.Text);
        }
        test.ExpectNothing();
    }

    [Fact]
    public async Task ShortWordsCountAndShorterSoundsDoNot()
    {
        using var test = new Session(new Device());
        await test.StartAsync();
        test.Play(0.2, true);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 1", "rejected 1");
        test.Play(0.3, true);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 2", "ended 2", "accepted 2");
    }

    [Fact]
    public async Task SoundBelowTheMinimumLevelIsIgnoredUntilTheUserSpeaks()
    {
        using var test = new Session(new Device());
        var minimum = -18;
        test.Mic.MinLevel = () => minimum;
        Assert.True(double.IsNaN(test.Mic.Level));
        await test.StartAsync();
        // About -21 dB, which the detector takes for speech.
        test.Play(2, true, 0.12f);
        test.Play(2.2, false);
        // A loud click must not let quiet speech through.
        test.Play(0.05, true);
        test.Play(2, true, 0.12f);
        test.Play(2.2, false);
        // About -13 dB. The quieter end of the sentence still belongs to it.
        test.Play(1, true);
        test.Play(2, true, 0.12f);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", "accepted 1");
        test.ExpectNothing();

        // A change applies without restarting the microphone.
        minimum = LevelGate.Off;
        test.Play(1, true, 0.12f);
        await test.ExpectAsync("possible 2", "confirmed 2");
        for (var i = 0; i < 100 && !(test.Mic.Level is > -23 and < -20); i++) await Task.Delay(20);
        Assert.InRange(test.Mic.Level, -23, -20);
        test.Mic.Stop();
        Assert.True(double.IsNaN(test.Mic.Level));
    }

    [Theory]
    [InlineData(-60, -60)]
    [InlineData(-10, -10)]
    [InlineData(-61, -50)]
    [InlineData(0, -50)]
    public void TheMinimumLevelStaysInRange(int saved, int used)
    {
        Assert.Equal(-50, new Skyreach.Core.Configuration.AppSettings().FreeMicMinLevel);
        var settings = new Skyreach.Core.Configuration.AppSettings { FreeMicMinLevel = saved };
        settings.Normalize();
        Assert.Equal(used, settings.FreeMicMinLevel);
    }

    [Fact]
    public async Task ALocalModelSendsTextOrOnlyChecksAudio()
    {
        using (var test = new Session(new Device()))
        {
            await test.StartAsync(model: "m");
            test.Play(1, true);
            test.Play(2.2, false);
            await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", "accepted 1");
            Assert.Equal("Where is the exit?", test.Last!.Text);
            Assert.Null(test.Last.OggOpus);
            Assert.Null(test.Last.Transcript);
        }
        using (var test = new Session(new Device()))
        {
            await test.StartAsync(check: "m");
            test.Mic.OwnSpeech = () => "The exit is behind the waterfall on the left side.";
            test.Transcript = "is behind the waterfall on the left";
            test.Play(1, true);
            test.Play(2.2, false);
            await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", "rejected 1 Skyreach's own voice");
            // What the check understood goes along, for an agent that may not get the recording.
            test.Transcript = "What about the other door?";
            test.Play(1, true);
            test.Play(2.2, false);
            await test.ExpectAsync("possible 2", "confirmed 2", "ended 2", "accepted 2");
            Assert.Equal(("", "What about the other door?"), (test.Last!.Text, test.Last.Transcript));
            Assert.NotNull(test.Last.OggOpus);
        }
    }

    [Theory]
    [InlineData(true, 0.2)]
    [InlineData(true, 1.0)]
    [InlineData(false, 1.0)]
    [InlineData(false, 21.0)]
    public async Task WindowsNotificationKeepsOneCompleteUtteranceAcrossReferenceLoss(bool noMonitor, double before)
    {
        using var test = new Session(new Device { NoMonitor = noMonitor, CancelsEcho = !noMonitor });
        await test.StartAsync(model: "m");
        var prefix = Voice(1, before);
        var notification = Voice(4, 0.6);
        var during = Voice(2, 0.6).Zip(notification, (speech, sound) => speech + 0.05f * sound).ToArray();
        var after = Voice(3, 1);
        var heard = test.Device.AfterSamples(prefix.Length);
        test.PlayOver([], prefix);
        await heard;
        await test.ExpectAsync("possible 1");
        if (before >= 1) await test.ExpectAsync("confirmed 1");

        // A notification overlaps distinct speech. The playback reference can drop
        // out and return halfway through, including in the middle of a VAD frame.
        test.Device.CancelsEcho = false;
        heard = test.Device.AfterSamples(during.Length / 2);
        test.PlayOver([], during[..(during.Length / 2)]);
        await heard;
        test.Device.CancelsEcho = !noMonitor;
        test.PlayOver(noMonitor ? [] : notification[(notification.Length / 2)..], during[(during.Length / 2)..]);
        test.PlayOver([], after);
        test.Play(3.2, false);

        if (before < 1) await test.ExpectAsync("confirmed 1");
        await test.ExpectAsync("ended 1", "accepted 1");
        float[] expected = [.. prefix, .. during, .. after];
        Assert.Equal(expected, test.Recognized![..expected.Length]);
        test.ExpectNothing();
    }

    [Fact]
    public async Task ABriefSoundFromTheSpeakersIsNeverShown()
    {
        var device = new Device { SpeakersOnly = true };
        using var test = new Session(device);
        await test.StartAsync(model: "m");
        test.Play(0.2, true);
        var heard = device.AfterSamples(3 * 16_000);
        test.Play(3.2, false);
        await heard;
        test.ExpectNothing();
        // Without playback to compare, the next sound counts at once.
        device.SpeakersOnly = false;
        test.Play(1, true);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 2", "confirmed 2", "ended 2", "accepted 2");
    }

    [Fact]
    public async Task WordsOverTheSpeakersAreShownAtOnceWithTheirFirstSyllable()
    {
        var device = new Device { SpeakersOnly = true };
        using var test = new Session(device);
        await test.StartAsync(model: "m");
        // Echo for a while, then somebody talks over it.
        var heard = device.AfterSamples(6 * 16_000 - 512);
        test.Play(6, true, 0.2f);
        await heard;
        test.ExpectNothing();
        device.SpeakersOnly = false;
        var person = Voice(2, 1);
        test.PlayOver([], person);
        await test.ExpectAsync("possible 1", "confirmed 1");
        test.Play(2.2, false);
        await test.ExpectAsync("ended 1", "accepted 1");
        var at = test.Recognized.AsSpan().IndexOf(person);
        // The long echo before it is gone.
        Assert.InRange(at, 1, 16_000 * 3 / 2);
        test.ExpectNothing();
    }

    [Theory]
    [InlineData("Where is the exit?", true)]
    [InlineData("Um...", false)]
    public async Task QuietWordsUnderTheSpeakersAreCheckedAtTheirEnd(string transcript, bool sent)
    {
        var device = new Device { SpeakersOnly = true };
        var turns = 0;
        using var test = new Session(device) { Other = _ => turns++ == 0 ? transcript : "Where is the exit?" };
        await test.StartAsync(model: "m");
        var heard = device.AfterSamples(51_200);
        test.Play(1, true);
        test.Play(2.2, false);
        await heard;
        if (sent) await test.ExpectAsync("possible 1", "ended 1", "accepted 1");
        // Turns are checked in order, so the first one is done by now.
        device.SpeakersOnly = false;
        test.Play(1, true);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 2", "confirmed 2", "ended 2", "accepted 2");
        test.ExpectNothing();
    }

    [Fact]
    public async Task AnEchoOfAWholeReplyStaysShortEnoughForTheCheckAtItsEnd()
    {
        var asked = new List<double>();
        var device = new Device { SpeakersOnly = true, Again = seconds => { asked.Add(seconds); return () => new(new float[16_000], []); } };
        using var test = new Session(device);
        await test.StartAsync(model: "m");
        var heard = device.AfterSamples(33 * 16_000);
        test.Play(30, true);
        test.Play(4, false);
        await heard;
        Assert.InRange(Assert.Single(asked), 9, 14.9);
        Assert.Null(test.Recognized);
        test.ExpectNothing();
    }

    [Fact]
    public async Task HeadphonesSkipSpeakerComparison()
    {
        using var test = new Session(new Device { SpeakersOnly = true });
        await test.StartAsync(model: "m", headphones: true);
        Assert.Null(test.Device.Played);
        test.Play(1, true);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", "accepted 1");
    }

    /// <summary>Tones that each get louder and quieter in their own way, as in speech.</summary>
    internal static float[] Voice(int seed, double seconds)
    {
        var random = new Random(seed);
        var sound = new float[(int)(seconds * 16_000)];
        foreach (var tone in new[] { 260, 410, 620, 1010, 1580, 2510, 3990, 5900 })
        {
            double from = random.NextDouble(), to = random.NextDouble();
            for (var i = 0; i < sound.Length; i++)
            {
                if (i % 1600 == 0) (from, to) = (to, random.NextDouble());
                var level = from + (to - from) * (i % 1600) / 1600;
                sound[i] += (float)(0.15 * level * level * Math.Sin(2 * Math.PI * tone * i / 16_000)) + 0.0001f * random.NextSingle();
            }
        }
        // A steady hum, so that the synthetic detector hears speech in every frame.
        for (var i = 0; i < sound.Length; i++) sound[i] += 0.3f * MathF.Sin(2 * MathF.PI * 80 * i / 16_000);
        return sound;
    }

    internal static float[] Echo(float[] sound, double delay = 0.12, float volume = 0.7f)
    {
        var late = (int)(delay * 16_000);
        return [.. new float[late], .. sound.Select(sample => volume * sample)];
    }

    [Fact]
    public async Task AnOngoingSpeakerEchoCannotEraseOrJoinAnEarlierQuestion()
    {
        using var test = new Session(new Device());
        await test.StartAsync(model: "m");
        var person = Voice(2, 0.6);
        var video = Voice(1, 3);
        float[] speakers = [.. new float[person.Length], .. video];
        float[] microphone = [.. person, .. Echo(video)];
        const int split = 17 * 1600;
        test.PlayOver(speakers[..split], microphone[..split]);
        await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", "accepted 1");
        Assert.Equal(person[..8000], test.Recognized![..8000]);
        Assert.All(test.Recognized![12000..], sample => Assert.Equal(0f, sample));

        test.PlayOver(speakers[split..], microphone[split..]);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 2", "confirmed 2", "rejected 2 speaker audio",
            "possible 3", "confirmed 3", "rejected 3 speaker audio");
        test.ExpectNothing();
    }

    [Fact]
    public async Task ShortEchoAndImmediateSpeechAreSeparatedAtTheEndOfATurn()
    {
        using var test = new Session(new Device());
        await test.StartAsync(model: "m");
        var alert = Voice(1, 0.65);
        var person = Voice(2, 0.6);
        var heard = Echo(alert);
        test.PlayOver(alert, [.. heard, .. person]);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", "accepted 1");
        Assert.All(test.Recognized![3000..9000], sample => Assert.Equal(0f, sample));
        Assert.Equal(person[2000..], test.Recognized![(heard.Length + 2000)..(heard.Length + person.Length)]);
    }

    [Fact]
    public async Task ARealEchoIsRejectedAndEveryDropHasADurationAndReason()
    {
        using var test = new Session(new Device());
        test.Mic.PhoneState = () => "app=background power=on mic=open";
        await test.StartAsync(model: "m");
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Record(LogLevel level, string line) => lines.Enqueue(line);
        Log.Written += Record;
        try
        {
            var video = Voice(1, 1);
            test.PlayOver(video, Echo(video));
            test.Play(2.2, false);
            await test.ExpectAsync("possible 1", "confirmed 1", "rejected 1 speaker audio");
            Assert.Null(test.Recognized);
            test.Play(0.2, true);
            test.Play(2.2, false);
            await test.ExpectAsync("possible 2", "rejected 2");
            test.Transcript = "Um...";
            test.Play(1, true);
            test.Play(2.2, false);
            await test.ExpectAsync("possible 3", "confirmed 3", "ended 3", "rejected 3");
            Assert.Contains(lines, line => line.StartsWith("Free mic utterance 1 seconds=") && line.Contains("ignored: speaker audio (end of speech)"));
            Assert.Contains(lines, line => line.StartsWith("Free mic utterance 2 seconds=") && line.Contains("ignored: too little speech"));
            Assert.Contains(lines, line => line.StartsWith("Free mic utterance 3 seconds=") && line.Contains("ignored: empty, short or filler transcript"));
            // Each decision tells whether the PC was playing, and what the phone was doing.
            const string where = "route=test app=background power=on mic=open";
            Assert.Contains(lines, line => line.StartsWith("Free mic possible id=1 ") && line.Contains($"playback=on {where}"));
            Assert.Contains(lines, line => line.StartsWith("Free mic utterance 1 ") && line.Contains($"playback=on {where} ignored"));
            Assert.Contains(lines, line => line.StartsWith("Free mic utterance 3 ") && line.Contains($"playback=off {where} ignored"));
            Assert.DoesNotContain(lines, line => line.Contains(test.Transcript));
            test.Transcript = "Open the synthetic page";
            test.Play(1, true);
            test.Play(2.2, false);
            await test.ExpectAsync("possible 4", "confirmed 4", "ended 4", "accepted 4");
            Assert.Contains(lines, line => line.StartsWith("Free mic utterance 4 ") && line.Contains(" accepted ") && line.EndsWith($"playback=off {where}"));
            Assert.DoesNotContain(lines, line => line.Contains(test.Transcript));
        }
        finally { Log.Written -= Record; }
    }

    [Theory]
    // The levels say that somebody speaks each time. Only the words tell the video from the user.
    [InlineData("two thousand so what", "so what should we do", "so what should we do", true, "rejected 1 speaker audio")]
    [InlineData("", "", "so what should we do", true, "rejected 1 speaker audio")]
    [InlineData("so what should we do", "", "last year so what should we do", true, "rejected 1 speaker audio")]
    [InlineData("so what open this file", "please open this file", "so what should we do", true, "accepted 1")]
    [InlineData("please open this file", "please open this file", "", true, "accepted 1")]
    [InlineData("yes", "yes", "so what should we do yes", true, "accepted 1")]
    // Another language while the PC is silent.
    [InlineData("", "", "", false, "accepted 1")]
    [InlineData("so what should we do", null, "so what should we do", true, "accepted 1")]
    public async Task WordsThatThePcPlaysAreNotTheUsers(string first, string? cleaned, string video, bool plays, string expected)
    {
        float[] voice = [.. new float[16_000], .. Voice(2, 0.4), .. new float[16_000]], played = [0.5f];
        using var test = new Session(new Device { Again = _ => plays ? () => new(voice, played) : null })
        {
            Transcript = first,
            Other = audio => audio == played ? video : audio != voice ? null : cleaned ?? throw new InvalidOperationException("test"),
        };
        await test.StartAsync(check: "m");
        test.Play(1, true);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", expected);
        test.ExpectNothing();
    }

    private const string Video = "last year it was more than eight thousand and now it is only two thousand so what should we do";

    /// <summary>24.7 seconds, as one that was sent although nobody spoke. The second pass reaches back 15.</summary>
    [Theory]
    [InlineData(Video, Video, "rejected 1 speaker audio")]
    [InlineData("", "", "rejected 1 speaker audio")]
    // One word in each part that was recognized wrong.
    [InlineData("last year it was more than eighty thousand and now it is only two thousand so what should we do",
        "last year it was more than eight thousand and now it is only two thousand so what could we do", "rejected 1 speaker audio")]
    // A person at the beginning, at the end, and shortly within many words of the video.
    [InlineData("please open this file and check it", Video, "accepted 1")]
    [InlineData(Video, "please open this file and check it", "accepted 1")]
    [InlineData("last year it was more than eight thousand and now open this file please it is only two thousand so what should we do " + Video, Video, "accepted 1")]
    // One part cannot be checked.
    [InlineData(null, Video, "accepted 1")]
    [InlineData(Video, null, "accepted 1")]
    [InlineData("error", Video, "accepted 1")]
    public async Task ALongTurnIsOnlyDroppedWhenEachPartIsTheSpeakers(string? first, string? second, string expected)
    {
        float[] played = [0.5f];
        var voices = new[] { Voice(2, 2), Voice(3, 2) };
        var words = new[] { first, second };
        var asked = new List<double>();
        using var test = new Session(new Device
        {
            Again = seconds =>
            {
                var part = asked.Count;
                asked.Add(seconds);
                return words[part] switch { null => null, "error" => () => throw new InvalidOperationException("test"), _ => () => new(voices[part], played) };
            }
        })
        {
            Other = audio => audio == played ? Video : Array.IndexOf(voices, audio) is >= 0 and var part ? words[part] :
                audio.Length < 15 * 16_000 && first == "" ? "" : null,
        };
        await test.StartAsync(check: "m");
        test.Play(21.7, true);
        test.Play(3.1, false);
        await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", expected);
        Assert.Equal(2, asked.Count);
        // Together they have all of it, and neither asks for more than is kept.
        Assert.All(asked, seconds => Assert.InRange(seconds, 13.5, 15));
        test.ExpectNothing();
    }

    [Fact]
    public async Task TheSilenceAfterALongVideoNeedsNoCheck()
    {
        var asked = 0;
        using var test = new Session(new Device { Again = _ => asked++ == 0 ? () => new(new float[16_000], []) : null });
        await test.StartAsync(model: "m");
        test.Play(13, true);
        test.Play(3.1, false);
        await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", "rejected 1 speaker audio");
        Assert.Equal(2, asked);
        Assert.Null(test.Recognized);
        // The next turn starts with parts of its own.
        asked = 0;
        test.Play(1, true);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 2", "confirmed 2", "ended 2", "rejected 2 speaker audio");
        Assert.Equal(1, asked);
    }

    /// <summary>4.6 seconds that were never louder than the speakers, which played 20 characters meanwhile.</summary>
    [Theory]
    [InlineData("既然有那么多人", "所以说既然有那么多人都觉得它不会成功", false, true, null)]
    // One character that was recognized wrong.
    [InlineData("既然有哪么多人", "所以说既然有那么多人都觉得它不会成功", false, true, "accepted 1 unchecked")]
    [InlineData("既然", "所以说既然有那么多人都觉得它不会成功", false, true, "accepted 1 unchecked")]
    // It could also be the user, quietly.
    [InlineData("打开这个文件", "所以说既然有那么多人都觉得它不会成功", false, true, "accepted 1 unchecked")]
    [InlineData("打开这个文件", "所以说既然有那么多人都觉得它不会成功", true, true, "accepted 1 unchecked")]
    // Without a draft to put it in, and while the PC plays no words.
    [InlineData("打开这个文件", "所以说既然有那么多人都觉得它不会成功", false, false, "accepted 1")]
    [InlineData("打开这个文件", "", false, true, "accepted 1")]
    // Enough words to be sure.
    [InlineData("请你打开这个文件然后帮我检查一下里面有没有写错的字", "所以说既然有那么多人都觉得它不会成功", false, true, "accepted 1")]
    public async Task ShortWordsThatOnlySoundLikeTheSpeakersWaitInTheDraft(string heard, string video, bool asText, bool drafts, string? expected)
    {
        const string aloud = "打开这个文件";
        float[] voice = Voice(2, 2), next = Voice(3, 2), played = [0.5f];
        var turn = 0;
        var device = new Device { SpeakersOnly = true, Again = _ => turn++ == 0 ? () => new(voice, played) : () => new(next, played) };
        // The first turn is the longer one.
        using var test = new Session(device) { Transcript = aloud, Other = audio => audio == played ? video : audio == voice || audio.Length > 4 * 16_000 ? heard : null };
        await test.StartAsync(model: asText ? "m" : null, check: asText ? null : "m", drafts: drafts);
        var done = device.AfterSamples(5 * 16_000 - 512);
        test.Play(2.1, true);
        test.Play(2.9, false);
        await done;
        if (expected != null)
        {
            await test.ExpectAsync("possible 1", "ended 1", expected);
            Assert.Equal(asText ? heard : "", test.Last!.Text);
            Assert.Equal(asText, test.Last.OggOpus == null);
        }
        // The same words from somebody who is louder than the speakers are shown at once and sent.
        device.SpeakersOnly = false;
        test.Play(1, true);
        await test.ExpectAsync("possible 2", "confirmed 2");
        test.Play(2.2, false);
        await test.ExpectAsync("ended 2", "accepted 2");
        test.ExpectNothing();
    }

    [Fact]
    public async Task EachTurnTellsHowLongTheSpeakersWereMissing()
    {
        var device = new Device { ReferenceGapMs = 5000 };
        using var test = new Session(device);
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Record(LogLevel level, string line) => lines.Enqueue(line);
        Log.Written += Record;
        try
        {
            await test.StartAsync(model: "m");
            test.Play(1, true);
            await test.ExpectAsync("possible 1", "confirmed 1");
            device.ReferenceGapMs = 5300;
            test.Play(2.2, false);
            await test.ExpectAsync("ended 1", "accepted 1");
            Assert.Contains(lines, line => line.StartsWith("Free mic utterance 1 ") && line.Contains(" accepted ") && line.EndsWith("route=test ref_gap_ms=300"));
        }
        finally { Log.Written -= Record; }
    }

    [Theory]
    [InlineData("echo", "rejected 1 speaker audio")]
    [InlineData("person", "accepted 1")]
    [InlineData("error", "accepted 1")]
    [InlineData("silent speakers", "accepted 1")]
    public async Task ATurnIsOnlyDroppedWhenASecondPassLeavesNoSpeech(string left, string expected)
    {
        var asked = 0.0;
        using var test = new Session(new Device
        {
            Again = seconds =>
            {
                asked = seconds;
                return left switch
                {
                    "echo" => () => new(new float[(int)(seconds * 16_000)], []),
                    "person" => () => new([.. new float[16_000], .. Voice(2, 0.4), .. new float[16_000]], []),
                    "error" => () => throw new InvalidOperationException("test"),
                    _ => null,
                };
            }
        });
        await test.StartAsync(model: "m");
        test.Play(1, true);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", expected);
        Assert.Equal(expected.StartsWith("rejected"), test.Recognized == null);
        Assert.InRange(asked, 3.2, 3.6);
        test.ExpectNothing();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OngoingPlaybackEchoIsRejectedEvenWithoutActiveAec(bool cancelsEcho)
    {
        using var test = new Session(new Device { CancelsEcho = cancelsEcho });
        await test.StartAsync(model: "m");
        var video = Voice(1, 3);
        test.PlayOver(video, Echo(video));
        await test.ExpectAsync("possible 1", "confirmed 1", "rejected 1 speaker audio");
        test.Play(2.2, false);
        await test.ExpectAsync("possible 2", "confirmed 2", "rejected 2 speaker audio");
        Assert.Null(test.Recognized);
        test.ExpectNothing();
    }

    [Fact]
    public async Task SpeechInTheSameBlockAsAProvenEchoIsNotDiscarded()
    {
        using var test = new Session(new Device());
        await test.StartAsync(model: "m");
        var video = Voice(1, 1.65);
        var reflected = Echo(video);
        var person = Voice(2, 1);
        // Cross the mid-speech echo check inside the block that also carries the user's words.
        const int split = 17 * 1600;
        test.PlayOver(video, reflected[..split]);
        await test.ExpectAsync("possible 1", "confirmed 1");
        var send = await test.Device.Samples.Task;
        send([.. reflected[split..], .. person]);
        test.Play(2.2, false);
        await test.ExpectAsync("rejected 1 speaker audio", "possible 2", "confirmed 2", "ended 2", "accepted 2");
        Assert.True(test.Recognized.AsSpan().IndexOf(person) >= 0);
        test.ExpectNothing();
    }

    [Fact]
    public async Task RepeatedEchoDoesNotBlockSpeechOverUnrelatedPlayback()
    {
        using var test = new Session(new Device());
        await test.StartAsync(model: "m");
        test.Play(1, false);
        for (var id = 1; id <= 2; id++)
        {
            var words = Voice(id, 1);
            test.PlayOver(words, Echo(words));
            test.Play(2.2, false);
            await test.ExpectAsync($"possible {id}", $"confirmed {id}", $"rejected {id} speaker audio");
        }
        var person = Voice(3, 1);
        test.PlayOver(Voice(4, 1), person);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 3", "confirmed 3", "ended 3", "accepted 3");
        Assert.True(test.Recognized.AsSpan().IndexOf(person) >= 0);
        test.ExpectNothing();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task APersonIsHeardWhileTheSpeakersPlaySomethingElse(double seconds)
    {
        using var test = new Session(new Device());
        await test.StartAsync();
        test.Play(1, false);
        var video = Voice(1, seconds);
        // Quiet speaker sound that was not removed is under the voice.
        var both = Voice(2, seconds).Zip(Echo(video, volume: 0.1f), (person, speakers) => person + speakers).ToArray();
        test.PlayOver(video, both);
        test.Play(3.2, false);
        await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", "accepted 1");
        test.ExpectNothing();
    }

    [Fact]
    public void ThePlayedSoundStaysAlignedAfterALongSilence()
    {
        var echo = new SpeakerEcho();
        echo.Heard(16_000 * 3600);
        var video = Voice(1, 2);
        foreach (var block in video.Chunk(800))
        {
            echo.Heard(block.Length);
            echo.Played(block);
        }
        const long end = 16_000 * 3602;
        var heard = Echo(video)[..video.Length][1920..];
        Assert.True(echo.Explains(heard, end));
        Assert.False(echo.Explains(Voice(2, 2), end));
        Assert.False(echo.Explains(heard, end - 16_000 * 60));
    }

    [Fact]
    public async Task ThreeMinutesOfSpeechAreMarkedAsCutOff()
    {
        using var test = new Session(new Device());
        await test.StartAsync(model: "m");
        // A minute and a half goes on: no stop at the old one-minute limit.
        test.Play(90, true);
        await test.ExpectAsync("possible 1", "confirmed 1");
        test.ExpectNothing();
        test.Play(89, true);
        test.ExpectNothing();
        test.Play(1.1, true);
        await test.ExpectAsync("ended 1", "accepted 1 cut");
    }

    [Theory]
    [InlineData(0.5, 2)]
    [InlineData(5, 2)]
    [InlineData(10, 2.25)]
    [InlineData(15, 2.5)]
    [InlineData(25, 3)]
    [InlineData(55, 3)]
    public void ThePauseGrowsWithTheSpeechUpToALimit(double speech, double pause) => Assert.Equal(pause, SpeechTurns.PauseAfter(speech), 3);

    [Theory]
    [InlineData(1, 1.8, 2.2)]
    [InlineData(15, 2.3, 2.8)]
    [InlineData(30, 2.7, 3.3)]
    public async Task ALongerTurnAllowsLongerPausesToThink(double speech, double thinking, double end)
    {
        using var test = new Session(new Device());
        await test.StartAsync();
        test.Play(speech, true);
        test.Play(thinking, false);
        test.Play(1, true);
        await test.ExpectAsync("possible 1", "confirmed 1");
        test.ExpectNothing();
        test.Play(end, false);
        await test.ExpectAsync("ended 1", "accepted 1");
        // Long speech does not make Skyreach slower for the next short turn, and noise still ends early.
        test.Play(1, true);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 2", "confirmed 2", "ended 2", "accepted 2");
        test.Play(0.2, true);
        test.Play(0.9, false);
        await test.ExpectAsync("possible 3", "rejected 3");
    }

    [Fact]
    public async Task SpeechThatEndsJustBeforeTheMinuteIsComplete()
    {
        using var test = new Session(new Device());
        await test.StartAsync();
        test.Play(58, true);
        test.Play(3.1, false);
        await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", "accepted 1");
    }

    [Fact]
    public async Task AFailedCheckKeepsTheWholeRecordingAndSendsItOnce()
    {
        using var test = new Session(new Device()) { Failure = new System.Runtime.InteropServices.SEHException() };
        await test.StartAsync(check: "m");
        test.Play(47, true);
        test.Play(3.2, false);
        await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", "accepted 1");
        test.ExpectNothing();
        Assert.InRange(new VoiceCaption(test.Last!.OggOpus!, "").Decode(CancellationToken.None).Length / 16_000d, 46.9, 47.6);

        // It could be what Skyreach just said, so the user decides.
        test.Mic.OwnSpeech = () => "The exit is behind the waterfall.";
        test.Play(1, true);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 2", "confirmed 2", "ended 2", "accepted 2 unchecked");
        Assert.NotNull(test.Last!.OggOpus);
    }

    [Fact]
    public async Task AFailedLocalTranscriptNeverSendsTheAudioInstead()
    {
        using var test = new Session(new Device()) { Failure = new System.Runtime.InteropServices.SEHException() };
        await test.StartAsync(model: "m");
        test.Play(1, true);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", "rejected 1 speech recognition failed");
        Assert.Null(test.Last);
    }

    [Fact]
    public async Task StopDuringAFailingCheckSendsNothing()
    {
        using var test = new Session(new Device());
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        test.Mic.OwnSpeech = () => { entered.Set(); release.Wait(5000); return ""; };
        test.Failure = new InvalidOperationException();
        await test.StartAsync(check: "m");
        test.Play(1, true);
        test.Play(2.2, false);
        await test.ExpectAsync("possible 1", "confirmed 1", "ended 1");
        Assert.True(entered.Wait(5000));
        test.Mic.Stop();
        release.Set();
        await Task.Delay(200);
        test.ExpectNothing();
        Assert.Null(test.Last);
    }

    [Fact]
    public async Task AStallDuringSilenceDoesNotProduceADraftOrSendAnything()
    {
        using var test = new Session(new Device());
        await test.StartAsync();
        var heard = test.Device.AfterSamples(16_000);
        test.Play(1, false);
        await heard;
        Assert.Null(await test.Mic.StopForDraftAsync());
        test.ExpectNothing();
    }

    [SkippableFact]
    public async Task InstalledRecognizerHearsTheInterruptedSentenceWithoutAnAcceptedTurn()
    {
        Skip.If(!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("SKYREACH_CHECK_LOCAL_ASR") != "1");
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Skyreach", "models", "stt", SpeechModels.XAsr);
        Skip.IfNot(Directory.Exists(folder));
        var sentence = await Recordings.SayAsync("There is a garden beside the long river. There is a garden beside the long river.", default);
        var speech = new VoiceCaption(sentence, "").Decode(default);
        using var test = new Session(new Device());
        await test.StartAsync();
        var heard = test.Device.AfterSamples(speech.Length);
        (await test.Device.Samples.Task)(speech);
        await heard;
        await test.ExpectAsync("possible 1", "confirmed 1");
        var draft = await test.Mic.StopForDraftAsync();
        Assert.NotNull(draft);
        test.ExpectNothing();
        using var recognizer = new LocalSpeechRecognizer { ModelFolder = folder };
        var text = recognizer.Transcribe(SpeechModels.XAsr, new VoiceCaption(draft, "").Decode(default));
        Assert.Contains("garden", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("river", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StopReleasesTheMicrophoneWithoutLaterEvents()
    {
        using var test = new Session(new Device());
        await test.StartAsync();
        test.Play(1, true);
        await test.ExpectAsync("possible 1", "confirmed 1");
        test.Mic.Stop();
        for (var i = 0; i < 100 && !test.Device.Disposed; i++) await Task.Delay(20);
        Assert.True(test.Device.Disposed);
        test.Play(2.2, false);
        await Task.Delay(100);
        test.ExpectNothing();
    }

    [Fact]
    public async Task AMicrophoneThatStopsForAnotherReasonIsReported()
    {
        using var test = new Session(new Device());
        await test.StartAsync();
        test.Device.Lost();
        await test.ExpectAsync("failed The microphone was disconnected");
    }

    [Theory]
    [InlineData("Yes.", "Say yes to continue.", null)]
    [InlineData("是", "请回答是或否", null)]
    [InlineData("Um...", "", "")]
    [InlineData("嗯。", "", "")]
    [InlineData("go behind the waterfall now", "The exit is behind the waterfall.", null)]
    [InlineData("出口在瀑布后面的左边", "出口在瀑布后面的左边，注意脚下。", "Skyreach's own voice")]
    [InlineData("Speech in another language", "", null)]
    public void OnlyNoiseAndOwnWordsAreDropped(string text, string own, string? reason)
    {
        Assert.Equal(reason, FreeMic.Reject(text, own, required: false));
        // A single Chinese character is too little to send as text without its sound.
        if (text != "是") Assert.Equal(reason, FreeMic.Reject(text, own, required: true));
    }

    [Fact]
    public void AnEmptyTranscriptOnlyMattersWhenTextIsSent()
    {
        Assert.Null(FreeMic.Reject("", "", required: false));
        Assert.Equal("", FreeMic.Reject("", "", required: true));
    }
}

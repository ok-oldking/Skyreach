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
            for (var i = 0; i < blocks; i++) phone.Feed(Enumerable.Repeat(value, SpeechTurns.FrameSize).ToArray());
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
        public volatile bool Audible;
        private const string DeviceName = "Synthetic";
        MicrophoneDevice IMicrophoneStream.Device => new("id", DeviceName);
        public bool CancelsEcho { get; set; } = true;
        public bool IsAudible => Audible;
        public Action<float[]>? Played;
        public volatile bool MonitorReady = true;
        private sealed class Follower(Device device) : IOutputMonitor
        {
            public bool Ready => device.MonitorReady;
            public void Dispose() => device.Played = null;
        }
        public IOutputMonitor? Monitor(Action<float[]> played)
        {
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
        public Exception? Failure;
        private readonly Channel<string> _events = Channel.CreateUnbounded<string>();
        public Utterance? Last;
        private Action<float[]> _send = null!;

        public Session(Device device)
        {
            Device = device;
            Mic = new FreeMic(device, device, (_, audio) =>
            {
                Recognized = audio;
                return Failure == null ? Transcript : throw Failure;
            }, () => device);
            void Add(string text) => _events.Writer.TryWrite(text);
            Mic.Possible += id => Add($"possible {id}");
            Mic.Confirmed += id => Add($"confirmed {id}");
            Mic.Ended += id => Add($"ended {id}");
            Mic.Accepted += said => { Last = said; Add($"accepted {said.Id}{(said.CutOff ? " cut" : "")}{(said.Unchecked ? " unchecked" : "")}"); };
            Mic.Rejected += (id, reason) => Add($"rejected {id} {reason}".Trim());
            Mic.Paused += paused => Add(paused ? "paused" : "resumed");
            Mic.Failed += message => Add("failed " + message);
        }

        public async Task StartAsync(string? model = null, string? check = null, bool headphones = false)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Mic.Listening += _ => ready.TrySetResult();
            Mic.Start(new FreeMicOptions("", model, check, headphones));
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
            foreach (var text in expected)
                Assert.Equal(text, await _events.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        }

        public async Task ExpectPauseAndAcceptanceAsync()
        {
            await ExpectAsync("ended 1");
            // Recognition finishes on another worker.
            var first = await _events.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(first is "paused" or "accepted 1", first);
            await ExpectAsync(first == "paused" ? "accepted 1" : "paused");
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

    [Fact]
    public async Task NotificationKeepsTheWholeConfirmedPrefixAndSpeechAsTheReferenceReturns()
    {
        using var test = new Session(new Device());
        await test.StartAsync(model: "m");
        var heard = test.Device.AfterSamples(21 * 16_000);
        test.Play(21, true);
        await heard;
        await test.ExpectAsync("possible 1", "confirmed 1");
        test.Device.Audible = true;
        test.Device.CancelsEcho = false;
        test.Play(0.032, true);
        await test.ExpectPauseAndAcceptanceAsync();
        Assert.InRange(test.Recognized!.Length, 21 * 16_000 - SpeechTurns.FrameSize, 21 * 16_000);
        Assert.True(test.Recognized.Take(16_000).Max() > 0.25f);
        Assert.True(test.Recognized.TakeLast(16_000).Max() > 0.25f);

        // The second turn starts with the echo of the alert, then distinct speech.
        test.Device.CancelsEcho = true;
        test.Device.Audible = false;
        var alert = Voice(1, 1.25);
        var person = Voice(2, 2);
        var reflected = Echo(alert);
        test.PlayOver(alert, [.. reflected, .. person]);
        test.Play(2.2, false);
        await test.ExpectAsync("resumed", "possible 2", "confirmed 2", "ended 2", "accepted 2");
        Assert.All(test.Recognized![4000..16000], sample => Assert.Equal(0f, sample));
        Assert.Equal(person[4000..], test.Recognized![(reflected.Length + 4000)..(reflected.Length + person.Length)]);
        test.ExpectNothing();
    }

    [Fact]
    public async Task ThePreviousAlertCannotPauseTheNextTurnWhenItsReferenceGoesQuiet()
    {
        using var test = new Session(new Device { Audible = true });
        await test.StartAsync(model: "m");
        test.Device.CancelsEcho = false;
        test.Play(0.032, false);
        await test.ExpectAsync("paused");
        test.Device.CancelsEcho = true;
        test.Play(0.5, true);
        await test.ExpectAsync("resumed", "possible 1", "confirmed 1");
        test.Device.Audible = false;
        test.Device.CancelsEcho = false;
        test.Play(1.5, true);
        test.Play(2.2, false);
        await test.ExpectAsync("ended 1", "accepted 1");
        Assert.True(test.Recognized!.Length >= 2 * 16_000);
        test.ExpectNothing();
    }

    [Fact]
    public async Task WaitsForTheSpeakersOnlyWhenTheirSoundCannotBeRemoved()
    {
        using var test = new Session(new Device { CancelsEcho = false });
        await test.StartAsync();
        test.Play(1, true);
        await test.ExpectAsync("possible 1", "confirmed 1");
        test.Device.Audible = true;
        test.Play(1, true);
        await test.ExpectPauseAndAcceptanceAsync();
        test.Device.Audible = false;
        test.Play(0.2, true);
        await Task.Delay(700);
        test.ExpectNothing();
        test.Play(1, true);
        await test.ExpectAsync("resumed", "possible 2", "confirmed 2");

        foreach (var (cancels, headphones) in new[] { (true, false), (false, true) })
        {
            using var free = new Session(new Device { CancelsEcho = cancels, Audible = true });
            await free.StartAsync(headphones: headphones);
            free.Play(1, true);
            await free.ExpectAsync("possible 1", "confirmed 1");
        }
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
        using var test = new Session(new Device { Audible = true });
        await test.StartAsync(model: "m");
        var person = Voice(2, 0.6);
        var video = Voice(1, 3);
        test.PlayOver([.. new float[person.Length], .. video], [.. person, .. Echo(video)]);
        await test.ExpectAsync("possible 1", "confirmed 1");
        await test.ExpectPauseAndAcceptanceAsync();
        Assert.Equal(person[..8000], test.Recognized![..8000]);
        Assert.All(test.Recognized![12000..], sample => Assert.Equal(0f, sample));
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
    public async Task ARealEchoAtTheGateIsRejectedAndEveryDropHasADurationAndReason()
    {
        using var test = new Session(new Device());
        await test.StartAsync(model: "m");
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Record(LogLevel level, string line) => lines.Enqueue(line);
        Log.Written += Record;
        try
        {
            var video = Voice(1, 1);
            var reflected = Echo(video);
            var heard = test.Device.AfterSamples(reflected.Length);
            test.PlayOver(video, reflected);
            await heard;
            await test.ExpectAsync("possible 1", "confirmed 1");
            test.Device.Audible = true;
            test.Device.CancelsEcho = false;
            test.Play(0.032, true);
            await test.ExpectAsync("rejected 1 speaker audio", "paused");
            Assert.Null(test.Recognized);
            test.Device.CancelsEcho = true;
            test.Device.Audible = false;
            test.Play(0.2, true);
            test.Play(2.2, false);
            await test.ExpectAsync("resumed", "possible 2", "rejected 2");
            test.Transcript = "Um...";
            test.Play(1, true);
            test.Play(2.2, false);
            await test.ExpectAsync("possible 3", "confirmed 3", "ended 3", "rejected 3");
            Assert.Contains(lines, line => line.StartsWith("Free mic utterance 1 seconds=") && line.Contains("ignored: speaker audio (playback gate)"));
            Assert.Contains(lines, line => line.StartsWith("Free mic utterance 2 seconds=") && line.Contains("ignored: too little speech"));
            Assert.Contains(lines, line => line.StartsWith("Free mic utterance 3 seconds=") && line.Contains("ignored: empty, short or filler transcript"));
            Assert.DoesNotContain(lines, line => line.Contains(test.Transcript));
        }
        finally { Log.Written -= Record; }
    }

    [Fact]
    public async Task SpeakerSoundThatWindowsDoesNotRemoveIsNeverSent()
    {
        using var test = new Session(new Device());
        await test.StartAsync();
        test.Play(1, false);
        var video = Voice(1, 3);
        test.Device.Audible = true;
        test.PlayOver(video, Echo(video));
        // Found out during the sentence, and from then on it waits for the speakers.
        await test.ExpectAsync("possible 1", "confirmed 1", "rejected 1 speaker audio", "paused");
        test.Play(1, true);
        test.Device.Audible = false;
        await Task.Delay(700);
        test.Play(1, true);
        test.Play(2.2, false);
        await test.ExpectAsync("resumed", "possible 2", "confirmed 2", "ended 2", "accepted 2");
        test.ExpectNothing();
    }

    [Fact]
    public async Task AShortEchoIsDroppedAndASecondOneProvesIt()
    {
        using var test = new Session(new Device());
        await test.StartAsync();
        test.Play(1, false);
        for (var id = 1; id <= 2; id++)
        {
            var words = Voice(id, 1);
            test.PlayOver(words, Echo(words));
            test.Play(2.2, false);
            await test.ExpectAsync($"possible {id}", $"confirmed {id}", $"rejected {id} speaker audio");
        }
        test.Device.Audible = true;
        test.Play(1, true);
        await test.ExpectAsync("paused");
        test.ExpectNothing();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task APersonIsHeardWhileTheSpeakersPlaySomethingElse(double seconds)
    {
        using var test = new Session(new Device { Audible = true });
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
    public async Task ItWaitsForTheSpeakersWhileTheirSoundCannotBeCompared()
    {
        using var test = new Session(new Device { Audible = true, MonitorReady = false });
        await test.StartAsync();
        test.Play(1, true);
        await test.ExpectAsync("paused");
        // Other sound may go on: it can be compared again.
        test.Device.MonitorReady = true;
        test.Play(1, true);
        await test.ExpectAsync("resumed", "possible 1", "confirmed 1");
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

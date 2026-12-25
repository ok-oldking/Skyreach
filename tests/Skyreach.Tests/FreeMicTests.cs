using System.Threading.Channels;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

public class FreeMicTests
{
    private sealed class Device : IMicrophone, IMicrophoneStream, IAudioOutput, ISpeechDetector
    {
        public readonly TaskCompletionSource<Action<float[]>> Samples = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action Lost = null!;
        public volatile bool Disposed;
        public volatile bool Audible;
        private const string DeviceName = "Synthetic";
        MicrophoneDevice IMicrophoneStream.Device => new("id", DeviceName);
        public bool CancelsEcho { get; init; } = true;
        public bool IsAudible => Audible;
        public IReadOnlyList<string> InputDevices() => [DeviceName];
        public IMicrophoneRecording Start(string deviceName) => throw new NotSupportedException();
        public IAudioStream Open(int sampleRate) => throw new NotSupportedException();
        public IMicrophoneStream Listen(string deviceName, Action<float[]> samples, Action<bool> lost)
        {
            Lost = () => lost(false);
            Samples.SetResult(samples);
            return this;
        }
        public bool IsSpeech(float[] frame) => frame.Max() > 0.1f;
        public void Reset() { }
        public void Dispose() => Disposed = true;
    }

    private sealed class Session : IDisposable
    {
        public readonly Device Device;
        public readonly FreeMic Mic;
        public string Transcript = "Where is the exit?";
        public Exception? Failure;
        private readonly Channel<string> _events = Channel.CreateUnbounded<string>();
        public Utterance? Last;
        private Action<float[]> _send = null!;

        public Session(Device device)
        {
            Device = device;
            Mic = new FreeMic(device, device, (_, _) => Failure == null ? Transcript : throw Failure, () => device);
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
            Mic.Start(new FreeMicOptions("", model, check, headphones));
            _send = await Device.Samples.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // In uneven blocks, as a device delivers them.
        public void Play(double seconds, bool speech, float volume = 0.3f)
        {
            var samples = Enumerable.Range(0, (int)(seconds * 16_000)).Select(i => speech ? volume * MathF.Sin(0.15f * i) : 0).ToArray();
            foreach (var block in samples.Chunk(seconds > 10 ? 7777 : 777)) _send(block);
        }

        public async Task ExpectAsync(params string[] expected)
        {
            foreach (var text in expected)
                Assert.Equal(text, await _events.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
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
        }
        using (var test = new Session(new Device()))
        {
            await test.StartAsync(check: "m");
            test.Mic.OwnSpeech = () => "The exit is behind the waterfall on the left side.";
            test.Transcript = "is behind the waterfall on the left";
            test.Play(1, true);
            test.Play(2.2, false);
            await test.ExpectAsync("possible 1", "confirmed 1", "ended 1", "rejected 1 Skyreach's own voice");
        }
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
        await test.ExpectAsync("rejected 1 speaker audio", "paused");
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

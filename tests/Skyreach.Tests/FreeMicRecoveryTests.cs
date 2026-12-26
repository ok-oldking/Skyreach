using System.Threading.Channels;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

/// <summary>Free mic over a disconnection. The devices exist only here.</summary>
public sealed class FreeMicRecoveryTests : IDisposable
{
    private sealed class Devices : IMicrophone, IAudioOutput, ISpeechDetector
    {
        public readonly List<string> Active = ["Main"];
        public readonly List<Stream> Opened = [];
        public string Default = "Main";
        /// <summary>A new stream delivers sound at once, as a working device does.</summary>
        public bool Sounds = true;
        public Exception? OpenError;
        public int Checks, MostOpen;
        public ManualResetEventSlim? HoldOpen;

        public sealed class Stream(Devices all, string name, Action<float[]> samples, Action<bool> lost) : IMicrophoneStream
        {
            public MicrophoneDevice Device => new("id " + name, name);
            public bool CancelsEcho => true;
            public volatile bool Closed;
            public void Send(double seconds, bool speech)
            {
                var sound = Enumerable.Range(0, (int)(seconds * 16_000)).Select(i => speech ? 0.3f * MathF.Sin(0.15f * i) : 0).ToArray();
                foreach (var block in sound.Chunk(800)) samples(block);
            }
            public void SendEcho(int seed)
            {
                var video = FreeMicTests.Voice(seed, 1);
                var played = new Queue<float[]>(video.Chunk(800));
                foreach (var heard in FreeMicTests.Echo(video).Chunk(800))
                {
                    if (played.TryDequeue(out var block)) all.Played!(block);
                    samples(heard);
                }
                Send(2.2, false);
            }
            public void Fail(bool gone) => lost(gone);
            public void Unplug()
            {
                lock (all.Opened) all.Active.Remove(name);
                lost(true);
            }
            public void Dispose() => Closed = true;
        }

        private Stream Open(string name, Action<float[]> samples, Action<bool> lost)
        {
            HoldOpen?.Wait(TimeSpan.FromSeconds(5));
            Stream stream;
            lock (Opened)
            {
                if (OpenError != null) throw OpenError;
                if (!Active.Contains(name)) throw new IOException("Not there");
                Opened.Add(stream = new Stream(this, name, samples, lost));
                MostOpen = Math.Max(MostOpen, Opened.Count(s => !s.Closed));
            }
            if (Sounds) stream.Send(0.05, false);
            return stream;
        }

        public IReadOnlyList<string> InputDevices() { lock (Opened) return Active.ToList(); }
        public IMicrophoneRecording Start(string deviceName) => throw new NotSupportedException();
        // As on Windows: a selection that is not there means the default device.
        public IMicrophoneStream Listen(string deviceName, Action<float[]> samples, Action<bool> lost) =>
            Open(InputDevices().Contains(deviceName) ? deviceName : Default, samples, lost);
        public IMicrophoneStream Listen(MicrophoneDevice device, Action<float[]> samples, Action<bool> lost) => Open(device.Name, samples, lost);
        public bool IsConnected(MicrophoneDevice device)
        {
            Interlocked.Increment(ref Checks);
            return InputDevices().Contains(device.Name);
        }
        public void Plug(string name) { lock (Opened) Active.Add(name); }

        public bool IsAudible => false;
        public Action<float[]>? Played;
        public int Monitors;
        private sealed class Follower(Devices all) : IOutputMonitor
        {
            public bool Ready => true;
            public void Dispose() => all.Monitors--;
        }
        public IOutputMonitor? Monitor(Action<float[]> played)
        {
            Played = played;
            Monitors++;
            return new Follower(this);
        }
        public IAudioStream Open(int sampleRate) => throw new NotSupportedException();
        public bool IsSpeech(float[] frame) => frame.Max() > 0.1f;
        public void Reset() { }
        public void Dispose() { }
    }

    private readonly Devices _devices = new();
    private readonly FreeMic _mic;
    private readonly Channel<string> _events = Channel.CreateUnbounded<string>();

    public FreeMicRecoveryTests()
    {
        _mic = new FreeMic(_devices, _devices, (_, _) => "Where is the exit?", () => _devices)
            { CheckEvery = TimeSpan.FromMilliseconds(20), SoundWithin = TimeSpan.FromMilliseconds(100) };
        void Add(string text) => _events.Writer.TryWrite(text);
        _mic.Listening += device => Add("listening " + device);
        _mic.Disconnected += device => Add("disconnected " + device);
        _mic.Failed += message => Add("failed " + message);
        _mic.Possible += id => Add($"possible {id}");
        _mic.Accepted += said => Add($"accepted {said.Id}");
        _mic.Rejected += (id, reason) => Add($"rejected {id} {reason}".Trim());
    }

    public void Dispose() => _mic.Dispose();

    private void Start(string selection = "") => _mic.Start(new FreeMicOptions(selection, null, null, false));
    private Devices.Stream Current { get { lock (_devices.Opened) return _devices.Opened[^1]; } }
    private int Opened { get { lock (_devices.Opened) return _devices.Opened.Count; } }

    private async Task ExpectAsync(params string[] expected)
    {
        foreach (var text in expected)
            Assert.Equal(text, await _events.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private async Task ExpectNothingAsync(int checks = 5)
    {
        // Several checks have looked for the device.
        var from = Volatile.Read(ref _devices.Checks);
        for (var i = 0; i < 100 && Volatile.Read(ref _devices.Checks) < from + checks; i++) await Task.Delay(10);
        Assert.False(_events.Reader.TryRead(out var text), text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Main")]
    public async Task ItWaitsForTheSameMicrophoneAndNeverTakesAnother(string selection)
    {
        _devices.Plug("Webcam");
        Start(selection);
        await ExpectAsync("listening Main");
        _devices.Default = "Webcam";
        Current.Unplug();
        await ExpectAsync("disconnected Main");
        Assert.True(double.IsNaN(_mic.Level));
        await ExpectNothingAsync();
        Assert.Equal(1, Opened);
        Assert.True(Current.Closed);

        _devices.Plug("Main");
        await ExpectAsync("listening Main");
        Assert.Equal((2, 1), (Opened, _devices.MostOpen));
        Current.Send(1, true);
        Current.Send(2, false);
        await ExpectAsync("possible 1", "accepted 1");
    }

    [Fact]
    public async Task SpeakerSoundIsRecognizedAfterTheMicrophoneMovedToAnotherPort()
    {
        Start();
        await ExpectAsync("listening Main");
        // The new stream has a clock of its own.
        Current.Send(7, false);
        Current.Unplug();
        await ExpectAsync("disconnected Main");
        _devices.Plug("Main");
        await ExpectAsync("listening Main");
        Current.Send(1, false);
        Current.SendEcho(1);
        await ExpectAsync("possible 1", "rejected 1 speaker audio");
        Current.Send(1, true);
        Current.Send(2.2, false);
        await ExpectAsync("possible 2", "accepted 2");
        Assert.Equal(1, _devices.Monitors);
    }

    [Fact]
    public async Task RepeatedDisconnectionsKeepOneStreamAndOldOnesSayNothing()
    {
        Start();
        await ExpectAsync("listening Main");
        for (var i = 0; i < 5; i++)
        {
            var old = Current;
            old.Unplug();
            old.Fail(true);
            await ExpectAsync("disconnected Main");
            _devices.Plug("Main");
            await ExpectAsync("listening Main");
            old.Fail(true);
            old.Fail(false);
            old.Send(1, true);
        }
        await Task.Delay(100);
        Assert.False(_events.Reader.TryRead(out var text), text);
        Assert.Equal((6, 1), (Opened, _devices.MostOpen));
    }

    [Fact]
    public async Task ASentenceThatWasCutOffIsDroppedAndAFinishedOneIsSent()
    {
        Start();
        await ExpectAsync("listening Main");
        Current.Send(1, true);
        Current.Send(2, false);
        await ExpectAsync("possible 1", "accepted 1");
        Current.Send(1, true);
        Current.Unplug();
        await ExpectAsync("possible 2", "rejected 2", "disconnected Main");
    }

    [Fact]
    public async Task TurningItOffEndsTheWait()
    {
        Start();
        await ExpectAsync("listening Main");
        Current.Unplug();
        await ExpectAsync("disconnected Main");
        _mic.Stop();
        _mic.Forget();
        _devices.Plug("Main");
        await Task.Delay(150);
        Assert.False(_events.Reader.TryRead(out var text), text);
        Assert.Equal(1, Opened);
        // On again is a new start with the device of the settings.
        _devices.Active.Remove("Main");
        _devices.Plug("Webcam");
        _devices.Default = "Webcam";
        Start();
        await ExpectAsync("listening Webcam");
    }

    [Fact]
    public async Task TurningItOffWhileTheDeviceOpensClosesItAgain()
    {
        Start();
        await ExpectAsync("listening Main");
        Current.Unplug();
        await ExpectAsync("disconnected Main");
        using var hold = _devices.HoldOpen = new ManualResetEventSlim();
        _devices.Plug("Main");
        await Task.Delay(100);
        _mic.Stop();
        Start(); // At once on again: one after the other, never both.
        await Task.Delay(50);
        hold.Set();
        await ExpectAsync("disconnected Main", "listening Main");
        Assert.Equal(1, _devices.MostOpen);
        Assert.Single(_devices.Opened, s => !s.Closed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStopForAMomentKeepsWaiting(bool lostBefore)
    {
        // As for hold-to-talk or a hidden overlay. The device can also go in the meantime.
        _devices.Plug("Webcam");
        Start();
        await ExpectAsync("listening Main");
        _devices.Default = "Webcam";
        if (lostBefore)
        {
            Current.Unplug();
            await ExpectAsync("disconnected Main");
        }
        _mic.Stop();
        if (!lostBefore) Current.Unplug();
        Start();
        await ExpectAsync("disconnected Main");
        await ExpectNothingAsync();
        // Another choice in the settings ends the wait.
        if (lostBefore)
        {
            Start("Webcam");
            await ExpectAsync("listening Webcam");
            return;
        }
        _devices.Plug("Main");
        await ExpectAsync("listening Main");
    }

    [Fact]
    public async Task OtherFailuresStillEndIt()
    {
        Start();
        await ExpectAsync("listening Main");
        Current.Fail(gone: false);
        await ExpectAsync("failed The microphone was disconnected");
        _mic.Stop();
        _mic.Forget();
        _devices.OpenError = new UnauthorizedAccessException("Access denied");
        Start();
        await ExpectAsync("failed Could not start the microphone: Access denied");
        await Task.Delay(100);
        Assert.Equal(1, Opened);
        Assert.False(_events.Reader.TryRead(out var text), text);
    }

    [Fact]
    public async Task ItOnlyListensAgainOnceThereIsSound()
    {
        Start();
        await ExpectAsync("listening Main");
        Current.Unplug();
        await ExpectAsync("disconnected Main");
        _devices.Sounds = false;
        _devices.Plug("Main");
        for (var i = 0; i < 100 && Opened < 3; i++) await Task.Delay(20);
        Assert.True(Opened >= 3);
        Assert.False(_events.Reader.TryRead(out var text), text);
        _devices.Sounds = true;
        await ExpectAsync("listening Main");
        Assert.Equal(1, _devices.MostOpen);
    }

    [Fact]
    public async Task ADeviceThatIsBackButCannotOpenIsReportedInTheEnd()
    {
        Start();
        await ExpectAsync("listening Main");
        Current.Unplug();
        await ExpectAsync("disconnected Main");
        _devices.OpenError = new UnauthorizedAccessException("Access denied");
        _devices.Plug("Main");
        await ExpectAsync("failed Could not start the microphone: Access denied");
        Assert.Equal(1, Opened);
    }
}

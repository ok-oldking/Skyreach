using System.Runtime.CompilerServices;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;
using Skyreach.Platform.Windows;
using NAudio.Wave;

namespace Skyreach.App.Tests;

/// <summary>No reply is read while the user speaks, and none of it is lost or repeated.</summary>
public partial class CompanionOverlayTests
{
    /// <summary>Plays in real time, 100 samples each second, and keeps what was heard.</summary>
    private sealed class Speakers : IAudioOutput, IAudioStream
    {
        private readonly Queue<float> _waiting = new();
        private readonly List<float> _heard = [];
        private readonly Timer _clock;
        private int _played;
        private int _written;
        public Speakers() => _clock = new Timer(_ =>
        {
            lock (_waiting)
            {
                if (Paused || !_waiting.TryDequeue(out var sample)) return;
                _heard.Add(sample);
                _played++;
            }
        }, null, 0, 10);
        public volatile bool Held;
        public int Pauses, Resumes;
        public bool Paused
        {
            get => Held;
            set
            {
                lock (_waiting)
                {
                    if (Held == value) return;
                    if (value) Pauses++; else Resumes++;
                    Held = value;
                }
            }
        }
        public float[] Heard { get { lock (_waiting) return _heard.ToArray(); } }
        public int SampleRate => 100;
        public IAudioStream Open(int sampleRate) { lock (_waiting) _played = _written = 0; return this; }
        public void Write(ReadOnlySpan<float> samples) { lock (_waiting) { foreach (var s in samples) _waiting.Enqueue(s); _written += samples.Length; } }
        public double BufferedSeconds { get { lock (_waiting) return _waiting.Count / 100.0; } }
        public double PlayedSeconds { get { lock (_waiting) return _played / 100.0; } }
        public async Task DrainAsync(CancellationToken cancel) { while (BufferedSeconds > 0) await Task.Delay(10, cancel); }
        public void Abort() { lock (_waiting) _waiting.Clear(); }
        public void Dispose() { }
        public void TurnOff() => _clock.Dispose();
    }

    /// <summary>Speaks a sentence such as "3." as 60 samples: 3.00, 3.01 and so on.</summary>
    private sealed class CountingVoice : ISystemVoice
    {
        public string Id => "counting";
        public string Language => "en";
        public string Device => "Counting";
        public int SampleRate => 100;
        public (bool Ok, string Message) Status() => (true, "");
        public Task EnsureStartedAsync(CancellationToken ct) => Task.CompletedTask;
        public static float[] Samples(int number) => Enumerable.Range(0, 60).Select(i => number + i / 100f).ToArray();
        public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return Samples(int.Parse(text.TrimEnd('.')));
        }
    }

    private async Task RunAloud(Func<AppHost, OverlayViewModel, Speakers, Task> test)
    {
        var speakers = new Speakers();
        try
        {
            await Run(async (host, vm, _) =>
            {
                host.Settings.PlayingBackend = "windows";
                host.Settings.SttBackend = "codex";
                host.ApplyVoiceSettings();
                Assert.True(host.UsesLocalVoice);
                await test(host, vm, speakers);
            }, services => services with { Audio = speakers, SystemVoices = [new CountingVoice()] });
        }
        finally { speakers.TurnOff(); }
    }

    private static async Task HearsNothing(Speakers speakers)
    {
        var heard = speakers.Heard.Length;
        await Task.Delay(250);
        Assert.Equal(heard, speakers.Heard.Length);
    }

    private static float[] Spoken(params int[] numbers) => numbers.SelectMany(CountingVoice.Samples).ToArray();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task OpeningFreeMicHoldsReadingImmediatelyAndTransfersToSpeech(bool talk) => RunAloud(async (host, vm, speakers) =>
    {
        host.Voice.Update("1. 2.", final: true);
        await Until(() => speakers.Heard.Length > 5);
        var microphone = await StartFreeMicAsync(host, vm);
        Assert.True(speakers.Paused);
        if (talk)
        {
            microphone.Speak(1);
            await Until(() => vm.FreeMicHearing);
            await Task.Delay(2600);
            Assert.True(speakers.Paused);
            microphone.Pause();
        }
        else await HearsNothing(speakers);
        await Until(() => !speakers.Paused);
        await Until(() => !host.Voice.IsPlaying);
        Assert.True(vm.FreeMicOn);
        Assert.Equal(Spoken(1, 2), speakers.Heard);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AReplyPausesWhileTheUserSpeaksAndTheNextOneFollowsIt(bool freeMic) => RunAloud(async (host, vm, speakers) =>
    {
        var hotkeys = (Hotkeys)host.Platform.Hotkeys;
        var microphone = freeMic ? await StartFreeMicAsync(host, vm) : null;
        async Task Begin()
        {
            if (microphone != null) microphone.Speak(1);
            else hotkeys.Press();
            await Until(() => speakers.Paused);
            if (microphone == null) await Until(() => vm.IsListening);
        }
        async Task End()
        {
            if (microphone != null) microphone.Pause();
            else { await Task.Delay(550); hotkeys.Release(); }
            await Until(() => !speakers.Paused);
        }

        host.Voice.Update("1. 2. 3.", final: true);
        // An open microphone that hears nothing holds nothing back.
        await Until(() => speakers.Heard.Length > 20);
        Assert.False(speakers.Paused);

        await Begin();
        await HearsNothing(speakers);
        Assert.InRange(speakers.Heard.Length, 20, 179);
        Assert.True(host.Voice.IsPlaying);
        await End();
        // The message is sent, and the rest is still read.
        await Until(() => vm.IsReplyPending);
        Assert.Equal("Voice message", vm.Prompt);
        var before = speakers.Heard.Length;
        await Until(() => speakers.Heard.Length > before + 5);

        // The answer arrives while the user speaks again.
        await Begin();
        host.Voice.Update("4. 5.", final: true);
        await HearsNothing(speakers);
        await End();
        await Until(() => speakers.Heard.Length == 300);
        Assert.Equal(Spoken(1, 2, 3, 4, 5), speakers.Heard);
        await Until(() => !vm.IsReading && !host.Voice.IsPlaying);
    });

    [Fact]
    public Task AReplyThatArrivesDuringARecordingWaitsForItsEnd() => RunAloud(async (host, vm, speakers) =>
    {
        // Click to record and click to stop.
        vm.ToggleTalk();
        Assert.True(speakers.Paused);
        await Until(() => vm.IsListening);
        host.Voice.Update("1.", final: true);
        await Until(() => vm.IsReading);
        await HearsNothing(speakers);
        Assert.Empty(speakers.Heard);
        vm.ToggleTalk();
        await Until(() => speakers.Heard.Length == 60);
        Assert.Equal(Spoken(1), speakers.Heard);
        Assert.NotNull(vm.PendingAudio);
    });

    [Theory]
    [InlineData("short hold")]
    [InlineData("no microphone")]
    [InlineData("cough")]
    [InlineData("microphone lost")]
    [InlineData("too long")]
    [InlineData("free mic off")]
    public Task HoweverARecordingEndsTheReplyContinues(string ending) => RunAloud(async (host, vm, speakers) =>
    {
        var hotkeys = (Hotkeys)host.Platform.Hotkeys;
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        var hold = ending is "short hold" or "no microphone";
        if (!hold) await StartFreeMicAsync(host, vm);
        host.Voice.Update("1. 2.", final: true);
        await Until(() => speakers.Heard.Length > 10);
        for (var i = 0; i < 2; i++)
        {
            if (ending == "no microphone") microphone.StartError = new IOException("Gone");
            if (hold) hotkeys.Press();
            else
            {
                if (!vm.FreeMicOn) { microphone.Samples = null; await StartFreeMicAsync(host, vm); }
                microphone.Speak(0.2);
                microphone.Pause(0.1);
            }
            await Until(() => speakers.Paused || ending == "no microphone");
            if (ending == "short hold") hotkeys.Release();
            else if (ending == "cough") microphone.Pause(1);
            else if (ending == "microphone lost") microphone.Broken!();
            else if (ending == "too long") microphone.Speak(181);
            else if (ending == "free mic off") hotkeys.Tap(HotkeyAction.ToggleFreeMic);
            await Until(() => !speakers.Paused && !vm.IsDictating && !vm.FreeMicHearing);
            if (ending == "too long")
            {
                await Until(() => vm.PendingAudio != null);
                vm.PendingAudio = null;
            }
            if (ending is not ("short hold" or "cough" or "no microphone")) await Until(() => !vm.FreeMicOn);
        }
        await Until(() => speakers.Heard.Length == 120);
        Assert.Equal(Spoken(1, 2), speakers.Heard);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task StopAndATypedMessageDropWhatIsPaused(bool typed) => RunAloud(async (host, vm, speakers) =>
    {
        var microphone = await StartFreeMicAsync(host, vm);
        host.Voice.Update("1. 2.", final: true);
        await Until(() => speakers.Heard.Length > 10);
        microphone.Speak(1);
        await Until(() => speakers.Paused);
        if (typed)
        {
            vm.ComposerText = "Something else";
            await vm.SendCommand.ExecuteAsync(null);
        }
        else vm.Stop();
        Assert.False(host.Voice.IsPlaying);
        var heard = speakers.Heard.Length;
        // Stop signals cancellation synchronously, but aborts the device off the UI thread.
        // While paused, only Abort can empty the buffer. Verify it before releasing the mic.
        await Until(() => speakers.BufferedSeconds == 0);
        microphone.Pause();
        await Until(() => !speakers.Paused);
        await Task.Delay(250);
        Assert.Equal(heard, speakers.Heard.Length);
    });

    [Fact]
    public Task AnEarlierUtteranceDoesNotEndThePauseOfTheNextOne() => RunAloud(async (host, vm, speakers) =>
    {
        var microphone = await StartFreeMicAsync(host, vm);
        microphone.Speak(1);
        await Until(() => vm.FreeMicHearing);
        microphone.Pause();
        await Until(() => !vm.FreeMicHearing);
        microphone.Speak(1);
        await Until(() => vm.FreeMicHearing);
        // The check of the first one only ends now.
        vm.OnUtteranceRejected(1, "speech recognition failed");
        Assert.True(vm.FreeMicHearing);
        Assert.True(speakers.Paused);
        microphone.Pause();
        await Until(() => !speakers.Paused);
    });

    [Fact]
    public Task AnIgnoredMessageDoesNotEndTheReplyBeforeIt() => RunAloud(async (host, vm, speakers) =>
    {
        var microphone = await StartFreeMicAsync(host, vm);
        host.Voice.Update("1. 2.", final: true);
        await Until(() => speakers.Heard.Length > 10);
        microphone.Speak(1);
        microphone.Pause();
        await Until(() => vm.IsReplyPending);
        host.Voice.Update("3.", final: true);
        vm.OnUtteranceIgnored();
        await Until(() => !host.Voice.IsPlaying && !vm.IsReading);
        Assert.Equal(Spoken(1, 2), speakers.Heard);
    });

    [Fact]
    public Task FreeMicWaitsForAPictureThatIsStillBeingRead() => RunAloud(async (host, vm, _) =>
    {
        var microphone = await StartFreeMicAsync(host, vm);
        using var read = new ManualResetEventSlim();
        var attaching = vm.AttachPictureAsync(() => { read.Wait(); return Png(40, 20); });
        microphone.Speak(1);
        microphone.Pause();
        await Until(() => !vm.FreeMicHearing);
        await Task.Delay(300);
        Assert.False(vm.IsReplyPending);
        read.Set();
        await attaching;
        await Until(() => vm.IsReplyPending);
        Assert.Equal((1, 0), (vm.PromptAttachments.Count, vm.Attachments.Count));
    });

    /// <summary>The real device with silent samples.</summary>
    [SkippableFact]
    public async Task ThePausedDeviceKeepsItsBufferAndFinishesIt()
    {
        var output = new WindowsAudioOutput();
        IAudioStream? opened = null;
        try { opened = output.Open(24_000); }
        catch (Exception error) { Skip.If(true, $"No speakers: {error.Message}"); }
        using var stream = opened!;
        stream.Write(new float[24_000]);
        await Until(() => stream.PlayedSeconds > 0.1);
        output.Paused = true;
        await Task.Delay(300); // The sound device still plays what it took before the pause.
        var played = stream.PlayedSeconds;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var drained = stream.DrainAsync(limit.Token);
        await Task.Delay(1500);
        Assert.Equal(played, stream.PlayedSeconds);
        Assert.InRange(played, 0.1, 0.9);
        Assert.False(drained.IsCompleted);
        output.Paused = false;
        await drained;
        Assert.Equal(1, stream.PlayedSeconds, 3);
    }

    private sealed class Counter : ISampleProvider
    {
        public int Next;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(1000, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            for (var i = 0; i < count; i++) buffer[offset + i] = ++Next;
            return count;
        }
    }

    [Fact]
    public void OnlyPaddingWithinASentenceCountsAsAnUnderrun()
    {
        var output = new WindowsAudioOutput();
        var source = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(24000, 1)) { ReadFully = false };
        var pauser = new WindowsAudioOutput.Pauser(source.ToSampleProvider(), output, "test", () => 10_000_000);
        var buffer = new float[240];
        void Read() => Assert.Equal(buffer.Length, pauser.Read(buffer, 0, buffer.Length));
        void Write(int samples, bool first)
        {
            var bytes = new byte[samples * sizeof(float)];
            source.AddSamples(bytes, 0, bytes.Length);
            pauser.Written(first);
        }

        Read(); // Start before the first write.
        Write(360, true); // 15 ms of actual PCM silence.
        Read();
        Array.Fill(buffer, 1f);
        Read();
        Assert.False(buffer.AsSpan().ContainsAnyExcept(0f));
        output.Paused = true;
        Read();
        output.Paused = false;
        Read();
        Write(240, false);
        Read();
        Read();
        Read();
        Write(240, true);
        Read();
        Read(); // Final drain.
        Assert.Equal("underruns=1 underrun_ms=15 between_sentences_ms=20 paused_ms=10", pauser.Diagnostics);
    }

    [Fact]
    public void PausedSpeakersReadNothingAndContinueAtTheNextSample()
    {
        var output = new WindowsAudioOutput();
        var source = new Counter();
        var pauser = new WindowsAudioOutput.Pauser(source, output, "test", () => PhoneMicBuffer.Now);
        var buffer = new float[100];
        Assert.Equal(100, pauser.Read(buffer, 0, 100));
        Assert.Equal(100, buffer[99]);
        output.Paused = true;
        for (var i = 0; i < 20; i++) Assert.Equal(100, pauser.Read(buffer, 0, 100)); // Zero would end the playback.
        Assert.All(buffer, s => Assert.Equal(0, s));
        Assert.Equal(100, source.Next);
        output.Paused = false;
        pauser.Read(buffer, 0, 100);
        Assert.InRange(buffer[0], 1, 101); // A short fade-in.
        Assert.Equal(Enumerable.Range(110, 91).Select(i => (float)i), buffer[9..]);
    }
}

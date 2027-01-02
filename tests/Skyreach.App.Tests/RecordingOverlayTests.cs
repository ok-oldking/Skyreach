using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.App.Tests;

/// <summary>The waveform and the timer of the speech that is recorded now.</summary>
public partial class CompanionOverlayTests
{
    private sealed class HandClock : TimeProvider
    {
        private long _now = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _now);
        public void Advance(double seconds) => Interlocked.Add(ref _now, TimeSpan.FromSeconds(seconds).Ticks);
    }

    [Fact]
    public Task HoldToTalkShowsTheWaveAndTheLengthOfEachRecording()
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
    {
        host.Store.Update(s => (s.FreeMic, s.SttBackend) = (false, "codex"));
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        var clock = new HandClock();
        vm.RecordingClock = clock;
        vm.Start();
        var keys = (Hotkeys)host.Platform.Hotkeys;
        for (var round = 0; round < 2; round++)
        {
            Assert.False(vm.IsTakingSpeech);
            microphone.Level = -20;
            keys.Press();
            await Until(() => vm.IsListening && vm.IsTakingSpeech);
            Assert.Equal("00:00", vm.RecordingTime);
            // The newest bar moves at once. Nothing is left of the recording before.
            Assert.All(vm.RecordingLevels.SkipLast(1), level => Assert.Equal(0, level));
            clock.Advance(0.5);
            await Until(() => vm.RecordingLevels[^1] > 0.7);
            clock.Advance(0.4);
            await Task.Delay(100);
            Assert.Equal("00:00", vm.RecordingTime);
            clock.Advance(0.2);
            await Until(() => vm.RecordingTime == "00:01");
            clock.Advance(64);
            await Until(() => vm.RecordingTime == "01:05");
            // Quiet again: what was loud moves on, and the newest bar is flat.
            microphone.Level = double.NegativeInfinity;
            // Smoothing advances per refresh, but each bar holds its peak until the
            // clock moves. Give each 30 ms of simulated silence a waveform update.
            for (var frame = 0; frame < 10; frame++)
            {
                var previous = vm.RecordingLevels;
                clock.Advance(0.03);
                await Until(() => vm.RecordingLevels != previous);
            }
            await Until(() => vm.RecordingLevels[^1] < 0.05 && vm.RecordingLevels[^8] > 0.5);
            // The first is sent, the second dropped by a press that was too short.
            if (round == 0) keys.Release();
            else vm.CancelTalking();
            await Until(() => !vm.IsTakingSpeech);
            var last = vm.RecordingTime;
            clock.Advance(30);
            await Task.Delay(100);
            Assert.Equal(last, vm.RecordingTime);
            if (round == 0)
            {
                await Until(() => chat.Sent.Count == 1);
                Assert.False(vm.IsTakingSpeech);
                chat.Finish();
            }
            else keys.Release();
            await Until(() => !vm.IsDictating && !vm.IsReplyPending);
        }
        Assert.Single(chat.Sent);
    }, provider: Fake(chat));
    }

    [Fact]
    public Task SwitchingToFreeMicCancelsAHeldKeyUntilAFreshPress() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var shortcut = host.Settings.HotkeyTalk;
        var keys = (Hotkeys)host.Platform.Hotkeys;
        keys.Press();
        await Until(() => vm.IsListening);
        vm.ToggleFreeMicCommand.Execute(null);
        await Until(() => !vm.IsDictating && vm.SpeakFreely);
        Assert.Empty(vm.Prompt);
        Assert.Null(vm.PendingAudio);
        vm.ToggleFreeMicCommand.Execute(null);
        keys.Release();
        await Drawn();
        Assert.False(vm.IsDictating);
        Assert.Equal(shortcut, host.Settings.HotkeyTalk);
        keys.Press();
        await Until(() => vm.IsListening);
        keys.Release();
        await Until(() => !vm.IsDictating);
    }, provider: Fake(new SkilledChat()));

    [Fact]
    public Task FreeMicShowsTheWaveAndTheLengthOfEachUtterance() => Run(async (host, vm, _) =>
    {
        var clock = new HandClock();
        vm.RecordingClock = clock;
        var microphone = await ListenFreelyAsync(host, vm);
        using var phone = vm.CreateDesk().CreateSpeech("meter");
        var opened = 0;
        for (var round = 0; round < 2; round++)
        {
            opened = microphone.Opened.Count;
            // Listening alone does not count.
            microphone.Pause(0.5);
            clock.Advance(100);
            await Task.Delay(100);
            Assert.False(vm.IsTakingSpeech);

            microphone.Speak(1);
            await Until(() => vm.FreeMicHearing && vm.IsTakingSpeech);
            Assert.Equal("00:00", vm.RecordingTime);
            clock.Advance(0.1);
            await Until(() => vm.RecordingLevels[^1] > 0.7);
            Assert.True((bool)phone.Voice["takingSpeech"]!);
            Assert.Equal(Math.Round(vm.RecordingLevels[^1], 3), (double)phone.Voice["level"]!);
            clock.Advance(7);
            await Until(() => vm.RecordingTime == "00:07");
            microphone.Pause(0.3);
            // A bar keeps the loudest moment of its time, and the level falls over several ticks. So the bars have to go on until a quiet one comes.
            await Until(() =>
            {
                clock.Advance(0.1);
                return vm.RecordingLevels[^1] < 0.05;
            });
            Assert.True(vm.IsTakingSpeech);
            var keys = (Hotkeys)host.Platform.Hotkeys;
            keys.Press();
            keys.Release();
            await Drawn();
            Assert.True(vm.IsTakingSpeech);
            Assert.False(vm.IsDictating);
            Assert.Equal(opened, microphone.Opened.Count);
            microphone.Pause();
            await Until(() => !vm.FreeMicHearing);
            Assert.False(vm.IsTakingSpeech);
            Assert.False((bool)phone.Voice["takingSpeech"]!);
            Assert.Null(phone.Voice["level"]);
        }
        // Turning it off in the middle of a sentence ends the recording too.
        await Until(() => vm.SpeakFreely);
        microphone.Speak(1);
        await Until(() => vm.IsTakingSpeech);
        vm.ToggleFreeMicCommand.Execute(null);
        Assert.False(vm.IsTakingSpeech);
    }, provider: Fake(new SkilledChat()));

    [Theory]
    [InlineData("en", 700)]
    [InlineData("zh", 520)]
    public Task TheOverlayHasRoomForTheRecording(string language, int width) => Run(async (host, vm, _) =>
    {
        host.Settings.Language = language;
        Localizer.Instance.SetLanguage(language);
        var microphone = await ListenFreelyAsync(host, vm);
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = width };
        try
        {
            window.Show();
            Control Shown() => vm.IsSmallView && !vm.ShowComposer
                ? Assert.Single(window.GetVisualDescendants().OfType<RecordingMeter>(), m => m.IsEffectivelyVisible)
                : window.Mic;
            void Fits()
            {
                var meter = Shown();
                Assert.Single(meter.GetVisualDescendants().OfType<LevelWave>(), w => w.IsEffectivelyVisible);
                var panel = window.FindControl<Border>("Panel")!;
                var at = meter.TranslatePoint(default, panel)!.Value;
                Assert.True(meter.Bounds.Width > 140 && at.X > 0 && at.X + meter.Bounds.Width <= panel.Bounds.Width, $"{at} {meter.Bounds} {panel.Bounds}");
            }
            foreach (var expanded in new[] { true, false })
            {
                vm.IsExpanded = expanded;
                await Drawn();
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<LevelWave>(), m => m.IsEffectivelyVisible);
                await Until(() => vm.ListeningState == "listening");
                Assert.Equal(language == "zh" ? "自由麦克风" : "Free mic", vm.MicLabel);
                if (expanded) Look(window, $"audio-free-{language}");
                microphone.Speak(0.5);
                await Until(() => vm.IsTakingSpeech);
                for (var i = 0; i < 12; i++) { if (i % 3 == 2) microphone.Pause(0.1); else microphone.Speak(0.1); await Task.Delay(90); }
                await Drawn();
                Fits();
                Look(window, $"overlay-free-{language}-{(expanded ? "full" : "small")}");
                vm.ToggleFreeMicCommand.Execute(null);
                microphone.Level = -25;
                var opened = microphone.Opened.Count;
                ((Hotkeys)host.Platform.Hotkeys).Press();
                await Until(() => vm.IsListening);
                for (var i = 0; i < 12; i++) { microphone.Level = -20 - i % 4 * 9; await Task.Delay(90); }
                await Drawn();
                Fits();
                Assert.True(window.FindControl<TextBlock>("DictationHint")!.Bounds.Width > 80);
                Look(window, $"overlay-held-{language}-{(expanded ? "full" : "small")}");
                vm.CancelTalking();
                ((Hotkeys)host.Platform.Hotkeys).Release();
                await Until(() => !vm.IsDictating);
                vm.ToggleFreeMicCommand.Execute(null);
                await Until(() => vm.SpeakFreely && microphone.Opened.Count > opened && microphone.Open == 1);
            }
        }
        finally
        {
            Localizer.Instance.SetLanguage("en");
            window.Close();
        }
    }, provider: Fake(new SkilledChat()));

    [Theory]
    [InlineData("en", 700)]
    [InlineData("zh", 520)]
    public Task TheRecordingTakesThePlaceOfTheHintButNotOfADraft(string language, int width)
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
    {
        host.Settings.Language = language;
        Localizer.Instance.SetLanguage(language);
        var microphone = await ListenFreelyAsync(host, vm);
        var keys = (Hotkeys)host.Platform.Hotkeys;
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = width };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var (input, composer, dictation) = (window.FindControl<TextBox>("Input")!, window.FindControl<Border>("Composer")!, window.FindControl<TextBlock>("DictationHint")!);
            var typed = input.GetVisualDescendants().OfType<TextPresenter>().Single();
            var hint = input.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == vm.ComposerHint && t.IsEffectivelyVisible);
            bool HintShows() => hint.IsEffectivelyVisible && hint.Opacity > 0;
            Rect In(Control c) => new(c.TranslatePoint(default, window)!.Value, c.Bounds.Size);
            var idle = vm.ComposerHint;

            // The button holds the only meter. The draft and hint keep their space.
            void Shows(bool inBox, Size size)
            {
                var meter = Assert.Single(window.GetVisualDescendants().OfType<LevelWave>(), w => w.IsEffectivelyVisible);
                Assert.True(In(window.Mic).Contains(In(meter)));
                Assert.Equal(inBox, vm.BoxIsEmpty);
                Assert.Equal(size, composer.Bounds.Size);
                Assert.False(HintShows());
                Assert.True(window.Mic.IsEffectivelyVisible);
                Assert.All(new[] { "AutoScreenshotsSwitch", "MicrophonePicker", "SendButton" },
                    name => Assert.True(window.GetVisualDescendants().OfType<Control>().Single(c => c.Name == name).IsEffectivelyVisible, name));
            }
            void Quiet(bool hasDraft, Size size)
            {
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<LevelWave>(), m => m.IsEffectivelyVisible);
                Assert.Equal((!hasDraft, idle, true), (HintShows(), hint.Text, input.IsEffectivelyEnabled));
                Assert.Equal(size, composer.Bounds.Size);
            }
            async Task ListensAgain(int opened) => await Until(() => vm.SpeakFreely && !vm.IsDictating && microphone.Opened.Count > opened && microphone.Open == 1);

            foreach (var draft in new[] { "", "A draft\nof two lines" })
            {
                vm.ToggleFreeMicCommand.Execute(null);
                vm.ComposerText = draft;
                await Drawn();
                idle = vm.ComposerHint;
                var (empty, size, height) = (draft.Length == 0, composer.Bounds.Size, window.Bounds.Height);
                Quiet(!empty, size);

                // Hold-to-talk says how to stop.
                // Every recording clears it.
                vm.Status = "";
                await Drawn();
                height = window.Bounds.Height;
                keys.Press();
                await Until(() => vm.IsListening);
                await Drawn();
                Shows(empty, size);
                Assert.Equal(height, window.Bounds.Height);
                Assert.NotEqual(idle, vm.ComposerHint);
                Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == vm.ComposerHint && t.IsEffectivelyVisible && t.Opacity > 0);
                Assert.Equal((empty, draft), (dictation.IsEffectivelyVisible, input.Text));
                Assert.True(input.IsEffectivelyVisible);
                Look(window, $"box-held-{language}-{(empty ? "empty" : "draft")}");
                vm.CancelTalking();
                keys.Release();
                await Until(() => !vm.IsDictating);
                await Drawn();
                Quiet(!empty, size);
                Assert.Equal(draft, vm.ComposerText);

                // Free mic: the box still takes what is typed, and typing moves the recording out of the way.
                var opened = microphone.Opened.Count;
                vm.ToggleFreeMicCommand.Execute(null);
                await ListensAgain(opened);
                idle = vm.ComposerHint;
                vm.Status = "";
                await Drawn();
                height = window.Bounds.Height;
                microphone.Speak(1);
                await Until(() => vm.IsTakingSpeech);
                await Drawn();
                Shows(empty, size);
                Assert.Equal(height, window.Bounds.Height);
                Assert.True(input.IsEffectivelyEnabled);
                Look(window, $"box-free-{language}-{(empty ? "empty" : "draft")}");
                if (empty)
                {
                    typed.PreeditText = "ni hao";
                    await Drawn();
                    Shows(false, size);
                    typed.PreeditText = null;
                    vm.ComposerText = "x";
                    await Drawn();
                    Shows(false, size);
                    vm.ComposerText = "";
                    await Drawn();
                    Shows(true, size);
                }
                microphone.Pause();
                await Until(() => !vm.IsTakingSpeech);
                // It is sent like any other, and the draft stays.
                await Until(() => chat.Sent.Count == (empty ? 1 : 2));
                Assert.True(chat.Sent[^1].FreeMic);
                Assert.NotEmpty(chat.Sent[^1].OggOpus!);
                chat.Finish();
                await Until(() => !vm.IsReplyPending);
                await Drawn();
                Quiet(!empty, size);
                Assert.Equal(draft, vm.ComposerText);
            }
        }
        finally
        {
            Localizer.Instance.SetLanguage("en");
            window.Close();
        }
    }, services => services with { Audio = new SilentSpeakers() }, Fake(chat));
    }

    // Keep echo detection active without comparing the synthetic microphone with real desktop audio.
    private sealed class SilentSpeakers : IAudioOutput, IDisposable
    {
        public IAudioStream Open(int sampleRate) => throw new NotSupportedException();
        public IDisposable Monitor(Action<float[]> played) => this;
        public void Dispose() { }
    }

    private sealed class AlwaysSpeech : ISpeechDetector
    {
        public bool IsSpeech(float[] frame) => true;
        public void Reset() { }
        public void Dispose() { }
    }

    /// <summary>The real microphone, 50 dB louder, so that the noise of a quiet room is on the scale and nobody has to speak.</summary>
    private sealed class LoudMicrophone : IMicrophone
    {
        private readonly Skyreach.Platform.Windows.WindowsMicrophone _real = new();
        public IReadOnlyList<string> InputDevices() => _real.InputDevices();
        public VoiceClarityInfo VoiceClarity(string deviceName) => _real.VoiceClarity(deviceName);
        public bool IsConnected(MicrophoneDevice device) => _real.IsConnected(device);
        public IMicrophoneStream Listen(string deviceName, Action<float[]> samples, Action<bool> lost) =>
            _real.Listen(deviceName, block => samples(block.Select(s => s * 316).ToArray()), lost);
        public IMicrophoneRecording Start(string deviceName) => new Loud(_real.Start(deviceName));
        private sealed class Loud(IMicrophoneRecording real) : IMicrophoneRecording
        {
            public string DeviceName => real.DeviceName;
            public float Peak => real.Peak;
            public double Level => real.Level + 50;
            public float[] Stop() => real.Stop();
            public void Dispose() => real.Dispose();
        }
    }

    /// <summary>
    /// The real default microphone. Opt in with SKYREACH_TEST_MICROPHONE=1. The chat is a fake, every recording is dropped, and only levels are printed.
    /// </summary>
    [SkippableFact]
    public async Task TheRealMicrophoneMovesTheLevelAndTheWave()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_MICROPHONE") != "1");
        var chat = new SkilledChat();
        var log = new List<string>();
        await Run(async (host, vm, _) =>
        {
            host.Store.Update(s => (s.FreeMic, s.SttBackend, s.FreeMicMinLevel, s.FreeMicHeadphones) = (false, "codex", -60, true));
            vm.Start();
            async Task Watch(string name, Func<double> level, Func<string> time)
            {
                var seen = new List<double>();
                for (var i = 0; i < 50; i++, await Task.Delay(50)) seen.Add(level());
                log.Add($"{name}: {seen.Distinct().Count()} different levels from {seen.Min():F2} to {seen.Max():F2} time={time()}");
                Assert.True(seen.Distinct().Count() > 10, log[^1]);
            }
            var settings = new SettingsViewModel(host);
            settings.SetRecordingPageOpen(true);
            await Until(() => settings.MicLevel > -60);
            await Until(() => settings.MicrophoneWatch.Info.Device != null);
            log.Add($"{settings.MicrophoneWatch.Info}");
            Assert.False(host.FreeMic.IsRunning || host.Dictation.IsRecording);
            await Watch("settings, free mic off", () => settings.MicLevel, () => "-");
            settings.SetRecordingPageOpen(false);
            settings.Detach();

            ((Hotkeys)host.Platform.Hotkeys).Press();
            await Until(() => vm.IsTakingSpeech);
            await Watch("hold-to-talk", () => vm.RecordingLevels[^1], () => vm.RecordingTime);
            Assert.InRange(vm.RecordingTime, "00:02", "00:04");
            vm.CancelTalking();
            await Until(() => !vm.IsTakingSpeech);
            ((Hotkeys)host.Platform.Hotkeys).Release();
            await Until(() => !vm.IsDictating);

            vm.ToggleFreeMicCommand.Execute(null);
            await Until(() => vm.IsTakingSpeech);
            Assert.Equal("00:00", vm.RecordingTime);
            await Watch("free mic", () => vm.RecordingLevels[^1], () => vm.RecordingTime);
            Assert.InRange(vm.RecordingTime, "00:02", "00:04");
            vm.StopFreeMic();
            Assert.False(vm.IsTakingSpeech || host.FreeMic.IsRunning);
            Assert.Empty(chat.Sent);
        }, p => p with { Microphone = new LoudMicrophone(), SpeechDetector = () => new AlwaysSpeech() }, Fake(chat));
        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "skyreach-microphone-check.txt"), log);
    }
}

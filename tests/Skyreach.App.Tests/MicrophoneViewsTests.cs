using Avalonia;
using Avalonia.Controls;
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

/// <summary>What the user sees of the microphone: the level in the settings and the hint about Voice Clarity.</summary>
public partial class CompanionOverlayTests
{
    private static VoiceClarityInfo Clarity(VoiceClarityStatus status, string id = "id") => new(status, new(id, "Synthetic"), "ms-settings:sound-properties?endpointId=" + id);

    private static void Look(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("SKYREACH_LOOK") is not { Length: > 0 } folder) return;
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        window.CaptureRenderedFrame()!.Save(file, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    /// <summary>Free mic listens and the overlay does nothing else.</summary>
    private static async Task<SyntheticMicrophone> ListenFreelyAsync(Skyreach.App.Services.AppHost host, OverlayViewModel vm)
    {
        host.Settings.SttBackend = "codex";
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        vm.Start();
        await Until(() => vm.SpeakFreely && microphone.Samples != null);
        return microphone;
    }

    [Theory]
    [InlineData("en")]
    [InlineData("zh")]
    public Task TheRecordingPageShowsTheLevelWithoutFreeMic(string language)
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
        {
            AddTheme();
            host.Settings.Language = language;
            Localizer.Instance.SetLanguage(language);
            var microphone = (SyntheticMicrophone)host.Platform.Microphone;
            microphone.Clarity = _ => Clarity(VoiceClarityStatus.Off);
            host.Store.Update(s => (s.FreeMic, s.SttBackend) = (false, "codex"));
            vm.Start();
            var settings = new SettingsViewModel(host);
            var window = new SettingsWindow(settings);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(microphone.Opened);

                window.ShowPage("recording");
                await Until(() => microphone.Open == 1);
                microphone.Speak(0.2);
                await Until(() => settings.MicLevel > -20 && settings.MicLevelPasses);
                await Until(() => settings.VoiceClarity.IsOff);
                await Drawn();
                Assert.Single(window.GetVisualDescendants().OfType<VoiceClarityHint>(), h => h.IsEffectivelyVisible);
                Look(window, "settings-recording-" + language);
                microphone.Pause(0.2);
                await Until(() => settings.MicLevel == -60 && !settings.MicLevelPasses);
                Assert.Equal("", settings.MicError);

                // It only measures.
                Assert.False(vm.FreeMicOn || vm.FreeMicHearing || vm.IsTakingSpeech || vm.HasRecording || host.Settings.FreeMic || host.FreeMic.IsRunning);
                Assert.Empty(chat.Sent);

                window.WindowState = WindowState.Minimized;
                await Until(() => microphone.Open == 0);
                window.WindowState = WindowState.Normal;
                await Until(() => microphone.Open == 1);
                window.ShowPage("general");
                await Until(() => microphone.Open == 0);
                window.ShowPage("recording");
                await Until(() => microphone.Open == 1);
            }
            finally
            {
                Localizer.Instance.SetLanguage("en");
                window.Close();
                settings.Detach();
            }
            await Until(() => microphone.Open == 0);
        }, provider: Fake(chat));
    }

    [SkippableFact]
    public Task RealLocalVirtualMicControls() => Run(async (host, _, _) =>
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_CHECK_RAZER") != "1");
        AddTheme();
        var mic = Assert.IsType<Platform.Windows.VirtualMicrophone>(host.VirtualMic);
        var settings = new SettingsViewModel(host);
        var window = new SettingsWindow(settings);
        var original = host.Settings.SttInputDevice;
        try
        {
            host.SetPcAudio(false);
            window.Show();
            window.ShowPage("recording");
            Assert.True(settings.HasVirtualMic);
            settings.ToggleVirtualMicCommand.Execute(null);
            Assert.False(mic.Active);
            host.SetPcAudio(true);
            settings.ToggleVirtualMicCommand.Execute(null);
            Assert.True(await mic.Started.WaitAsync(TimeSpan.FromSeconds(10)), mic.Error);
            Assert.Equal(original, host.Settings.SttInputDevice);
            var cable = Assert.Single(settings.Microphones, item => item.Value == "CABLE Output (VB-Audio Virtual Cable)");
            settings.Microphone = cable;
            using var stream = host.Platform.Microphone.Listen(cable.Value, _ => { }, _ => { });
            Assert.True(stream.CancelsEcho);
            await Until(() => settings.CanCompareVirtualMic);
            settings.CompareVirtualMicCommand.Execute(null);
            Assert.True(mic.Measuring);
            settings.ToggleVirtualMicCommand.Execute(null);
            Assert.False(mic.Active || mic.Measuring);
            settings.ToggleVirtualMicCommand.Execute(null);
            Assert.True(await mic.Started.WaitAsync(TimeSpan.FromSeconds(10)), mic.Error);
            window.Close();
            Assert.True(mic.Ready);
            host.SetPcAudio(false);
            Assert.False(mic.Active);
        }
        finally
        {
            if (window.IsVisible) window.Close();
            settings.Detach();
        }
    }, services => services with { Microphone = new Platform.Windows.WindowsMicrophone() }, Fake(new SkilledChat()));

    [Fact]
    public Task TheLevelLeavesTheMicrophoneToFreeMicAndRecordings() => Run(async (host, vm, _) =>
    {
        var microphone = await ListenFreelyAsync(host, vm);
        var settings = new SettingsViewModel(host);
        try
        {
            settings.SetRecordingPageOpen(true);
            microphone.Speak(0.1);
            await Until(() => settings.MicLevel > -20);
            // Free mic tells its own level, so nothing else opened the microphone.
            Assert.False(host.CanStartVirtualMic);
            Assert.Equal([""], microphone.Opened);

            vm.ToggleFreeMicCommand.Execute(null);
            await Until(() => microphone.Opened.Count == 2 && microphone.Open == 1);
            microphone.Speak(0.1);
            await Until(() => settings.MicLevel > -20);
            Assert.False(vm.FreeMicOn);

            microphone.Level = -33;
            ((Hotkeys)host.Platform.Hotkeys).Press();
            await Until(() => vm.IsListening && settings.MicLevel == -33 && microphone.Open == 0);
            Assert.False(host.CanStartVirtualMic);
            ((Hotkeys)host.Platform.Hotkeys).Release();
            await Until(() => !host.Dictation.IsRecording && microphone.Open == 1);

            vm.ToggleFreeMicCommand.Execute(null);
            await Until(() => vm.SpeakFreely && microphone.Open == 1);
            settings.SetRecordingPageOpen(false);
            await Task.Delay(100);
            // Leaving the page does not stop free mic.
            Assert.True(vm.SpeakFreely && microphone.Open == 1);
        }
        finally { settings.Detach(); }
    }, provider: Fake(new SkilledChat()));

    [Fact]
    public Task TheLevelFollowsTheMicrophone() => Run(async (host, vm, _) =>
    {
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        microphone.Clarity = _ => Clarity(VoiceClarityStatus.On);
        var settings = new SettingsViewModel(host);
        try
        {
            settings.SetRecordingPageOpen(true);
            await Until(() => microphone.Open == 1 && settings.VoiceClarity.Info.Status == VoiceClarityStatus.On);
            Assert.False(settings.VoiceClarity.IsOff);

            // Plugged in at another port, where Windows starts with another choice.
            microphone.Clarity = _ => Clarity(VoiceClarityStatus.Off, "other");
            settings.VoiceClarity.Refresh();
            await Until(() => settings.VoiceClarity.IsOff && microphone.Opened.Count == 2 && microphone.Open == 1);

            settings.Microphone = settings.Microphones.Single(m => m.Value == "Synthetic");
            await Until(() => microphone.Opened.Count == 3 && microphone.Open == 1);
            Assert.Equal(["", "", "Synthetic"], microphone.Opened);

            microphone.Lost!();
            await Until(() => settings.MicError.Length > 0);
            microphone.Connected = true;
            await Until(() => microphone.Opened.Count == 4);
            microphone.Speak(0.1);
            await Until(() => settings.MicError.Length == 0 && settings.MicLevel > -20);
        }
        finally { settings.Detach(); }
        await Until(() => microphone.Open == 0);
        Assert.False(vm.FreeMicOn);
    });

    [Fact]
    public Task TheHintAboutVoiceClarityOnlyShowsWhatCanBeTurnedOn()
    {
        var desktop = (FakeDesktop)System.Reflection.DispatchProxy.Create<IDesktopIntegration, FakeDesktop>();
        return Run(async (host, _, _) =>
        {
            var microphone = (SyntheticMicrophone)host.Platform.Microphone;
            var asked = 0;
            var now = VoiceClarityInfo.Unknown;
            microphone.Clarity = _ => { Interlocked.Increment(ref asked); return now; };
            var model = new VoiceClarityModel(host);
            model.Refresh();
            await Task.Delay(50);
            Assert.Equal(0, asked);
            model.SetActive(true);
            foreach (var status in new[] { VoiceClarityStatus.Unknown, VoiceClarityStatus.NotSupported, VoiceClarityStatus.Off, VoiceClarityStatus.On })
            {
                now = Clarity(status);
                model.Refresh();
                await Until(() => model.Info == now);
                Assert.Equal(status == VoiceClarityStatus.Off, model.IsOff);
            }
            now = Clarity(VoiceClarityStatus.Off);
            // Without anything that the user does.
            await Until(() => model.IsOff);
            Assert.Contains("Synthetic", model.Text);
            model.OpenWindowsSettingsCommand.Execute(null);
            Assert.Equal(["ms-settings:sound-properties?endpointId=id"], desktop.Opened);
            microphone.Clarity = _ => throw new InvalidOperationException("broken");
            model.Refresh();
            await Until(() => model.Info.Status == VoiceClarityStatus.Unknown);
            model.SetActive(false);
            Assert.False(model.IsOff);
        }, p => { desktop.Real = p.Desktop; return p with { Desktop = (IDesktopIntegration)(object)desktop }; });
    }

    [Theory]
    [InlineData("en")]
    [InlineData("zh")]
    public Task TheSetupShowsTheSameHint(string language) => Run(async (host, vm, _) =>
    {
        AddTheme();
        host.Settings.Language = language;
        Localizer.Instance.SetLanguage(language);
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        microphone.Clarity = _ => Clarity(VoiceClarityStatus.Off);
        var setup = new SetupViewModel(host, vm, [host.Provider]) { FreeMic = false };
        var window = new SetupWindow(setup);
        try
        {
            window.Show();
            GoToTest(setup);
            await Until(() => setup.VoiceClarity.IsOff && microphone.Open == 1);
            await Drawn();
            Assert.Single(window.GetVisualDescendants().OfType<VoiceClarityHint>(), h => h.IsEffectivelyVisible);
            Look(window, "setup-microphone-" + language);
            // Turned on in Windows meanwhile.
            microphone.Clarity = _ => Clarity(VoiceClarityStatus.On);
            setup.VoiceClarity.Refresh();
            await Until(() => !setup.VoiceClarity.IsOff);
            microphone.Clarity = _ => Clarity(VoiceClarityStatus.Off);
            setup.BackCommand.Execute(null);
            await Until(() => microphone.Open == 0);
            Assert.False(setup.VoiceClarity.IsOff);
        }
        finally
        {
            Localizer.Instance.SetLanguage("en");
            window.Close();
        }
    }, provider: Fake(new SkilledChat()));
}

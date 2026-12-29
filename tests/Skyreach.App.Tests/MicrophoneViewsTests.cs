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

public partial class CompanionOverlayTests
{
    private static VoiceClarityInfo Clarity(VoiceClarityStatus status, string id = "id") => new(status, new(id, "Synthetic"));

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
                await Drawn();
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
            Assert.True(stream.MayCancelEcho);
            Assert.Equal(mic.CancelsEcho(stream.Device.Id), stream.CancelsEcho);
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
            await Until(() => microphone.Open == 1 && settings.MicrophoneWatch.Info.Status == VoiceClarityStatus.On);

            // Plugged in at another port, where Windows starts with another choice.
            microphone.Clarity = _ => Clarity(VoiceClarityStatus.Off, "other");
            settings.MicrophoneWatch.Refresh();
            await Until(() => microphone.Opened.Count == 2 && microphone.Open == 1);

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
}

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

    private static void Look(TopLevel window, string name)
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

            settings.MicPanel.Select(settings.MicPanel.Inputs().Single(i => i.Device == "Synthetic"));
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

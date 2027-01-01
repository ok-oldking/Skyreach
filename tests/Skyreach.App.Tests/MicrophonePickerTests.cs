using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [Fact]
    public Task MicrophonePickerKeepsBothViewsAndActualCaptureInSync() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var mic = (SyntheticMicrophone)host.Platform.Microphone;
        var settings = new SettingsViewModel(host);
        var page = new SettingsWindow(settings) { RequestedThemeVariant = ThemeVariant.Dark };
        var window = new OverlayWindow(host, vm) { Width = 520, KeepPosition = true, RequestedThemeVariant = ThemeVariant.Dark };
        async Task<MenuItem[]> Open(Window view)
        {
            var button = view.FindControl<Button>("MicrophonePicker")!;
            var at = button.TranslatePoint(new Point(18, 12), view)!.Value;
            view.MouseDown(at, Avalonia.Input.MouseButton.Left);
            view.MouseUp(at, Avalonia.Input.MouseButton.Left);
            await Drawn();
            var menu = Assert.IsType<MenuFlyout>(button.Flyout);
            Assert.True(menu.IsOpen);
            var choices = menu.ItemsSource!.OfType<MenuItem>().Where(i => i.ToggleType == MenuItemToggleType.Radio).ToArray();
            Assert.All(choices, i => Assert.True(i.IsEffectivelyVisible && i.Bounds.Height > 0));
            menu.Hide();
            return choices;
        }
        try
        {
            Localizer.Instance.SetLanguage("zh");
            window.Show();
            await Drawn();
            var flyout = Assert.IsType<Flyout>(window.MicrophonePicker.Flyout);
            flyout.ShowAt(window.MicrophonePicker);
            // It opens before Windows has listed the devices.
            await Until(() => SceneButtons(flyout).Any(i => Avalonia.Automation.AutomationProperties.GetName(i) == "Synthetic"));
            var scenes = SceneButtons(flyout);
            Assert.DoesNotContain(scenes, i => Avalonia.Automation.AutomationProperties.GetName(i) == "虚拟麦克风");
            Assert.Contains(scenes, i => i.Classes.Contains("selected") && Avalonia.Automation.AutomationProperties.GetName(i) == "系统默认");
            Assert.Null(host.Settings.AudioChoices.Owner);
            PressScene(scenes.Single(i => Avalonia.Automation.AutomationProperties.GetName(i) == "Synthetic"));
            Assert.True(flyout.IsOpen);
            flyout.Hide();
            Assert.Equal("Synthetic", host.RecordingInput);
            vm.ToggleTalk();
            await Until(() => vm.IsListening);
            Assert.Equal("Synthetic", mic.RecordedFrom);
            Assert.False(host.MicPanel.Inputs()[1].Enabled);
            vm.ToggleTalk();
            await Until(() => !vm.IsDictating);
            page.ShowPage("recording");
            page.Show();
            await Drawn();
            Assert.True((await Open(page))[2].IsChecked);
            Look(page, "settings-mic");
            (await Open(page))[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Drawn();
            Assert.Equal("", host.RecordingInput);
            Assert.StartsWith("录音：系统默认", Avalonia.Automation.AutomationProperties.GetName(window.MicrophonePicker));
            Look(window, "composer-zh");
        }
        finally
        {
            page.Close();
            settings.Detach();
            window.Close();
            Localizer.Instance.SetLanguage("en");
        }
    }, provider: Fake(new SkilledChat()));

    [Fact]
    public Task MicrophonePickerRejectsImpostorsAndStaleOrUnsupportedPeers() => Run((host, vm, _) =>
    {
        var panel = host.MicPanel;
        panel.Select(panel.Inputs()[1]);
        using var phone = vm.CreateDesk().CreateSpeech("paired");
        foreach (var platform in new[] { "android", "unknown", null, "iOS" })
        {
            phone.Identify(platform, "iPhone", false);
            phone.SupportsVirtualMic = platform != "iOS";
            phone.NegotiateAudio(new());
            phone.Peer = new AudioPeer();
            Assert.True(vm.PcAudio);
            Assert.False(panel.Inputs()[0].Enabled);
            Assert.Equal("unavailable", phone.SwitchAudio("mic.start"));
            Assert.Equal("bad_message", phone.ApplyAudio(Edit("virtual", 1, true)));
            phone.Peer = null;
        }
        phone.SupportsVirtualMic = true;
        phone.Peer = new AudioPeer();
        var stale = panel.Inputs()[0];
        Assert.True(stale.Enabled);
        phone.Peer = null;
        panel.Select(stale);
        Assert.False(panel.Active || panel.Requested);
        return Task.CompletedTask;
    });

    [Fact]
    public Task MicrophonePickerSwitchesFreeMicBetweenPcAndCableAndForgetsTheGrant() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var panel = host.MicPanel;
        var mic = (SyntheticMicrophone)host.Platform.Microphone;
        mic.VirtualMic = new TestCable();
        panel.Select(panel.Inputs()[2]);
        await StartFreeMicAsync(host, vm);
        using var phone = vm.CreateDesk().CreateSpeech("paired");
        phone.Identify("iOS", "Pocket", false);
        phone.SupportsVirtualMic = true;
        phone.NegotiateAudio(new());
        var peer = new AudioPeer();
        phone.Peer = peer;
        Assert.True(vm.PcAudio);
        panel.Probe = () => CableState.Missing;
        panel.Select(panel.Inputs()[0]);
        Assert.True(vm.FreeMicOn && !panel.Active && !panel.Requested);
        panel.Probe = () => CableState.Ready;
        panel.Select(panel.Inputs()[0]);
        Assert.True(phone.VirtualMicRequested && !peer.AcceptsAudio);
        Assert.Null(phone.SwitchAudio("mic.open"));
        peer.SendMic(0, [1]);
        panel.Advance();
        await Until(() => mic.Opened.Count == 2 && mic.Open == 1);
        Assert.Equal("iPhone mic · Pocket", panel.InputLabel);
        Assert.Equal("PC playback", vm.PlaybackLabel);
        Assert.Equal("Synthetic", host.Settings.SttInputDevice);
        panel.Select(panel.Inputs()[1]);
        await Until(() => mic.Opened.Count == 3 && mic.Open == 1);
        Assert.Equal(["Synthetic", "CABLE Output (VB-Audio Virtual Cable)", ""], mic.Opened);
        Assert.False(peer.AcceptsUplink || panel.Active || panel.Requested);
        Assert.Equal("conflict", phone.SwitchAudio("mic.open"));
        phone.Peer = null;
        phone.NegotiateAudio(new());
        phone.Peer = peer;
        Assert.Null(phone.SwitchAudio("mic.retry"));
        Assert.True(vm.PcAudio && vm.FreeMicOn && !panel.Active && !peer.AcceptsAudio);
        phone.Peer = null;
    }, provider: Fake(new SkilledChat()));

    [Fact]
    public Task MicrophonePickerWaitsForANamedDeviceAndHandlesFailureAfterRelease() => Run(async (host, vm, _) =>
    {
        host.Settings.SttInputDevice = "Unplugged";
        var panel = host.MicPanel;
        await panel.CheckInputAsync();
        Assert.Contains("not connected", panel.InputLabel);
        Assert.False(panel.Inputs().Single(i => i.Selected).Enabled);
        Assert.Equal("Unplugged", host.RecordingInput);
        var cable = new TestCable { FailStart = true };
        ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = cable;
        using var phone = vm.CreateDesk().CreateSpeech("paired");
        var peer = new AudioPeer();
        phone.Identify("iOS", "Pocket", false);
        phone.SupportsVirtualMic = true;
        phone.NegotiateAudio(new());
        phone.Peer = peer;
        panel.Select(panel.Inputs()[0]);
        Assert.Null(phone.SwitchAudio("released"));
        Assert.Equal("unavailable", phone.SwitchAudio("mic.open"));
        Assert.True(peer.AcceptsAudio && !peer.AcceptsUplink && !panel.Active && !vm.PcAudio);
        panel.Select(panel.Inputs()[1]);
        Assert.Null(phone.SwitchAudio("released"));
        Assert.True(vm.PcAudio && vm.CanUseMic && !panel.Requested);
        Assert.Equal("", host.RecordingInput);
        phone.Peer = null;
    });

    [Fact]
    public Task MicrophonePickerKeepsSpeechOnArrivalAndLossOfThePhone() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var mic = (SyntheticMicrophone)host.Platform.Microphone;
        mic.VirtualMic = new TestCable();
        vm.ToggleTalk();
        await Until(() => vm.IsListening);
        using var phone = vm.CreateDesk().CreateSpeech("paired");
        var peer = new AudioPeer();
        phone.Identify("iOS", "Pocket", false);
        phone.SupportsVirtualMic = true;
        phone.NegotiateAudio(new());
        phone.Peer = peer;
        Assert.True(vm.PcAudio && vm.IsListening && !peer.AcceptsAudio);
        vm.ToggleTalk();
        await Until(() => vm.HasRecording && peer.AcceptsAudio);
        vm.PendingAudio = null;
        var panel = host.MicPanel;
        panel.Select(panel.Inputs()[0]);
        Assert.Null(phone.SwitchAudio("released"));
        Assert.Null(phone.SwitchAudio("mic.open"));
        peer.SendMic(0, [1]);
        panel.Advance();
        vm.ToggleTalk();
        await Until(() => vm.IsListening);
        Assert.Equal("CABLE Output (VB-Audio Virtual Cable)", mic.RecordedFrom);
        phone.Peer = null;
        await Until(() => vm.HasRecording && !vm.IsDictating);
        Assert.False(peer.AcceptsUplink || vm.CanUseMic || vm.IsReplyPending);
        panel.Select(panel.Inputs()[1]);
        Assert.True(vm.CanUseMic);
    }, provider: Fake(new SkilledChat()));

    [Fact]
    public Task MicrophonePickerCanGoFromFullPhoneToVirtualAndBackOrCancelWhileOffline() => Run((host, vm, _) =>
    {
        ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
        using var phone = vm.CreateDesk().CreateSpeech("paired");
        var peer = new AudioPeer();
        phone.Identify("iOS", "Pocket", false);
        phone.SupportsVirtualMic = true;
        phone.NegotiateAudio(new());
        phone.Peer = peer;
        var panel = host.MicPanel;
        Assert.True(peer.AcceptsAudio);
        panel.Select(panel.Inputs()[0]);
        Assert.True(vm.SwitchingAudio && !peer.AcceptsAudio && !peer.AcceptsUplink);
        Assert.Null(phone.SwitchAudio("released"));
        Assert.Null(phone.SwitchAudio("mic.open"));
        peer.SendMic(0, [1]);
        panel.Advance();
        Assert.True(vm.CanSwitchAudio && peer.AcceptsUplink && !peer.AcceptsAudio);
        vm.SelectAudio(vm.ShownPhone);
        Assert.True(peer.AcceptsAudio && !peer.AcceptsUplink && !panel.Requested);
        panel.Select(panel.Inputs()[0]);
        Assert.Null(phone.SwitchAudio("released"));
        phone.Peer = null;
        Assert.True(panel.Waiting && !vm.CanUseMic);
        panel.Select(panel.Inputs()[2]);
        phone.NegotiateAudio(new());
        phone.Peer = peer;
        Assert.False(peer.AcceptsAudio || peer.AcceptsUplink || panel.Requested);
        Assert.True(vm.CanUseMic);
        Assert.Equal("Synthetic", host.RecordingInput);
        phone.Peer = null;
        return Task.CompletedTask;
    });
}

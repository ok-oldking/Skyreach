using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Localization;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    private static Button[] SceneButtons(Flyout menu) =>
        Assert.IsType<ScrollViewer>(menu.Content).GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && b.TemplatedParent == null).ToArray();
    private static void PressScene(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static (PhoneSpeech Phone, AudioPeer Peer) ConnectIPhone(OverlayViewModel vm, string device, string name)
    {
        var phone = (PhoneSpeech)vm.CreateDesk().CreateSpeech(device);
        phone.Identify("iOS", name, false);
        phone.SupportsVirtualMic = true;
        phone.NegotiateAudio(new());
        var peer = new AudioPeer();
        phone.Peer = peer;
        return (phone, peer);
    }

    private static void OpenVirtual(VirtualMicPanel panel, PhoneSpeech phone, AudioPeer peer)
    {
        Assert.Null(phone.SwitchAudio("mic.open"));
        peer.SendMic(0, [1]);
        panel.Advance();
        Assert.True(panel.Ready);
    }

    private static MicInput Checked(VirtualMicPanel panel) => panel.Inputs().Concat(panel.PhoneInputs()).Single(i => i.Selected);

    [Fact]
    public Task SceneClickTwiceKeepsADraftAndStopIsOneClick() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
        try
        {
            window.Show();
            await Drawn();
            void Tap(Button b)
            {
                var point = b.TranslatePoint(new Point(12, 12), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }
            Tap(window.Mic);
            await Until(() => vm.IsListening);
            Tap(window.Mic);
            await Until(() => vm.HasRecording);
            Assert.False(vm.IsDictating);
            vm.RemoveRecordingCommand.Execute(null);
            await Drawn();
            Tap(window.MicrophonePicker);
            await Drawn();
            var menu = Assert.IsType<Flyout>(window.MicrophonePicker.Flyout);
            Assert.True(menu.IsOpen);
            PressScene(Assert.Single(SceneButtons(menu), b => AutomationProperties.GetName(b) == Localizer.T("Free mic")));
            await Drawn();
            Assert.True(menu.IsOpen);
            menu.Hide();
            await Drawn();
            Assert.False(window.Mic.IsEffectivelyVisible);
            Assert.True(window.FreeMicButton.IsEffectivelyVisible);
            Tap(window.FreeMicButton);
            await Drawn();
            Assert.False(vm.StopVisible || window.FreeMicButton.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task SceneSharingNeedsConsentAndACableButOrdinaryCaptureDoesNot() => Run((host, vm, _) =>
    {
        ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
        var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
        using var lifetime = phone;
        var requests = 0;
        host.MicPanel.SetupRequested += () => requests++;
        host.MicPanel.Install = _ => throw new InvalidOperationException("Never launch without a click");
        host.MicPanel.Probe = () => Skyreach.Core.Platform.CableState.Missing;
        Assert.Equal("unavailable", phone.SceneAction(new() { ["share"] = true }));
        Assert.Equal(1, requests);
        Assert.True(peer.AcceptsAudio && host.MicPanel.CanInstall);
        Assert.False(host.MicPanel.Requested || host.MicPanel.Active || peer.AcceptsUplink);
        Assert.Null(phone.SceneAction(new() { ["target"] = "hybrid" }));
        Assert.True(phone.LocalPlayback && peer.AcceptsAudio);
        host.MicPanel.Probe = () => Skyreach.Core.Platform.CableState.Ready;
        Assert.Null(phone.SceneAction(new() { ["share"] = true }));
        Assert.Equal(1, requests);
        Assert.Null(phone.SwitchAudio("released"));
        OpenVirtual(host.MicPanel, phone, peer);
        Assert.True(peer.AcceptsUplink && !peer.AcceptsAudio);
        Assert.Null(phone.SceneAction(new() { ["target"] = "phone" }));
        Assert.True(peer.AcceptsAudio && !peer.AcceptsUplink && !phone.LocalPlayback);
        return Task.CompletedTask;
    });

    [Fact]
    public async Task SceneHybridNeedsNoCablePausesLocalSpeechAndRestoresAfterDisconnect()
    {
        var chat = new SkilledChat();
        var voice = new MixedVoice();
        var speakers = new Speakers();
        try
        {
            await Run(async (host, vm, _) =>
            {
                host.Settings.SttBackend = "codex";
                host.MicPanel.Probe = () => throw new InvalidOperationException("No driver probe for ordinary audio");
                var desk = vm.CreateDesk();
                var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
                using var lifetime = phone;
                Assert.Null(phone.SelectReader("windows:0"));
                Assert.Null(phone.SceneAction(new() { ["target"] = "hybrid" }));
                Assert.True(phone.LocalPlayback && peer.AcceptsAudio && !peer.AcceptsUplink);
                Assert.Equal("hybrid", phone.Scenes["active"]!.GetValue<string>());
                Assert.Null(phone.SceneAction(new() { ["read"] = true }));
                Assert.Null(desk.Send(new("a", "m1", "typed"), "Question"));
                chat.Accept();
                chat.Answer("A synthetic reply.");
                chat.ReadText("A synthetic reply.");
                await Until(() => speakers.Heard.Length > 0);
                Assert.Equal(0, peer.Packets);
                vm.BeginTalk();
                peer.Feed(new float[320]);
                await Until(() => phone.State == "listening");
                await HearsNothing(speakers);
                vm.EndTalk("cancel");
                await Until(() => !speakers.Paused);
                Assert.Null(phone.SceneAction(new() { ["read"] = false }));
                Assert.False(phone.ReadAloud || vm.ReadAloud);
                Assert.Null(phone.SceneAction(new() { ["free"] = true }));
                peer.Feed(new float[320]);
                await Until(() => phone.FreeMicOn);
                phone.Peer = null;
                Assert.True(vm.StopVisible);
                vm.ToggleFreeMicCommand.Execute(null);
                Assert.False(vm.StopVisible);
                phone.Peer = peer;
                Assert.True(phone.LocalPlayback && !phone.FreeMicOn && !host.MicPanel.Requested);
                Assert.Null(phone.SceneAction(new() { ["outputs"] = new System.Text.Json.Nodes.JsonObject { ["bt"] = "Pods" } }));
                Assert.Null(vm.ChooseScene(phone, "phone", null, "bt"));
                Assert.Equal("bt", phone.Scenes["requested"]!.GetValue<string>());
                Assert.False(phone.LocalPlayback);
                Assert.True(phone.ReadAloud);
            }, services => services with { Audio = speakers, SystemVoices = [voice] }, Fake(chat));
        }
        finally { speakers.TurnOff(); }
    }

    [Theory]
    [InlineData("report")]
    [InlineData("sound")]
    [InlineData("release")]
    public Task HoldToTalkAtThePcShowsWhenThePhoneMicrophoneIsReallyOpen(string proof) => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
        using var lifetime = phone;
        // Some connections send silence all the time, long before the microphone opens.
        peer.Feed(new float[320]);
        vm.BeginTalk();
        Assert.True(phone.Scenes["capture"]!.GetValue<bool>());
        await Until(() => phone.RecordingLevel > double.NegativeInfinity);
        for (var i = 0; i < 25; i++)
        {
            peer.Feed(new float[320]);
            await Task.Delay(20);
        }
        Assert.Equal("starting", phone.State);
        Assert.True(vm.TalkActive && !vm.IsTakingSpeech);
        Assert.Equal("Starting… ■", vm.TalkLabel);
        // The report about the end of the turn before can come late.
        phone.ReportProcessing(false);
        await Task.Delay(250);
        Assert.Equal("starting", phone.State);
        if (proof == "release")
        {
            // A short press does not lose what was said, although the display had not changed yet.
            peer.Feed(Enumerable.Repeat(0.4f, 3200).ToArray());
            vm.EndTalk("send");
            Assert.Equal("transcribing", phone.State);
            return;
        }
        if (proof == "report") phone.ReportProcessing(true);
        else peer.Feed(Enumerable.Repeat(0.01f, 320).ToArray());
        await Until(() => vm.IsTakingSpeech);
        Assert.Equal("■", vm.TalkLabel);
        vm.EndTalk("cancel");
        await Until(() => phone.State == "idle");
    }, services => services with { PhoneVoice = null }, Fake(new SkilledChat()));

    [Fact]
    public Task ASilentPhoneMicrophoneIsShownAfterItsOpeningTime() => Run(async (_, vm, _) =>
    {
        var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
        using var lifetime = phone;
        // At the phone, the microphone is open before the turn starts.
        peer.Feed(new float[320]);
        Assert.Null(phone.Start("phone"));
        peer.Feed(new float[320]);
        await Until(() => phone.State == "listening");
        Assert.Null(phone.Stop("phone", false));
        // At the PC, a quiet room must not keep the user waiting.
        peer.Feed(new float[320]);
        vm.BeginTalk();
        await Until(() => phone.RecordingLevel > double.NegativeInfinity);
        peer.Feed(new float[320]);
        await Until(() => phone.State == "listening");
        vm.EndTalk("cancel");
    }, services => services with { PhoneVoice = null }, Fake(new SkilledChat()));

    [Theory]
    [InlineData(520)]
    [InlineData(700)]
    [InlineData(920)]
    public Task AudioButtonsStayRightAlignedAcrossRecordingStates(int width) => Run(async (host, vm, _) =>
    {
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        microphone.VirtualMic = new TestCable();
        host.Settings.SttBackend = "codex";
        vm.RecordingClock = new HandClock();
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = width, RequestedThemeVariant = ThemeVariant.Dark };
        var picker = window.MicrophonePicker;
        var composer = window.FindControl<Border>("Composer")!;
        double[] Positions() => new Control[] { picker, window.AutoScreenshotsSwitch, window.SendButton }
            .Select(b => b.TranslatePoint(default, composer)!.Value.X).ToArray();
        async Task CheckRecording(Button button, string look)
        {
            await Drawn();
            Assert.True(button.IsEffectivelyVisible);
            Assert.True(button.TranslatePoint(default, composer)!.Value.X >= 0);
            Assert.True(window.Input.Bounds.Width >= 150);
            var wave = Assert.Single(button.GetVisualDescendants().OfType<LevelWave>(), w => w.IsEffectivelyVisible);
            Assert.True(wave.Bounds.Width > 0);
            Assert.Contains(button.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "0:07");
            Look(window, $"audio-{width}-{look}");
        }
        try
        {
            Localizer.Instance.SetLanguage("zh");
            window.Show();
            await Drawn();
            Assert.Equal(width, window.Bounds.Width);
            Assert.Empty(picker.GetVisualDescendants().OfType<TextBlock>());
            Assert.Equal(AudioIconKind.Microphone, vm.RecordingDevice.Icon);
            var positions = Positions();
            microphone.Level = -20;
            vm.BeginTalk(draft: true);
            await Until(() => vm.IsTakingSpeech);
            ((HandClock)vm.RecordingClock).Advance(7);
            await Until(() => vm.ElapsedTime == "0:07" && vm.RecordingLevels[^1] > 0.5);
            await CheckRecording(window.Mic, "pc");
            Assert.Equal(positions, Positions());
            vm.EndTalk("cancel");
            await Until(() => !vm.IsDictating);

            var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
            using var lifetime = phone;
            await Drawn();
            Assert.Equal(AudioIconKind.PhoneMic, vm.RecordingDevice.Icon);
            Assert.Equal(vm.DeviceTip, AutomationProperties.GetName(picker));
            ToolTip.SetIsOpen(picker, true);
            await Drawn();
            var tip = Assert.IsType<ToolTip>(ToolTip.GetTip(picker));
            Assert.Equal(vm.DeviceTip, tip.Content);
            Assert.Contains("录音：iPhone\n朗读：", vm.DeviceTip);
            Assert.Same(Application.Current!.FindResource("PopupBrush"), tip.Background);
            Assert.Same(Application.Current!.FindResource("TextBrush"), tip.Foreground);
            Assert.Same(Application.Current!.FindResource("MenuFlyoutPresenterBorderBrush"), tip.BorderBrush);
            Look(TopLevel.GetTopLevel(tip)!, "audio-tooltip");
            ToolTip.SetIsOpen(picker, false);
            for (var i = 0; i < 2; i++)
            {
                vm.BeginTalk(draft: true);
                peer.Feed(new float[320]);
                await Until(() => vm.IsTakingSpeech);
                Assert.Equal("0:00", vm.ElapsedTime);
                peer.Feed(Enumerable.Repeat(0.4f, 320).ToArray());
                ((HandClock)vm.RecordingClock).Advance(7);
                await Until(() => vm.ElapsedTime == "0:07" && vm.RecordingLevels[^1] > 0.5);
                await CheckRecording(window.Mic, "phone");
                Assert.Equal(positions, Positions());
                vm.EndTalk("cancel");
                await Until(() => !vm.IsTakingSpeech && phone.State == "idle");
            }
            Assert.True(vm.ToggleSharing(phone, false));
            Assert.Null(phone.SwitchAudio("released"));
            OpenVirtual(host.MicPanel, phone, peer);
            Localizer.Instance.SetLanguage("en");
            await Drawn();
            var sharing = Positions();
            Assert.Contains(picker.GetVisualDescendants().OfType<AudioIcon>(), a => a.IsEffectivelyVisible && a.Kind == AudioIconKind.Cable);
            vm.BeginTalk(draft: true);
            await Until(() => vm.IsTakingSpeech);
            ((HandClock)vm.RecordingClock).Advance(7);
            await Until(() => vm.ElapsedTime == "0:07");
            await CheckRecording(window.Mic, "virtual");
            Assert.Equal(sharing, Positions());
            vm.EndTalk("cancel");
            await Until(() => !vm.IsDictating);
            phone.Peer = null;
            await Drawn();
            Assert.Single(picker.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>(), e => e.IsEffectivelyVisible);
            Look(window, $"audio-{width}-offline");
        }
        finally { window.Close(); Localizer.Instance.SetLanguage("en"); }
    }, services => services with { PhoneVoice = null }, Fake(new SkilledChat()));

    [Fact]
    public Task SharedTooltipWrapsPlainTextOutsideTheOverlay() => Run(async (_, _, _) =>
    {
        var button = new Button { Content = "Settings" };
        var window = new Window { Content = button, Width = 620, Height = 320, RequestedThemeVariant = ThemeVariant.Light };
        var message = "First line\n" + string.Concat(Enumerable.Repeat("A long tooltip should wrap. ", 7));
        ToolTip.SetTip(button, message);
        try
        {
            window.Show();
            await Drawn();
            ToolTip.SetIsOpen(button, true);
            await Drawn();
            var tip = Assert.Single(window.GetVisualDescendants().OfType<ToolTip>());
            Assert.Same(Application.Current!.FindResource("PopupBrush"), tip.Background);
            Assert.Same(Application.Current!.FindResource("TextBrush"), tip.Foreground);
            Assert.Same(Application.Current!.FindResource("MenuFlyoutPresenterBorderBrush"), tip.BorderBrush);
            Assert.InRange(tip.Bounds.Width, 100, 480);
            Assert.True(tip.Bounds.Height > 62);
            Look(window, "audio-long-tooltip");
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task AudioMenuRestoresOnlyManualChoicesAcrossCableLossAndPhoneEdits() => Run((host, vm, _) =>
    {
        ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
        var (phone, peer) = ConnectIPhone(vm, "a", "Pocket");
        using var lifetime = phone;
        var panel = host.MicPanel;
        Assert.True(vm.ToggleSharing(phone, false));
        Assert.Null(phone.SwitchAudio("released"));
        OpenVirtual(panel, phone, peer);
        phone.Peer = null;
        panel.Probe = () => Skyreach.Core.Platform.CableState.Missing;
        phone.Peer = peer;
        Assert.True(peer.AcceptsAudio && !panel.Requested && host.Settings.AudioChoices.ResumeVirtual);
        Assert.True(vm.PickInput(null, "", false));
        Assert.Null(phone.SwitchAudio("released"));
        var saved = System.Text.Json.JsonSerializer.Serialize(host.Settings.AudioChoices);
        host.Settings.AudioChoices = System.Text.Json.JsonSerializer.Deserialize<Skyreach.Core.Configuration.AudioChoices>(saved)!;
        panel.Probe = () => Skyreach.Core.Platform.CableState.Ready;
        Assert.True(vm.PickInput(phone, "", false));
        Assert.True(phone.VirtualMicRequested);
        OpenVirtual(panel, phone, peer);
        Assert.Null(phone.ApplyAudio(Edit("virtual", 1, false)));
        Assert.False(panel.Requested || host.Settings.AudioChoices.ResumeVirtual);
        Assert.True(vm.PickInput(phone, "", false));
        Assert.True(peer.AcceptsAudio && !phone.VirtualMicRequested);
        phone.Peer = null;
        return Task.CompletedTask;
    });

    [Fact]
    public Task AudioMenuShowsPhoneFreeMicSpeechAndResetsOnStop() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var clock = new HandClock();
        vm.RecordingClock = clock;
        var (phone, peer) = ConnectIPhone(vm, "a", "Pocket");
        using var lifetime = phone;
        vm.SetFreeMic(true);
        peer.Feed(new float[320]);
        await Until(() => phone.State == "listening");
        Assert.Equal("Free mic ■", vm.StopLabel);
        Assert.False(vm.IsTakingSpeech);
        peer.Feed(Enumerable.Range(0, 16000).Select(i => 0.25f * MathF.Sin(i * 0.15f)).ToArray());
        await Until(() => vm.IsTakingSpeech);
        clock.Advance(7);
        await Until(() => vm.ElapsedTime == "0:07" && vm.RecordingLevels[^1] > 0.5);
        vm.SetFreeMic(false);
        Assert.False(vm.IsTakingSpeech || vm.StopVisible);
        phone.Peer = null;
        phone.Peer = peer;
        Assert.False(vm.StopVisible);
        phone.Peer = null;
    }, services => services with { PhoneVoice = null }, Fake(new SkilledChat()));

    private sealed class MenuSpeakers : Skyreach.Core.Platform.IAudioOutput
    {
        public string SelectedDevice { get; set; } = "";
        public bool Connected { get; set; } = true;
        public IReadOnlyDictionary<string, string> Devices() =>
            Connected ? new Dictionary<string, string> { ["desk"] = "电脑音箱", ["bt"] = "耳机 (Bluetooth)" } :
                new Dictionary<string, string>();
        public Skyreach.Core.Platform.IAudioStream Open(int sampleRate) => throw new NotSupportedException();
    }

    [Fact]
    public Task AudioMenuSeparatesDevicesAndRemembersSharing() => Run(async (host, vm, _) =>
    {
        ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520, RequestedThemeVariant = ThemeVariant.Dark };
        var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
        using var lifetime = phone;
        var menu = Assert.IsType<Flyout>(window.MicrophonePicker.Flyout);
        var panel = host.MicPanel;
        Button Item(string label, bool last = false) => last ? SceneButtons(menu).Last(b => AutomationProperties.GetName(b) == label)
            : SceneButtons(menu).First(b => AutomationProperties.GetName(b) == label);
        async Task Click(string label, bool last = false)
        {
            var item = Item(label, last);
            Assert.True(item.IsEnabled, label);
            PressScene(item);
            await Drawn();
            Assert.True(menu.IsOpen);
        }
        void Picture(string name)
        {
            var presenter = ((Control)menu.Content!).FindAncestorOfType<FlyoutPresenter>()!;
            Assert.Same(Application.Current!.FindResource("MenuFlyoutPresenterBackground"), presenter.Background);
            if (Environment.GetEnvironmentVariable("SKYREACH_LOOK") is not { Length: > 0 } folder) return;
            using var frame = new Avalonia.Media.Imaging.RenderTargetBitmap(PixelSize.FromSize(presenter.Bounds.Size, 1));
            frame.Render(presenter);
            frame.Save(Path.Combine(folder, $"audio-menu-{name}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
        try
        {
            Localizer.Instance.SetLanguage("zh");
            window.Show();
            await Drawn();
            menu.ShowAt(window.MicrophonePicker);
            await Drawn();
            Assert.Contains("录音", ((Control)menu.Content!).GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
            Assert.Contains("朗读", ((Control)menu.Content!).GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
            Assert.False(panel.Requested);
            await Click("朗读回复");
            Assert.True(vm.Narrating);
            await Click("系统默认", true);
            Assert.True(phone.LocalPlayback && peer.AcceptsAudio);
            Picture("phone");
            await Click("耳机 (Bluetooth)");
            Assert.Equal("bt", host.Platform.Audio.SelectedDevice);
            Assert.Equal(AudioIconKind.Headphones, vm.ReadingDevice.Icon);
            Assert.True(phone.LocalPlayback && peer.AcceptsAudio);
            var speakers = (MenuSpeakers)host.Platform.Audio;
            speakers.Connected = false;
            vm.ReadDevices();
            await Drawn();
            Assert.Equal(new AudioDevice("耳机 (Bluetooth)", AudioIconKind.Headphones, true), vm.ReadingDevice);
            Assert.False(Item("耳机 (Bluetooth)").IsEnabled);
            Assert.Contains("耳机 (Bluetooth)", vm.DeviceTip);
            speakers.Connected = true;
            vm.ReadDevices();
            await Drawn();
            Assert.False(vm.ReadingDevice.Disconnected);
            await Click("iPhone", true);
            Assert.False(phone.LocalPlayback);
            await Click("虚拟麦克风");
            Assert.Null(phone.SwitchAudio("released"));
            OpenVirtual(panel, phone, peer);
            await Drawn();
            Assert.True(panel.Requested && !vm.ReadingOnPhone);
            Assert.False(Item("iPhone", true).IsEnabled);
            await Click("电脑音箱");
            Assert.True(panel.Ready && peer.AcceptsUplink);
            Assert.Equal("desk", host.Platform.Audio.SelectedDevice);
            Picture("sharing");
            await Click("Synthetic");
            Assert.False(panel.Active || panel.Requested);
            Assert.DoesNotContain(SceneButtons(menu), b => AutomationProperties.GetName(b) == "虚拟麦克风");
            Assert.False(Item("iPhone", true).IsEnabled);
            Assert.Contains("需用 iPhone 录音", ToolTip.GetTip(Item("iPhone", true))!.ToString());
            Picture("pc");
            var phoneRow = Item("iPhone");
            var point = phoneRow.TranslatePoint(new Point(20, 12), window)!.Value;
            window.MouseMove(point);
            await Drawn();
            Picture("hover");
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await Drawn();
            Assert.True(menu.IsOpen);
            Assert.True(phone.VirtualMicRequested);
            OpenVirtual(panel, phone, peer);
            phone.Peer = null;
            await Drawn();
            Assert.True(vm.RecordingDevice.Disconnected && panel.Requested);
            Picture("waiting");
            await Click("虚拟麦克风");
            Assert.False(panel.Requested);
            Assert.True(vm.OfflineIPhone);
            Assert.False(Item("虚拟麦克风").IsEnabled);
            phone.Peer = peer;
            await Drawn();
            Assert.True(peer.AcceptsAudio && !phone.VirtualMicRequested);
            await Click("Synthetic");
            Assert.Null(phone.SwitchAudio("released"));
            await Drawn();
            await Click("iPhone");
            Assert.True(phone.LocalPlayback && peer.AcceptsAudio && !panel.Requested);
            await Click("虚拟麦克风");
            Assert.Null(phone.SwitchAudio("released"));
            OpenVirtual(panel, phone, peer);
            await Drawn();
            await Click("系统默认");
            panel.Probe = () => Skyreach.Core.Platform.CableState.Missing;
            panel.Install = _ => throw new InvalidOperationException();
            await Click("iPhone");
            Assert.True(peer.AcceptsAudio && !panel.Requested && !panel.Active);
            Assert.DoesNotContain(SceneButtons(menu), b => AutomationProperties.GetName(b) == "虚拟麦克风");
            Picture("setup");
            var requested = false;
            window.VirtualMicSettingsRequested += () => requested = true;
            PressScene(Item("去设置 ›"));
            Assert.True(requested);
            Assert.False(menu.IsOpen);
            menu.ShowAt(window.MicrophonePicker);
            await Drawn();
            window.MouseDown(new Point(8, 8), MouseButton.Left);
            window.MouseUp(new Point(8, 8), MouseButton.Left);
            await Drawn();
            Assert.False(menu.IsOpen);
        }
        finally { phone.Peer = null; window.Close(); Localizer.Instance.SetLanguage("en"); }
    }, services => services with { Audio = new MenuSpeakers() });

    [Fact]
    public Task AudioMenuLeavesAPendingVirtualMicForEveryOtherRoute() => Run((host, vm, _) =>
    {
        ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
        var panel = host.MicPanel;
        var (phone, peer) = ConnectIPhone(vm, "a", "Pocket");
        using var _1 = phone;
        MicInput Virtual() => panel.Inputs().First(i => i.Phone == phone);
        MicInput Pc() => panel.Inputs().Single(i => i.Device == "");

        // The phone still releases its audio.
        panel.Select(Virtual());
        Assert.True(vm.SwitchingAudio && panel.Pending);
        Assert.Equal(phone, Checked(panel).Phone);
        Assert.False(Checked(panel).Full);
        Assert.All(panel.PhoneInputs(), i => Assert.False(i.Enabled));
        panel.Select(Pc());
        Assert.True(vm.SwitchingAudio && !panel.Active && !panel.Requested);
        Assert.Null(phone.SwitchAudio("released"));
        Assert.True(vm.PcAudio && !phone.VirtualMicRequested && !peer.AcceptsAudio);
        Assert.Equal("", Checked(panel).Device);

        // It was asked to open its microphone, which has not started yet.
        panel.Select(Virtual());
        Assert.True(panel.Pending && phone.VirtualMicRequested);
        panel.Select(panel.PhoneInputs().Single());
        Assert.True(peer.AcceptsAudio && !peer.AcceptsUplink && !panel.Active && !panel.Requested);
        Assert.Equal("phone", host.Settings.AudioChoices.Owner);
        Assert.Equal("conflict", phone.SwitchAudio("mic.open"));

        // It starts, and the PC takes over.
        panel.Select(Virtual());
        Assert.Null(phone.SwitchAudio("released"));
        OpenVirtual(panel, phone, peer);
        panel.Select(Pc());
        Assert.True(vm.PcAudio && !peer.AcceptsUplink && !panel.Active && !panel.Requested);

        // The selected phone is gone. Waiting for it is the selected state, and the PC can still be chosen.
        panel.Select(Virtual());
        phone.Peer = null;
        Assert.Equal(("iPhone waiting", false), (Checked(panel).Label, Checked(panel).Enabled));
        panel.Select(Pc());
        Assert.False(panel.Requested);
        Assert.Equal("", Checked(panel).Device);
        return Task.CompletedTask;
    });

    [Fact]
    public Task AudioMenuSwitchesBetweenPhonesAndKeepsAMissingPcMicrophone() => Run((host, vm, _) =>
    {
        ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
        host.Settings.SttInputDevice = "Unplugged";
        var panel = host.MicPanel;
        var (phone, peer) = ConnectIPhone(vm, "a", "Pocket");
        var (second, other) = ConnectIPhone(vm, "b", "Desk phone");
        using var _1 = phone;
        using var _2 = second;
        panel.Select(panel.PhoneInputs().Single(i => i.Phone == second));
        Assert.True(vm.SwitchingAudio && !other.AcceptsAudio);
        Assert.Null(phone.SwitchAudio("released"));
        Assert.True(other.AcceptsAudio && !peer.AcceptsAudio);
        Assert.Equal(second, Checked(panel).Phone);

        // From one phone's full audio to the other phone's microphone.
        panel.Select(panel.Inputs().Single(i => i.Phone == phone));
        Assert.Null(second.SwitchAudio("released"));
        OpenVirtual(panel, phone, peer);
        Assert.Equal((phone, false), (Checked(panel).Phone, Checked(panel).Full));
        panel.Select(panel.PhoneInputs().Single(i => i.Phone == second));
        Assert.True(other.AcceptsAudio && !peer.AcceptsUplink && !panel.Requested);

        // Going back to the PC does not force another microphone on the user.
        panel.Select(panel.Inputs().Single(i => i.Device == "Unplugged"));
        Assert.Null(second.SwitchAudio("released"));
        Assert.True(vm.PcAudio);
        Assert.Equal("Unplugged", host.Settings.SttInputDevice);
        Assert.Equal("Unplugged", Checked(panel).Device);

        // A phone that cannot release its audio is shown, but is no route.
        second.Peer = null;
        second.SupportsRelease = false;
        second.Peer = other;
        Assert.False(panel.PhoneInputs().Single(i => i.Phone == second).Enabled);
        phone.Peer = second.Peer = null;
        return Task.CompletedTask;
    });

    [Fact]
    public Task AudioMenuKeepsAPcRecordingUntilTheUserAgreesToCancelIt() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var panel = host.MicPanel;
        var (phone, peer) = ConnectIPhone(vm, "a", "Pocket");
        using var _1 = phone;
        panel.Select(panel.Inputs().Single(i => i.Device == ""));
        Assert.Null(phone.SwitchAudio("released"));
        var stale = panel.PhoneInputs().Single();
        Assert.False(stale.Confirm);
        vm.ToggleDictationCommand.Execute(null);
        await Until(() => vm.IsListening);
        Assert.All(panel.Inputs(), i => Assert.False(i.Enabled));
        panel.Select(stale);
        Assert.True(vm.IsListening && vm.PcAudio);
        var choice = panel.PhoneInputs().Single();
        Assert.True(choice.Enabled && choice.Confirm);
        panel.Select(choice);
        Assert.True(peer.AcceptsAudio && !vm.PcAudio);
        await Until(() => !vm.IsDictating);
        phone.Peer = null;
    }, provider: Fake(new SkilledChat()));
}

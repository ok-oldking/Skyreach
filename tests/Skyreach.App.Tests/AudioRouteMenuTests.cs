using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Localization;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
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

    [Theory]
    [InlineData(520)]
    [InlineData(700)]
    [InlineData(920)]
    public Task AudioPickerFitsItsTextAndCutsOffOnlyLongNames(int width) => Run(async (host, vm, _) =>
    {
        AddTheme();
        ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = width, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            Localizer.Instance.SetLanguage("zh");
            window.Show();
            await Drawn();
            var picker = window.MicrophonePicker;
            var text = picker.GetVisualDescendants().OfType<TextBlock>().Single();
            var composer = window.FindControl<Border>("Composer")!;
            async Task<double> Fits(string label, bool cut, string look)
            {
                await Drawn();
                Look(window, $"picker-{width}-{look}");
                Assert.Equal(label, text.Text);
                Assert.Equal(cut, text.TextLayout.TextLines[0].HasCollapsed);
                Assert.InRange(picker.Bounds.Width, 30, 200);
                // The text, the 14 pixels of arrow and gap, the padding and the border. Nothing else.
                if (!cut) Assert.InRange(picker.Bounds.Width - text.TextLayout.Width, 14, 32);
                var buttons = composer.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.TemplatedParent == null).ToArray();
                Assert.All(buttons, b => Assert.InRange(b.TranslatePoint(default, composer)!.Value.X, 0, composer.Bounds.Width - b.Bounds.Width));
                Assert.True(window.FindControl<TextBox>("Input")!.Bounds.Width >= 150);
                return picker.Bounds.Width;
            }

            var idle = await Fits("系统默认", false, "default");
            var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
            using (phone)
            {
                var full = await Fits("手机录放 · iPhone", false, "phone");
                var panel = host.MicPanel;
                panel.Select(panel.Inputs()[0]);
                await Fits("切换中…", false, "switching");
                Assert.Null(phone.SwitchAudio("released"));
                OpenVirtual(panel, phone, peer);
                var virtualMic = await Fits("iPhone 麦克风", false, "virtual");
                Assert.True(idle < virtualMic && idle < full);
                phone.Peer = null;
                panel.Select(panel.Inputs()[1]);
            }
            const string name = "A phone with a very long name that no toolbar could show in full";
            var (other, _) = ConnectIPhone(vm, "b", name);
            using (other)
            {
                vm.SelectAudio(other);
                await Fits("手机录放 · " + name, true, "long");
                ToolTip.SetIsOpen(picker, true);
                await Drawn();
                Assert.Contains(name, Assert.IsType<string>(Assert.IsType<ToolTip>(ToolTip.GetTip(picker)).Content));
                ToolTip.SetIsOpen(picker, false);
                Assert.Contains(name, AutomationProperties.GetName(picker));
                other.Peer = null;
            }
        }
        finally
        {
            window.Close();
            Localizer.Instance.SetLanguage("en");
        }
    });

    [Fact]
    public Task AudioMenuGroupsBothPhoneModesWithoutAStopAction() => Run(async (host, vm, _) =>
    {
        AddTheme();
        ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
        var (phone, peer) = ConnectIPhone(vm, "a", "Pocket");
        var (second, _) = ConnectIPhone(vm, "b", "Desk phone");
        using var _1 = phone;
        using var _2 = second;
        async Task<MenuItem[]> Open()
        {
            var menu = Assert.IsType<MenuFlyout>(window.MicrophonePicker.Flyout);
            menu.ShowAt(window.MicrophonePicker);
            await Drawn();
            var items = menu.ItemsSource!.OfType<MenuItem>().ToArray();
            Look(TopLevel.GetTopLevel(items[0])!, vm.PcAudio ? "menu-virtual" : "menu-phone");
            menu.Hide();
            return items;
        }
        static void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        try
        {
            Localizer.Instance.SetLanguage("zh");
            window.Show();
            await Drawn();
            var items = await Open();
            Assert.Equal(["电脑播放", "iPhone 麦克风 · Pocket", "iPhone 麦克风 · Desk phone", "系统默认", "Synthetic",
                "手机录音和播放", "Pocket", "Desk phone", "虚拟麦克风设置"], items.Select(i => i.Header));
            Assert.Equal("Pocket", items.Single(i => i.IsChecked).Header);
            Assert.Equal("手机录音和播放 · Pocket", AutomationProperties.GetName(items[6]));

            Click(items[1]);
            Assert.Null(phone.SwitchAudio("released"));
            OpenVirtual(host.MicPanel, phone, peer);
            items = await Open();
            Assert.Equal("iPhone 麦克风 · Pocket", items.Single(i => i.IsChecked).Header);
            Assert.DoesNotContain(items, i => i.Header is string text && text.Contains("停止"));

            Click(items[6]);
            Assert.True(peer.AcceptsAudio && !peer.AcceptsUplink && !vm.PcAudio && !host.MicPanel.Requested);
            Assert.Equal("Pocket", (await Open()).Single(i => i.IsChecked).Header);
        }
        finally
        {
            phone.Peer = second.Peer = null;
            window.Close();
            Localizer.Instance.SetLanguage("en");
        }
    });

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

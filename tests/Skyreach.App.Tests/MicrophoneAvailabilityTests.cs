using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Configuration;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

/// <summary>The microphone button and the device menu while the phone, the cable or the input is missing or slow. All devices are simulated.</summary>
public partial class CompanionOverlayTests
{
    private static async Task OpenVirtualAsync(VirtualMicPanel panel, Services.PhoneSpeech phone, AudioPeer peer)
    {
        await Until(() => phone.VirtualMicRequested);
        OpenVirtual(panel, phone, peer);
    }

    [Theory]
    [InlineData("zh", "iPhone 未连接", "自由麦克风", "按住 Right Alt 说话")]
    [InlineData("en", "iPhone not connected", "Free mic", "Hold Right Alt to talk")]
    public Task TheMicButtonSaysThatTheIPhoneIsNotConnected(string language, string offline, string free, string hold) => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        microphone.VirtualMic = new TestCable();
        // As saved by an earlier run, before any phone is there.
        host.Settings.AudioChoices = new AudioChoices { Device = "a", IPhone = true, Virtual = true, Free = true, FreeOnVirtual = true, Owner = "phone" };
        Localizer.Instance.SetLanguage(language);
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520 };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.StartSavedFreeMic();
            await Drawn();
            // The text gets shorter on the left. The right end stays.
            void Click() => Press(window, window.Mic, new Point(window.Mic.Bounds.Width - 12, 15));
            void Shows(string label)
            {
                Assert.Equal((label, label), (vm.MicLabel, window.MicModeText.Text));
                Assert.StartsWith(label + ".", AutomationProperties.GetName(window.Mic));
                Assert.False(vm.RecordingNow || vm.HasRecording);
                Assert.Null(microphone.RecordedFrom);
            }
            Shows(offline);
            Look(window, $"mic-offline-{language}");

            // The click still switches the mode, and says what it did.
            Click();
            await Drawn();
            Shows(offline);
            Assert.False(vm.FreeMicSelected || host.Settings.AudioChoices.Free == true);
            Assert.True(window.HoldIcon.IsEffectivelyVisible);
            Click();
            await Drawn();
            Shows(offline);
            Assert.True(vm.FreeMicSelected && host.Settings.AudioChoices.Free == true && !vm.FreeMicOn);
            Assert.Contains("iPhone", vm.Status);
            Assert.False(vm.StatusIsError);

            var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
            using var lifetime = phone;
            await Drawn();
            Shows(free);
            await OpenVirtualAsync(host.MicPanel, phone, peer);
            await Until(() => vm.SpeakFreely && microphone.Open == 1);

            // Lost in the middle: at once, without waiting for a timer.
            phone.Peer = null;
            Assert.Equal(offline, vm.MicLabel);
            await Drawn();
            Shows(offline);
            await Until(() => microphone.Open == 0);

            phone.Peer = peer;
            Assert.Equal(free, vm.MicLabel);
            await OpenVirtualAsync(host.MicPanel, phone, peer);
            await Until(() => vm.SpeakFreely && microphone.Open == 1);
            vm.SetFreeMic(false);
            await Drawn();
            Shows(hold);
            phone.Peer = null;
            await Drawn();
            Shows(offline);
            // Another input brings back the mode.
            Assert.True(vm.PickInput(null, "Synthetic", false));
            await Drawn();
            Shows(hold);
            Click();
            await Until(() => vm.SpeakFreely);
            await Drawn();
            Shows(free);
        }
        finally { window.Close(); Localizer.Instance.SetLanguage("en"); }
    }, provider: Fake(new SkilledChat()));

    /// <summary>During a call the virtual microphone stops and starts again and again, and Windows is slow to open its devices.</summary>
    [Fact]
    public Task TheModeAndTheMenuWorkWhileTheVirtualMicrophoneRestarts() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        var cable = new TestCable();
        microphone.VirtualMic = cable;
        var panel = host.MicPanel;
        await panel.ProbeCableAsync();
        var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
        using var lifetime = phone;
        Assert.True(vm.ToggleSharing(phone, false));
        Assert.Null(phone.SwitchAudio("released"));
        OpenVirtual(panel, phone, peer);
        vm.SetFreeMic(true);
        await Until(() => vm.SpeakFreely);

        using var gate = new ManualResetEventSlim();
        var heldBackTheView = false;
        var asked = 0;
        panel.Probe = () =>
        {
            Interlocked.Increment(ref asked);
            if (Dispatcher.UIThread.CheckAccess()) heldBackTheView = true;
            else gate.Wait(TimeSpan.FromSeconds(20));
            return CableState.Ready;
        };
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var menu = Assert.IsType<Flyout>(window.MicrophonePicker.Flyout);
            for (var round = 0; round < 4; round++)
            {
                // It ends by itself, and the phone asks to go on at once.
                cable.Stop();
                panel.Advance();
                Assert.False(panel.Active);
                Assert.Null(phone.SwitchAudio("mic.retry"));
                Assert.True(panel.Pending && phone.VirtualMicRequested);
                // Both directions, in the middle of it.
                foreach (var free in new[] { false, true, false, true })
                {
                    Press(window, window.Mic, new Point(window.Mic.Bounds.Width - 12, 15));
                    Assert.Equal((free, free), (vm.FreeMicSelected, host.Settings.AudioChoices.Free));
                    Assert.False(vm.RecordingNow || vm.HasRecording);
                    await Drawn();
                    Assert.Equal(free ? "Free mic" : "Hold Right Alt to talk", window.MicModeText.Text);
                }
                Press(window, window.MicrophonePicker, new Point(10, 15));
                Assert.True(menu.IsOpen, $"round {round}");
                await Drawn();
                Assert.True(menu.IsOpen, $"round {round}");
                menu.Hide();
                OpenVirtual(panel, phone, peer);
                await Until(() => vm.SpeakFreely);
            }
            Assert.False(heldBackTheView);
            Assert.True(asked > 0);

            // Away from it, also while it is not ready.
            cable.Stop();
            panel.Advance();
            Press(window, window.MicrophonePicker, new Point(10, 15));
            await Until(() => SceneButtons(menu).Any(b => AutomationProperties.GetName(b) == "Synthetic"));
            PressScene(SceneButtons(menu).Single(b => AutomationProperties.GetName(b) == "Synthetic"));
            Assert.False(panel.Requested || panel.Active);
            await Until(() => vm.SpeakFreely && microphone.Opened.Last() == "Synthetic");
            Assert.Null(microphone.RecordedFrom);
        }
        finally { gate.Set(); window.Close(); phone.Peer = null; }
    }, provider: Fake(new SkilledChat()));

    [Fact]
    public Task ACableThatWentAwayLeavesThePhoneAsAnOrdinaryMicrophone() => Run(async (host, vm, _) =>
    {
        ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
        var panel = host.MicPanel;
        await panel.ProbeCableAsync();
        var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
        using var lifetime = phone;
        panel.Probe = () => throw new IOException("Synthetic");
        Assert.True(vm.ToggleSharing(phone, false));
        await Until(() => !panel.Active);
        // Whatever the phone had already released comes back to it.
        if (vm.SwitchingAudio) Assert.Null(phone.SwitchAudio("released"));
        Assert.True(peer.AcceptsAudio && !panel.Requested && host.Settings.AudioChoices.ResumeVirtual);
        Assert.NotEmpty(phone.VirtualError!);
        phone.Peer = null;
    });

    /// <summary>In a call free mic hears something nearly all the time. That must not lock the devices.</summary>
    [Fact]
    public Task TheInputCanBeChangedWhileFreeMicHearsACall() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        host.Settings.SttInputDevice = "";
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
        try
        {
            window.Show();
            // Only now: a window that is not shown yet closes the microphone, and it opens again on another thread.
            var microphone = await StartFreeMicAsync(host, vm);
            vm.IsExpanded = true;
            await vm.ReadDevicesAsync();
            await Drawn();
            var menu = Assert.IsType<Flyout>(window.MicrophonePicker.Flyout);
            Press(window, window.MicrophonePicker, new Point(10, 15));
            await Drawn();
            Button Row() => SceneButtons(menu).Single(b => AutomationProperties.GetName(b) == "Synthetic");
            var row = Row();
            microphone.Speak(1);
            await Until(() => vm.FreeMicHearing);
            await Drawn();
            Assert.Same(row, Row()); // A click that has begun on it still counts.
            Assert.True(row.IsEnabled);
            PressScene(row);
            await Drawn();
            Assert.Equal("", host.Settings.SttInputDevice);
            Assert.True(vm.FreeMicHearing);
            PressScene(SceneButtons(menu).Single(b => AutomationProperties.GetName(b) == "Cancel recording and switch"));
            Assert.Equal("Synthetic", host.Settings.SttInputDevice);
            Assert.False(vm.FreeMicHearing || vm.HasPendingCapture);
            await Until(() => vm.SpeakFreely && microphone.Opened.Last() == "Synthetic" && microphone.Open == 1);
            Assert.False(vm.IsReplyPending || vm.HasRecording);
        }
        finally { window.Close(); }
    }, provider: Fake(new SkilledChat()));

    [Fact]
    public Task ARefusedModeClickSaysWhyAndTheNextOneWorks() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var (phone, _) = ConnectIPhone(vm, "a", "iPhone");
        using var lifetime = phone;
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            void Click() => Press(window, window.Mic, new Point(window.Mic.Bounds.Width - 12, 15));
            // The phone prepares a recording of its own.
            Assert.Null(phone.Prepare("turn"));
            Click();
            Assert.False(vm.FreeMicSelected);
            Assert.True(vm.StatusIsError && vm.Status.StartsWith("Finish or cancel"), vm.Status);
            phone.EnableAudio(false);
            phone.EnableAudio(true);
            await Drawn();
            Click();
            Assert.True(vm.FreeMicSelected && phone.FreeMicOn);
            await Drawn();
            Click();
            Assert.False(vm.FreeMicSelected || phone.FreeMicOn);

            // A phone that never confirms the switch.
            vm.ReleaseLimit = TimeSpan.FromMilliseconds(300);
            Assert.True(vm.PickInput(null, "", false));
            Assert.True(vm.SwitchingAudio);
            await Drawn();
            Click();
            Assert.True(vm.StatusIsError && vm.Status.StartsWith("The audio device is still switching"), vm.Status);
            Assert.False(vm.FreeMicSelected);
            await Until(() => !vm.SwitchingAudio);
            Assert.True(vm.PcAudio);
            Assert.Equal("conflict", phone.SwitchAudio("released"));
            await Drawn();
            Click();
            await Until(() => vm.SpeakFreely);
            Assert.False(vm.RecordingNow || vm.HasRecording);
            phone.Peer = null;
        }
        finally { window.Close(); }
    }, services => services with { PhoneVoice = null }, Fake(new SkilledChat()));

    /// <summary>An exclusive call, for example: the device is there, but does not open.</summary>
    [Fact]
    public Task AClickOnABusyInputReportsItAndCanBeRepeated() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        host.Store.Update(s => s.FreeMic = false);
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            void Click() => Press(window, window.Mic, new Point(window.Mic.Bounds.Width - 12, 15));
            for (var round = 0; round < 2; round++)
            {
                Click();
                await Until(() => vm.SpeakFreely && microphone.Open == 1);
                microphone.Broken!();
                await Until(() => !vm.FreeMicOn);
                Assert.True(vm.StatusIsError);
                await Drawn();
                Assert.Equal("Hold Right Alt to talk", window.MicModeText.Text);
            }
            Click();
            await Until(() => vm.SpeakFreely && microphone.Open == 1);
            Assert.False(vm.RecordingNow || vm.HasRecording);
        }
        finally { window.Close(); }
    }, provider: Fake(new SkilledChat()));

    /// <summary>The tooltips open over the buttons at the lower edge of the screen. The first click counts all the same.</summary>
    [Fact]
    public Task ATooltipOverTheButtonsDoesNotTakeTheClick() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        host.Store.Update(s => s.FreeMic = false);
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520 };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var menu = Assert.IsType<Flyout>(window.MicrophonePicker.Flyout);
            async Task Covered(Control owner, Control below)
            {
                // Right above the button that is clicked next, wherever the mouse was.
                ToolTip.SetPlacement(owner, PlacementMode.Pointer);
                ToolTip.SetVerticalOffset(owner, -12);
                window.MouseMove(below.TranslatePoint(new Point(below.Bounds.Width - 12, 15), window)!.Value);
                await Drawn();
                ToolTip.SetIsOpen(owner, true);
                await Drawn();
                var at = below.TranslatePoint(new Point(below.Bounds.Width - 12, 15), window)!.Value;
                var covers = window.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.OverlayPopupHost>()
                    .Where(h => h.GetVisualDescendants().OfType<ToolTip>().Any()).ToList();
                Assert.Contains(covers, h => new Rect(h.Bounds.Size).Contains(window.TranslatePoint(at, h)!.Value));
            }
            foreach (var free in new[] { true, false, true, false })
            {
                await Covered(window.Mic, window.Mic);
                Press(window, window.Mic, new Point(window.Mic.Bounds.Width - 12, 15));
                Assert.Equal((free, free), (vm.FreeMicSelected, host.Settings.FreeMic));
                await Drawn();
            }
            foreach (var owner in new Control[] { window.Mic, window.MicrophonePicker })
            {
                await Covered(owner, window.MicrophonePicker);
                Press(window, window.MicrophonePicker, new Point(window.MicrophonePicker.Bounds.Width - 12, 15));
                await Drawn();
                Assert.True(menu.IsOpen, $"under the tooltip of {owner.Name}");
                menu.Hide();
                await Drawn();
            }
            Assert.False(vm.RecordingNow || vm.HasRecording);
        }
        finally { window.Close(); }
    }, provider: Fake(new SkilledChat()));

    [Fact]
    public Task AClickCountsWhenTheWaveformEndsUnderIt() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
        try
        {
            window.Show();
            // Only now: a window that is not shown yet closes the microphone, and it opens again on another thread.
            var microphone = await StartFreeMicAsync(host, vm);
            vm.IsExpanded = true;
            microphone.Speak(1);
            await Until(() => vm.IsTakingSpeech);
            await Drawn();
            var wide = window.Mic.Bounds.Width;
            var left = window.Mic.TranslatePoint(new Point(4, 15), window)!.Value;
            window.MouseMove(left);
            window.MouseDown(left, MouseButton.Left);
            vm.FreeMicHearing = false;
            await Drawn();
            Assert.DoesNotContain(window.Mic.GetVisualDescendants().OfType<LevelWave>(), w => w.IsEffectivelyVisible);
            window.MouseUp(left, MouseButton.Left);
            await Drawn();
            Assert.False(vm.FreeMicSelected);
            await Until(() => window.Mic.MinWidth < wide);
        }
        finally { window.Close(); }
    }, provider: Fake(new SkilledChat()));
}

/// <summary>Without the real cable: only the order of its workers.</summary>
public sealed class VirtualMicrophoneStopTests
{
    [Fact]
    public async Task ADeviceThatIsSlowToCloseDoesNotHoldBackTheCallerOrMeetItsSuccessor()
    {
        using var closing = new ManualResetEventSlim();
        var (running, most) = (0, 0);
        var mic = new VirtualMicrophone
        {
            Simulated = (token, ready) =>
            {
                most = Math.Max(most, Interlocked.Increment(ref running));
                ready();
                token.WaitHandle.WaitOne();
                ready(); // Too late, it was stopped.
                closing.Wait(TimeSpan.FromSeconds(20));
                Interlocked.Decrement(ref running);
                throw new IOException("Synthetic");
            }
        };
        mic.StartPhone();
        Assert.True(await mic.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        mic.Stop(); // Returns although the device still closes.
        Assert.Equal(1, Volatile.Read(ref running));
        Assert.False(mic.Active || mic.Ready);
        mic.StartPhone();
        var second = mic.Started;
        Assert.True(mic.Active && !mic.Ready && !second.IsCompleted);
        closing.Set();
        Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(mic.Ready);
        Assert.Null(mic.Error);
        Assert.Equal(1, most);
        mic.Stop();
        Assert.False(mic.Active || mic.Ready);
    }
}

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.Views;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;

namespace Skyreach.App.Tests;

/// <summary>What stays where it is while the user types, and the device menu, which opens at once and in full.</summary>
public partial class CompanionOverlayTests
{
    [Theory]
    [InlineData(false, 700)]
    [InlineData(true, 700)]
    [InlineData(false, 520)]
    [InlineData(true, 520)]
    public Task TypingAndRecordingLeaveTheChatAndTheBoxInPlace(bool pinned, int width) => Run(async (host, vm, _) =>
    {
        host.Store.Update(s => (s.FreeMic, s.SttBackend) = (false, "codex"));
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = width };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.KeepExpanded = pinned;
            vm.Status = "";
            await Drawn();
            Rect In(Control c) => new(c.TranslatePoint(default, window)!.Value, c.Bounds.Size);
            // The mic button is wider while it shows the recording, so only the heights and the left edges count.
            (double Window, double Chat, double ChatHeight, double Box, double BoxHeight, double Text, double Left) Places()
            {
                var (chat, box, input) = (In(window.Conversation), In(window.Composer), In(window.Input));
                return (window.Bounds.Height, chat.Y, chat.Height, box.Y, box.Height, input.Y, input.X);
            }
            async Task Stays(string when, object before)
            {
                await Drawn();
                Assert.True(before.Equals(Places()), $"{when}: {before} became {Places()}");
            }

            var idle = Places();
            window.Input.Focus();
            window.KeyTextInput("a");
            Assert.Equal("a", vm.ComposerText);
            await Stays("first character", idle);

            vm.BeginTalk();
            await Until(() => vm.IsListening);
            await Stays("recording beside a draft", idle);
            Assert.True(window.DictationRow.IsEffectivelyVisible);
            var (hint, panel) = (In(window.DictationRow), In(window.Panel));
            Assert.True(panel.Contains(hint) && hint.Height >= 14, $"{hint} in {panel}");
            Assert.False(hint.Intersects(In(window.Input)));
            Look(window, $"draft-recording-{(pinned ? "pinned" : "free")}-{width}");
            vm.EndTalk("cancel");
            await Until(() => !vm.IsDictating);
            await Stays("after the recording", idle);
            Assert.Contains(window.DictationRow.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "Dictation cancelled");
            Assert.False(vm.ShowStatus || vm.DictatesBesideDraft);
            // Another message has its own row again.
            vm.Status = "Connected";
            Assert.True(vm.ShowStatus && !vm.ShowRecordingRow);
            vm.Status = "";

            window.Input.Focus();
            window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
            Assert.Equal("", vm.ComposerText);
            await Stays("last character deleted", idle);

            vm.ComposerText = "One\ntwo\nthree\nfour";
            await Drawn();
            Assert.True(Places().BoxHeight > idle.BoxHeight);
        }
        finally { vm.ComposerText = ""; window.Close(); }
    }, provider: Fake(new SkilledChat()));

    /// <summary>Lists its devices only when it may, and remembers whether the view had to wait for it.</summary>
    private sealed class SlowSpeakers(int count) : IAudioOutput
    {
        public readonly ManualResetEventSlim Gate = new(true);
        public volatile bool HeldBackTheView;
        public volatile int Asked;
        public string SelectedDevice { get; set; } = "";
        public bool Paused { get; set; }
        public IReadOnlyDictionary<string, string> Devices()
        {
            if (Dispatcher.UIThread.CheckAccess()) HeldBackTheView = true;
            else Gate.Wait(TimeSpan.FromSeconds(20));
            Asked++;
            return Enumerable.Range(1, count).ToDictionary(i => $"id{i}", i => $"Speaker {i}");
        }
        public IAudioStream Open(int sampleRate) => throw new NotSupportedException();
    }

    [Fact]
    public Task TheDeviceMenuOpensWithTheFirstClickWhileWindowsStillListsTheDevices()
    {
        var speakers = new SlowSpeakers(3);
        return Run(async (host, vm, _) =>
        {
            speakers.Gate.Reset();
            ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
            var (phone, _) = ConnectIPhone(vm, "a", "iPhone");
            using var lifetime = phone;
            using var cable = new ManualResetEventSlim();
            var probedByTheView = false;
            host.MicPanel.Probe = () =>
            {
                if (Dispatcher.UIThread.CheckAccess()) probedByTheView = true;
                else cable.Wait(TimeSpan.FromSeconds(20));
                return CableState.Ready;
            };
            var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
            try
            {
                window.Show();
                vm.IsExpanded = true;
                await Drawn();
                var menu = Assert.IsType<Flyout>(window.MicrophonePicker.Flyout);
                Button? Row(string name) => SceneButtons(menu).FirstOrDefault(b => AutomationProperties.GetName(b) == name);
                for (var round = 0; round < 3; round++)
                {
                    Press(window, window.MicrophonePicker, new Point(10, 15));
                    Assert.True(menu.IsOpen, $"round {round}");
                    await Drawn();
                    Assert.True(menu.IsOpen && Row("iPhone") != null, $"round {round}");
                    // Closed by a click elsewhere, by a key, and by the program.
                    if (round == 0)
                    {
                        window.MouseDown(new Point(8, 8), MouseButton.Left);
                        window.MouseUp(new Point(8, 8), MouseButton.Left);
                    }
                    else if (round == 1) window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                    else menu.Hide();
                    await Drawn();
                    Assert.False(menu.IsOpen);
                }
                Press(window, window.MicrophonePicker, new Point(10, 15));
                await Drawn();
                Assert.Null(Row("Speaker 3"));
                // Only the switch waits until the cable is found.
                var share = Assert.Single(((Control)menu.Content!).GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>(),
                    b => AutomationProperties.GetName(b) == "Virtual microphone");
                Assert.False(share.IsEnabled);
                cable.Set();
                speakers.Gate.Set();
                await Until(() => Row("Speaker 3") != null);
                await Until(() => ((Control)menu.Content!).GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>()
                    .Any(b => AutomationProperties.GetName(b) == "Virtual microphone" && b.IsEnabled));
                Assert.True(menu.IsOpen);
                Assert.False(speakers.HeldBackTheView || probedByTheView);
            }
            finally { cable.Set(); speakers.Gate.Set(); window.Close(); }
        }, services => services with { Audio = speakers }, Fake(new SkilledChat()));
    }

    [Fact]
    public Task TheDeviceMenuIsAsHighAsItsDevicesAndScrollsOnlyOnASmallScreen()
    {
        var speakers = new SlowSpeakers(18);
        return Run(async (host, vm, _) =>
        {
            var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
            try
            {
                window.Show();
                vm.IsExpanded = true;
                await vm.ReadDevicesAsync();
                await Drawn();
                var menu = Assert.IsType<Flyout>(window.MicrophonePicker.Flyout);
                Press(window, window.MicrophonePicker, new Point(10, 15));
                await Drawn();
                var scroller = Assert.IsType<ScrollViewer>(menu.Content);
                var last = SceneButtons(menu).Single(b => AutomationProperties.GetName(b) == "Speaker 18");
                Assert.True(scroller.Extent.Height > 600);
                Assert.True(scroller.Extent.Height <= scroller.Viewport.Height, $"{scroller.Extent} in {scroller.Viewport}");
                var screen = window.Screens.Primary!;
                Assert.Equal(SceneMenu.MaxHeight(screen.WorkingArea, screen.Scaling), scroller.MaxHeight);

                // A laptop at 150 %: every device is still in reach.
                scroller.MaxHeight = SceneMenu.MaxHeight(new PixelRect(0, 0, 1366, 728), 1.5);
                await Drawn();
                Assert.InRange(scroller.Bounds.Height, 400, 728 / 1.5 - 22);
                Assert.True(scroller.Extent.Height > scroller.Viewport.Height);
                last.BringIntoView();
                await Drawn();
                Assert.InRange(last.TranslatePoint(default, scroller)!.Value.Y, 0, scroller.Viewport.Height - last.Bounds.Height + 1);
            }
            finally { window.Close(); }
        }, services => services with { Audio = speakers }, Fake(new SkilledChat()));
    }

    [Fact]
    public Task AnIPhoneIsOnlyIPhoneInBothLanguages() => Run(async (host, vm, _) =>
    {
        ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
        var (phone, _) = ConnectIPhone(vm, "a", "手机");
        using var lifetime = phone;
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var menu = Assert.IsType<Flyout>(window.MicrophonePicker.Flyout);
            menu.ShowAt(window.MicrophonePicker);
            string[] Phones() => [.. SceneButtons(menu).Select(b => AutomationProperties.GetName(b)!).Where(n => n.StartsWith("iPhone"))];
            string[] Shown() => [.. SceneButtons(menu).SelectMany(b => b.GetVisualDescendants().OfType<TextBlock>()).Select(t => t.Text!).Where(t => t.StartsWith("iPhone"))];
            async Task Are(params string[] names)
            {
                // A device refresh replaces the rows. Their automation names can
                // already be present while the text templates are still empty.
                await Until(() => Phones().Length == names.Length && Shown().Length == names.Length);
                Assert.Equal(names, Phones());
                Assert.Equal(names, Shown());
            }
            await Are("iPhone", "iPhone");
            Assert.Equal("iPhone", vm.RecordingDevice.Name);
            // Its own speaker has the name of the phone, and another output keeps its own.
            Assert.Null(phone.SceneAction(new() { ["outputs"] = new System.Text.Json.Nodes.JsonObject { ["own"] = "手机", ["bt"] = "Pods" } }));
            vm.RefreshDevices();
            await Are("iPhone", "iPhone", "iPhone · Pods");
            Assert.Null(phone.SceneAction(new() { ["outputs"] = new System.Text.Json.Nodes.JsonObject() }));
            Localizer.Instance.SetLanguage("zh");
            vm.RefreshDevices();
            await Are("iPhone", "iPhone");
            Assert.Null(phone.SceneAction(new() { ["outputs"] = new System.Text.Json.Nodes.JsonObject { ["own"] = "手机", ["bt"] = "Pods" } }));
            vm.RefreshDevices();
            await Are("iPhone", "iPhone", "iPhone · Pods");
            phone.ReadAloud = true;
            Assert.Equal(("iPhone", "iPhone"), (vm.RecordingDevice.Description, vm.ReadingDevice.Description));
            // What the iPhone app really sends.
            Assert.Null(phone.SceneAction(new() { ["outputs"] = new System.Text.Json.Nodes.JsonObject { ["speaker"] = "扬声器", ["earpiece"] = "内置听筒" }, ["current"] = "speaker" }));
            vm.RefreshDevices();
            await Are("iPhone", "iPhone", "iPhone · 听筒");
            Assert.Equal("iPhone", vm.ReadingDevice.Description);
            Assert.DoesNotContain(host.MicPanel.Inputs().Concat(host.MicPanel.PhoneInputs()), i => i.Label.Contains("手机"));
            Assert.Null(vm.ChooseScene(phone, "phone", null, null));
            phone.Peer = null;
            vm.RefreshDevices();
            await Drawn();
            // What is wrong with the phone is still said.
            Assert.Equal("iPhone（未连接）", vm.RecordingDevice.Description);
            phone.Peer = new AudioPeer();
            Assert.Null(phone.SceneAction(new() { ["outputs"] = new System.Text.Json.Nodes.JsonObject() }));
            Localizer.Instance.SetLanguage("en");
            // Two of them have to be told apart.
            var (other, _) = ConnectIPhone(vm, "b", "Work");
            using var second = other;
            vm.RefreshDevices();
            await Drawn();
            Assert.Equal(["iPhone", "iPhone · Work"], Phones().Distinct().Order(StringComparer.Ordinal));
        }
        finally { phone.Peer = null; window.Close(); Localizer.Instance.SetLanguage("en"); }
    }, provider: Fake(new SkilledChat()));
}

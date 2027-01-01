using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    private static void Press(Window window, Control control, Point at, int times = 1)
    {
        var point = control.TranslatePoint(at, window)!.Value;
        window.MouseMove(point);
        for (var i = 0; i < times; i++)
        {
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheMicButtonOnlySwitchesTheMode(bool expanded) => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
        try
        {
            window.Show();
            vm.IsExpanded = expanded;
            await Drawn();
            if (!window.Mic.IsEffectivelyVisible) return; // The small view has no message box.
            void Shows(bool free)
            {
                Assert.Equal((free, free), (vm.FreeMicSelected, host.Settings.FreeMic));
                Assert.Equal(free ? "Free mic" : "Hold Right Alt to talk", window.MicModeText.Text);
                Assert.Equal((free, !free), (window.FreeMicIcon.IsEffectivelyVisible, window.HoldIcon.IsEffectivelyVisible));
                Assert.False(vm.RecordingNow || vm.HasRecording);
                Assert.Null(microphone.RecordedFrom);
            }
            host.Store.Update(s => s.FreeMic = false);
            await Drawn();
            Shows(false);
            Press(window, window.Mic, new Point(12, 12));
            await Until(() => vm.SpeakFreely);
            await Drawn();
            Shows(true);
            Press(window, window.Mic, new Point(12, 12));
            await Drawn();
            Shows(false);
            // Holding it is one click, and nothing is recorded meanwhile.
            var point = window.Mic.TranslatePoint(new Point(window.Mic.Bounds.Width - 12, 15), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            await Task.Delay(500);
            Shows(false);
            window.MouseUp(point, MouseButton.Left);
            await Drawn();
            Shows(true);
            // The shortcut and the settings change the same mode.
            var keys = (Hotkeys)host.Platform.Hotkeys;
            keys.Tap(HotkeyAction.ToggleFreeMic);
            await Drawn();
            Shows(false);
            vm.SetFreeMic(true);
            await Drawn();
            Shows(true);
        }
        finally { window.Close(); }
    }, provider: Fake(new SkilledChat()));

    /// <summary>In the real window, which stays at the pet when the row about free mic comes or goes.</summary>
    [Fact]
    public Task ADoubleClickOnTheMicButtonIsThereAndBack() => OnStage(async s =>
    {
        s.Host.Settings.SttBackend = "codex";
        s.Host.Store.Update(o => o.FreeMic = false);
        s.Vm.SetFreeMic(false);
        s.Window.ShowFull();
        await Drawn();
        var mic = s.Window.Mic;
        // The text gets shorter on the left. The right end stays.
        var at = mic.PointToScreen(new Point(mic.Bounds.Width - 12, 15));
        void Click()
        {
            var point = s.Window.PointToClient(at);
            s.Window.MouseMove(point);
            s.Window.MouseDown(point, MouseButton.Left);
            s.Window.MouseUp(point, MouseButton.Left);
        }
        s.Cursor = (at.X, at.Y);
        foreach (var free in new[] { true, false, true, false })
        {
            Click();
            Assert.Equal((free, free), (s.Vm.FreeMicSelected, s.Host.Settings.FreeMic));
            await Drawn();
            Assert.True(new Rect(mic.Bounds.Size).Contains(mic.PointToClient(at)), $"{at} is at {mic.PointToClient(at)} in {mic.Bounds}");
            Assert.False(s.Vm.RecordingNow || s.Vm.HasRecording);
        }
        Click();
        Click();
        await Drawn();
        Assert.False(s.Vm.FreeMicSelected || s.Vm.RecordingNow || s.Vm.HasRecording);
    });

    [Fact]
    public Task AClickDuringTheTalkKeyChangesNothing() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 700 };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var keys = (Hotkeys)host.Platform.Hotkeys;
            keys.Press();
            await Until(() => vm.IsTakingSpeech);
            await Drawn();
            Assert.Single(window.Mic.GetVisualDescendants().OfType<LevelWave>(), w => w.IsEffectivelyVisible);
            Press(window, window.Mic, new Point(12, 12), times: 2);
            await Drawn();
            Assert.True(vm.IsListening && !vm.FreeMicSelected);
            await Task.Delay(550);
            keys.Release();
            // The key still sends on release.
            await Until(() => vm.IsReplyPending);
            Assert.False(vm.HasRecording);
        }
        finally { window.Close(); }
    }, provider: Fake(new SkilledChat()));

    [Theory]
    [InlineData("en", 520)]
    [InlineData("zh", 520)]
    [InlineData("en", 700)]
    [InlineData("zh", 700)]
    public Task TheMicButtonNamesTheKeyAndFits(string language, int width) => Run(async (host, vm, _) =>
    {
        Localizer.Instance.SetLanguage(language);
        var zh = language == "zh";
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = width };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            foreach (var key in new[] { "Right Alt", "F8", "Ctrl+Shift+Alt+Backspace", "Ctrl+Shift+Alt+Win+PageDown", "Ctrl+Shift+Space", "" })
            {
                // A changed key shows at once.
                host.Store.Update(s => s.HotkeyTalk = key);
                await Drawn();
                var label = key.Length == 0 ? zh ? "按住说话" : "Hold to talk" : zh ? key == "Right Alt" ? "按住右 Alt 说话" : $"按住 {key} 说话" : $"Hold {key} to talk";
                Assert.Equal((label, label), (vm.MicLabel, window.MicModeText.Text));
                Assert.StartsWith(label, AutomationProperties.GetName(window.Mic));
                Assert.Contains(zh ? "点击切换到自由麦克风" : "Click to switch to free mic", vm.MicTip);
                var composer = window.FindControl<Border>("Composer")!;
                var buttons = composer.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.TemplatedParent == null).ToList();
                Rect In(Control c) => new(c.TranslatePoint(default, composer)!.Value, c.Bounds.Size);
                Assert.All(buttons, b => Assert.True(In(b).X >= 0 && In(b).Right <= composer.Bounds.Width, $"{b.Name} {In(b)} in {composer.Bounds}"));
                foreach (var (left, right) in buttons.Zip(buttons.Skip(1))) Assert.True(In(left).Right <= In(right).X);
                // All of the text is inside the button, if need be in smaller letters.
                var text = window.MicModeText;
                var (start, end) = (text.TranslatePoint(default, window.Mic)!.Value, text.TranslatePoint(new Point(text.Bounds.Width, text.Bounds.Height), window.Mic)!.Value);
                Assert.True(start.X > window.HoldIcon.TranslatePoint(new Point(18, 0), window.Mic)!.Value.X && end.X <= window.Mic.Bounds.Width - 8, $"{key}: {start} to {end} in {window.Mic.Bounds}");
                Assert.True(text.TextLayout.WidthIncludingTrailingWhitespace <= text.Bounds.Width + 1);
                Assert.True((end.X - start.X) / text.Bounds.Width >= 0.6, $"{key}: the letters are too small");
                var input = window.FindControl<TextBox>("Input")!;
                Assert.True(input.Bounds.Width >= 150, $"{key}: {input.Bounds}");
                Assert.True(In(input).Right <= In(window.Mic).X || In(input).Bottom <= In(window.Mic).Y + 1);
                Look(window, $"mic-hold-{language}-{width}-{(key.Length == 0 ? "none" : key.Replace("+", ""))}");
            }
        }
        finally
        {
            Localizer.Instance.SetLanguage("en");
            window.Close();
        }
    });

    [Theory]
    [InlineData(520)]
    [InlineData(700)]
    public Task TheWholeDevicePickerOpensItsMenu(int width) => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = width };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var (picker, mic) = (window.MicrophonePicker, window.Mic);
            var menu = Assert.IsType<Flyout>(picker.Flyout);
            var opened = 0;
            menu.Opened += (_, _) => opened++;
            var mode = vm.FreeMicSelected;
            // The icons, the gaps between them, the padding and the edges.
            var points = Enumerable.Range(0, (int)picker.Bounds.Width / 6 + 1).Select(i => new Point(Math.Min(2 + i * 6, picker.Bounds.Width - 2), 15))
                .Concat([new Point(picker.Bounds.Width / 2, 2), new Point(picker.Bounds.Width / 2, 28)]).ToArray();
            for (var i = 0; i < points.Length; i++)
            {
                Press(window, picker, points[i]);
                await Drawn();
                Assert.True(menu.IsOpen && opened == i + 1, $"{points[i]} in {picker.Bounds}: open={menu.IsOpen} opened={opened}");
                Assert.DoesNotContain(SceneButtons(menu), b => AutomationProperties.GetName(b) == "Free mic");
                if (i == 0) Look(TopLevel.GetTopLevel((Visual)menu.Content!)!, $"audio-menu-{width}");
                menu.Hide();
                await Drawn();
            }
            Assert.Equal(mode, vm.FreeMicSelected);
            // The button beside it does not open the menu.
            Press(window, mic, new Point(mic.Bounds.Width - 2, 15));
            await Drawn();
            Assert.False(menu.IsOpen);
            Assert.NotEqual(mode, vm.FreeMicSelected);
        }
        finally { window.Close(); }
    }, provider: Fake(new SkilledChat()));
}

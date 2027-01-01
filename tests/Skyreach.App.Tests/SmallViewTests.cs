using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Configuration;
using Skyreach.Core;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

/// <summary>The small view with its way to the full one, and the buttons beside the message box.</summary>
public partial class CompanionOverlayTests
{
    [Fact]
    public Task TheSmallViewIsEasyToReachFromThePet() => Run(async (host, vm, _) =>
    {
        var (cursor, front) = (((int X, int Y)?)(5, 5), (nint)0);
        var window = new OverlayWindow(host, vm) { CursorSource = () => cursor, ForegroundSource = () => front };
        try
        {
            window.Show();
            vm.IsConnected = true;
            (vm.FreeMicOn, vm.FreeMicStatus) = (true, "Free mic · listening");
            await Drawn();
            var screen = window.Screens.Primary!.WorkingArea;
            window.Position = new PixelPoint(300, screen.Bottom - 300);
            var (pet, panel) = (window.FindControl<Control>("Pet")!, window.FindControl<Border>("Panel")!);
            (int, int) At(Visual visual, double x, double y) { var p = visual.PointToScreen(new Point(x, y)); return (p.X, p.Y); }
            async Task Move((int, int) to) { cursor = to; window.UpdateView(); await Drawn(); }
            async Task Leave()
            {
                await Move((5, 5));
                for (var i = 0; i < 100 && vm.IsContentVisible; i++) { await Task.Delay(20); window.UpdateView(); }
                await Drawn();
                Assert.False(vm.IsContentVisible);
            }

            await Leave();
            await Move(At(pet, 40, 50));
            Assert.True(vm.IsSmallView);
            // Nothing but the listening label and a hint, and still as large as the pet beside it.
            Assert.True(panel.Bounds.Width >= 280 && panel.Bounds.Height >= 88, $"{panel.Bounds}");

            // A moment beside both does not take the view away.
            await Move(At(pet, 40, -60));
            Assert.True(vm.IsSmallView);
            // Just beside the panel is enough.
            await Move(At(panel, 150, panel.Bounds.Height + 8));
            Assert.True(vm.IsExpanded);
            await Leave();

            // Far from it is not.
            await Move(At(pet, 40, 50));
            await Move(At(panel, 150, panel.Bounds.Height + 60));
            Assert.False(vm.IsExpanded);
            await Leave();

            // A click opens it, on the panel without a move, and on the pet.
            await Move(At(pet, 40, 50));
            Assert.True(vm.IsSmallView);
            var spot = panel.TranslatePoint(new Point(150, 40), window)!.Value;
            window.MouseDown(spot, MouseButton.Left);
            window.MouseUp(spot, MouseButton.Left);
            Assert.True(vm.IsExpanded);
            await Leave();
            foreach (var locked in new[] { false, true })
            {
                vm.IsLocked = locked;
                await Move(At(pet, 40, 50));
                spot = pet.TranslatePoint(new Point(40, 50), window)!.Value;
                window.MouseDown(spot, MouseButton.Left);
                window.MouseUp(spot, MouseButton.Left);
                Assert.True(vm.IsExpanded);
                await Leave();
            }
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WhatFreeMicDoesIsASlimPillWhenItIsAlone(bool right) => OnStage(async s =>
    {
        var (vm, window) = (s.Vm, s.Window);
        // An earlier conversation, of which nothing is shown now.
        vm.Prompt = "Earlier";
        vm.History.Add(new("user", "Earlier"));
        vm.Prompt = "";
        (vm.FreeMicOn, vm.FreeMicStatus) = (true, "Free mic · listening");
        // What stays after connecting is no news.
        (vm.Status, vm.StatusIsError, vm.ConnectionStatus) = ("Connected to Codex", false, "Connected to Codex");
        var pet = s.PetAt;
        await s.Point((pet.X + 40, pet.Y + 50));
        Assert.True(vm.IsSmallView && window.IsPill);
        var label = window.FindControl<Border>("SmallFreeMic")!;
        Rect In(Control c) => new(c.TranslatePoint(default, window)!.Value, c.Bounds.Size);
        // The words fill it: hardly higher than they are, in the middle, and as wide as they need.
        Assert.InRange(s.Panel.Bounds.Height, 30, 42);
        Assert.True(s.Panel.Bounds.Width < 280 && s.Panel.Bounds.Width - label.Bounds.Width < 40);
        Assert.Equal(In(s.Panel).Center.Y, In(label).Center.Y, 1.0);
        // Beside the pet and not above or below it.
        Assert.InRange(In(s.Panel).Center.Y, In(s.Pet).Y + 20, In(s.Pet).Bottom - 20);
        Assert.Equal(right, In(s.Panel).X < In(s.Pet).X);

        // Around it is enough, above and below, and further away is not.
        (int, int) At(double x, double y) { var p = s.Panel.PointToScreen(new Point(x, y)); return (p.X, p.Y); }
        foreach (var y in new[] { -30, s.Panel.Bounds.Height + 30 })
        {
            await s.Point(At(100, y));
            Assert.True(vm.IsExpanded);
            await s.Leave();
            await s.Point((pet.X + 40, pet.Y + 50));
            Assert.True(window.IsPill);
        }
        await s.Point(At(100, -60));
        Assert.False(vm.IsExpanded);
        await s.Leave();
        // A click opens it without a move.
        await s.Point((pet.X + 40, pet.Y + 50));
        var spot = s.Panel.TranslatePoint(new Point(100, 15), window)!.Value;
        window.MouseDown(spot, MouseButton.Left);
        window.MouseUp(spot, MouseButton.Left);
        Assert.True(vm.IsExpanded);
        Assert.False(window.IsPill);
        await s.Leave();
        Assert.Equal(pet, s.PetAt);

        // With words or a notice, it is the usual box again.
        await s.Point((pet.X + 40, pet.Y + 50));
        Assert.True(window.IsPill);
        vm.ReplyText = "An answer.";
        await Drawn();
        Assert.False(window.IsPill);
        Assert.True(s.Panel.Bounds.Width >= 280 && s.Panel.Bounds.Height >= 88);
        vm.ReplyText = "";
        await Drawn();
        Assert.True(window.IsPill);
        vm.Status = "Nothing was heard";
        await Drawn();
        Assert.False(window.IsPill);
        vm.Status = vm.ConnectionStatus;
        await Drawn();
        Assert.True(window.IsPill);
        vm.FreeMicOn = false;
        await Drawn();
        Assert.False(window.IsPill);
    }, right);

    [Fact]
    public Task TheListeningLabelIsAboveTheWordsOfTheSmallView() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            (vm.FreeMicOn, vm.FreeMicStatus, vm.FreeMicHearing) = (true, "Free mic · hearing you…", true);
            (vm.Prompt, vm.ReplyText, vm.IsReplyPending) = ("Question", "An answer.", true);
            vm.IsExpanded = false;
            await Drawn();
            var (label, words) = (window.FindControl<Border>("SmallFreeMic")!, window.FindControl<TextBlock>("SubtitleText")!);
            Rect In(Control c) => new(c.TranslatePoint(default, window)!.Value, c.Bounds.Size);
            Assert.True(label.IsEffectivelyVisible && label.Classes.Contains("hearing"));
            Assert.InRange(In(words).Y - In(label).Bottom, 4, 10);
            Assert.Equal(In(label).X, In(words).X, 1.0);
            int Shown(string text) => window.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Text == text && t.IsEffectivelyVisible);
            Assert.Equal((1, 0), (Shown("Recording"), Shown(vm.FreeMicStatus)));
            vm.IsExpanded = true;
            await Drawn();
            Assert.False(label.IsEffectivelyVisible);
            Assert.Equal((1, 0), (Shown("Recording"), Shown(vm.FreeMicStatus)));
        }
        finally { vm.IsReplyPending = false; window.Close(); }
    });

    [Theory]
    [InlineData(700)]
    [InlineData(520)]
    [InlineData(600)]
    [InlineData(920)]
    public Task ComposerGroupsRecordingAndPlaybackAndFits(int width) => Run(async (host, vm, _) =>
    {
        host.Settings.PlayingBackend = "codex";
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = width, RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark };
        try
        {
            window.Show();
            await Drawn();
            var composer = window.FindControl<Border>("Composer")!;
            var camera = window.FindControl<ToggleButton>("AutoScreenshotsSwitch")!;
            foreach (var button in new[] { camera })
            {
                Assert.True(button.IsChecked);
                Assert.Empty(button.GetVisualDescendants().OfType<TextBlock>());
                Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(button)));
                Assert.EndsWith(button == camera ? "Click to turn them off." : "they only show as text.", (string)ToolTip.GetTip(button)!);
                var at = button.TranslatePoint(new Point(17, 17), window)!.Value;
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                await Drawn();
                Assert.False(button.IsChecked);
                Assert.EndsWith(button == camera ? "Click to turn them on." : "Click to have them read aloud.", (string)ToolTip.GetTip(button)!);
                Assert.Single(button.GetVisualDescendants().OfType<PathIcon>(), i => i.IsVisible);
            }
            var menu = Assert.IsType<Flyout>(window.MicrophonePicker.Flyout);
            menu.ShowAt(window.MicrophonePicker);
            await Drawn();
            PressScene(SceneButtons(menu).Single(b => AutomationProperties.GetName(b) == "Read replies aloud"));
            Assert.True(menu.IsOpen);
            menu.Hide();
            Assert.Equal((false, "none"), (host.Settings.AutoScreenshots, host.Settings.PlayingBackend));

            // During a reply there is the same button to send, and none to stop.
            vm.IsReplyPending = true;
            await Drawn();
            var buttons = composer.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.TemplatedParent == null).ToList();
            Assert.Equal(["Mic", "MicrophonePicker", "AutoScreenshotsSwitch", "SendButton"], buttons.Select(b => b.Name));
            for (var i = 1; i < buttons.Count; i++)
                Assert.True(buttons[i - 1].TranslatePoint(new Point(buttons[i - 1].Bounds.Width, 0), composer)!.Value.X <= buttons[i].TranslatePoint(default, composer)!.Value.X);
            Assert.True(window.FindControl<TextBox>("Input")!.Bounds.Width >= 150);
            Assert.All(buttons, b => Assert.InRange(b.TranslatePoint(default, composer)!.Value.X, 0, composer.Bounds.Width - b.Bounds.Width));
            Look(window, $"composer-{width}");
        }
        finally { vm.IsReplyPending = false; window.Close(); }
    });

    [Fact]
    public Task MutingStopsTheVoiceAndTurningItOnBringsTheSameOneBack() => Run(async (host, vm, _) =>
    {
        host.Settings.PlayingBackend = "codex";
        host.ApplyVoiceSettings();
        var reader = new PacedReader();
        host.Voice.SetSynthesizer(null, reader);
        vm.ReplyText = "Hello there.";
        host.Voice.ReadCodexReply("Hello there.");
        await reader.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Until(() => vm.IsReading);

        vm.ReadAloud = false;
        Assert.False(vm.IsReading || host.Voice.IsPlaying || vm.ReadAloud);
        Assert.Equal(("none", "Hello there."), (host.PlayingBackend, vm.Caption));
        Assert.False(vm.StatusIsError);
        // The choice is the one in the settings, and lasts.
        host.Store.SaveNow();
        Assert.Equal(("none", "codex"), (new SettingsStore(AppPaths.ConfigFile).Settings.PlayingBackend, new SettingsStore(AppPaths.ConfigFile).Settings.PreviousReader));
        var settings = new Skyreach.App.ViewModels.SettingsViewModel(host);
        Assert.True(settings.NoAutomaticReading);
        vm.ReadAloud = true;
        Assert.Equal("codex", host.PlayingBackend);
        Assert.Equal("Replies are read aloud. Click to mute, and they only show as text.", vm.ReadAloudTip);

        // The settings can turn it off as well.
        host.Store.Update(s => s.PlayingBackend = "sherpa");
        host.Store.Update(s => s.PlayingBackend = "none");
        vm.ReadAloud = true;
        Assert.Equal("sherpa", host.Settings.PlayingBackend);

        // A voice that is gone.
        host.Store.Update(s => (s.PlayingBackend, s.PreviousReader) = ("none", "windows"));
        if (host.Platform.SystemVoices.Count == 0)
        {
            vm.ReadAloud = true;
            Assert.Equal((false, "none", true), (vm.ReadAloud, host.Settings.PlayingBackend, vm.StatusIsError));
        }
        settings.Detach();
    });

    [Theory]
    [InlineData(700)]
    [InlineData(520)]
    [InlineData(390)]
    [InlineData(360)]
    public Task TopRightHeaderHasStandaloneIconTogglesWithoutAMenuAtEveryWidth(int width) => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = width };
        try
        {
            window.Show();
            await Drawn();
            Assert.Null(window.FindControl<MenuItem>("EarlierChats"));
            Assert.Null(window.FindControl<TextBox>("NotesInput"));

            var header = window.FindControl<Grid>("Header")!;
            var agent = window.FindControl<Button>("AgentButton")!;
            var pin = window.FindControl<ToggleButton>("PinButton")!;
            Assert.Null(window.FindControl<Button>("MoreButton"));
            var autoHide = window.FindControl<ToggleButton>("AutoHideButton")!;
            var lockPos = window.FindControl<ToggleButton>("LockButton")!;
            var settings = window.FindControl<Button>("SettingsButton")!;
            var close = window.FindControl<Button>("CloseButton")!;

            vm.ModelLabel = "GPT-5 · Thinking";
            await Drawn();
            var rightButtons = new Button[] { pin, autoHide, lockPos, settings, window.FindControl<Button>("MinimizeButton")!, close };
            Assert.All(rightButtons, b => Assert.True(b.IsEffectivelyVisible && b.Bounds.Width >= 24 && b.Bounds.Height >= 24));
            Assert.All(rightButtons, b => Assert.Null(b.Flyout));
            Assert.Equal(rightButtons, header.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("icon")));
            Assert.True(agent.Bounds.Width >= (width < 520 ? 90 : 120), $"AgentButton width too narrow: {agent.Bounds.Width}");

            // Header buttons sit left-to-right without overlapping each other or the agent picker.
            var agentRight = agent.TranslatePoint(new Point(agent.Bounds.Width, 0), header)!.Value.X;
            var rightEdge = window.FindControl<Control>("ChatUsageRing") is { IsEffectivelyVisible: true } ring
                ? ring.TranslatePoint(default, header)!.Value.X
                : pin.TranslatePoint(default, header)!.Value.X;
            Assert.True(agentRight <= rightEdge);
            for (var i = 1; i < rightButtons.Length; i++)
                Assert.True(rightButtons[i - 1].TranslatePoint(new Point(rightButtons[i - 1].Bounds.Width, 0), header)!.Value.X
                    <= rightButtons[i].TranslatePoint(default, header)!.Value.X);

            // Check English tooltips & accessible names, then Chinese localization.
            var toggles = new[] { pin, autoHide, lockPos };
            void Named(params string[] words)
            {
                Assert.Equal(words, toggles.Select(t => (string)ToolTip.GetTip(t)!));
                Assert.Equal(words, toggles.Select(t => AutomationProperties.GetName(t)!));
            }
            Named("Keep expanded", "Hide the overlay when idle", "Lock position");

            Skyreach.Core.Localization.Localizer.Instance.SetLanguage("zh");
            await Drawn();
            Named("固定展开", "空闲时隐藏悬浮窗", "锁定位置");
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage("en");
            await Drawn();

            // Clicking each of them updates ViewModel, settings, and visual state.
            void Click(Control control)
            {
                var at = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
                window.MouseMove(at);
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
            }

            Assert.False(vm.KeepExpanded);
            Click(pin);
            await Drawn();
            Assert.True(vm.KeepExpanded && pin.IsChecked == true);

            Assert.False(vm.AutoHide);
            Click(autoHide);
            await Drawn();
            Assert.True(vm.AutoHide && autoHide.IsChecked == true && host.Settings.AutoHide);

            Assert.False(vm.IsLocked);
            var open = Assert.Single(lockPos.GetVisualDescendants().OfType<PathIcon>(), i => i.IsVisible);
            Click(lockPos);
            await Drawn();
            Assert.True(vm.IsLocked && lockPos.IsChecked == true && host.Settings.WindowLocked && vm.AutoHide && vm.KeepExpanded);
            Assert.NotSame(open, Assert.Single(lockPos.GetVisualDescendants().OfType<PathIcon>(), i => i.IsVisible));

            // The keyboard turns each of them off again.
            foreach (var toggle in toggles)
            {
                Assert.True(toggle.Focus(NavigationMethod.Tab));
                window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                await Drawn();
                Assert.False(toggle.IsChecked);
            }
            Assert.False(vm.KeepExpanded || vm.AutoHide || vm.IsLocked || host.Settings.AutoHide || host.Settings.WindowLocked);
        }
        finally
        {
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage("en");
            window.Close();
        }
    });

    [Fact]
    public Task HeaderTogglesSurviveClosingAndStartingSkyreach() => desktop.Session.Dispatch(async () =>
    {
        var previous = AppPaths.ConfigDirectory;
        var folder = Directory.CreateTempSubdirectory("skyreach-header-");
        AppPaths.ConfigDirectory = folder.FullName;
        try
        {
            File.WriteAllText(AppPaths.ConfigFile, """
                { "auto_hide": true, "window_locked": false, "check_updates": false, "free_mic": false, "playing_backend": "none" }
                """);
            // Start with an older config, then close the window and dispose the host between starts.
            await Start(false, true, false, change: (true, false, true));
            await Start(true, false, true, change: (true, true, true));
            await Start(true, true, true, minimized: true);
            await Start(true, true, true, change: (false, false, false));
            await Start(false, false, false);
            return true;
        }
        finally
        {
            AppPaths.ConfigDirectory = previous;
            folder.Delete(true);
        }

        async Task Start(bool pinned, bool autoHide, bool locked, (bool Pin, bool Idle, bool Lock)? change = null, bool minimized = false)
        {
            var store = new SettingsStore(AppPaths.ConfigFile);
            var services = WindowsDesktop.CreateServices() with
            {
                Hotkeys = new Hotkeys(), Microphone = new SyntheticMicrophone(), Capture = new Synthetic(), CodexReader = null
            };
            await using var host = new AppHost(services, store, Fake(new PlainChat()));
            var vm = new OverlayViewModel(host);
            var window = new OverlayWindow(host, vm) { CursorSource = () => null, ForegroundSource = () => 0 };
            try
            {
                window.ShowOnStartup(minimized);
                vm.Start();
                await Drawn();
                window.UpdateView();
                Assert.True(window.IsVisible);
                Assert.Equal(pinned, vm.IsExpanded);
                var pin = window.FindControl<ToggleButton>("PinButton")!;
                var idle = window.FindControl<ToggleButton>("AutoHideButton")!;
                var position = window.FindControl<ToggleButton>("LockButton")!;
                Assert.Equal(pinned, pin.IsChecked);
                Assert.Equal(autoHide, idle.IsChecked);
                Assert.Equal(locked, position.IsChecked);
                if (change is not { } next) return;
                window.ShowFull();
                pin.IsChecked = next.Pin;
                idle.IsChecked = next.Idle;
                position.IsChecked = next.Lock;
                await Drawn();
            }
            finally { window.Close(); }
        }
    }, CancellationToken.None);

    [Fact]
    public Task PinButtonKeepsOverlayExpandedUntilUnpinnedOrHidden() => Run(async (host, vm, _) =>
    {
        var (cursor, front) = (((int X, int Y)?)(5, 5), (nint)100);
        var window = new OverlayWindow(host, vm) { CursorSource = () => cursor, ForegroundSource = () => front };
        try
        {
            window.Show();
            vm.IsConnected = true;
            // High enough to keep its size with the pin and without it.
            (vm.Prompt, vm.ReplyText) = ("Question", Lines(12));
            await Drawn();
            var screen = window.Screens.Primary!.WorkingArea;
            window.Position = new PixelPoint(300, screen.Bottom - 300);
            var (pet, panel) = (window.FindControl<Control>("Pet")!, window.FindControl<Border>("Panel")!);
            (int, int) At(Visual visual, double x, double y) { var p = visual.PointToScreen(new Point(x, y)); return (p.X, p.Y); }
            async Task Move((int, int) to) { cursor = to; window.UpdateView(); await Drawn(); }

            // Expand via the mouse moving from the pet to the panel.
            await Move(At(pet, 40, 50));
            await Move(At(panel, 150, 40));
            Assert.True(vm.IsExpanded);

            var pin = window.FindControl<ToggleButton>("PinButton")!;
            var at = pin.TranslatePoint(new Point(pin.Bounds.Width / 2, pin.Bounds.Height / 2), window)!.Value;
            await Move(At(pin, pin.Bounds.Width / 2, pin.Bounds.Height / 2));
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            await Drawn();
            Assert.True(vm.KeepExpanded && window.KeepFullView());

            // Auto-hide must not fire while pinned expanded.
            vm.AutoHide = true;
            Assert.False(vm.CanAutoHide);

            // Moving mouse away and switching to another foreground window does not auto-collapse while pinned.
            front = 200;
            await Move((5, 5));
            Assert.True(vm.IsExpanded);

            // Unpinning allows auto-collapse when mouse is away.
            await Move(At(pin, pin.Bounds.Width / 2, pin.Bounds.Height / 2));
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            await Drawn();
            Assert.False(vm.KeepExpanded);
            Assert.True(vm.CanAutoHide);
            await Move((5, 5));
            Assert.False(vm.IsExpanded);

            // Explicitly hiding clears the pin state.
            window.ShowFull();
            await Drawn();
            vm.KeepExpanded = true;
            window.Hide();
            Assert.False(vm.KeepExpanded);
        }
        finally { window.Close(); }
    });
}

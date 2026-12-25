using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

/// <summary>Where the overlay is on the screen, on both sides of the pet, and that it comes back when something hides it.</summary>
public partial class CompanionOverlayTests
{
    /// <summary>The real desktop, except for what it says about the overlay.</summary>
    public class FakeDesktop : DispatchProxy
    {
        public IDesktopIntegration Real = null!;
        public int Raised;
        public bool Covered, Minimized;
        public nint Desktop = 77;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case nameof(IDesktopIntegration.BringToFront): Raised++; return null;
                case nameof(IDesktopIntegration.IsCovered): return Covered;
                case nameof(IDesktopIntegration.IsMinimized): return Minimized;
                case nameof(IDesktopIntegration.IsDesktop): return (nint)args![0]! == Desktop;
                default: return method.Invoke(Real, args);
            }
        }
    }

    private sealed class Stage(AppHost host, OverlayViewModel vm, OverlayWindow window, FakeDesktop desktop)
    {
        public (int X, int Y) Cursor = (900, 5);
        public nint Front = 5;
        public OverlayViewModel Vm => vm;
        public AppHost Host => host;
        public OverlayWindow Window => window;
        public FakeDesktop Desktop => desktop;
        public PixelRect Screen => window.Screens.Primary!.Bounds;
        public Control Pet => window.FindControl<Control>("Pet")!;
        public Border Panel => window.FindControl<Border>("Panel")!;
        public PixelRect Rect => new(window.Position, new PixelSize((int)Math.Ceiling(window.Bounds.Width), (int)Math.Ceiling(window.Bounds.Height)));
        public PixelPoint PetAt => Pet.PointToScreen(default);

        public void IsOnScreen() => Assert.True(Screen.Contains(Rect.TopLeft) && Rect.Right <= Screen.Right && Rect.Bottom <= Screen.Bottom, $"{Rect} on {Screen}");
        public async Task Look() { window.UpdateView(); await Drawn(); }
        public async Task Point((int, int) at) { Cursor = at; await Look(); }
        public async Task Leave()
        {
            await Point((Screen.Width / 2, 5));
            for (var i = 0; i < 100 && vm.IsContentVisible; i++) { await Task.Delay(20); window.UpdateView(); }
            await Drawn();
            Assert.False(vm.IsContentVisible);
        }
        /// <summary>Press on a control, move the mouse on the screen in steps, and let go.</summary>
        public async Task Drag(Control grip, Point on, params (int X, int Y)[] to)
        {
            var start = grip.PointToScreen(on);
            Cursor = (start.X, start.Y);
            window.MouseDown(grip.TranslatePoint(on, window)!.Value, MouseButton.Left);
            foreach (var step in to)
            {
                Cursor = step;
                window.MouseMove(grip.TranslatePoint(on, window)!.Value);
                await Drawn();
                IsOnScreen();
            }
            window.MouseUp(grip.TranslatePoint(on, window)!.Value, MouseButton.Left);
            await Drawn();
        }
    }

    private Task OnStage(Func<Stage, Task> test, bool right = false, List<int>? geometry = null)
    {
        var desktop = (FakeDesktop)DispatchProxy.Create<IDesktopIntegration, FakeDesktop>();
        return Run(async (host, vm, _) =>
        {
            AddTheme();
            host.Settings.PetPosition = right ? "bottom_right" : "bottom_left";
            if (geometry != null) host.Settings.WindowGeometry = geometry;
            var window = new OverlayWindow(host, vm) { CheckEvery = TimeSpan.Zero };
            var stage = new Stage(host, vm, window, desktop);
            (window.CursorSource, window.ForegroundSource) = (() => stage.Cursor, () => stage.Front);
            try
            {
                window.Show();
                vm.IsConnected = true;
                await Drawn();
                await stage.Leave();
                await test(stage);
            }
            finally { vm.ComposerText = ""; window.Close(); }
        }, services => { desktop.Real = services.Desktop; return services with { Desktop = (IDesktopIntegration)(object)desktop }; });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ThePetStaysWhileTheViewsOpenBesideIt(bool right) => OnStage(async s =>
    {
        var pet = s.PetAt;
        // The pet is alone, in a window hardly larger than it.
        Assert.Equal(100, s.Window.Bounds.Width);
        s.IsOnScreen();
        await s.Point((pet.X + 40, pet.Y + 50));
        Assert.True(s.Vm.IsSmallView);
        Assert.Equal(pet, s.PetAt);
        s.IsOnScreen();
        double PanelLeft() => s.Panel.PointToScreen(default).X;
        if (right) Assert.InRange(PanelLeft() + s.Panel.Bounds.Width, pet.X, pet.X + 20);
        else Assert.InRange(PanelLeft(), pet.X + 72, pet.X + 92);

        // Just beside the panel opens the full view, on either side.
        await s.Point((right ? (int)PanelLeft() - 8 : (int)(PanelLeft() + s.Panel.Bounds.Width) + 8, s.Panel.PointToScreen(new Point(0, 40)).Y));
        Assert.True(s.Vm.IsExpanded);
        Assert.Equal(pet, s.PetAt);
        Assert.Equal(right, PanelLeft() < pet.X);
        s.IsOnScreen();
        // More text makes it taller, and the pet stays.
        s.Vm.ReplyText = string.Join("\n\n", Enumerable.Range(1, 60).Select(i => $"Line {i}"));
        await Drawn();
        Assert.Equal(pet, s.PetAt);
        s.IsOnScreen();
        await s.Leave();
        Assert.Equal(pet, s.PetAt);

        // A click on the pet does the same.
        await s.Drag(s.Pet, new Point(40, 50));
        Assert.True(s.Vm.IsExpanded);
        Assert.Equal(pet, s.PetAt);
    }, right);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ThePetCannotLeaveTheScreenAndTheViewsFitBesideEveryPlace(bool right) => OnStage(async s =>
    {
        var screen = s.Screen;
        foreach (var (x, y) in new[] { (-400, -400), (screen.Right + 400, -400), (screen.Right + 400, screen.Bottom + 400), (-400, screen.Bottom + 400), (screen.Width / 2, screen.Height / 2) })
        {
            // Hovering shows the small view, and the pet is dragged out of it.
            var at = s.PetAt;
            await s.Point((at.X + 40, at.Y + 50));
            await s.Drag(s.Pet, new Point(40, 50), (screen.Width / 2, screen.Height / 2), (x, y));
            await s.Leave();
            s.IsOnScreen();
            var home = s.PetAt;
            // It gets all the way to the edges.
            if (x < 0) Assert.InRange(s.Rect.X, 0, 0);
            if (x > screen.Right) Assert.Equal(screen.Right, s.Rect.Right);
            if (y < 0) Assert.Equal(0, s.Rect.Y);
            if (y > screen.Bottom) Assert.Equal(screen.Bottom, s.Rect.Bottom);

            // In a corner the views have to move the pet. They stay open while the mouse is where it was, and it goes back there.
            await s.Point((home.X + 40, home.Y + 50));
            Assert.True(s.Vm.IsSmallView);
            s.IsOnScreen();
            for (var i = 0; i < 5; i++) await s.Look();
            Assert.True(s.Vm.IsSmallView);
            s.Window.ShowFull();
            await Drawn();
            Assert.True(s.Vm.IsExpanded);
            s.IsOnScreen();
            await s.Point((s.Rect.Center.X, s.Rect.Center.Y));
            await s.Leave();
            Assert.Equal(home, s.PetAt);
        }
    }, right);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheFullViewCannotLeaveTheScreen(bool right) => OnStage(async s =>
    {
        s.Vm.ComposerText = "Draft"; // Keeps the full view open.
        s.Window.ShowFull();
        await Drawn();
        var header = s.Window.FindControl<Grid>("Header")!;
        var empty = new Point(1, 1);
        foreach (var to in new[] { (-3000, -3000), (6000, -3000), (6000, 6000), (-3000, 6000) })
        {
            await s.Drag(header, empty, (s.Screen.Width / 2, s.Screen.Height / 2), to);
            Assert.True(s.Vm.IsExpanded);
            Assert.Equal(to.Item1 < 0 ? s.Screen.X : s.Screen.Right, to.Item1 < 0 ? s.Rect.X : s.Rect.Right);
            Assert.Equal(to.Item2 < 0 ? s.Screen.Y : s.Screen.Bottom, to.Item2 < 0 ? s.Rect.Y : s.Rect.Bottom);
        }
        // The grip away from the pet changes the width, up to the edge of the screen.
        await s.Drag(header, empty, (s.Screen.Width / 2, s.Screen.Height / 2));
        var grip = s.Window.FindControl<Border>("ResizeGrip")!;
        var (width, corner) = (s.Window.Bounds.Width, right ? s.Rect.Right : s.Rect.X);
        var from = grip.TranslatePoint(new Point(4, 20), s.Window)!.Value;
        s.Window.MouseDown(from, MouseButton.Left);
        s.Window.MouseMove(new Point(from.X + (right ? 100 : -100), from.Y));
        await Drawn();
        Assert.True(s.Window.Bounds.Width < width);
        s.Window.MouseUp(new Point(from.X, from.Y), MouseButton.Left);
        await Drawn();
        Assert.Equal(corner, right ? s.Rect.Right : s.Rect.X);
        s.IsOnScreen();
        // A locked overlay stays.
        s.Vm.IsLocked = true;
        var before = s.Rect;
        await s.Drag(header, empty, (10, 10));
        Assert.Equal(before, s.Rect);
    }, right);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheSavedPlaceComesBackAndIsMovedOntoTheScreen(bool right)
    {
        List<int> saved = [];
        var pet = new PixelPoint();
        return Steps();
        async Task Steps()
        {
            await OnStage(async s =>
            {
                await s.Drag(s.Pet, new Point(40, 50), (right ? 900 : 300, 500));
                await s.Leave();
                pet = s.PetAt;
                await Until(() => s.Host.Settings.WindowGeometry.Count == 4);
                await Task.Delay(700);
                saved = [.. s.Host.Settings.WindowGeometry];
            }, right);
            await OnStage(s => { Assert.Equal(pet, s.PetAt); return Task.CompletedTask; }, right, saved);
            // From a screen that is gone.
            foreach (var x in new[] { -9000, 9000 })
                await OnStage(s => { s.IsOnScreen(); Assert.Equal(x < 0 ? s.Screen.X : s.Screen.Right, x < 0 ? s.Rect.X : s.Rect.Right); return Task.CompletedTask; }, right, [x, x, 700, 300]);
        }
    }

    [Fact]
    public Task ChangingTheSideKeepsThePetAndIsSaved() => OnStage(async s =>
    {
        await s.Drag(s.Pet, new Point(40, 50), (s.Screen.Width / 2, s.Screen.Height - 200));
        await s.Leave();
        var pet = s.PetAt;
        var settings = new SettingsViewModel(s.Host);
        Assert.Equal("bottom_left", settings.PetPosition!.Value);
        foreach (var side in new[] { "bottom_right", "bottom_left" })
        {
            settings.PetPosition = settings.PetPositions.Single(p => p.Value == side);
            await Drawn();
            Assert.Equal(side, s.Host.Settings.PetPosition);
            Assert.Equal(pet, s.PetAt);
            s.Window.ShowFull();
            await Drawn();
            Assert.Equal(pet, s.PetAt);
            Assert.Equal(side == "bottom_right", s.Panel.PointToScreen(default).X < pet.X);
            await s.Point((s.Rect.Center.X, s.Rect.Center.Y));
            await s.Leave();
        }
        // The chat can do it, and an open settings window follows.
        Assert.Equal("applied", (await Ask(s.Vm, AppTools.Change, new { changes = new[] { new { setting = "pet_position", value = "bottom_right" } } })).GetProperty("status").GetString());
        await Drawn();
        Assert.Equal(("bottom_right", true), (settings.PetPosition!.Value, s.Vm.PetOnRight));
        settings.Detach();
    });

    [Fact]
    public Task TheTrayAlwaysShowsTheOverlayInFrontAndOnTheScreen() => OnStage(async s =>
    {
        // It counts as visible, but a game is above it.
        Assert.True(s.Window.IsVisible);
        var raised = s.Desktop.Raised;
        s.Window.ShowFull();
        await Drawn();
        Assert.True(s.Desktop.Raised > raised && s.Vm.IsExpanded);
        // The mouse is still at the tray, and the focus goes back to the game.
        s.Front = 6;
        for (var i = 0; i < 3; i++) await s.Look();
        Assert.True(s.Vm.IsExpanded);
        // Once the mouse was there, it decides again.
        await s.Point((s.Rect.Center.X, s.Rect.Center.Y));
        await s.Leave();

        s.Window.WindowState = WindowState.Minimized;
        s.Window.ShowFull();
        await Drawn();
        Assert.Equal((WindowState.Normal, true), (s.Window.WindowState, s.Vm.IsExpanded));

        s.Window.Hide();
        s.Window.ShowFull();
        await Drawn();
        Assert.True(s.Window.IsVisible && s.Vm.IsExpanded);
        s.IsOnScreen();
        // Before the first setup there is nothing to show.
        s.Window.Hide();
        s.Window.IsHeld = true;
        s.Window.ShowFull();
        Assert.False(s.Window.IsVisible);
    });

    [Fact]
    public Task TheOverlayComesBackByItselfWhenSomethingHidesIt() => OnStage(async s =>
    {
        // A game that comes to the front goes above it. One raise for each window in front.
        var raised = s.Desktop.Raised;
        await s.Look();
        Assert.Equal(raised, s.Desktop.Raised);
        s.Desktop.Covered = true;
        for (var i = 0; i < 3; i++) await s.Look();
        Assert.Equal(raised + 1, s.Desktop.Raised);
        s.Front = 9;
        for (var i = 0; i < 3; i++) await s.Look();
        Assert.Equal(raised + 2, s.Desktop.Raised);
        s.Desktop.Covered = false;
        await s.Look();
        s.Desktop.Covered = true;
        await s.Look();
        Assert.Equal(raised + 3, s.Desktop.Raised);
        s.Desktop.Covered = false;

        // Show desktop minimizes it, and it comes back with the next window. Windows first moves it to the lower left.
        var home = s.Window.Position;
        s.Desktop.Minimized = true;
        s.Window.Position = new PixelPoint(237, s.Screen.Bottom - 39);
        s.Desktop.Minimized = false;
        s.Window.WindowState = WindowState.Minimized;
        s.Front = s.Desktop.Desktop;
        for (var i = 0; i < 3; i++) await s.Look();
        Assert.Equal(WindowState.Minimized, s.Window.WindowState);
        s.Front = 9;
        for (var i = 0; i < 3; i++) await s.Look();
        Assert.Equal((WindowState.Normal, home), (s.Window.WindowState, s.Window.Position));

        // Something moved it outside.
        s.Window.Position = new PixelPoint(s.Screen.Right - 20, s.Screen.Bottom - 20);
        await s.Look();
        s.IsOnScreen();
    });

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint exStyle, string type, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);

    /// <summary>With tiny real windows, because the order of windows is up to Windows.</summary>
    [Fact]
    public void WindowsKeepsTheOverlayAboveOtherWindows()
    {
        const uint popup = 0x80000000, visible = 0x10000000, noActivate = 0x08000000, tool = 0x80, topmost = 8, keep = 0x13;
        var desktop = new WindowsDesktop();
        var overlay = CreateWindowEx(noActivate | tool | topmost, "Static", "overlay", popup | visible, 4, 4, 6, 6, 0, 0, 0, 0);
        var game = CreateWindowEx(noActivate | tool, "Static", "game", popup | visible, 0, 0, 14, 14, 0, 0, 0, 0);
        try
        {
            Assert.True(overlay != 0 && game != 0);
            Assert.False(WindowsDesktop.IsCovered(overlay, ownCount: true));
            // It lost its place on top.
            SetWindowPos(overlay, -2, 0, 0, 0, 0, keep);
            SetWindowPos(game, 0, 0, 0, 0, 0, keep);
            Assert.True(WindowsDesktop.IsCovered(overlay, ownCount: true));
            desktop.BringToFront(overlay);
            Assert.False(WindowsDesktop.IsCovered(overlay, ownCount: true));
            // A small topmost window above it, such as a menu, is fine.
            SetWindowPos(game, -1, 0, 0, 0, 0, keep);
            Assert.False(WindowsDesktop.IsCovered(overlay, ownCount: true));
            ShowWindow(overlay, 6);
            Assert.True(IsIconic(overlay) && desktop.IsMinimized(overlay));
            desktop.BringToFront(overlay);
            Assert.False(IsIconic(overlay));
            Assert.NotEqual(overlay, desktop.ForegroundWindow());
            Assert.False(desktop.IsDesktop(overlay));
        }
        finally { DestroyWindow(overlay); DestroyWindow(game); }
    }
}

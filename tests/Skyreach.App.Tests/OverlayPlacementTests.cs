using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

/// <summary>Where the overlay is on the screen, on every side of the pet, and that it comes back when something hides it.</summary>
public partial class CompanionOverlayTests
{
    /// <summary>The real desktop, except for what it says about the overlay.</summary>
    public class FakeDesktop : DispatchProxy
    {
        public IDesktopIntegration Real = null!;
        public int Raised;
        public bool Covered, Minimized;
        public nint Desktop = 77;
        public IReadOnlyList<WindowRegionPart> Region = [];
        public Action? Drawing;
        /// <summary>Gets the place and the pixels of a still picture, and returns what ends it.</summary>
        public Func<PixelRect, byte[], IDisposable?>? Holding;
        public readonly List<string> Opened = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case nameof(IDesktopIntegration.BringToFront): Raised++; return null;
                case nameof(IDesktopIntegration.DrawNow): Drawing?.Invoke(); return null;
                case nameof(IDesktopIntegration.SetOverlayRegion): Region = (IReadOnlyList<WindowRegionPart>)args![1]!; return true;
                case nameof(IDesktopIntegration.HoldPicture): return Holding?.Invoke(new((int)args![1]!, (int)args[2]!, (int)args[3]!, (int)args[4]!), (byte[])args[5]!);
                case nameof(IDesktopIntegration.WaitForScreen): return null;
                case nameof(IDesktopIntegration.OpenUrl): Opened.Add((string)args![0]!); return null;
                case nameof(IDesktopIntegration.RevealFile): Opened.Add("in folder: " + args![0]); return null;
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
        public Point Center(Control control) => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        public bool InRegion(Point point) => desktop.Region.Any(r =>
            point.X >= r.Left && point.X < r.Right && point.Y >= r.Top && point.Y < r.Bottom);

        public void IsOnScreen() => Assert.True(Screen.Contains(Rect.TopLeft) && Rect.Right <= Screen.Right && Rect.Bottom <= Screen.Bottom, $"{Rect} on {Screen}");
        public async Task Look() { window.UpdateView(); await Drawn(); }
        public async Task Point((int, int) at) { Cursor = at; await Look(); }
        public async Task Leave()
        {
            // A view that was asked for stays until the mouse has been on it.
            if (vm.IsExpanded) await Point((Rect.Center.X, Rect.Center.Y));
            // The mouse takes the tip of the button under it along.
            window.MouseMove(new Point(-50, -50));
            // Far from the view, wherever that is.
            await Point((Screen.Width / 2, PetAt.Y < Screen.Height / 2 ? Screen.Height - 5 : 5));
            for (var i = 0; i < 100 && vm.IsContentVisible; i++) { await Task.Delay(20); window.UpdateView(); }
            await Drawn();
            Assert.False(vm.IsContentVisible);
        }
        /// <summary>Drag the pet there, by its middle.</summary>
        public async Task Put(int x, int y)
        {
            await Drag(Pet, new Point(46, 50), (Screen.Width / 2, Screen.Height / 2), (x, y));
            await Leave();
        }
        /// <summary>Press on a control, move the mouse on the screen in steps, and let go.</summary>
        public Task Drag(Control grip, Point on, params (int X, int Y)[] to) => Drag(grip, on, to, null);
        /// <param name="look">After each step.</param>
        public async Task Drag(Control grip, Point on, (int X, int Y)[] to, Action? look, bool onScreen = true)
        {
            // A click goes to what was drawn last, and the pet has another place in the window with another view.
            bool OnGrip(object? hit) => hit is Visual visual && (visual == grip || grip.IsVisualAncestorOf(visual));
            // Even then a press can still go to the picture before that one, so make sure that it arrived.
            var arrived = false;
            void Pressed(object? sender, PointerPressedEventArgs e) => arrived = OnGrip(e.Source);
            window.AddHandler(InputElement.PointerPressedEvent, Pressed, RoutingStrategies.Tunnel);
            for (var i = 0; i < 10 && !arrived; i++)
            {
                await Until(() => OnGrip(window.InputHitTest(grip.TranslatePoint(on, window)!.Value)));
                var start = grip.PointToScreen(on);
                Cursor = (start.X, start.Y);
                window.MouseDown(grip.TranslatePoint(on, window)!.Value, MouseButton.Left);
                if (arrived) break;
                window.MouseUp(grip.TranslatePoint(on, window)!.Value, MouseButton.Left);
                await Drawn();
            }
            window.RemoveHandler(InputElement.PointerPressedEvent, Pressed);
            Assert.True(arrived);
            foreach (var step in to)
            {
                Cursor = step;
                window.MouseMove(grip.TranslatePoint(on, window)!.Value);
                // The view follows the mouse at once, so a step needs a drawn picture and no time.
                for (var frame = 0; frame < 2; frame++)
                {
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                }
                Dispatcher.UIThread.RunJobs();
                if (onScreen) IsOnScreen();
                look?.Invoke();
            }
            window.MouseUp(grip.TranslatePoint(on, window)!.Value, MouseButton.Left);
            await Drawn();
        }
    }

    /// <param name="right">The pet is in the rightmost quarter of the screen.</param>
    /// <param name="top">It is near the top.</param>
    private Task OnStage(Func<Stage, Task> test, bool right = false, List<int>? geometry = null, bool top = false, bool wasOnRight = false, int petHeight = 100,
        Func<PlatformServices, PlatformServices>? change = null)
    {
        var desktop = (FakeDesktop)DispatchProxy.Create<IDesktopIntegration, FakeDesktop>();
        return Run(async (host, vm, _) =>
        {
            host.Settings.PetWasOnRight = wasOnRight;
            host.Settings.PetHeight = petHeight;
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
                if (geometry == null && (right || top)) await stage.Put(stage.Screen.Width * (right ? 7 : 2) / 8, top ? 80 : stage.Screen.Height - 100);
                await test(stage);
            }
            finally { vm.ComposerText = ""; window.Close(); }
        }, services =>
        {
            desktop.Real = services.Desktop;
            services = services with { Desktop = (IDesktopIntegration)(object)desktop };
            return change?.Invoke(services) ?? services;
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task ThePetStaysWhileTheViewsOpenBesideIt(bool right, bool top) => OnStage(async s =>
    {
        var pet = s.PetAt;
        // The pet is alone, in a window that is hardly larger.
        Assert.Equal(92, s.Window.Bounds.Width);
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
        // More text makes it taller, away from the pet, and the pet stays.
        var before = s.Rect;
        s.Vm.Prompt = "Question";
        s.Vm.ReplyText = string.Join("\n\n", Enumerable.Range(1, 60).Select(i => $"Line {i}"));
        await Drawn();
        Assert.Equal(pet, s.PetAt);
        Assert.True(s.Rect.Height > before.Height + 50);
        Assert.Equal(top ? before.Y : before.Bottom, top ? s.Rect.Y : s.Rect.Bottom);
        Assert.Equal(top, s.Rect.Bottom > pet.Y + 200);
        s.IsOnScreen();

        // The edge away from the pet sets the height.
        var grip = s.Window.FindControl<Border>("TopGrip")!;
        var from = grip.TranslatePoint(new Point(40, 4), s.Window)!.Value;
        Assert.InRange(from.Y, top ? s.Window.Bounds.Height - 30 : 0, top ? s.Window.Bounds.Height : 30);
        var height = s.Window.FindControl<Grid>("Root")!.Bounds.Height;
        s.Window.MouseDown(from, MouseButton.Left);
        s.Window.MouseMove(new Point(from.X, from.Y + (top ? -40 : 40)));
        Assert.Equal(height - 40, s.Window.FindControl<Grid>("Root")!.MaxHeight, 1.0);
        s.Window.MouseUp(new Point(from.X, from.Y + (top ? -40 : 40)), MouseButton.Left);
        await Drawn();
        Assert.Equal(pet, s.PetAt);
        await s.Leave();
        Assert.Equal(pet, s.PetAt);

        // A click on the pet does the same.
        await s.Drag(s.Pet, new Point(40, 50));
        Assert.True(s.Vm.IsExpanded);
        Assert.Equal(pet, s.PetAt);
    }, right, top: top);

    [Fact]
    public Task ThePetCanBeAnywhereAndNoViewMovesIt() => OnStage(async s =>
    {
        var screen = s.Screen;
        s.Vm.Prompt = "Question";
        s.Vm.ReplyText = string.Join("\n\n", Enumerable.Range(1, 60).Select(i => $"Line {i}"));
        foreach (var (x, y) in new[] { (-400, -400), (screen.Right + 400, -400), (screen.Right + 400, screen.Bottom + 400), (-400, screen.Bottom + 400), (screen.Width / 2 + 60, -400), (-400, screen.Height / 3), (screen.Width / 3, screen.Bottom - 80) })
        {
            // Hovering shows the small view, and the pet is dragged out of it.
            var at = s.PetAt;
            await s.Point((at.X + 40, at.Y + 50));
            await s.Drag(s.Pet, new Point(40, 50), (screen.Width / 2, screen.Height / 2), (x, y));
            await s.Leave();
            s.IsOnScreen();
            var home = s.PetAt;
            // It gets all the way to the edges.
            if (x < 0) Assert.Equal((0, 0), (s.Rect.X, home.X));
            if (x > screen.Right) Assert.Equal((screen.Right, screen.Right - 92), (s.Rect.Right, home.X));
            if (y < 0) Assert.Equal(0, s.Rect.Y);
            if (y > screen.Bottom) Assert.Equal(screen.Bottom, s.Rect.Bottom);

            await s.Point((home.X + 40, home.Y + 50));
            Assert.True(s.Vm.IsSmallView);
            s.IsOnScreen();
            Assert.Equal(home, s.PetAt);
            s.Window.ShowFull();
            await Drawn();
            Assert.True(s.Vm.IsExpanded);
            s.IsOnScreen();
            Assert.Equal(home, s.PetAt);
            Assert.Equal(home.X + 46 > screen.Width * 3 / 4, s.Panel.PointToScreen(default).X < home.X);
            await s.Leave();
            Assert.Equal(home, s.PetAt);
        }
    });

    [Fact]
    public Task AnOpenViewKeepsItsSideUntilItCloses() => OnStage(async s =>
    {
        s.Vm.ComposerText = "Draft"; // Keeps the full view open.
        s.Window.ShowFull();
        await Drawn();
        // Narrow, so that the pet at its left gets into the rightmost quarter of the screen.
        s.Window.Width = s.Window.MinWidth;
        await Drawn();
        var header = s.Window.FindControl<Grid>("Header")!;
        await s.Drag(header, new Point(1, 1), (s.Screen.Width - 200, 100), (s.Screen.Right + 500, -500));
        // The window is in the corner, and the pet is still at its lower left.
        Assert.Equal((s.Screen.Right, 0), (s.Rect.Right, s.Rect.Y));
        var pet = s.PetAt;
        Assert.True(s.Panel.PointToScreen(default).X > pet.X);
        s.Vm.ComposerText = "";
        await s.Leave();
        Assert.Equal(pet, s.PetAt);
        // Now with the pet where the drag left it.
        await s.Point((pet.X + 40, pet.Y + 50));
        Assert.Equal(pet, s.PetAt);
        Assert.True(pet.X + 46 > s.Screen.Width * 3 / 4);
        Assert.True(s.Panel.PointToScreen(default).X < pet.X);
    });

    [Theory]
    [InlineData(1, "running-right", "running-left")]
    [InlineData(-1, "running-left", "running-right")]
    public Task PetTurnsBeforeCrossingTheDragOrigin(int sign, string forward, string reverse) => OnStage(async s =>
    {
        var pet = Assert.IsType<Skyreach.App.Controls.PetSprite>(s.Pet);
        var grab = new Point(46, 50);
        var start = pet.PointToScreen(grab);
        var seen = new List<string?>();
        await s.Drag(pet, grab,
            [(start.X + sign * 80, start.Y), (start.X + sign * 50, start.Y),
             (start.X + sign * 50, start.Y - 20), (start.X + sign * 60, start.Y - 20)],
            () => seen.Add(pet.DragAnimation));
        Assert.Equal([forward, reverse, reverse, forward], seen);
        Assert.Null(pet.DragAnimation);
    });

    [Fact]
    public Task RestoredMaximumPetFitsAtTheTopRightWithEitherView() => OnStage(async s =>
    {
        Assert.Equal(new Size(294, 320), s.Pet.Bounds.Size);
        var home = s.PetAt;
        await s.Point((home.X + 147, home.Y + 160));
        Assert.True(s.Vm.IsSmallView);
        Assert.Equal(home, s.PetAt);
        Assert.True(s.Panel.PointToScreen(default).X < home.X);
        s.IsOnScreen();
        await OpenLongView(s);
        Assert.Equal(home, s.PetAt);
        Assert.True(s.Panel.Bounds.Width >= 428);
        s.IsOnScreen();
    }, right: true, top: true, petHeight: 320);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task ExpandedRegionLeavesTheEmptyPartOfThePetColumnFree(bool right, bool top) => OnStage(async s =>
    {
        Assert.Single(s.Desktop.Region);
        await OpenLongView(s);
        var pet = s.Center(s.Pet);
        var gap = new Point(pet.X, top ? s.Window.Bounds.Height - 40 : 40);
        Assert.False(s.InRegion(gap));
        Assert.True(s.InRegion(pet));
        Assert.True(s.InRegion(s.Center(s.Window.FindControl<Button>("SettingsButton")!)));
        foreach (var name in new[] { "TopGrip", "CornerGrip", "ResizeGrip" })
        {
            var grip = s.Window.FindControl<Border>(name)!;
            var edge = grip.TranslatePoint(new Point(right ? 1 : grip.Bounds.Width - 1, top ? grip.Bounds.Height - 1 : 1), s.Window)!.Value;
            Assert.True(s.InRegion(edge), name);
        }
    }, right, top: top);

    [Fact]
    public Task ReadingRegionFollowsTheSubtitleInsideTheWideWindow() => OnStage(async s =>
    {
        s.Vm.Prompt = "Question";
        s.Vm.IsReading = true;
        s.Vm.SpokenText = string.Join(" ", Enumerable.Repeat("These are the spoken words.", 20));
        s.Vm.SpokenCharacters = 5;
        await s.Point((s.PetAt.X + 40, s.PetAt.Y + 50));
        Assert.True(s.Vm.IsSmallView);
        var subtitle = s.Window.FindControl<ScrollViewer>("Subtitle")!;
        Assert.True(s.InRegion(s.Center(subtitle)));
        Assert.True(s.InRegion(s.Center(s.Pet)));
        var width = s.Window.Bounds.Width;
        var gap = new Point(width - 80, s.Center(s.Panel).Y);
        Assert.False(s.InRegion(gap));

        s.Vm.SpokenCharacters = s.Vm.SpokenText.Length;
        await Drawn();
        Assert.Equal(width, s.Window.Bounds.Width);
        Assert.True(s.InRegion(gap));
        Assert.True(s.InRegion(s.Center(subtitle)));
        s.Vm.SpokenCharacters = 5;
        await Drawn();
        Assert.False(s.InRegion(gap));
    });

    [Fact]
    public Task WheelZoomsOnlyThePetAndKeepsItsHitAreaInSync() => OnStage(async s =>
    {
        async Task Wheel(int direction, int count)
        {
            for (var i = 0; i < count; i++)
            {
                var center = s.Pet.TranslatePoint(new Point(s.Pet.Bounds.Width / 2, s.Pet.Bounds.Height / 2), s.Window)!.Value;
                await Until(() => s.Window.InputHitTest(center) == s.Pet);
                s.Window.MouseWheel(center, new Vector(0, direction));
                await Drawn();
            }
        }

        await Wheel(1, 1);
        Assert.Equal(110, s.Pet.Bounds.Height);
        await Wheel(1, 22);
        Assert.Equal(new Size(294, 320), s.Pet.Bounds.Size);
        Assert.Equal(new Size(294, 334), s.Window.Bounds.Size);
        Assert.Same(s.Pet, s.Window.InputHitTest(new Point(280, 300)));
        Assert.True(s.InRegion(new Point(280, 300)));
        s.IsOnScreen();
        await Until(() => s.Host.Settings.PetHeight == 320);

        await OpenLongView(s);
        Assert.True(s.Panel.Bounds.Width >= 428);
        s.IsOnScreen();
        await Wheel(-1, 1);
        Assert.Equal(310, s.Pet.Height);
        await Wheel(1, 2);
        Assert.Equal(320, s.Pet.Height);
        Assert.True(s.Panel.Bounds.Width >= 428);
        s.IsOnScreen();
        await Wheel(-1, 26);
        Assert.Equal(new Size(64, 70), s.Pet.Bounds.Size);
        Assert.NotSame(s.Pet, s.Window.InputHitTest(s.Pet.TranslatePoint(new Point(85, 40), s.Window)!.Value));
        var scroll = s.Window.FindControl<ScrollViewer>("ReplyScroller")!;
        scroll.ScrollToEnd();
        await Drawn();
        var offset = scroll.Offset.Y;
        s.Window.MouseWheel(scroll.TranslatePoint(new Point(30, 30), s.Window)!.Value, new Vector(0, 1));
        await Drawn();
        Assert.True(scroll.Offset.Y < offset);
        Assert.Equal(70, s.Pet.Height);
        s.Vm.ComposerText = "";
        await s.Leave();
        Assert.Equal(64, s.Window.Bounds.Width);
        await Until(() => s.Host.Settings.PetHeight == 70);
    });

    /// <summary>A long conversation that stays open, and what must never happen while the pet is dragged.</summary>
    private static async Task<Func<int>> OpenLongView(Stage s)
    {
        s.Vm.ComposerText = "Draft"; // Keeps the full view open.
        s.Vm.Prompt = "Question";
        s.Vm.ReplyText = string.Join("\n\n", Enumerable.Range(1, 60).Select(i => $"Line {i}"));
        s.Window.ShowFull();
        await Drawn();
        var changes = 0;
        s.Vm.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(s.Vm.IsExpanded) or nameof(s.Vm.IsContentVisible)) changes++; };
        return () => changes;
    }

    /// <summary>Where the window with the pet alone would be for a mouse on the middle of the pet, and with it the pet.</summary>
    private static PixelPoint PetFor(Stage s, int x, int y) =>
        new(Math.Clamp(x - 46, 0, s.Screen.Right - 92), Math.Clamp(y - 54, 0, s.Screen.Bottom - 114) + 4);

    [Fact]
    public Task TheWholeViewComesAlongWithThePetToEveryPlace() => OnStage(async s =>
    {
        var changes = await OpenLongView(s);
        var (w, h) = (s.Screen.Width, s.Screen.Height);
        foreach (var (x, y) in new[] { (w / 2, h / 2), (-300, h / 2), (w + 300, h / 2), (w / 2, -300), (w / 2, h + 300), (-300, -300), (w + 300, -300), (w + 300, h + 300), (-300, h + 300), (w / 2, h / 2) })
        {
            var from = s.PetAt;
            var steps = Enumerable.Range(1, 8).Select(i => (from.X + 46 + (x - from.X - 46) * i / 8, from.Y + 50 + (y - from.Y - 50) * i / 8)).ToArray();
            await s.Drag(s.Pet, new Point(46, 50), steps, () =>
            {
                Assert.True(s.Vm.IsExpanded && s.Panel.IsEffectivelyVisible && s.Window.Bounds.Width >= 520);
                Assert.Equal(PetFor(s, s.Cursor.X, s.Cursor.Y), s.PetAt);
            });
            // Nothing jumps after the release, and the view is where it opens at this place.
            var (rect, pet) = (s.Rect, s.PetAt);
            s.IsOnScreen();
            await Task.Delay(100);
            await Drawn();
            Assert.Equal((rect, pet), (s.Rect, s.PetAt));
            Assert.Equal(PetFor(s, x, y), pet);
            Assert.Equal(pet.X + 46 > w * 3 / 4, s.Panel.PointToScreen(default).X < pet.X);
            Assert.Equal(0, changes());
        }
        // It closes and opens again at the same place.
        var last = s.Rect;
        s.Vm.ComposerText = "";
        await s.Leave();
        s.Window.ShowFull();
        await Drawn();
        Assert.Equal(last.X, s.Rect.X);
        Assert.Equal(last.Bottom, s.Rect.Bottom);
    });

    [Fact]
    public Task AShakingHandDoesNotFlipTheDraggedView() => OnStage(async s =>
    {
        await OpenLongView(s);
        s.Window.Width = s.Window.MinWidth;
        await Drawn();
        var (limit, y) = (s.Screen.Width * 3 / 4, s.Screen.Height - 200);
        var sides = new List<bool>();
        void Note() => sides.Add(s.Panel.PointToScreen(default).X < s.PetAt.X);
        await s.Drag(s.Pet, new Point(46, 50), [(limit - 200, y), (limit - 10, y), (limit + 40, y), (limit - 10, y), (limit + 10, y), (limit - 10, y), (limit - 60, y), (limit - 10, y)], Note);
        Assert.Equal([false, false, true, true, true, true, false, false], sides);
        // A wider view changes its side before it would get narrower, and keeps its width.
        s.Window.Width = 900;
        await Drawn();
        sides.Clear();
        await s.Drag(s.Pet, new Point(46, 50), [(s.Screen.Width / 2, y), (limit - 300, y), (limit - 100, y)], () => { Note(); Assert.Equal(900, s.Window.Bounds.Width); });
        Assert.Equal([false, true, true], sides);
    });

    [Fact]
    public Task TheNewPictureIsThereBeforeTheWindowJumps() => OnStage(async s =>
    {
        await OpenLongView(s);
        s.Window.Width = s.Window.MinWidth;
        await Drawn();
        var y = s.Screen.Height - 200;
        var order = new List<string>();
        s.Desktop.Drawing = () => order.Add("picture");
        s.Window.PositionChanged += (_, _) => order.Add("place");
        var limit = s.Screen.Width * 3 / 4;
        await s.Drag(s.Pet, new Point(46, 50), [(limit - 200, y), (limit - 100, y), (limit + 100, y)], () => { if (s.Cursor.X != limit + 100) order.Clear(); });
        Assert.Equal(["picture", "place"], order.Take(2));
        Assert.Single(order, "place");
    });

    private sealed class Ending(Action end) : IDisposable { public void Dispose() => end(); }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task APictureOfThePetStandsAtItsPlaceWhileTheViewsComeAndGo(bool right, bool top) => OnStage(async s =>
    {
        var home = s.PetAt;
        var root = s.Window.FindControl<Grid>("Root")!;
        var steps = new List<string>();
        s.Desktop.Holding = (rect, pixels) =>
        {
            Assert.Equal(new PixelRect(home, new PixelSize(92, 100)), rect);
            Assert.Contains(pixels, b => b != 0);
            steps.Add("held");
            return new Ending(() => steps.Add("released"));
        };
        s.Desktop.Drawing = () => steps.Add(root.Opacity == 0 ? "empty" : "view");
        async Task Changes(Func<Task> go)
        {
            steps.Clear();
            await go();
            // The full view can close by way of the small one.
            Assert.NotEmpty(steps);
            Assert.All(steps.Chunk(4), step => Assert.Equal(["held", "empty", "view", "released"], step));
            Assert.Equal(1, root.Opacity);
            Assert.Equal(home, s.PetAt);
        }
        for (var i = 0; i < 4; i++)
        {
            await Changes(() => s.Point((home.X + 40, home.Y + 50)));
            Assert.True(s.Vm.IsSmallView);
            // The mouse moves on the pet, and nothing changes.
            steps.Clear();
            await s.Point((home.X + 45, home.Y + 55));
            Assert.Empty(steps);
            if (i % 2 == 1)
            {
                var beside = s.Panel.PointToScreen(new Point(right ? 0 : s.Panel.Bounds.Width, 40));
                await Changes(() => s.Point((beside.X + (right ? -8 : 8), beside.Y)));
                Assert.True(s.Vm.IsExpanded);
            }
            await Changes(s.Leave);
            Assert.Equal(92, s.Window.Bounds.Width);
        }
    }, right, top: top);

    [Fact]
    public Task TheEndOfALongAnswerStaysInViewWithLessRoom() => OnStage(async s =>
    {
        // On a tall desktop both positions have room for the maximum expanded height.
        const int bottom = 900;
        ChangedScreen.Set(s.Window, new PixelRect(0, 0, s.Screen.Width, bottom));
        s.Window.FollowScreens();
        s.Host.Settings.ExpandedReplyHeight = 632;
        await OpenLongView(s);
        var scroller = s.Window.FindControl<ScrollViewer>("ReplyScroller")!;
        var x = s.Screen.Width / 2;
        await s.Drag(s.Pet, new Point(46, 50), (x, bottom - 60));
        scroller.ScrollToEnd();
        await Drawn();
        var height = s.Rect.Height;
        await s.Drag(s.Pet, new Point(46, 50), [(x, bottom - 200), (x, bottom - 440)], () => Assert.Equal(scroller.Extent.Height - scroller.Viewport.Height, scroller.Offset.Y, 1.0));
        Assert.True(s.Rect.Height < height - 200);
    });

    [Fact]
    public Task TextThatArrivesWhileThePetIsHeldDoesNotMoveThePet() => OnStage(async s =>
    {
        await OpenLongView(s);
        s.Vm.ReplyText = "Short";
        await Drawn();
        var at = (s.Screen.Width / 2, s.Screen.Height - 200);
        var held = false;
        await s.Drag(s.Pet, new Point(46, 50), [(s.Screen.Width / 2, s.Screen.Height / 2), at, at], () =>
        {
            Assert.Equal(PetFor(s, s.Cursor.X, s.Cursor.Y), s.PetAt);
            if (s.Cursor != at || held) return;
            held = true;
            s.Vm.ReplyText = string.Join("\n\n", Enumerable.Range(1, 60).Select(i => $"Line {i}"));
        });
        Assert.Equal(PetFor(s, at.Item1, at.Item2), s.PetAt);
        s.IsOnScreen();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ThePetIsDraggedAloneWithoutTheFullView(bool small) => OnStage(async s =>
    {
        if (small) await s.Point((s.PetAt.X + 40, s.PetAt.Y + 50));
        Assert.Equal(small, s.Vm.IsSmallView);
        var (w, h) = (s.Screen.Width, s.Screen.Height);
        await s.Drag(s.Pet, new Point(46, 50), [(w / 2, h / 2), (-300, h / 2), (w + 300, -300), (w / 2, h + 300)], () =>
        {
            Assert.False(s.Vm.IsContentVisible);
            Assert.Equal((92.0, 114.0), (s.Window.Bounds.Width, s.Window.Bounds.Height));
            Assert.Equal(PetFor(s, s.Cursor.X, s.Cursor.Y), s.PetAt);
        });
        Assert.False(s.Vm.IsExpanded);
    });

    /// <summary>What a window knows about its screens, with one more at the right of the only one in these tests.</summary>
    public class TwoScreens : DispatchProxy
    {
        private object _real = null!;
        private Avalonia.Platform.Screen[] _all = [];

        public static PixelRect AddTo(Window window)
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var field = typeof(Screens).GetFields(any).Single(f => f.FieldType.Name == "IScreenImpl");
            var first = window.Screens.Primary!;
            var second = (Avalonia.Platform.Screen)Activator.CreateInstance(first.GetType(), 2)!;
            var bounds = new PixelRect(first.Bounds.Right, 200, 1600, 1000);
            foreach (var (name, value) in new (string, object)[] { ("Bounds", bounds), ("WorkingArea", bounds), ("IsPrimary", false) })
                typeof(Avalonia.Platform.Screen).GetProperty(name, any)!.GetSetMethod(true)!.Invoke(second, [value]);
            var proxy = Create(field.FieldType, typeof(TwoScreens));
            ((TwoScreens)proxy)._real = field.GetValue(window.Screens)!;
            ((TwoScreens)proxy)._all = [first, second];
            field.SetValue(window.Screens, proxy);
            return bounds;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "get_AllScreens" => _all,
            "get_ScreenCount" => _all.Length,
            _ => method.Invoke(_real, args)
        };
    }

    [Fact]
    public Task TheWholeViewComesAlongToAnotherScreen() => OnStage(async s =>
    {
        await OpenLongView(s);
        var first = s.Screen;
        var second = TwoScreens.AddTo(s.Window);
        Assert.Equal(2, s.Window.Screens.All.Count);
        foreach (var (x, y) in new[] { (second.X + 800, 700), (second.Right + 300, second.Bottom + 300), (second.Right + 300, -300), (second.X + 5, 700), (first.Width - 5, 700), (first.Width / 2, 700) })
        {
            var from = s.PetAt;
            var on = x >= second.X ? second : first;
            var steps = Enumerable.Range(1, 6).Select(i => (from.X + 46 + (x - from.X - 46) * i / 6, from.Y + 50 + (y - from.Y - 50) * i / 6)).ToArray();
            await s.Drag(s.Pet, new Point(46, 50), steps, () =>
            {
                Assert.True(s.Vm.IsExpanded);
                // All of it is on the screen with the mouse.
                var screen = s.Cursor.X >= second.X ? second : first;
                Assert.True(s.Rect.X >= screen.X && s.Rect.Y >= screen.Y && s.Rect.Right <= screen.Right && s.Rect.Bottom <= screen.Bottom, $"{s.Rect} on {screen}");
            }, onScreen: false);
            Assert.Equal(new PixelPoint(Math.Clamp(x - 46, on.X, on.Right - 92), Math.Clamp(y - 54, on.Y, on.Bottom - 114) + 4), s.PetAt);
        }
    });

    [Fact]
    public Task ALockedOverlayStaysWhenThePetIsDragged() => OnStage(async s =>
    {
        await OpenLongView(s);
        s.Vm.IsLocked = true;
        var before = s.Rect;
        await s.Drag(s.Pet, new Point(46, 50), (s.Screen.Width / 2, 400), (50, 50));
        Assert.Equal(before, s.Rect);
        Assert.True(s.Vm.IsExpanded);
    });

    [Fact]
    public Task TheViewsOpenToTheRightUntilThePetIsPastThreeQuartersOfTheScreen() => OnStage(async s =>
    {
        var limit = s.Screen.Width * 3 / 4;
        foreach (var (middle, right) in new[] { (s.Screen.Width / 2 + 60, false), (limit - 3, false), (limit, false), (limit + 3, true), (limit - 3, false) })
        {
            await s.Put(middle, s.Screen.Height - 100);
            var pet = s.PetAt;
            Assert.Equal(middle, pet.X + 46);
            await s.Point((pet.X + 40, pet.Y + 50));
            Assert.True(s.Vm.IsSmallView);
            Assert.Equal(right, s.Panel.PointToScreen(default).X < pet.X);
            s.Window.ShowFull();
            await Drawn();
            Assert.True(s.Vm.IsExpanded);
            Assert.Equal(right, s.Panel.PointToScreen(default).X < pet.X);
            // The narrowest view still fits on this screen, so the pet did not have to make room.
            Assert.Equal(pet, s.PetAt);
            s.IsOnScreen();
            await s.Leave();
            Assert.Equal(pet, s.PetAt);
        }
    });

    [Fact]
    public Task AWideViewIsNarrowerWhereItHasLessRoomAndKeepsItsWidth() => OnStage(async s =>
    {
        s.Window.ShowFull();
        await Drawn();
        s.Window.Width = 1400;
        await Drawn();
        await s.Leave();
        await s.Put(s.Screen.Width / 2 - 60, s.Screen.Height - 100);
        var pet = s.PetAt;
        s.Window.ShowFull();
        await Drawn();
        Assert.Equal(pet, s.PetAt);
        Assert.InRange(s.Window.Width, s.Window.MinWidth, s.Screen.Width / 2 + 120);
        await s.Leave();
        await Until(() => s.Host.Settings.WindowGeometry is [_, _, 1400, _]);
    });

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
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TheSavedPlaceComesBackAndIsMovedOntoTheScreen(bool right, bool top)
    {
        List<int> saved = [];
        var pet = new PixelPoint();
        await OnStage(async s =>
        {
            pet = s.PetAt;
            await Until(() => s.Host.Settings.WindowGeometry.Count == 4);
            await Task.Delay(700);
            saved = [.. s.Host.Settings.WindowGeometry];
            // Saving with an open view tells the same place.
            s.Window.ShowFull();
            await Task.Delay(700);
            await Drawn();
            var open = s.Host.Settings.WindowGeometry;
            Assert.Equal((saved[0], saved[1] + saved[3], saved[2]), (open[0], open[1] + open[3], open[2]));
        }, right, top: top);
        await OnStage(s => { Assert.Equal(pet, s.PetAt); return Task.CompletedTask; }, geometry: saved);
        // From a screen that is gone.
        foreach (var x in new[] { -9000, 9000 })
            await OnStage(s => { s.IsOnScreen(); Assert.Equal(x < 0 ? s.Screen.X : s.Screen.Right, x < 0 ? s.Rect.X : s.Rect.Right); return Task.CompletedTask; }, geometry: [x, x, 700, 300]);
    }

    [Theory]
    [InlineData(false, 200)]
    [InlineData(true, 200 + 700 - 92)]
    public Task ThePlaceFromTheOldSettingIsWhereThePetWas(bool wasOnRight, int x) => OnStage(async s =>
    {
        Assert.Equal(x, s.PetAt.X);
        Assert.False(s.Host.Settings.PetWasOnRight);
        // It is saved in the new way at once, so the next start does not need the old setting.
        await Until(() => s.Host.Settings.WindowGeometry[0] == x);
    }, geometry: [200, 300, 700, 300], wasOnRight: wasOnRight);

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public Task ExplicitMinimizeOnlyReturnsOnManualRestore(bool idle, bool pinned) => OnStage(async s =>
    {
        s.Window.ShowFull();
        s.Vm.AutoHide = idle;
        s.Vm.KeepExpanded = pinned;
        var mic = s.Vm.FreeMicOn;
        var viewer = new Window();
        s.Window.TrackViewer(viewer);
        viewer.Show();
        for (var cycle = 0; cycle < 2; cycle++)
        {
            if (cycle == 1) s.Vm.IsExpanded = false;
            if (cycle == 0)
            {
                await Drawn();
                var minimize = s.Window.FindControl<Button>("MinimizeButton")!;
                Click(s.Window, minimize, new Rect(minimize.Bounds.Size).Center);
            }
            else s.Window.MinimizeOverlay();
            Assert.False(viewer.IsVisible);
            var raised = s.Desktop.Raised;
            s.Vm.Prompt = "New message";
            s.Vm.IsReading = true;
            s.Vm.PendingAudio = [1, 2];
            s.Vm.ShowTaskList([Task_("wait", AgentTaskStage.NeedsUser, "Pending action")], Now);
            s.Vm.SpokenText = "Synthetic reply";
            s.Vm.SpokenCharacters = 3;
            s.Front = 9;
            s.Desktop.Covered = true;
            s.Window.Reveal();
            await s.Look();
            await s.Look();
            Assert.True(s.Window.ShowInTaskbar && s.Vm.MinimizedToTaskbar);
            Assert.Equal(WindowState.Minimized, s.Window.WindowState);
            Assert.Equal(raised, s.Desktop.Raised);
            Assert.Equal((idle, pinned, mic), (s.Vm.AutoHide, s.Vm.KeepExpanded, s.Vm.FreeMicOn));
            if (cycle == 0)
            {
                s.Window.WindowState = WindowState.Normal;
                s.Window.WindowState = WindowState.Minimized;
            }
            else
            {
                s.Window.ShowFull();
                s.Window.ShowFull();
            }
            await Drawn();
            Assert.True(s.Vm.IsExpanded && s.Window.IsVisible);
            Assert.False(s.Vm.MinimizedToTaskbar || s.Window.ShowInTaskbar);
            Assert.Equal(WindowState.Normal, s.Window.WindowState);
            Assert.Equal("Synthetic reply", s.Vm.SpokenText);
            Assert.True(viewer.IsVisible && s.Vm.HasRecording && s.Vm.IsReading);
            Assert.Equal("Pending action", Assert.Single(s.Vm.ActiveTasks).Summary);
        }
        viewer.Close();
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

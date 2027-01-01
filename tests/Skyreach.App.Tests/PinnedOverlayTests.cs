using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.Views;
using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>The size of the pinned overlay and the share of the task list.</summary>
public partial class CompanionOverlayTests
{
    private static string Lines(int count) => string.Join("\n\n", Enumerable.Range(1, count).Select(i => $"Line {i}"));
    private static AgentTaskView[] Working(int count) => [.. Enumerable.Range(1, count).Select(i => Task_($"t{i}", AgentTaskStage.Working, $"Task {i} with a title", canStop: true))];
    private static AgentTaskView[] Finished(int count) => [.. Enumerable.Range(1, count).Select(i => Task_($"e{i}", AgentTaskStage.Completed, $"Finished {i}", ended: true))];

    private static Rect Part(Stage s, string name)
    {
        var control = s.Window.FindControl<Control>(name)!;
        return control.IsEffectivelyVisible ? new(control.TranslatePoint(default, s.Window)!.Value, control.Bounds.Size) : default;
    }

    private static async Task Pin(Stage s)
    {
        s.Window.ShowFull();
        await Drawn();
        Click(s.Window, s.Window.FindControl<Control>("PinButton")!, new Point(8, 8));
        await Drawn();
        Assert.True(s.Vm.KeepExpanded);
    }

    /// <summary>Nothing is cut off: the parts are one below the other inside the panel, and what does not fit scrolls.</summary>
    private static void AllIsReachable(Stage s, string step)
    {
        var (panel, chat, composer, input, list) = (Part(s, "Panel"), Part(s, "Conversation"), Part(s, "Composer"), Part(s, "Input"), Part(s, "TaskArea"));
        Assert.True(composer.Bottom <= panel.Bottom - 8 && input.Bottom <= composer.Bottom && input.Height >= 39, $"{step}: input {input}, composer {composer}, panel {panel}");
        var tools = Part(s, "ComposerTools");
        Assert.True(tools.Bottom <= composer.Bottom && tools.Height >= 28, $"{step}: tools {tools}, composer {composer}");
        Assert.True(chat.Height >= 30 && chat.Bottom <= composer.Y, $"{step}: chat {chat}, composer {composer}");
        if (Part(s, "NoticesScroller") is { Height: > 0 } notices) Assert.True(notices.Y >= chat.Bottom - 0.5 && notices.Bottom <= composer.Y + 0.5, $"{step}: notices {notices}, chat {chat}, composer {composer}");
        if (Part(s, "DraftAttachments") is { Height: > 0 } files) Assert.True(files.Height >= 38 && files.Y >= composer.Y && files.Bottom <= input.Y + 0.5, $"{step}: attachments {files}, input {input}");
        if (list.Height > 0) ChatKeepsItsShare(s, step);
        foreach (var name in new[] { "ActiveTaskList" })
        {
            if (Part(s, name) is not { Height: > 0 }) continue;
            // With very little room all of the tasks scroll as well.
            s.Window.FindControl<Control>(name)!.BringIntoView();
            s.Window.UpdateLayout();
            var part = Part(s, name);
            Assert.True(part.Height >= 28 && part.Y >= list.Y - 0.5 && part.Bottom <= list.Bottom + 0.5, $"{step}: {name} {part} in {list}");
        }
    }

    private static void ChatKeepsItsShare(Stage s, string step)
    {
        var (list, chat) = (Part(s, "TaskArea"), Part(s, "Conversation"));
        Assert.True(list.Bottom <= chat.Y + 0.5, $"{step}: list {list}, chat {chat}");
        Assert.True(chat.Height >= 30, $"{step}: list {list}, chat {chat}");
    }

    [Theory]
    [InlineData(false, false, 700)]
    [InlineData(true, false, 700)]
    [InlineData(false, true, 520)]
    [InlineData(true, true, 520)]
    public Task ThePinnedOverlayKeepsItsPlaceAndSize(bool right, bool top, int width) => OnStage(async s =>
    {
        var vm = s.Vm;
        s.Window.ShowFull();
        await Drawn();
        s.Window.Width = width;
        await Drawn();
        await Pin(s);
        var (before, pet, wrong) = (s.Rect, s.PetAt, new List<string>());
        async Task Step(string name, Action change)
        {
            change();
            await Drawn();
            await s.Look();
            if ((before, pet) != (s.Rect, s.PetAt)) wrong.Add($"{name}: {s.Rect}, pet {s.PetAt}");
            else AllIsReachable(s, name);
        }
        await Step("typing", () => vm.ComposerText = "D");
        await Step("more lines", () => vm.ComposerText = string.Join("\n", Enumerable.Range(1, 12).Select(i => $"Draft {i}")));
        await Step("attachments", () => { for (var i = 1; i <= 9; i++) vm.Attachments.Add(new(AttachmentKind.Text, $"Pasted text {i}", Text: "Words")); });
        await Step("a status", () => { vm.Status = "Something went wrong"; vm.StatusIsError = true; });
        await Step("a question", () => { vm.Prompt = "Question"; vm.ReplyText = "Line 1"; vm.IsReplyPending = true; });
        foreach (var count in new[] { 5, 60 }) await Step($"{count} lines", () => vm.ReplyText = Lines(count));
        var chat = s.Window.FindControl<ScrollViewer>("ReplyScroller")!;
        Assert.InRange(chat.Extent.Height - chat.Viewport.Height - chat.Offset.Y, -1, 1);
        foreach (var count in new[] { 1, 4, 25 }) await Step($"{count} tasks", () => vm.ShowTaskList([.. Working(count), .. Finished(8)], Now));
        await Step("finished tasks", () => vm.SelectedTab = TaskTab.Completed);
        Assert.InRange(chat.Extent.Height - chat.Viewport.Height - chat.Offset.Y, -1, 1);
        await Step("a sent message", () => { vm.ComposerText = ""; vm.Attachments.Clear(); vm.IsReplyPending = false; });
        vm.ReadTask = _ => new("Request", Lines(60), false, false);
        await Step("details", () => vm.ShowTaskCommand.Execute(vm.ActiveTasks[0]));
        // Someone who follows the progress still sees its end when a long draft takes some of the room.
        await Step("a draft below the details", () => vm.ComposerText = string.Join("\n", Enumerable.Repeat("Draft", 12)));
        var details = s.Window.FindControl<ScrollViewer>("TaskScroller")!;
        Assert.True(details.Offset.Y > 0 && details.Viewport.Height > 20);
        Assert.InRange(details.Extent.Height - details.Viewport.Height - details.Offset.Y, -1, 1);
        await Step("a short draft", () => vm.ComposerText = "D");
        await Step("the list again", () => vm.CloseTaskCommand.Execute(null));
        await Step("no tasks", () => vm.ShowTaskList([], Now));
        await Step("no status", () => { vm.Status = ""; vm.StatusIsError = false; });
        await Step("a new chat", () => (vm.Prompt, vm.ReplyText) = ("", ""));
        Assert.True(wrong.Count == 0, $"Pinned at {before}, pet {pet}, and then\n{string.Join('\n', wrong)}");
        // End the edit before exercising automatic fit. A draft holds the current height.
        vm.ComposerText = "";
        // Without the pin, a view that was opened on request closes after a while, unless the mouse is on it.
        await s.Point((s.Rect.Center.X, s.Rect.Center.Y));
        vm.KeepExpanded = false;
        (vm.Prompt, vm.ReplyText) = ("Question", Lines(60));
        await Drawn();
        Assert.True(s.Rect.Height > before.Height && s.PetAt == pet, $"{s.Rect} after {before}");
        vm.ReplyText = "Short";
        await Drawn();
        Assert.True(s.Rect.Height <= before.Height + 60, $"{s.Rect} after {before}, chat {Part(s, "Transcript")}, wanted {s.Window.FindControl<Control>("Transcript")!.DesiredSize}, editing {!vm.BoxIsEmpty}");
    }, right, top: top);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OnlyTheUserResizesThePinnedOverlay(bool top) => OnStage(async s =>
    {
        (s.Vm.Prompt, s.Vm.ReplyText) = ("Question", Lines(5));
        await Pin(s);
        var (before, pet) = (s.Rect, s.PetAt);
        var pulls = 0;
        async Task Pull(string name, int dx, int dy)
        {
            var grip = s.Window.FindControl<Border>(name)!;
            var from = grip.TranslatePoint(new Point(grip.Bounds.Width / 2, grip.Bounds.Height / 2), s.Window)!.Value;
            // Two presses at one place are a double click.
            if (name == "TopGrip") from += new Point(20 * ++pulls, 0);
            s.Window.MouseDown(from, MouseButton.Left);
            s.Window.MouseMove(new Point(from.X + dx, from.Y + dy));
            await Drawn();
            s.Window.MouseUp(new Point(from.X, from.Y), MouseButton.Left);
            await Drawn();
        }
        // Away from the pet is taller.
        await Pull("TopGrip", 0, top ? 90 : -90);
        Assert.Equal((before.Width, before.Height + 90, pet), (s.Rect.Width, s.Rect.Height, s.PetAt));
        await Pull("ResizeGrip", 60, 0);
        Assert.Equal((before.Width + 60, before.Height + 90, pet), (s.Rect.Width, s.Rect.Height, s.PetAt));
        await Pull("CornerGrip", -30, top ? -40 : 40);
        var chosen = new PixelSize(before.Width + 30, before.Height + 50);
        Assert.Equal((chosen, pet), (s.Rect.Size, s.PetAt));
        s.Vm.ShowTaskList(Working(20), Now);
        s.Vm.ReplyText = Lines(60);
        await Drawn();
        Assert.Equal((chosen, pet), (s.Rect.Size, s.PetAt));

        // It cannot get too small for the composer, and moving it keeps its size.
        await Pull("TopGrip", 0, top ? -2000 : 2000);
        s.Vm.ComposerText = string.Join("\n", Enumerable.Repeat("Draft", 12));
        await Drawn();
        AllIsReachable(s, "smallest");
        await Pull("TopGrip", 0, top ? 200 : -200);
        chosen = s.Rect.Size;
        await s.Drag(s.Window.FindControl<Grid>("Header")!, new Point(300, 1), [(s.Screen.Width / 2, s.Screen.Height / 2), (-3000, -3000), (6000, 6000), (s.Screen.Width / 2, 500)], () => Assert.Equal(chosen, s.Rect.Size));
        await s.Drag(s.Pet, new Point(46, 50), [(s.Screen.Width / 2, s.Screen.Height / 2), (40, 60), (s.Screen.Right - 20, 60), (s.Screen.Right - 20, s.Screen.Bottom - 20), (600, 700)], () => Assert.Equal(chosen, s.Rect.Size));
        Assert.Equal(chosen, s.Rect.Size);
        await Task.Delay(700);
        Assert.Equal((chosen.Width, chosen.Height), (s.Host.Settings.WindowGeometry[2], s.Host.Settings.WindowGeometry[3]));
        // A double click on the edge fits it to its content once.
        (s.Vm.ComposerText, s.Vm.ReplyText) = ("", "Short");
        s.Vm.ShowTaskList([], Now);
        await Drawn();
        Assert.Equal(chosen, s.Rect.Size);
        var edge = s.Window.FindControl<Border>("TopGrip")!.TranslatePoint(new Point(60, 4), s.Window)!.Value;
        for (var i = 0; i < 2; i++) { s.Window.MouseDown(edge, MouseButton.Left); s.Window.MouseUp(edge, MouseButton.Left); }
        await Drawn();
        var fitted = s.Rect.Size;
        Assert.Equal(600, fitted.Height);
        s.Vm.ReplyText = Lines(60);
        await Drawn();
        Assert.Equal(fitted, s.Rect.Size);
    }, top: top);

    [Fact]
    public Task EveryPinnedHeightSettlesWithAllOfItsParts() => OnStage(async s =>
    {
        s.Window.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        (s.Vm.Prompt, s.Vm.ReplyText) = ("Question", Lines(60));
        s.Vm.ComposerText = string.Join("\n", Enumerable.Repeat("Draft", 12));
        for (var i = 1; i <= 9; i++) s.Vm.Attachments.Add(new(AttachmentKind.Text, $"Pasted text {i}", Text: "Words"));
        (s.Vm.Status, s.Vm.StatusIsError) = ("Something went wrong", true);
        s.Vm.ShowTaskList([.. Working(20), .. Finished(8)], Now);
        s.Vm.SelectedTab = TaskTab.Completed;
        await Pin(s);
        var layouts = 0;
        s.Window.LayoutUpdated += (_, _) => layouts++;
        var grip = s.Window.FindControl<Border>("TopGrip")!;
        var heights = new List<int>();
        for (var i = 0; i < 24; i++)
        {
            var from = grip.TranslatePoint(new Point(20 + 20 * i, 4), s.Window)!.Value;
            s.Window.MouseDown(from, MouseButton.Left);
            s.Window.MouseMove(new Point(from.X, from.Y + (i == 0 ? 2000 : -27)));
            await Drawn();
            s.Window.MouseUp(from, MouseButton.Left);
            await Drawn();
            heights.Add(s.Rect.Height);
            AllIsReachable(s, $"{s.Rect.Height} high");
            await Drawn();
            layouts = 0;
            await Drawn();
            Assert.True(layouts < 10, $"{s.Rect.Height} high: {layouts} layouts without a change");
        }
        // The headless platform limits auto-sized windows to 1080 even on its taller screen.
        var limit = Math.Min(s.Screen.Height, 1080);
        Assert.Equal(Enumerable.Range(0, 24).Select(i => Math.Min(limit, heights[0] + 27 * i)), heights);
        Assert.True(heights[^1] > 860);
        Picture(s.Window, "tall-pinned");
    });

    [Fact]
    public async Task ThePinnedSizeIsThereAgainAfterARestart()
    {
        List<int> saved = [];
        PixelRect before = default;
        await OnStage(async s =>
        {
            (s.Vm.Prompt, s.Vm.ReplyText) = ("Question", Lines(14));
            await Pin(s);
            before = s.Rect;
            await Until(() => s.Host.Settings.WindowGeometry is [_, _, _, var h] && h == before.Height);
            saved = [.. s.Host.Settings.WindowGeometry];
        });
        await Run(async (host, vm, _) =>
        {
            (host.Settings.WindowGeometry, vm.KeepExpanded) = (saved, true);
            var window = new OverlayWindow(host, vm) { CursorSource = () => (5, 5), ForegroundSource = () => 0 };
            try
            {
                window.Show();
                await Drawn();
                Assert.True(vm.IsExpanded);
                Assert.Equal(before, new PixelRect(window.Position, PixelSize.FromSize(window.Bounds.Size, 1)));
                (vm.Prompt, vm.ReplyText) = ("Question", Lines(60));
                await Drawn();
                Assert.Equal(before, new PixelRect(window.Position, PixelSize.FromSize(window.Bounds.Size, 1)));
            }
            finally { window.Close(); }
        });
    }

    /// <summary>The only screen of these tests with another size.</summary>
    public class ChangedScreen : DispatchProxy
    {
        private object _real = null!;
        private Avalonia.Platform.Screen[] _all = [];

        public static void Set(Window window, PixelRect bounds)
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var field = typeof(Screens).GetFields(any).Single(f => f.FieldType.Name == "IScreenImpl");
            var screen = (Avalonia.Platform.Screen)Activator.CreateInstance(window.Screens.Primary!.GetType(), 2)!;
            foreach (var (name, value) in new (string, object)[] { ("Bounds", bounds), ("WorkingArea", bounds), ("IsPrimary", true) })
                typeof(Avalonia.Platform.Screen).GetProperty(name, any)!.GetSetMethod(true)!.Invoke(screen, [value]);
            var proxy = Create(field.FieldType, typeof(ChangedScreen));
            var old = field.GetValue(window.Screens)!;
            ((ChangedScreen)proxy)._real = old is ChangedScreen changed ? changed._real : old;
            ((ChangedScreen)proxy)._all = [screen];
            field.SetValue(window.Screens, proxy);
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "get_AllScreens" => _all,
            "get_ScreenCount" => 1,
            _ => method.Invoke(_real, args)
        };
    }

    [Fact]
    public Task ExpandedHeightMeasuresCardsAndProtectsTheComposer() => OnStage(async s =>
    {
        Assert.Equal(600, OverlayWindow.ExpandedHeight(0, 1080));
        Assert.Equal(400, OverlayWindow.ExpandedHeight(220, 1080));
        Assert.Equal(1440, OverlayWindow.ExpandedHeight(1440, 2160));
        Assert.Equal(1080, OverlayWindow.ExpandedHeight(1800, 1080));
        Assert.Equal(340, OverlayWindow.ExpandedHeight(600, 680 / 2.0));
        s.Window.ShowFull();
        s.Window.Width = 520;
        s.Vm.ShowTaskList(Working(10), Now);
        await Drawn();
        var list = s.Window.FindControl<ScrollViewer>("ActiveTaskList")!;
        var tabs = s.Window.FindControl<Panel>("TaskTabs")!;
        foreach (var (height, cap) in new[] { (400, 2), (519, 2), (520, 3), (639, 3), (640, 4), (759, 4), (760, 5), (860, 5) })
        {
            s.Host.Settings.ExpandedReplyHeight = height - 228;
            s.Window.FollowScreens();
            await Drawn();
            Assert.Equal(height, s.Rect.Height);
            Assert.Equal(cap, TaskRows.Cap(height));
            Assert.True(Math.Abs(list.Extent.Height * cap / 10 - list.Viewport.Height) <= 1,
                $"{height}: {cap} rows, extent {list.Extent}, viewport {list.Viewport}, tasks {Part(s, "TaskArea")}, chat {Part(s, "Conversation")}, composer {Part(s, "Composer")}");
            var tab = Assert.Single(tabs.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Classes.Contains("taskTab"));
            Assert.True(tab.Bounds.Width > 60 && tab.Bounds.Right <= tabs.Bounds.Width + 0.5);
            Assert.Equal("Running 10", Avalonia.Automation.AutomationProperties.GetName(tab));
            AllIsReachable(s, height.ToString());
        }

        s.Host.Settings.ExpandedReplyHeight = 292;
        s.Window.FollowScreens();
        await Drawn();
        foreach (var text in list.GetVisualDescendants().OfType<TextBlock>().Where(b => b.Classes.Contains("taskTitle") || b.Classes.Contains("taskState")))
            text.FontSize = 26;
        await Drawn();
        Assert.InRange(list.Viewport.Height, list.Extent.Height / 10 - 1, 2 * list.Extent.Height / 10 + 1);
        AllIsReachable(s, "large type");
        s.Vm.ComposerText = Lines(12);
        await Drawn();
        Assert.Equal(520, s.Rect.Height);
        AllIsReachable(s, "long draft");

        ChangedScreen.Set(s.Window, new PixelRect(0, 0, 700, 360));
        s.Window.FollowScreens();
        await Drawn();
        Assert.True(s.Rect.Height <= 360 && s.Rect.Y >= 0 && s.Rect.Bottom <= 360);
        AllIsReachable(s, "small work area");
    });

    [Fact]
    public Task ThePinnedOverlayStaysOnAScreenThatChanges() => OnStage(async s =>
    {
        var full = s.Screen;
        (s.Vm.Prompt, s.Vm.ReplyText) = ("Question", Lines(60));
        await Pin(s);
        var (before, pet) = (s.Rect, s.PetAt);
        var small = new PixelRect(0, 0, 640, 480);
        ChangedScreen.Set(s.Window, small);
        s.Window.FollowScreens();
        await Drawn();
        Assert.True(small.Contains(s.Rect.TopLeft) && s.Rect.Right <= small.Right && s.Rect.Bottom <= small.Bottom, $"{s.Rect} on {small}");
        s.Vm.ComposerText = string.Join("\n", Enumerable.Repeat("Draft", 12));
        s.Vm.ShowTaskList(Working(20), Now);
        await Drawn();
        AllIsReachable(s, "a small screen");
        // The size that the user chose is back with the screen.
        ChangedScreen.Set(s.Window, full);
        s.Window.FollowScreens();
        await Drawn();
        Assert.Equal(before.Size, s.Rect.Size);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ALongTaskListLeavesRoomForTheChat(bool pinned) => OnStage(async s =>
    {
        var vm = s.Vm;
        (vm.Prompt, vm.ReplyText) = ("Question", Lines(pinned ? 20 : 1));
        s.Window.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        // A test window does not get higher than 1080, although the screen is.
        await s.Put(s.Screen.Width / 3, 980);
        vm.ComposerText = "Draft"; // Keeps the full view open.
        s.Window.ShowFull();
        await Drawn();
        if (pinned) await Pin(s);
        var active = s.Window.FindControl<ScrollViewer>("ActiveTaskList")!;

        vm.ShowTaskList(Working(1), Now);
        await Drawn();
        Picture(s.Window, $"list-short-{(pinned ? "pinned" : "free")}");
        ChatKeepsItsShare(s, "short");
        // The divider is outside the scrolling rows. It only belongs to a visible task section.
        Assert.Equal(active.Extent.Height, active.Bounds.Height, 1.0);
        var divider = Part(s, "TaskDivider");
        Assert.Equal(1, divider.Height);
        Assert.True(divider.Y > Part(s, "ActiveTaskList").Bottom);
        Assert.True(divider.Bottom < Part(s, "Conversation").Y);
        Assert.InRange(Part(s, "Conversation").Y - Part(s, "ActiveTaskList").Bottom, 8, 18);

        foreach (var (name, open) in new[] { ("long", false), ("long-open", true) })
        {
            vm.ShowTaskList([.. Working(40), .. Finished(12)], Now);
            vm.SelectedTab = open ? TaskTab.Completed : TaskTab.Running;
            await Drawn();
            Picture(s.Window, $"list-{name}-{(pinned ? "pinned" : "free")}");
            ChatKeepsItsShare(s, name);
            Assert.True(active.Extent.Height > active.Viewport.Height + 100);
            active.ScrollToEnd();
            await Drawn();
            Assert.InRange(active.Extent.Height - active.Viewport.Height - active.Offset.Y, -1, 1);
            Assert.True(active.Offset.Y > 100);
            AllIsReachable(s, name);
            s.IsOnScreen();
            // It takes the room that it may have.
            var (list, chat) = (Part(s, "TaskArea"), Part(s, "Conversation"));
            Assert.InRange(active.Viewport.Height, 40, 310);
            Assert.True(chat.Height >= 120);
        }
        vm.SelectedTab = TaskTab.Running;
        vm.ShowTaskList([], Now);
        await Drawn();
        Assert.False(s.Window.FindControl<Control>("TaskTabs")!.IsEffectivelyVisible);
        Assert.False(s.Window.FindControl<Border>("TaskDivider")!.IsEffectivelyVisible);
        Assert.Equal(0, Part(s, "TaskArea").Height);
        Assert.True(vm.EmptyTab);
    });
}

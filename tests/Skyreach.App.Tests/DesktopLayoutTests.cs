using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.App.Tests;

/// <summary>Where the full view and the settings put things, in both languages and at both usual widths. Set SKYREACH_LOOK to a folder for the pictures.</summary>
public partial class CompanionOverlayTests
{
    private static string Say(string language, string zh, string en) => language == "zh" ? zh : en;

    private static Rect On(Visual control, Visual over) => new(control.TranslatePoint(default, over)!.Value, control.Bounds.Size);

    private static OverlayWindow Overlay(Skyreach.App.Services.AppHost host, OverlayViewModel vm, int width, string language)
    {
        host.Settings.Language = language;
        Localizer.Instance.SetLanguage(language);
        // The narrow ones are as high as a phone.
        if (width < 520) host.Settings.ExpandedReplyHeight = 844 - 228 - 88;
        return new OverlayWindow(host, vm) { KeepPosition = true, Width = width, RequestedThemeVariant = ThemeVariant.Dark, CursorSource = () => (5, 5), ForegroundSource = () => 0 };
    }

    [Theory]
    [InlineData(700, "zh")]
    [InlineData(700, "en")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    public Task PauseAndResumeStandBesideTheProjectsAndOnlyMoveTheSelectedOne(int width, string language) => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        string Folder(string name) => state.Directory.CreateSubdirectory(name).FullName;
        UiFakeOther Busy(string folder, string app) => new(Folder(folder), app) { Active = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var (one, two) = (Busy("skyreach-desktop", "claude"), Busy("ok-wuthering-waves-assistant", "dsh"));
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, one, two);
        host.Agents = agents;
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            foreach (var other in new[] { one, two })
                foreach (var part in new[] { "first", "second" })
                {
                    var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
                    {
                        project = other.Project, app = other.App, message = part, summary = Say(language, "检查设置页 ", "Check the settings ") + part, dispatch = "immediate"
                    }), true, default);
                    Assert.False(sent.Error, sent.Text);
                }
            await Until(() => one.Starts + two.Starts == 2);
            vm.RefreshTasks();
            vm.SelectedTab = TaskTab.Queue;
            await Drawn();
            Assert.Equal(2, vm.QueueProjects.Count);
            var button = window.FindControl<Button>("QueueAction")!;
            var tabs = window.FindControl<Panel>("TaskTabs")!;
            Button[] Projects() => window.FindControl<ItemsControl>("ProjectTabs")!.GetVisualDescendants().OfType<Button>().ToArray();
            void OneRow(string name)
            {
                var (row, action) = (Projects(), On(button, window));
                Assert.True(action.Y >= On(tabs, window).Bottom && button.IsEffectivelyVisible);
                Assert.All(row, p => Assert.InRange(On(p, window).Center.Y - action.Center.Y, -3, 3));
                var shown = window.FindControl<ScrollViewer>("ProjectScroller")!;
                Assert.InRange(action.X - On(shown, window).Right, 0, 12);
                Assert.InRange(action.Right, 0, window.Bounds.Width);
                Assert.True(action.Width >= 30 && action.Height >= 24);
                Look(window, $"ui-queue-{name}-{width}-{language}");
            }
            OneRow("running");
            // The keyboard changes the project, and the button follows.
            var second = vm.QueueProjects[1];
            Assert.True(Projects()[0].Focus(NavigationMethod.Tab));
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            window.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            await Drawn();
            Assert.True(vm.QueueProjects[1].Selected && Projects()[1].IsFocused);
            Assert.Contains(second.Label, AutomationProperties.GetName(button));
            Click(window, button, new Rect(button.Bounds.Size).Center);
            await Drawn();
            agents.Snapshot(out var held);
            Assert.Equal(second.Key, Assert.Single(held).Key);
            Assert.Equal([false, true], vm.QueueProjects.Select(p => p.Held));
            OneRow("paused");
            // Empty and paused, it is still there to be resumed.
            foreach (var waiting in vm.VisibleTasks.ToList()) Assert.True(await agents.StopTaskAsync(waiting.Id));
            vm.RefreshTasks();
            await Drawn();
            Assert.True(vm.EmptyTab && vm.QueueHeld && vm.QueueProjects[1].Selected);
            OneRow("empty");
            Assert.True(button.Focus(NavigationMethod.Tab));
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            await Drawn();
            agents.Snapshot(out held);
            Assert.Empty(held);
            Assert.True(Assert.Single(vm.QueueProjects).Selected && !vm.QueueHeld);
            Assert.Equal(Say(language, "暂停队列", "Pause queue"), vm.QueueAction);
            OneRow("single");
            foreach (var tab in Enum.GetValues<TaskTab>().Where(t => t != TaskTab.Queue))
            {
                vm.SelectTabCommand.Execute(tab);
                await Drawn();
                if (!vm.IsQueueTab) Assert.False(button.IsEffectivelyVisible);
            }
        }
        finally
        {
            one.Active!.TrySetResult(new(true, null, "Done", ""));
            two.Active!.TrySetResult(new(true, null, "Done", ""));
            window.Close();
        }
    });

    /// <summary>Widths in pixels of the layout: two phones, the usual ones, and a window of 1333 pixels at 150 %.</summary>
    public static TheoryData<int, double, string, bool> QueueRows()
    {
        var rows = new TheoryData<int, double, string, bool>();
        foreach (var (width, scale) in new[] { (390, 1.0), (360, 1.0), (520, 1.0), (700, 1.0), (889, 1.5) })
            foreach (var language in new[] { "zh", "en" })
                foreach (var many in new[] { false, true }) rows.Add(width, scale, language, many);
        return rows;
    }

    [Theory]
    [MemberData(nameof(QueueRows))]
    public Task TheWholePauseButtonIsAtTheRightEndOfTheProjects(int width, double scale, string language, bool many) => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        string[] names = many ? ["skyreach-desktop", "ok-wuthering-waves-assistant-with-a-long-name", "skyreach-client", "another-project-with-a-long-name"] : ["skyreach-desktop"];
        string[] apps = ["claude", "claude@work", "dsh", "antigravity"];
        var others = names.Select((n, i) => new UiFakeOther(state.Directory.CreateSubdirectory(n).FullName, apps[i]) { Active = new(TaskCreationOptions.RunContinuationsAsynchronously) }).ToArray();
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, others);
        host.Agents = agents;
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            window.SetRenderScaling(scale);
            window.Width = width;
            vm.IsExpanded = true;
            await Drawn();
            foreach (var other in others)
                foreach (var part in new[] { "first", "second" })
                    Assert.False((await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
                    {
                        project = other.Project, app = other.App, message = part, summary = Say(language, "检查设置页 ", "Check the settings ") + part, dispatch = "immediate"
                    }), true, default)).Error);
            await Until(() => others.All(o => o.Starts == 1));
            vm.RefreshTasks();
            vm.SelectedTab = TaskTab.Queue;
            await Drawn();
            Assert.Equal(names.Length, vm.QueueProjects.Count);
            var (row, button, scroller) = (window.FindControl<Control>("QueueRow")!, window.FindControl<Button>("QueueAction")!, window.FindControl<ScrollViewer>("ProjectScroller")!);
            Button[] Projects() => window.FindControl<ItemsControl>("ProjectTabs")!.GetVisualDescendants().OfType<Button>().ToArray();
            string Words(bool held) => held ? Say(language, "恢复队列", "Resume queue") : Say(language, "暂停队列", "Pause queue");
            // Everything of the button can be seen, and not only is there.
            void Whole(bool held, string name)
            {
                Look(window, $"ui-pause-{(many ? "many" : "one")}-{name}-{width}-{language}");
                var label = Assert.Single(button.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible);
                var icon = Assert.Single(button.GetVisualDescendants().OfType<Avalonia.Controls.PathIcon>(), p => p.IsEffectivelyVisible);
                Assert.Equal(Words(held), label.Text);
                Assert.False(label.TextLayout.TextLines.Single().HasCollapsed);
                Assert.True(label.TextLayout.Width <= label.Bounds.Width + 0.5, $"{label.TextLayout.Width} in {label.Bounds.Width}");
                foreach (var part in new Visual[] { icon, label })
                    Assert.True(On(part, button).X >= 4 && On(part, button).Right <= button.Bounds.Width - 4 && On(part, button).Y >= 0 && On(part, button).Bottom <= button.Bounds.Height, $"{part} {On(part, button)} in {button.Bounds}");
                var (at, line, list, tabs) = (On(button, window), On(row, window), On(window.FindControl<Control>("TaskList")!, window), On(scroller, window));
                Assert.Equal(line.Right, at.Right, 0.5);
                Assert.Equal(list.Right, line.Right, 0.5);
                Assert.True(at.Right <= On(window.FindControl<Border>("Panel")!, window).Right);
                // The projects have all the rest, and never lie under it.
                Assert.InRange(at.X - tabs.Right, 4, 8);
                Assert.Equal(line.X, tabs.X, 0.5);
                Assert.All(Projects(), p => Assert.InRange(On(p, window).Center.Y - at.Center.Y, -3, 3));
            }
            async Task Press(Point at)
            {
                window.MouseMove(at);
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                await Drawn();
            }
            string[] Held() { agents.Snapshot(out var held); return held.Select(h => h.Key).ToArray(); }

            Whole(false, "running");
            if (many)
            {
                // The last one is reached with the wheel, and a click on it selects it without pausing anything.
                var place = On(button, window);
                Assert.Equal(width < 800, scroller.Extent.Width > scroller.Viewport.Width);
                var middle = On(scroller, window).Center;
                for (var i = 0; i < 8; i++) window.MouseWheel(middle, new Vector(0, -1));
                await Drawn();
                var last = Projects()[^1];
                Assert.True(On(last, window).X >= On(scroller, window).X - 0.5 && On(last, window).Right <= On(scroller, window).Right + 0.5);
                Assert.Equal(place, On(button, window));
                // The bar below does not cover any of it.
                foreach (var y in new[] { 2, last.Bounds.Height / 2, last.Bounds.Height - 2 })
                    Assert.Contains(last, (window.InputHitTest(On(last, window).TopLeft + new Point(last.Bounds.Width / 2, y)) as Visual).GetSelfAndVisualAncestors());
                await Press(On(last, window).Center);
                Assert.True(vm.QueueProjects[^1].Selected);
                Assert.Empty(Held());
                // The bar below can be dragged as well.
                if (width < 800)
                {
                    var bar = Assert.Single(scroller.GetVisualDescendants().OfType<Thumb>(), t => t.IsEffectivelyVisible);
                    var (from, before) = (On(bar, window).Center, scroller.Offset.X);
                    window.MouseMove(from);
                    window.MouseDown(from, MouseButton.Left);
                    window.MouseMove(from - new Point(20, 0));
                    window.MouseUp(from - new Point(20, 0), MouseButton.Left);
                    await Drawn();
                    Assert.True(scroller.Offset.X < before - 10, $"{before} to {scroller.Offset.X}");
                }
                // The keyboard goes back and brings each one into view.
                window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
                window.KeyRelease(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
                await Drawn();
                Assert.True(vm.QueueProjects[^2].Selected && Projects()[^2].IsFocused);
                Assert.InRange(On(Projects()[^2], window).X, On(scroller, window).X - 0.5, On(scroller, window).Right);
            }
            var selected = vm.QueueProjects.Single(p => p.Selected).Key;
            // The last pixels of the label are the button as well.
            await Press(On(button, window).TopRight + new Point(-5, button.Bounds.Height / 2));
            Assert.Equal([selected], Held());
            Assert.Contains(names.Single(n => selected.EndsWith(n, StringComparison.OrdinalIgnoreCase)), AutomationProperties.GetName(button));
            Whole(true, "paused");
            // Empty, it can still be resumed, here with the keyboard.
            foreach (var waiting in vm.VisibleTasks.ToList()) Assert.True(await agents.StopTaskAsync(waiting.Id));
            vm.RefreshTasks();
            await Drawn();
            Assert.True(vm.EmptyTab && vm.QueueHeld && vm.QueueProjects.Single(p => p.Selected).Key == selected);
            Whole(true, "empty");
            Assert.True(button.Focus(NavigationMethod.Tab));
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            await Drawn();
            Assert.Empty(Held());
        }
        finally
        {
            foreach (var other in others) other.Active!.TrySetResult(new(true, null, "Done", ""));
            window.Close();
        }
    });

    [Theory]
    [InlineData(700, "zh")]
    [InlineData(700, "en")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    public Task CardsTellWhatIsNeededAndHowLongNothingCame(int width, string language) => Run(async (host, vm, _) =>
    {
        string S(string zh, string en) => Say(language, zh, en);
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            // The other language reads the tasks again.
            await Drawn();
            (vm.Prompt, vm.ReplyText) = (S("现在进度如何？", "How is it going?"), S("两项任务正在运行。", "Two tasks are running."));
            AgentTaskView Mine(string id, AgentTaskStage stage, string zh, string en, bool ended = false, string problem = "", bool retry = false) =>
                Task_(id, stage, S(zh, en), problem: problem, ended: ended, canStop: !ended, canRetry: retry, app: "claude@work") with { AppName = "Claude Code (work)", Project = "skyreach-desktop", Effective = new("claude-opus-5-6", "high") };
            vm.ShowTaskList([
                Mine("run", AgentTaskStage.Working, "修复登录页在高缩放比例下的布局错位", "Fix the sign-in layout at high scaling") with { Step = new("Bash: dotnet test", Now.AddMinutes(-23)) },
                Mine("fine", AgentTaskStage.Working, "审查合并请求", "Review the pull request") with { Step = new("Read: a.cs", Now.AddMinutes(-1)) },
                Mine("choose", AgentTaskStage.Unresolved, "发布 Windows 版本", "Release the Windows version", ended: true) with
                    { Work = new("user", 1, [new(1, "external", S("构建仍在运行", "The build still runs")), new(2, "user", S("选择稳定版或测试版渠道", "Choose the stable or the beta channel"))], null) },
                Mine("ask", AgentTaskStage.NeedsUser, "更新依赖", "Update the dependencies") with { Attention = S("允许访问包管理源吗？", "May it use the package feed?") },
                Mine("bad", AgentTaskStage.Failed, "统计测试数量", "Count the tests", ended: true, problem: "stream disconnected before completion", retry: true),
                Mine("outside", AgentTaskStage.WaitsForReset, "整理文档", "Tidy the documents") with { ResumeAt = Now.AddMinutes(95), ProjectKey = "p" },
                Mine("ok", AgentTaskStage.Completed, "整理提交", "Sum up the commits", ended: true), Mine("ok2", AgentTaskStage.Completed, "复查", "Review it", ended: true)], Now);
            vm.SelectedTab = TaskTab.Running;
            await Drawn();
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            TextBlock Part(string id, string name) => list.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains(name) && t.DataContext is TaskItem item && item.Id == id);
            void TwoLines() => Assert.All(list.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("task")), card =>
            {
                Assert.All(card.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible), b => Assert.InRange(On(b, card).Right, 0, card.Bounds.Width + 0.5));
                Assert.Equal(2, card.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("task")).GetVisualDescendants().OfType<TextBlock>().Select(t => Math.Round(On(t, card).Center.Y / 8)).Distinct().Count());
            });
            TwoLines();
            var stalled = Part("run", "cardAlert");
            Assert.Equal(S(" · 23 分钟没有进展", " · no progress for 23 min"), stalled.Text);
            Assert.False(stalled.TextLayout.TextLines.Single().HasCollapsed);
            Assert.Equal(Color.Parse("#F0A04B"), ((ISolidColorBrush)stalled.Foreground!).Color);
            Assert.Equal("", Part("fine", "cardAlert").Text);
            // It is no failure, and its agent is still named.
            Assert.True(vm.Tasks[0] is { IsRunning: true, HasFailed: false, NeedsUser: false });
            Assert.Contains("Claude Code (work)", Part("run", "taskState").Text);
            Look(window, $"ui-running-{width}-{language}");

            vm.SelectedTab = TaskTab.NeedsYou;
            await Drawn();
            TwoLines();
            Assert.Equal(S(" · 选择稳定版或测试版渠道（另有 1 项）", " · Choose the stable or the beta channel (+1 more)"), Part("choose", "cardNote").Text);
            Assert.Equal(S(" · 允许访问包管理源吗？", " · May it use the package feed?"), Part("ask", "cardNote").Text);
            Assert.StartsWith(S(" · 未送达 · ", " · Not delivered · "), Part("bad", "cardNote").Text);
            Assert.All(vm.VisibleTasks, t => Assert.True(Part(t.Id, "cardNote").Bounds.Width >= 90, t.Id + Part(t.Id, "cardNote").Bounds.Width));
            Assert.All(vm.VisibleTasks, t => Assert.StartsWith("skyreach-desktop", Part(t.Id, "taskState").Text));
            Look(window, $"ui-needs-{width}-{language}");

            // What only waits stays quiet.
            vm.SelectedTab = TaskTab.Queue;
            await Drawn();
            Assert.DoesNotContain("stands", Part("outside", "cardNote").Classes);
            Look(window, $"ui-queue-{width}-{language}");
            vm.SelectedTab = TaskTab.Completed;
            await Drawn();
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Command == vm.ClearTasksCommand);
            Assert.Equal(2, list.GetVisualDescendants().OfType<Button>().Count(b => b.IsEffectivelyVisible && b.Command == vm.DismissTaskCommand));
            Look(window, $"ui-completed-{width}-{language}");
        }
        finally { vm.ShowTaskList([], Now); window.Close(); }
    });

    [Theory]
    [InlineData(700, "zh")]
    [InlineData(700, "en")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    public Task OnlyASecondAnswerStopsWorkThatHasBegun(int width, string language) => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var other = new UiFakeOther(state.Directory.CreateSubdirectory("skyreach-desktop").FullName) { Active = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, other);
        host.Agents = agents;
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            foreach (var summary in new[] { Say(language, "修复登录页的布局", "Fix the sign-in layout"), Say(language, "更新说明文档", "Update the guide") })
            {
                var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { project = other.Project, app = other.App, message = summary, summary, dispatch = "immediate" }), true, default);
                Assert.False(sent.Error, sent.Text);
            }
            await Until(() => other.Starts == 1 && agents.Snapshot().Any(t => t.Stage == AgentTaskStage.Working));
            vm.RefreshTasks();
            vm.SelectedTab = TaskTab.Running;
            await Drawn();
            var row = Assert.Single(vm.VisibleTasks);
            Button Named(string name) => window.FindControl<ItemsControl>("ActiveTaskItems")!.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains(name));
            async Task Press(string name)
            {
                Assert.True(Named(name).IsEffectivelyVisible);
                Click(window, Named(name), new Rect(Named(name).Bounds.Size).Center);
                await Drawn();
            }
            Assert.Equal(Say(language, "停止", "Stop"), Named("askStop").Content);
            Assert.False(Named("stopTask").IsEffectivelyVisible);
            await Press("askStop");
            Assert.True(row.AskingStop && Named("confirmStop").IsEffectivelyVisible && Named("keepRunning").IsFocused);
            Assert.False(Named("askStop").IsEffectivelyVisible);
            Assert.Null(agents.Snapshot().Single(t => t.Id == row.Id).Ended);
            Look(window, $"ui-stop-{width}-{language}");
            await Press("keepRunning");
            Assert.True(!row.AskingStop && Named("askStop").IsFocused);
            // Escape is the harmless answer as well, and it does not close the overlay.
            await Press("askStop");
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            await Drawn();
            Assert.True(!row.AskingStop && vm.IsExpanded && Named("askStop").IsFocused);
            // A double click stops nothing, and a question does not wait on another tab.
            var at = On(Named("askStop"), window).Center;
            for (var i = 0; i < 2; i++) { window.MouseDown(at, MouseButton.Left); window.MouseUp(at, MouseButton.Left); }
            await Drawn();
            Assert.Null(agents.Snapshot().Single(t => t.Id == row.Id).Ended);
            Assert.True(row.AskingStop && !vm.HasOpenTask);
            vm.SelectedTab = TaskTab.Queue;
            await Drawn();
            Assert.False(row.AskingStop);
            // What has not begun is cancelled at once.
            var next = Assert.Single(vm.VisibleTasks);
            Assert.Equal(Say(language, "取消", "Cancel"), Named("stopTask").Content);
            await Press("stopTask");
            await Until(() => agents.Snapshot().All(t => t.Id != next.Id || t.Ended != null));
            vm.RefreshTasks();
            vm.SelectedTab = TaskTab.Running;
            await Drawn();
            await Press("askStop");
            await Press("confirmStop");
            await Until(() => agents.Snapshot().Single(t => t.Id == row.Id).Ended != null);
            vm.RefreshTasks();
            Assert.False(row.AskingStop || row.CanStop);
            Assert.Equal(1, other.Starts);
        }
        finally
        {
            other.Active!.TrySetResult(new(true, null, "Done", ""));
            window.Close();
        }
    });

    [Theory]
    [InlineData(700, "zh")]
    [InlineData(700, "en")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    public Task DraftsUseTheRoomOfAnEmptyChat(int width, string language) => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        UiFakeOther Agent(string folder, string app) => new(state.Directory.CreateSubdirectory(folder).FullName, app) { Catalog = ClaudeModels(Model_("opus", "Opus 5.6", "low", "high")) };
        UiFakeOther[] others = [Agent("skyreach-desktop", "claude"), Agent("skyreach-client", "claude@work"), Agent("ok-wuthering-waves", "dsh")];
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, others);
        host.Agents = agents;
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var empty = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == Say(language, "想问什么？", "What would you like to ask?") || t.Text == Localizer.T("What would you like to ask?"));
            Assert.True(empty.IsEffectivelyVisible);
            string[] titles = language == "zh" ? ["修复登录页的布局", "检查手机端通知", "更新自动化脚本"] : ["Fix the sign-in layout", "Check the phone notifications", "Update the automation scripts"];
            foreach (var (other, summary) in others.Zip(titles))
            {
                var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
                {
                    project = other.Project, app = other.App, message = "Work on " + summary, summary, dispatch = other == others[0] ? "buffered" : "confirm",
                    notes = Say(language, "保留现有设置，并运行相关测试。", "Keep the current settings and run the related tests.")
                }), true, default);
                Assert.False(sent.Error, sent.Text);
            }
            vm.RefreshTasks();
            await Until(() => vm.VisibleTasks.Count == 3 && vm.VisibleTasks.All(t => t.DraftPicker?.Busy == false));
            await Drawn();
            Assert.True(vm.IsNeedsYouTab && vm.DraftsFillChat && !empty.IsEffectivelyVisible);
            Look(window, $"ui-drafts-{width}-{language}");
            var list = window.FindControl<ScrollViewer>("ActiveTaskList")!;
            var view = new Rect(list.Bounds.Size);
            bool Whole(Visual part) => view.Contains(On(part, list).TopLeft) && On(part, list).Bottom <= view.Height + 0.5;
            var shown = list.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("taskTitle") && Whole(t)).Select(t => t.Text).ToArray();
            Assert.True(shown.Length >= 2, $"{shown.Length} titles in {view.Height}");
            var first = list.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("sendDraft"));
            Assert.True(Whole(first));
            // The composer keeps its place below them.
            var composer = window.FindControl<Border>("Composer")!;
            Assert.True(On(list, window).Bottom <= On(composer, window).Y && On(composer, window).Bottom <= window.Bounds.Height);
            // A conversation gets its room back.
            (vm.Prompt, vm.ReplyText) = ("Hello", "Hi");
            await Drawn();
            Assert.False(vm.DraftsFillChat);
            Assert.True(window.FindControl<Panel>("Conversation")!.Bounds.Height >= 36);
            Look(window, $"ui-drafts-chat-{width}-{language}");
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(700, "zh")]
    [InlineData(700, "en")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    public Task TheHeaderNamesALostConnectionAndHidesWhatIsNotKnown(int width, string language) => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.IsConnected = true;
            vm.ModelLabel = "GPT-5 · Thinking";
            await Drawn();
            var header = window.FindControl<Grid>("Header")!;
            var ring = window.FindControl<UsageRing>("ChatUsageRing")!.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("usage"));
            var lost = window.FindControl<TextBlock>("Disconnected")!;
            Assert.False(ring.IsEffectivelyVisible || lost.IsEffectivelyVisible);
            Look(window, $"ui-header-unknown-{width}-{language}");
            vm.ShowMadeUpUsage([new("codex", [new("", 300, 40, DateTime.UtcNow.AddHours(2))], DateTime.UtcNow)]);
            vm.IsConnected = false;
            await Drawn();
            Assert.True(ring.IsEffectivelyVisible && lost.IsEffectivelyVisible);
            Assert.Equal(Say(language, "未连接", "Offline"), lost.Text);
            var agent = window.FindControl<Button>("AgentButton")!;
            var name = window.FindControl<TextBlock>("AgentName")!;
            string[] toggles = ["PinButton", "AutoHideButton", "LockButton"];
            Visual[] parts = [lost, agent, ring, .. toggles.Concat(["SettingsButton", "MinimizeButton", "CloseButton"]).Select(n => window.FindControl<Button>(n)!)];
            // All of them are there next to each other, and the agent can be read.
            void Fits()
            {
                var shown = parts.Where(p => p.IsEffectivelyVisible).ToArray();
                Assert.Equal(parts.Length - (vm.IsConnected ? 1 : 0), shown.Length);
                for (var i = 1; i < shown.Length; i++) Assert.True(On(shown[i - 1], header).Right <= On(shown[i], header).X + 0.5, $"{shown[i].Name}: {On(shown[i - 1], header)} {On(shown[i], header)}");
                Assert.True(On(shown[^1], header).Right <= header.Bounds.Width + 0.5);
                Assert.Equal(vm.ChatHeading, name.Text);
                Assert.True(name.TextLayout.TextLines[0].Length >= 5 && name.Bounds.Width >= 36, $"{name.Text}: {name.Bounds.Width} in {agent.Bounds.Width}");
                Assert.Equal(agent.Bounds.Width, parts[1].Bounds.Width);
            }
            Fits();
            Look(window, $"ui-header-lost-{width}-{language}");
            vm.IsConnected = true;
            await Drawn();
            Fits();
            Look(window, $"ui-header-off-{width}-{language}");
            foreach (var toggle in toggles)
            {
                var button = window.FindControl<ToggleButton>(toggle)!;
                Click(window, button, new Rect(button.Bounds.Size).Center);
                await Drawn();
                Assert.True(button.IsChecked);
            }
            Assert.True(vm.KeepExpanded && vm.AutoHide && vm.IsLocked);
            Fits();
            Look(window, $"ui-header-on-{width}-{language}");
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(700, "zh")]
    [InlineData(700, "en")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    public Task BothViewsTellTheSameAboutTheMicrophone(int width, string language) => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsConnected = true;
            // The made-up states of the snapshots, without any sound device.
            foreach (var (name, hears, waits) in new[] { ("listening", false, false), ("waiting", false, true), ("hearing", true, false) })
            {
                (vm.FreeMicOn, vm.FreeMicWaiting, vm.FreeMicHearing) = (true, waits, hears);
                vm.RefreshScene();
                vm.IsExpanded = true;
                await Drawn();
                var mic = window.FindControl<Button>("Mic")!;
                Assert.Equal(waits, mic.Classes.Contains("waiting"));
                var label = window.FindControl<TextBlock>("MicModeText")!;
                var (words, color) = (label.IsEffectivelyVisible ? label.Text : null, ((ISolidColorBrush)label.Foreground!).Color);
                // All words are in the button, also while it shows a recording.
                Assert.All(mic.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Text?.Length > 0 && t.FindAncestorOfType<Viewbox>() == null), t =>
                    Assert.InRange(On(t, mic).Right, 0, mic.Bounds.Width));
                // The mode has one symbol and the devices have others.
                var devices = window.FindControl<Button>("MicrophonePicker")!.GetVisualDescendants().OfType<AudioIcon>().Where(i => i.IsEffectivelyVisible).Select(i => i.Kind).ToArray();
                Assert.DoesNotContain(AudioIconKind.Microphone, devices);
                Assert.Contains(AudioIconKind.PcMic, devices);
                Look(window, $"ui-mic-{name}-{width}-{language}");
                vm.IsExpanded = false;
                vm.IsContentVisible = vm.OverSmallView = true;
                await Drawn();
                var small = window.FindControl<TextBlock>("SmallMicText")!;
                Assert.True(small.IsEffectivelyVisible);
                Assert.Equal(waits, window.FindControl<Border>("SmallFreeMic")!.Classes.Contains("waiting"));
                if (words != null) Assert.Equal((words, color), (small.Text, ((ISolidColorBrush)small.Foreground!).Color));
                Look(window, $"ui-mic-small-{name}-{width}-{language}");
            }
            vm.IsExpanded = true;
            (vm.FreeMicOn, vm.FreeMicWaiting, vm.FreeMicHearing) = (false, false, false);
            vm.RefreshScene();
            await Drawn();
            Assert.True(window.FindControl<AudioIcon>("HoldIcon")!.IsEffectivelyVisible);
            Look(window, $"ui-mic-hold-{width}-{language}");
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(760, 760, "zh")]
    [InlineData(760, 760, "en")]
    [InlineData(390, 844, "zh")]
    [InlineData(390, 844, "en")]
    [InlineData(360, 640, "zh")]
    [InlineData(360, 640, "en")]
    public Task SettingsGroupWhatBelongsTogetherAndKeepSaveInView(int width, int height, string language) => Run(async (host, vm, _) =>
    {
        host.Settings.Language = language;
        Localizer.Instance.SetLanguage(language);
        var settings = new SettingsViewModel(host);
        var window = new SettingsWindow(settings) { RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            (window.Width, window.Height) = (width, height);
            window.ShowPage("guide");
            await Drawn();
            var bar = window.FindControl<Border>("GuideBar")!;
            Assert.False(bar.IsEffectivelyVisible);
            Assert.True(window.FindControl<Border>("IdentityCard")!.Bounds.Y < window.FindControl<Border>("PreferencesCard")!.Bounds.Y);
            Assert.True(window.FindControl<Border>("PreferencesCard")!.Bounds.Y < window.FindControl<Border>("RecentWorkCard")!.Bounds.Y);
            Look(window, $"ui-settings-memory-{width}-{language}");
            var box = window.FindControl<TextBox>("SoftwareNameBox")!;
            box.Text = "Nova";
            await Drawn();
            var (save, page) = (window.FindControl<Button>("SaveGuideButton")!, window.FindControl<ScrollViewer>("GuideScroll")!);
            void InView()
            {
                Assert.True(save.IsEffectivelyVisible && save.IsEffectivelyEnabled && save.Bounds.Width >= 50);
                Assert.True(new Rect(window.Bounds.Size).Contains(On(save, window).TopLeft) && On(save, window).Bottom <= window.Bounds.Height);
            }
            InView();
            Assert.Equal(Say(language, "有未保存的修改。", "You have unsaved changes."), window.FindControl<TextBlock>("GuideBarStatus")!.Text);
            Look(window, $"ui-settings-renamed-{width}-{language}");
            page.ScrollToEnd();
            await Drawn();
            InView();
            Click(window, save, new Rect(save.Bounds.Size).Center);
            await Drawn();
            Assert.Equal("Nova", ProductName.Current);
            Assert.False(save.IsEffectivelyVisible);
            Assert.True(bar.IsEffectivelyVisible);
            Look(window, $"ui-settings-saved-{width}-{language}");
            settings.ResetNameCommand.Execute(null);
            settings.SaveGuideCommand.Execute(null);

            window.ShowPage("tasks");
            await Drawn();
            var quota = window.FindControl<Border>("QuotaCard")!;
            Assert.DoesNotContain(quota, window.FindControl<ComboBox>("TaskConfirmationBox")!.GetVisualAncestors());
            Assert.Contains(quota, window.FindControl<ToggleSwitch>("PreferQuotaSwitch")!.GetVisualAncestors());
            Look(window, $"ui-settings-tasks-{width}-{language}");

            // A list that cannot be read is told once for each agent, with one button.
            window.ShowPage("chat");
            await Drawn();
            await Until(() => settings.Agents.All(a => !a.Picker.Busy && !a.SideModel.Busy));
            await Drawn();
            Assert.All(settings.Agents, a => Assert.True(a.Picker.ShowRefresh && !a.SideModel.ShowRefresh));
            Assert.All(settings.Agents.Where(a => a.Picker.Failed), a => Assert.Equal("", a.SideModel.Status));
            Look(window, $"ui-settings-chat-{width}-{language}");
        }
        finally
        {
            window.Close();
            settings.Detach();
        }
    });

    [Theory]
    [InlineData(390, "zh")]
    [InlineData(360, "en")]
    public Task InANarrowViewThePetStandsInItsCornerAndThePanelHasTheWidth(int width, string language) => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var (pet, panel) = (window.FindControl<PetSprite>("Pet")!, window.FindControl<Border>("Panel")!);
            foreach (var (right, top) in new[] { (false, false), (true, false), (false, true), (true, true) })
            {
                window.ShowSide(right, top);
                await Drawn();
                var (a, b, all) = (On(pet, window), On(panel, window), new Rect(window.Bounds.Size));
                Assert.True(b.Width >= width - 20 && all.Contains(b.TopLeft) && b.Right <= width + 0.5, $"{b}");
                Assert.Equal((right, top), (a.Center.X > width / 2.0, a.Center.Y < all.Height / 2));
                // They only touch.
                Assert.InRange(a.Intersect(b).Height, 0, 12);
                Assert.InRange(all.Height, 800, 845);
                Look(window, $"ui-pet-{(right ? "right" : "left")}-{(top ? "top" : "bottom")}-{width}-{language}");
            }
            window.ShowSide(false, false);
            await Drawn();
            // The edge makes it wide enough for the pet to stand beside the panel, and as narrow as a phone again.
            var grip = window.FindControl<Border>("ResizeGrip")!;
            async Task Drag(double by)
            {
                var from = On(grip, window).Center;
                window.MouseDown(from, MouseButton.Left);
                window.MouseMove(from + new Point(by, 0));
                window.MouseUp(from + new Point(by, 0), MouseButton.Left);
                await Drawn();
            }
            await Drag(600 - width);
            Assert.Equal(600, window.Width, 1.0);
            Assert.True(On(panel, window).X >= 70 && On(pet, window).Bottom <= On(panel, window).Bottom + 10);
            await Drag(-400);
            Assert.Equal(360, window.Width, 1.0);
            Assert.True(On(panel, window).X < 10);

            // The details of a task take the same place, with the way back and what can be done in reach.
            vm.ShowTaskList([Task_("run", AgentTaskStage.Working, Say(language, "修复登录页在高缩放比例下的布局错位", "Fix the sign-in layout at high scaling"), canStop: true, app: "claude@work") with
                { AppName = "Claude Code (work)", Project = "skyreach-desktop", Step = new("Bash: dotnet test", Now.AddMinutes(-23)) }], Now);
            vm.ReadTask = _ => new(Say(language, "请修复登录页的布局。", "Please fix the layout of the sign-in page."), Say(language, "正在运行测试。", "The tests are running."), false, false);
            vm.ShowTaskCommand.Execute(vm.ActiveTasks[0]);
            await Drawn();
            Assert.True(vm.HasOpenTask);
            Assert.All(window.FindControl<Border>("Panel")!.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.FindAncestorOfType<ScrollViewer>() == null), b =>
                Assert.InRange(On(b, panel).Right, 0, panel.Bounds.Width));
            var state = window.FindControl<TextBlock>("TaskStateText")!;
            Assert.True(On(state, panel).Right <= panel.Bounds.Width && state.TextLayout.TextLines.All(l => l.Width <= state.Bounds.Width + 1));
            Look(window, $"ui-details-360-{language}");
        }
        finally { vm.ShowTaskList([], Now); window.Close(); }
    });

    /// <summary>What is cut off at the side of a page: controls past its edge, and the words of buttons and lists that do not fit into them.</summary>
    private static IEnumerable<string> CutOff(Window window, ScrollViewer page)
    {
        var (left, right) = (On(page, window).X, On(page, window).Right);
        foreach (var part in page.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && c.Bounds.Width > 0))
        {
            if (part is not (Button or TextBlock or TextBox or ComboBox or ToggleSwitch or NumericUpDown or Slider or Image)) continue;
            // A long value scrolls inside its box.
            if (part is TextBlock && part.FindAncestorOfType<TextBox>() != null) continue;
            var at = On(part, window);
            if (at.X < left - 0.5 || at.Right > right + 0.5) yield return $"{part.GetType().Name} {part.Name} {(part as TextBlock)?.Text} {at}";
            if (part is TextBlock { TextLayout.TextLines: var lines } text && lines.Any(l => l.Width > text.Bounds.Width + 1 || l.HasCollapsed && text.FindAncestorOfType<Button>() != null))
                yield return $"cut: {text.Text}";
            if (part is TextBlock { TextWrapping: TextWrapping.Wrap, Bounds.Width: < 80, Text.Length: > 24 } thin) yield return $"thin: {thin.Text} {thin.Bounds.Width}";
        }
        // Words never lie over other words or over a control.
        var all = page.GetVisualDescendants().OfType<Control>().Where(c => c is TextBlock { Text.Length: > 0 } or Button or ComboBox or NumericUpDown or ToggleSwitch && c.IsEffectivelyVisible && c.Bounds.Width > 0)
            .Where(c => c.IsEffectivelyVisible).Select(c => (Part: c, At: On(c, window))).ToList();
        for (var i = 0; i < all.Count; i++)
            for (var j = i + 1; j < all.Count; j++)
            {
                var ((one, a), (two, b)) = (all[i], all[j]);
                var over = a.Intersect(b);
                if (over.Width > 1 && over.Height > 1 && !one.IsVisualAncestorOf(two) && !two.IsVisualAncestorOf(one) && one.FindAncestorOfType<NumericUpDown>() == null)
                    yield return $"over each other: {(one as TextBlock)?.Text ?? one.GetType().Name} and {(two as TextBlock)?.Text ?? two.GetType().Name}";
            }
    }

    [Theory]
    [InlineData(390, 844, "zh")]
    [InlineData(390, 844, "en")]
    [InlineData(360, 640, "zh")]
    [InlineData(360, 640, "en")]
    [InlineData(760, 760, "zh")]
    [InlineData(760, 760, "en")]
    public Task EveryPageOfTheSettingsFitsIntoItsWindow(int width, int height, string language) => Run(async (host, vm, _) =>
    {
        host.Settings.Language = language;
        Localizer.Instance.SetLanguage(language);
        await UseClockAsync(host);
        var settings = new SettingsViewModel(host);
        var window = new SettingsWindow(settings) { RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            (window.Width, window.Height) = (width, height);
            var nav = window.FindControl<ListBox>("NavList")!;
            var view = window.FindControl<Carousel>("PageView")!;
            var problems = new List<string>();
            // With a phone and a schedule that is being changed.
            settings.PhoneRows = [new("example", "Test phone", "Not connected · Paired 12/24/2026 · DEMO", false)];
            AddSchedule(host);
            settings.ShowSchedules();
            var schedule = Assert.Single(settings.Schedules);
            settings.EditScheduleCommand.Execute(schedule);
            schedule.Editor!.Kind = schedule.Editor.Kinds.First(k => k.Value == "Weekly");
            for (var i = 0; i < nav.ItemCount; i++)
            {
                nav.SelectedIndex = i;
                await Drawn();
                var item = (ListBoxItem)nav.Items[i]!;
                Assert.InRange(On(item, window).Right, 30, window.Bounds.Width);
                Assert.True(item.Bounds.Width >= 30 && item.Bounds.Height >= 36);
                var page = view.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Classes.Contains("page") && s.IsEffectivelyVisible);
                if (page.Extent.Width > page.Viewport.Width + 0.5) problems.Add($"{item.Name} scrolls sideways {page.Extent.Width} > {page.Viewport.Width}");
                problems.AddRange(CutOff(window, page).Select(p => $"{item.Name}: {p}"));
                Look(window, $"ui-page-{item.Name}-{width}-{language}");
                if (page.ScrollBarMaximum.Y <= 0) continue;
                page.ScrollToEnd();
                await Drawn();
                Look(window, $"ui-page-{item.Name}-end-{width}-{language}");
            }
            Assert.True(problems.Count == 0, string.Join("\n", problems.Distinct()));
            // The arrow keys go through the pages, also side by side.
            nav.SelectedIndex = 0;
            await Drawn();
            Assert.True(((ListBoxItem)nav.Items[0]!).Focus(NavigationMethod.Tab));
            var (key, code) = width < 600 ? (Key.Right, PhysicalKey.ArrowRight) : (Key.Down, PhysicalKey.ArrowDown);
            window.KeyPress(key, RawInputModifiers.None, code, null);
            window.KeyRelease(key, RawInputModifiers.None, code, null);
            await Drawn();
            Assert.Equal(1, nav.SelectedIndex);
        }
        finally
        {
            window.Close();
            settings.Detach();
        }
    });
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>Which group a task is in, how it leaves it, and that nothing says the same twice.</summary>
public partial class CompanionOverlayTests
{
    private static string[] Ids(IEnumerable<TaskItem> tasks) => tasks.Select(t => t.Id).ToArray();

    [Fact]
    public Task TaskMetadataStaysInlineAndUsesOnlyReportedOrProposedFields() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520 };
        try
        {
            window.Show();
            var run = Task_("a", AgentTaskStage.Working, "Build desktop", canStop: true) with
            {
                AppName = "Account name", Effective = new("Sonnet", "high"), Clock = new(TimeSpan.FromMinutes(5), null)
            };
            var longName = run with { Id = "b", Project = new string('W', 120) };
            vm.ShowTaskList([run, longName, run with { Id = "c", Effective = new(), Clock = null },
                run with { Id = "d", Effective = new("", "medium"), Project = "", Clock = null }], Now);
            await Drawn();
            Assert.Equal("web · Account name · Sonnet · High · 5 min", vm.VisibleTasks[0].Caption);
            Assert.Equal("web · Account name", vm.VisibleTasks[2].Caption);
            Assert.Equal("Account name · Medium", vm.VisibleTasks[3].Caption);
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var lines = list.GetVisualDescendants().OfType<TaskCardLine>().ToList();
            Assert.Equal(4, lines.Count);
            foreach (var row in lines.Take(2))
            {
                var fields = row.Children.OfType<TextBlock>().ToList();
                Assert.StartsWith(" · Account name", fields[1].Text);
                Assert.Equal(fields[0].Bounds.Right, fields[1].Bounds.Left, 1);
                Assert.True(fields[0].Bounds.Width > 0 && fields[1].Bounds.Width > 80);
                Assert.Equal(" · 5 min", fields[2].Text);
                Assert.Equal(fields[1].Bounds.Right, fields[2].Bounds.Left, 1);
                Assert.InRange(fields[2].Bounds.Right, 30, row.Bounds.Width + 1);
                Assert.Single(fields[2].TextLayout.TextLines);
                Assert.False(fields[2].TextLayout.TextLines.Single().HasCollapsed);
            }
            Picture(window, "time-inline");
            foreach (var block in lines.SelectMany(l => l.Children).OfType<TextBlock>()) block.FontSize = 20;
            await Drawn();
            Picture(window, "time-large");
            var viewport = window.FindControl<ScrollViewer>("ActiveTaskList")!.Viewport.Height;
            var heights = Enumerable.Range(0, 4).Select(i => list.ContainerFromIndex(i)!.Bounds.Height).ToArray();
            Assert.True(Enumerable.Range(1, 3).Any(i => Math.Abs(heights.Take(i).Sum() - viewport) <= 1),
                $"Viewport {viewport}, cards {string.Join(", ", heights)}");
            Assert.All(lines, row => Assert.True(row.Children.Last().Bounds.Right <= row.Bounds.Right + 1));
            vm.ShowTaskList([run with { Stage = AgentTaskStage.Draft, CanSend = true, ProposedModel = true }], Now);
            Assert.StartsWith("web · Account name · Sonnet · High · Awaiting confirmation", Assert.Single(vm.VisibleTasks).Caption);
            vm.ShowTaskList([run with { Stage = AgentTaskStage.Queued, Blocked = "Waiting for files", NeverSent = true }], Now);
            vm.SelectedTab = TaskTab.Queue;
            Assert.Equal("Account name · Sonnet · High · Waiting for files", Assert.Single(vm.VisibleTasks).Caption);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TaskMetadataTracksAccountWithoutGuessingAndOrdersCacheRows() => Run((_, vm, _) =>
    {
        vm.IsExpanded = true;
        var job = Task_("one", AgentTaskStage.Queued) with { AppName = "Codex (pro)" };
        vm.ShowTaskList([job], Now);
        var row = Assert.Single(vm.ActiveTasks);
        foreach (var name in new[] { "Codex (pro)", "Claude Code (work)", "" })
        {
            vm.ShowTaskList([job with { Stage = AgentTaskStage.Working, AppName = name }], Now);
            Assert.Same(row, Assert.Single(vm.VisibleTasks));
            Assert.Equal(name.Length == 0 ? "web" : "web · " + name, row.Metadata);
        }
        foreach (var main in new[] { true, false })
        {
            var facts = OverlayViewModel.WithUsage(new("", [], ""), new(CacheHit: 1m, Average: .9m), main);
            Assert.Equal([main ? "Session average cache hit" : "Task average cache hit", "Last request cache hit"], facts.Items.Select(f => f.Label));
            Assert.Equal(["90%", "100%"], facts.Items.Select(f => f.Value));
            Assert.Equal("0%", Assert.Single(OverlayViewModel.WithUsage(new("", [], ""), new(CacheHit: 0), main).Items).Value);
        }
        return Task.CompletedTask;
    });

    [Fact]
    public Task FinishedRowsShareReportPresentationAndKeepDismissSeparate() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            var task = Task_("done", AgentTaskStage.Completed, "Title", ended: true) with
                { AppName = "Codex", Effective = new("GPT-6", "high") };
            vm.ShowTaskList([task], Now);
            var item = Assert.Single(vm.VisibleTasks);
            Assert.Equal("Codex · GPT-6 · High", item.Facts?.Title);
            Assert.Equal("GPT-6", OverlayViewModel.TaskHeading("", "GPT-6", " "));
            Assert.Empty(OverlayViewModel.TaskHeading("", "", ""));
            vm.Prompt = "Hi";
            vm.History.Add(new ChatMessage(ChatMessage.ReportRole, "Task finished") { Task = item.Finished! with { Result = "Result" } });
            vm.ReadTask = _ => new("Request", "Result", true, true);
            foreach (var minutes in new[] { 0, 8 })
            {
                vm.ShowTaskList([task], Now.AddMinutes(minutes));
                await Drawn();
                var cards = window.GetVisualDescendants().OfType<TaskReportCard>().Where(r => r.IsEffectivelyVisible && r.Task?.Id == task.Id).ToList();
                Assert.Equal(2, cards.Count);
                foreach (var card in cards)
                {
                    Assert.Contains("done", card.Classes);
                    Assert.Equal(["Title", $"web · {5 + minutes} min ago"], card.GetVisualDescendants().OfType<SelectableTextBlock>().Select(b => b.Text));
                    Assert.Same(vm.ShowReportCommand, card.Command);
                    card.Command!.Execute(card.Task);
                    Assert.Same(item, vm.OpenTask);
                    vm.CloseTaskCommand.Execute(null);
                }
            }
            var close = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Command == vm.DismissTaskCommand);
            var listed = close.FindAncestorOfType<TaskReportCard>()!;
            var ring = listed.GetVisualDescendants().OfType<UsageRing>().Single();
            Assert.InRange(ring.TranslatePoint(default, listed)!.Value.X - close.TranslatePoint(default, listed)!.Value.X - close.Bounds.Width, 0, 8);
            Click(window, close, new Rect(close.Bounds.Size).Center);
            await Drawn();
            Assert.Null(vm.OpenTask);
            Assert.Empty(vm.VisibleTasks);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task OnlyBlockingQuotaHoldsLeaveQueue() => Run((_, vm, _) =>
    {
        vm.IsExpanded = true;
        var held = Task_("held", AgentTaskStage.WaitsForReset, canStop: true) with
        {
            App = "claude@work", ProjectKey = "p", Position = 1, ResumeAt = Now.AddHours(1),
            CanEditQueue = true, QuotaBlocks = ["Second"]
        };
        var next = Task_("next", AgentTaskStage.Queued, "Second") with { ProjectKey = "p", Position = 2 };
        vm.ShowTaskList([next, held], Now);
        vm.SelectedTab = TaskTab.NeedsYou;
        var row = Assert.Single(vm.VisibleTasks);
        Assert.True(row.CanEdit && row.CanStop);
        Assert.Contains("claude@work", row.Caption);
        Assert.Contains("Second", row.Caption);
        Assert.Equal((1, 1, 2), (vm.NeedsCount, vm.QueueCount, vm.Tasks.Count));
        vm.ShowTaskList([held with { QuotaBlocks = [] }], Now);
        Assert.Equal((0, 1), (vm.NeedsCount, vm.QueueCount));
        Assert.DoesNotContain("Second", Assert.Single(vm.VisibleTasks).Tip);
        return Task.CompletedTask;
    });

    [Fact]
    public Task TaskTabsFollowNonemptyGroupsAndProjects() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520 };
        try
        {
            window.Show();
            var strip = window.FindControl<Panel>("TaskTabs")!;
            async Task Show(string name, AgentTaskView[] rows, TaskTab? selected, params string[] titles)
            {
                vm.ShowTaskList(rows, Now);
                await Drawn();
                var tabs = strip.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("taskTab")).ToArray();
                Assert.Equal(titles, tabs.Select(b => Avalonia.Automation.AutomationProperties.GetName(b)));
                Assert.Equal(selected, tabs.SingleOrDefault(b => b.Classes.Contains("selected"))?.CommandParameter);
                Assert.Equal(selected != null, strip.IsEffectivelyVisible);
                if (selected != null)
                {
                    Assert.NotEmpty(vm.VisibleTasks);
                    Assert.InRange(strip.Children.Where(c => c.IsVisible).Sum(t => t.Bounds.Width), strip.Bounds.Width - 2, strip.Bounds.Width + 2);
                }
                else Assert.Empty(vm.VisibleTasks);
                Picture(window, "tabs-" + name);
            }
            var run = Task_("run", AgentTaskStage.Working, "Build desktop");
            var first = Task_("one", AgentTaskStage.Queued, "Run checks") with { ProjectKey = "one", Project = "desktop" };
            var second = first with { Id = "two", ProjectKey = "two", Project = "web" };
            var done = Task_("done", AgentTaskStage.Completed, "Prepare report", ended: true);
            await Show("none", [], null);
            await Show("two", [run, done], TaskTab.Running, "Running 1", "Completed 1");
            await Show("queue", [first, second, done], TaskTab.Queue, "Queue 2", "Completed 1");
            vm.SelectProjectCommand.Execute(second.ProjectKey);
            await Show("removed", [first, done], TaskTab.Queue, "Queue 1", "Completed 1");
            Assert.Equal(first.ProjectKey, Assert.Single(vm.QueueProjects).Key);
            await Show("restored", [run, first, second, done], TaskTab.Queue, "Running 1", "Queue 2", "Completed 1");
            Assert.Equal(2, vm.QueueProjects.Count);
            Assert.Equal(first.Id, Assert.Single(vm.VisibleTasks).Id);
            await Show("completed", [done], TaskTab.Completed, "Completed 1");
            await Show("cleared", [], null);
            await Show("draft", [run, Task_("draft", AgentTaskStage.Draft, "Check release")], TaskTab.NeedsYou, "Running 1", "Needs you 1");
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ProposedModelIsOnlyShownOnDraftsAndReportedFieldsReplaceOverrides() => Run((_, vm, _) =>
    {
        vm.IsExpanded = true;
        var draft = Task_("same", AgentTaskStage.Draft) with
        {
            Overrides = new("requested", "high"), Effective = new("requested", "high"),
            ProposedModel = true, ProposedEffort = true, NeverSent = true
        };
        vm.ShowTaskList([draft], Now);
        var row = Assert.Single(vm.VisibleTasks);
        Assert.Equal("web · Codex · requested · High", row.Metadata);
        void Check(AgentTaskView task, string metadata)
        {
            vm.ShowTaskList([task], Now);
            Assert.Same(row, Assert.Single(vm.VisibleTasks));
            Assert.Equal(metadata, row.Metadata);
        }
        Check(draft with { Stage = AgentTaskStage.PendingDispatch }, "web · Codex · requested · High");
        Check(draft with { Effective = new("", "high") }, "web · Codex · High");
        Check(draft with { Stage = AgentTaskStage.Queued }, "Codex · requested · High");
        var run = draft with { Stage = AgentTaskStage.Working, NeverSent = false };
        Check(run, "web · Codex");
        Assert.DoesNotContain("requested", row.FullState);
        Assert.Empty(row.ModelSummary);
        Check(run with { Effective = new("requested", "low"), ProposedEffort = false }, "web · Codex · Low");
        Check(run with { Effective = new("actual", "high"), ProposedModel = false }, "web · Codex · actual");
        var actual = run with { Effective = new("actual", "low"), ProposedModel = false, ProposedEffort = false };
        Check(actual, "web · Codex · actual · Low");
        Assert.Contains("actual · Low", row.FullState);
        Check(run with { Stage = AgentTaskStage.NeedsUser }, "web");
        Check(actual with { Stage = AgentTaskStage.Completed, Ended = Now }, "web");
        Check(run with { Stage = AgentTaskStage.Unresolved, Ended = Now, Work = new("user", 1, [new(1, "user", "Review")], null) }, "web");
        return Task.CompletedTask;
    });

    [Fact]
    public Task OnlyEligibleRowsFeedTheFourTabsDuringHandoffAndRefresh() => Run((_, vm, _) =>
    {
        vm.IsExpanded = true;
        var run = Task_("active", AgentTaskStage.Working) with { ProjectKey = "other", Project = "ok-wuthering-waves" };
        var changed = Task_("correction", AgentTaskStage.Working, changes: new AgentTaskChange("Edit", Delivery.Unconfirmed));
        var uncertain = Task_("unsure", AgentTaskStage.Unconfirmed);
        var wait = Task_("wait", AgentTaskStage.WaitsForTask) with { ProjectKey = "p", Blocked = "Waiting for a24f24db" };
        var merge = Task_("merge", AgentTaskStage.Queued) with { Here = true, ProjectFolder = "p" };
        var prior = Task_("a24f24db", AgentTaskStage.Unfinished, ended: true) with
        {
            ProjectKey = "p"
        };
        var approval = Task_("approval", AgentTaskStage.NeedsUser);
        var user = prior with { Id = "mixed", Stage = AgentTaskStage.Unresolved, Work = new("user", 2, [new(2, "user", "Choose")], null) };
        var done = Task_("done", AgentTaskStage.Completed, ended: true);
        vm.ShowTaskList([prior, run, changed, uncertain, merge, wait, approval, user, done], Now);
        Assert.Equal(("Running 1", "Needs you 4", "Queue 2", "Completed 2"), (vm.RunningTitle, vm.NeedsTitle, vm.QueueTitle, vm.CompletedTitle));
        var visible = new List<string>();
        foreach (var tab in Enum.GetValues<TaskTab>())
        {
            vm.SelectTabCommand.Execute(tab);
            visible.AddRange(Ids(vm.VisibleTasks));
        }
        Assert.Equal(Ids(vm.Tasks).Order(), visible.Order());
        Assert.Equal([prior.Id, done.Id], Ids(vm.EndedTasks));
        Assert.Equal("1. Your action · Choose", vm.Tasks.Single(t => t.Id == user.Id).Detail);
        Assert.True(vm.CanClearTasks);
        Assert.Equal("p", Assert.Single(vm.QueueProjects).Key);
        vm.SelectedTab = TaskTab.Queue;
        Assert.Equal(["merge", "wait"], Ids(vm.VisibleTasks));
        var attempt = wait with { Id = "attempt", Summary = "Continue rebalancing" };
        vm.ShowTaskList([prior with { Stage = AgentTaskStage.Unresolved, Work = new("handling", 2, [new(2, "user", "Choose")], attempt.Id) }, attempt], Now);
        Assert.Equal(attempt.Id, Assert.Single(vm.VisibleTasks).Id);
        Assert.Empty(vm.EndedTasks);
        vm.ShowTaskList([attempt with { Stage = AgentTaskStage.Working, StillOpen = "Wait for release" }], Now);
        Assert.Empty(vm.QueueProjects);
        Assert.True(vm.IsRunningTab);
        Assert.Equal(attempt.Id, Assert.Single(vm.VisibleTasks).Id);
        // A report can still hold other work until reviewed, without being queued itself.
        vm.ShowTaskList([prior with { PausedProject = true, CanResumeProject = true },
            attempt with { Stage = AgentTaskStage.Stopped, Ended = Now }], Now);
        Assert.True(vm.IsNeedsYouTab && !vm.ShowQueueStrip);
        Assert.True(Assert.Single(vm.VisibleTasks).CanResumeProject);
        Assert.Equal([attempt.Id], Ids(vm.EndedTasks));
        Assert.Equal("Completed 1", vm.CompletedTitle);
        vm.ShowTaskList([done], Now);
        Assert.Empty(vm.QueueProjects);
        Assert.Equal(done.Id, Assert.Single(vm.VisibleTasks).Id);
        Assert.False(vm.ShowQueueStrip);
        return Task.CompletedTask;
    });

    [Fact]
    public Task CompletionLabelsUseTheLocalCalendarAndTheRecordedFinish() => Run(async (_, vm, _) =>
    {
        var noon = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Local).ToUniversalTime();
        var finish = noon.AddMinutes(-5);
        var done = Task_("a", AgentTaskStage.Completed, ended: true) with { Ended = finish };
        vm.IsExpanded = true;
        vm.SelectedTab = TaskTab.Completed;
        foreach (var (now, label) in new[]
        {
            (finish.AddSeconds(59), "Just now"), (noon, "5 min ago"),
            (finish.AddHours(2), "2 hr ago"), (noon.AddHours(12), "Yesterday"),
            (noon.AddHours(36), "2 days ago")
        })
        {
            vm.ShowTaskList([done], now);
            var item = Assert.Single(vm.VisibleTasks);
            Assert.Equal(label, item.CardTime);
            Assert.Contains(finish.ToLocalTime().ToString("G"), item.FullState);
        }
        await InChinese(async () =>
        {
            await Task.CompletedTask;
            vm.ShowTaskList([done], noon);
            Assert.Equal("5 分钟前", Assert.Single(vm.VisibleTasks).CardTime);
        });
        vm.ShowTaskList([done with { Ended = null }], noon);
        Assert.Empty(Assert.Single(vm.VisibleTasks).CardTime);
    });

    [Fact]
    public Task TaskTabsSeparateHoverSelectionAndKeyboardFocus() => Run((host, vm, _) => InChinese(async () =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520 };
        try
        {
            window.Show();
            await Drawn();
            vm.IsExpanded = true;
            vm.ShowTaskList([
                Task_("ask", AgentTaskStage.NeedsUser, "选择平台"),
                Task_("first", AgentTaskStage.Queued, "修复登录页") with { ProjectKey = "web", Project = "网站" },
                Task_("second", AgentTaskStage.Queued, "排查刷新问题") with { ProjectKey = "desktop", Project = "桌面应用" },
                Task_("open", AgentTaskStage.Completed, "核对测试结果", ended: true)
            ], Now);
            vm.SelectedTab = TaskTab.Completed;
            await Drawn();
            Assert.True(Assert.Single(vm.VisibleTasks).IsDone);
            var tabs = window.FindControl<Panel>("TaskTabs")!.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("taskTab")).ToArray();
            Border Part(Button tab, string name) => tab.GetVisualDescendants().OfType<Border>().Single(b => b.Name == name);
            async Task Hover(Button tab)
            {
                window.MouseMove(tab.TranslatePoint(new Rect(tab.Bounds.Size).Center, window)!.Value);
                await Drawn();
                var content = tab.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_ContentPresenter");
                Assert.Same(window.FindResource("SurfaceHoverBrush"), content.Background);
                Assert.True(content.CornerRadius.TopLeft > 0);
                Assert.True(content.Bounds.Width < tab.Bounds.Width && content.Bounds.Height < tab.Bounds.Height);
            }
            Assert.True(tabs[1].Focus(NavigationMethod.Tab));
            await Hover(tabs[2]);
            Assert.NotNull(Part(tabs[1], "FocusRing").BorderBrush);
            Assert.Null(Part(tabs[2], "FocusRing").BorderBrush);
            Assert.False(Part(tabs[2], "Indicator").IsVisible);
            Assert.True(Part(tabs[3], "Indicator").IsVisible);
            Picture(window, "tabs-hover");

            vm.SelectedTab = TaskTab.Queue;
            await Drawn();
            var projects = window.FindControl<ItemsControl>("ProjectTabs")!.GetVisualDescendants().OfType<Button>().ToArray();
            Assert.True(projects[1].Focus(NavigationMethod.Tab));
            await Hover(projects[0]);
            Assert.NotNull(Part(projects[1], "FocusRing").BorderBrush);
            Assert.True(Part(projects[0], "Indicator").IsVisible);
            Picture(window, "projects-hover");
        }
        finally { window.Close(); }
    }));

    [Fact]
    public Task ProjectTabsKeepQueueOrderAndScopeAcrossRefresh() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520 };
        try
        {
            window.Show();
            var name = new string('A', 100);
            AgentTaskView Queued(string id, string key) => Task_(id, AgentTaskStage.Queued, canStop: true) with
            {
                Movable = true, Project = name, ProjectKey = key, Joins = [("other", 1, "Other")], Position = 2,
                Blocked = "Waiting for X", Parallel = new(true, false, "Same files")
            };
            var a = Queued("a", "one");
            var b = Queued("b", "two") with { BlockedByPause = true, CanResumeProject = true, Blocked = "Queue paused by X" };
            var more = Enumerable.Range(3, 12).Select(i => Queued($"q{i}", $"p{i}")).ToArray();
            vm.ShowTaskList([a, b, .. more], Now);
            Assert.True(vm.IsQueueTab && vm.ShowProjects);
            vm.SelectTabCommand.Execute(TaskTab.Queue);
            Assert.Equal("Queue 14", vm.QueueTitle);
            Assert.Equal("a", Assert.Single(vm.VisibleTasks).Id);
            var first = window.FindControl<ItemsControl>("ProjectTabs")!;
            await Drawn();
            var projectButtons = first.GetVisualDescendants().OfType<Button>().ToList();
            Assert.Equal(14, projectButtons.Count);
            Assert.True(projectButtons[0].Focus());
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            window.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            await Drawn();
            var focused = Assert.Single(first.GetVisualDescendants().OfType<Button>(), b => b.IsFocused);
            Assert.Contains("selected", focused.Classes);
            Assert.NotNull(focused.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "FocusRing").BorderBrush);
            vm.ShowTaskList([b, a, b with { Id = "third", Position = 3 }, .. more], Now);
            Assert.Equal(["b", "third"], Ids(vm.VisibleTasks));
            vm.SelectTabCommand.Execute(TaskTab.NeedsYou);
            vm.SelectTabCommand.Execute(TaskTab.Queue);
            await Drawn();
            Assert.Equal("two", Assert.Single(vm.QueueProjects, p => p.Selected).Key);
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            Assert.All(vm.VisibleTasks, row =>
            {
                Assert.True(row.Movable && row.CanJoin && !row.ShowCombine && row.CanResumeProject);
                Assert.Equal("Codex · Queue paused by X", row.Caption);
            });
            var buttons = list.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
            Assert.DoesNotContain(buttons, b => b.Classes.Contains("combineTask"));
            Assert.Equal(2, buttons.Count(b => b.Command == vm.ResumeProjectCommand));
            Assert.All(buttons, button =>
            {
                Assert.True(button.Bounds.Height >= 20);
                var left = button.TranslatePoint(default, list)!.Value.X;
                Assert.InRange(left, 0, list.Bounds.Width - button.Bounds.Width + 0.5);
            });
            vm.SelectProjectCommand.Execute("p14");
            await Drawn();
            Assert.Equal("q14", Assert.Single(vm.VisibleTasks).Id);
            var scroll = window.FindControl<ScrollViewer>("ProjectScroller")!;
            Assert.True(scroll.Offset.X > 0);
            Picture(window, "projects-overflow");
            vm.ShowTaskList([a], Now);
            Assert.Equal("a", Assert.Single(vm.VisibleTasks).Id);
            Assert.Equal("Queue 1", vm.QueueTitle);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ATaskMovesOnByItselfWhenItsRequestIsSettled() => Run(async (_, vm, _) =>
    {
        await Task.CompletedTask;
        vm.IsExpanded = true;
        var other = Task_("other", AgentTaskStage.Working);
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.NeedsUser) with { Attention = "Say ready." }], Now);
        var item = vm.ActiveTasks[0];
        Assert.Equal(("a", true, "The agent reports: Say ready.", true), (item.Id, item.IsAttention, item.Detail, vm.TaskNeedsUser));
        Assert.Equal(["a"], vm.TasksWithNeeds);
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.Working)], Now);
        Assert.Equal(["other", "a"], Ids(vm.ActiveTasks));
        Assert.Equal((false, "", false), (item.IsAttention, item.Detail, vm.TaskNeedsUser));
        Assert.Empty(vm.TasksWithNeeds);
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.WaitsForReset) with { ResumeAt = Now.AddHours(1) }], Now);
        Assert.Equal((false, true), (item.IsAttention, item.IsWaiting));
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.Unverified, ended: true)], Now);
        Assert.Equal(["a", "other"], Ids(vm.ActiveTasks));
        // It is over, so it does not open the small view.
        Assert.False(vm.TaskNeedsUser);
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.Completed, ended: true)], Now);
        Assert.Same(item, Assert.Single(vm.EndedTasks));
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.Completed, ended: true)], Now.AddHours(2));
        Assert.Same(item, Assert.Single(vm.EndedTasks));
        vm.ShowTaskList([], Now);
    });

    [Fact]
    public Task AllProblemsStayReachableAndClearingTheFinishedOnesKeepsThem() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            AgentTaskView[] tasks = [Task_("ask", AgentTaskStage.NeedsUser), .. Enumerable.Range(1, 5).Select(i => Task_($"p{i}", AgentTaskStage.Failed, ended: true)),
                Task_("ok", AgentTaskStage.Completed, ended: true), Task_("off", AgentTaskStage.Stopped, ended: true)];
            vm.ShowTaskList(tasks, Now);
            await Drawn();
            vm.SelectedTab = TaskTab.NeedsYou;
            await Drawn();
            Assert.Equal(["ask", "p1", "p2", "p3", "p4", "p5"], Ids(vm.VisibleTasks));
            Assert.Equal("Needs you 6", vm.NeedsTitle);
            Assert.True(vm.CanClearProblems);
            Assert.False(vm.CanClearTasks);
            var clear = window.FindControl<Button>("ClearFinished")!;
            var problems = window.FindControl<Button>("ClearProblems")!;
            var divider = window.FindControl<Border>("TaskDivider")!;
            var list = window.FindControl<ScrollViewer>("ActiveTaskList")!;
            var tabs = window.FindControl<Panel>("TaskTabs")!;
            Assert.True(problems.IsEffectivelyVisible && !clear.IsEffectivelyVisible);
            var y = divider.TranslatePoint(default, window)!.Value.Y;
            list.ScrollToEnd();
            await Drawn();
            Assert.True(list.Offset.Y > 0);
            Assert.Equal(y, divider.TranslatePoint(default, window)!.Value.Y);
            Assert.True(problems.Focus(NavigationMethod.Tab));
            Assert.True(problems.TranslatePoint(default, tabs)!.Value.X >= tabs.Bounds.Width);
            vm.SelectedTab = TaskTab.Completed;
            await Drawn();
            Assert.True(clear.IsEffectivelyVisible && !problems.IsEffectivelyVisible);
            Assert.True(clear.Focus(NavigationMethod.Tab));
            Assert.True(vm.CanClearTasks);
            Assert.False(vm.CanClearProblems);
            vm.SelectedTab = TaskTab.NeedsYou;
            // What it removes is only what is finished, never something that still needs the user.
            Assert.Equal(["ok", "off"], Ids(vm.EndedTasks));
            // Clearing issues is only offered when several ended.
            vm.ShowTaskList(tasks[..3], Now);
            Assert.True(vm.CanClearProblems);
            // The small view only shows what asks now, without counts of what it does not show.
            vm.IsExpanded = false;
            Assert.Equal(["ask"], Ids(vm.ActiveTasks.Where(t => t.IsShown)));
            Assert.False(divider.IsEffectivelyVisible);
            vm.IsExpanded = true;
            Assert.All(vm.ActiveTasks, t => Assert.True(t.IsShown));
        }
        finally { vm.ShowTaskList([], Now); window.Close(); }
    });

    [Fact]
    public Task ANoticeGoesWhenItIsNoLongerTrueAndIsNotShownBesideItsTask() => Run(async (_, vm, _) =>
    {
        await Task.CompletedTask;
        var now = DateTime.UtcNow;
        var waiting = Task_("q", AgentTaskStage.WaitsForReset) with { ResumeAt = now.AddHours(1) };
        vm.OnTaskNotice(new("q", "codex", "Codex", "Fix it", TaskNoticeKind.WaitingForReset, now.AddHours(1), 0));
        vm.ShowTaskList([waiting], now);
        vm.IsExpanded = false;
        Assert.True(vm.ShowChatNotice);
        vm.IsExpanded = true;
        Assert.False(vm.ShowChatNotice);
        vm.ExpireTaskNotice(now.AddMinutes(30));
        Assert.NotEqual("", vm.ChatNotice);
        // Another notice has nothing to do with the task.
        var text = vm.ChatNotice;
        vm.ChatNotice = "You stopped this reply.";
        Assert.True(vm.ShowChatNotice);
        vm.ChatNotice = text;
        vm.ShowTaskList([Task_("q", AgentTaskStage.Working)], now.AddHours(1));
        Assert.Equal("", vm.ChatNotice);

        vm.OnTaskNotice(new("q", "codex", "Codex", "Fix it", TaskNoticeKind.Resumed, null, 1));
        vm.ExpireTaskNotice(DateTime.UtcNow.AddSeconds(5));
        Assert.NotEqual("", vm.ChatNotice);
        vm.ExpireTaskNotice(DateTime.UtcNow.AddSeconds(11));
        Assert.Equal("", vm.ChatNotice);
        vm.ShowTaskList([], Now);
    });

    [Fact]
    public Task ACardStopsAskingOnceItsTaskDoesNot() => Run(async (_, _, _) =>
    {
        await Task.CompletedTask;
        var report = AgentReport.Task(AgentReport.Prompt("prompt:t1", "t1", "Claude Code", "Record", "Demo", "chat-9", @"D:\demo", "Record", "Say ready.").Text)!;
        var card = new TaskReportCard { Task = report };
        string Where() => Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(card).OfType<SelectableTextBlock>().Single(t => t.Classes.Contains("where")).Text!;
        Assert.StartsWith("Needs you", Where());
        card.Needs = ["t1"];
        Assert.StartsWith("Needs you", Where());
        Assert.Contains("needsUser", card.Classes);
        var shown = card.Child;
        card.Needs = ["t1", "t2"];
        Assert.Same(shown, card.Child);
        card.Needs = ["t2"];
        Assert.StartsWith("No longer waiting for you", Where());
        Assert.DoesNotContain("needsUser", card.Classes);
    });

    /// <summary>Pictures of the task area for a person to look at. Without the variable it only checks that every state fits.</summary>
    [Theory]
    [InlineData(700, "en")]
    [InlineData(700, "zh")]
    [InlineData(520, "zh")]
    [InlineData(520, "en")]
    public Task TheTaskAreaFitsAtEveryWidth(int width, string language) => Run(async (host, vm, _) =>
    {
        Skyreach.Core.Localization.Localizer.Instance.SetLanguage(language);
        // Keep this layout fixture expanded regardless of foreground or cursor changes.
        var window = new OverlayWindow(host, vm) { Width = width, KeepPosition = true };
        try
        {
            window.Show();
            await Drawn(); // The new language refreshes the list once.
            window.Width = width;
            var zh = language == "zh";
            string S(string chinese, string english) => zh ? chinese : english;
            vm.ShowTaskList([
                Task_("ask", AgentTaskStage.NeedsUser, S("录制演示视频", "Record the demo"), canStop: true, app: "claude") with { AppName = "Claude Code", Attention = S("请收起面板，完成四步，再说“好了”。", "Fold the panel, do the four steps, then say ready.") },
                Task_("run", AgentTaskStage.Working, S("修复登录页报错，并为会话过期的情况补充测试", "Fix the login page and add tests for an expired session"), canStop: true) with { Step = new("Bash: dotnet test tests/Skyreach.Tests --filter Login", Now.AddMinutes(-7)) },
                Task_("run2", AgentTaskStage.Working, S("审查 PR", "Review the pull request"), canStop: true, app: "claude@work") with { Project = new string('P', 120), AppName = "Claude Code (work)" },
                Task_("limit", AgentTaskStage.WaitsForReset, S("重新设计任务展示", "Redesign the task area"), canStop: true, app: "claude") with { ProjectKey = "web", AppName = "Claude Code", ResumeAt = Now.AddMinutes(95) },
                Task_("next", AgentTaskStage.WaitsForTask, S("准备发布", "Prepare the release"), canStop: true),
                Task_("bad", AgentTaskStage.Failed, S("统计测试数量", "Count the tests"), problem: "The message was not delivered. stream disconnected before completion", ended: true, canRetry: true),
                Task_("open", AgentTaskStage.Unresolved, S("更新依赖", "Update the dependencies"), ended: true) with { Attention = S("推送被拒绝", "The push was refused") },
                Task_("ci", AgentTaskStage.Unresolved, S("发布构建", "Release build"), ended: true) with { Attention = S("构建仍在运行", "The build still runs"), Waiting = true },
                Task_("ok2", AgentTaskStage.Completed, S("复查", "Review"), ended: true),
                Task_("ok", AgentTaskStage.Completed, S("整理提交", "Sum up the commits"), ended: true)
            ], Now);
            await Drawn();
            var list = window.FindControl<ScrollViewer>("ActiveTaskList")!;
            var account = list.GetVisualDescendants().OfType<TextBlock>().Single(b => b.Classes.Contains("taskState") && b.Text?.StartsWith(" · Claude Code (work)") == true);
            Assert.False(account.TextLayout.TextLines.Single().HasCollapsed);
            Assert.All(list.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("task")), card =>
                Assert.All(card.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible), b => Assert.InRange(b.TranslatePoint(default, card)!.Value.X + b.Bounds.Width, 0, card.Bounds.Width + 0.5)));
            if (Environment.GetEnvironmentVariable("SKYREACH_RENDER") is { Length: > 0 } folder)
            {
                Save("groups");
                vm.SelectedTab = TaskTab.Completed;
                await Drawn();
                Save("groups-open");
                vm.SelectedTab = TaskTab.Running;
                vm.ReadTask = _ => new("Record", "Recording.", false, false);
                vm.ShowTaskCommand.Execute(vm.ActiveTasks[0]);
                await Drawn();
                Save("groups-details");
                vm.CloseTaskCommand.Execute(null);
                vm.SelectedTab = TaskTab.Queue;
                await Drawn();
                Save("queue");
                vm.SelectedTab = TaskTab.NeedsYou;
                await Drawn();
                Save("needs");
                void Save(string name)
                {
                    using var frame = window.CaptureRenderedFrame()!;
                    frame.Save(Path.Combine(folder, $"{name}-{width}-{language}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                }
            }
            foreach (var tab in Enum.GetValues<TaskTab>())
            {
                vm.SelectedTab = tab;
                await Drawn();
                window.UpdateLayout(); // On a busy computer the cards of this tab may not be there yet.
                Assert.True(vm.IsExpanded && list.IsEffectivelyVisible);
                var strip = window.FindControl<Panel>("TaskTabs")!;
                foreach (var (page, action) in new[] { (TaskTab.Queue, "QueueAction"), (TaskTab.Completed, "ClearFinished") })
                {
                    var button = window.FindControl<Button>(action)!;
                    Assert.Equal(tab == page, button.IsEffectivelyVisible);
                    if (page != tab) continue;
                    var label = strip.GetVisualDescendants().OfType<Button>().Single(b => b.CommandParameter is TaskTab target && target == page);
                    var group = label.FindAncestorOfType<Grid>()!;
                    Assert.Contains(group, button.GetVisualAncestors());
                    Assert.True(label.Bounds.Width > 45 && button.Bounds.Width >= 24);
                    Assert.True(label.Bounds.Right <= button.TranslatePoint(default, group)!.Value.X);
                    Assert.InRange(button.TranslatePoint(default, strip)!.Value.X + button.Bounds.Width, 1, strip.Bounds.Width + 1);
                    Assert.True(button.Focus(NavigationMethod.Tab));
                }
                Assert.NotEmpty(vm.VisibleTasks);
                Assert.All(vm.VisibleTasks, item =>
                {
                    var card = Card(item.Id);
                    Assert.InRange(card.Bounds.Height, 30, 62);
                    Assert.All(card.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible), b =>
                        Assert.InRange(b.TranslatePoint(default, card)!.Value.X + b.Bounds.Width, 0, card.Bounds.Width + 0.5));
                });
            }
            Control Card(string id) => vm.SelectedTab == TaskTab.Completed
                ? list.GetVisualDescendants().OfType<TaskReportCard>().Single(r => r.Task?.Id == id).FindAncestorOfType<Grid>()!
                : list.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("task") && b.DataContext is TaskItem t && t.Id == id);
        }
        finally
        {
            Skyreach.Core.Localization.Localizer.Instance.SetLanguage("en");
            vm.ShowTaskList([], Now);
            window.Close();
        }
    });
}

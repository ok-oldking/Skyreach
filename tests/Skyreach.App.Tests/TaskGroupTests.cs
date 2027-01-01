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
            Assert.Equal("web · Account name · Sonnet · High · Waiting for files", Assert.Single(vm.VisibleTasks).Caption);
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
        var row = vm.VisibleTasks.Single(t => t.Id == "held");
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
            Assert.Same(row, Assert.Single(vm.Tasks));
            Assert.Equal(metadata, row.Metadata);
        }
        Check(draft with { Stage = AgentTaskStage.PendingDispatch }, "web · Codex · requested · High");
        Check(draft with { Effective = new("", "high") }, "web · Codex · High");
        Check(draft with { Stage = AgentTaskStage.Queued }, "web · Codex · requested · High");
        var run = draft with { Stage = AgentTaskStage.Working, NeverSent = false };
        Check(run, "web · Codex");
        Assert.DoesNotContain("requested", row.FullState);
        Assert.Empty(row.ModelSummary);
        Check(run with { Effective = new("requested", "low"), ProposedEffort = false }, "web · Codex · Low");
        Check(run with { Effective = new("actual", "high"), ProposedModel = false }, "web · Codex · actual");
        var actual = run with { Effective = new("actual", "low"), ProposedModel = false, ProposedEffort = false };
        Check(actual, "web · Codex · actual · Low");
        Assert.Contains("actual · Low", row.FullState);
        Check(run with { Stage = AgentTaskStage.NeedsUser }, "web · Codex");
        Check(actual with { Stage = AgentTaskStage.Completed, Ended = Now }, "web");
        Check(run with { Stage = AgentTaskStage.Unresolved, Ended = Now, Work = new("user", 1, [new(1, "user", "Review")], null) }, "web · Codex");
        return Task.CompletedTask;
    });

    [Fact]
    public Task CompletionLabelsUseTheLocalCalendarAndTheRecordedFinish() => Run(async (_, vm, _) =>
    {
        var noon = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Local).ToUniversalTime();
        var finish = noon.AddMinutes(-5);
        var done = Task_("a", AgentTaskStage.Completed, ended: true) with { Ended = finish };
        vm.IsExpanded = true;
        foreach (var (now, label) in new[]
        {
            (finish.AddSeconds(59), "Just now"), (noon, "5 min ago"),
            (finish.AddHours(2), "2 hr ago"), (noon.AddHours(12), "Yesterday"),
            (noon.AddHours(36), "2 days ago")
        })
        {
            vm.ShowTaskList([done], now);
            var item = Assert.Single(vm.EndedTasks);
            Assert.Equal(label, item.CardTime);
            Assert.Contains(finish.ToLocalTime().ToString("G"), item.FullState);
        }
        await InChinese(async () =>
        {
            await Task.CompletedTask;
            vm.ShowTaskList([done], noon);
            Assert.Equal("5 分钟前", Assert.Single(vm.EndedTasks).CardTime);
        });
        vm.ShowTaskList([done with { Ended = null }], noon);
        Assert.Empty(Assert.Single(vm.EndedTasks).CardTime);
    });

    [Fact]
    public Task ATaskMovesOnByItselfWhenItsRequestIsSettled() => Run(async (_, vm, _) =>
    {
        await Task.CompletedTask;
        vm.IsExpanded = true;
        var other = Task_("other", AgentTaskStage.Working);
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.NeedsUser) with { Attention = "Say ready." }], Now);
        var item = vm.ActiveTasks.Single(t => t.Id == "a");
        Assert.Equal(("a", true, "The agent reports: Say ready.", true), (item.Id, item.IsAttention, item.Detail, vm.TaskNeedsUser));
        Assert.Equal(["a"], vm.TasksWithNeeds);
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.Working)], Now);
        Assert.Equal(["other", "a"], Ids(vm.ActiveTasks));
        Assert.Equal((false, "", false), (item.IsAttention, item.Detail, vm.TaskNeedsUser));
        Assert.Empty(vm.TasksWithNeeds);
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.WaitsForReset) with { ResumeAt = Now.AddHours(1) }], Now);
        Assert.Equal((false, true), (item.IsAttention, item.IsWaiting));
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.Unverified, ended: true)], Now);
        Assert.Equal(["other"], Ids(vm.ActiveTasks));
        // It is over, so it does not open the small view.
        Assert.False(vm.TaskNeedsUser);
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.Completed, ended: true)], Now);
        Assert.Same(item, Assert.Single(vm.EndedTasks));
        vm.ShowTaskList([other, Task_("a", AgentTaskStage.Completed, ended: true)], Now.AddHours(2));
        Assert.Same(item, Assert.Single(vm.EndedTasks));
        vm.ShowTaskList([], Now);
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
}

using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.VisualTree;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>A finished task with a result stays at the top of the list until its result was opened.</summary>
public partial class CompanionOverlayTests
{
    private static AgentTaskView Result(string id, int minutesAgo, string summary = "Review") =>
        Task_(id, AgentTaskStage.Completed, summary, ended: true) with { Unread = true, HasDetailedResult = true, Ended = Now.AddMinutes(-minutesAgo), Submitted = Now.AddHours(-1) };

    private static async Task OpenCard(Window window, ViewModels.OverlayViewModel vm, string id)
    {
        var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
        var button = list.ContainerFromItem(vm.VisibleTasks.Single(t => t.Id == id))!.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("task"));
        Click(window, button, new Rect(button.Bounds.Size).Center);
        await Drawn();
    }

    [Theory]
    [InlineData(360, "zh")]
    [InlineData(390, "en")]
    [InlineData(700, "en")]
    public Task UnreadResultsLeadTheListUntilEachOneWasOpened(int width, string language) => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, width, language);
        string S(string zh, string en) => Say(language, zh, en);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            // The new language refreshes the real list once, which is empty here.
            await Drawn();
            (vm.Prompt, vm.ReplyText) = (S("现在进度如何？", "How is it going?"), S("一切正常。", "All is well."));
            AgentTaskView Waits(string id, int position) => Task_(id, AgentTaskStage.Queued, S("检查设置", "Check settings"), canStop: true) with { ProjectKey = "web", Position = position, Movable = true, Submitted = Now.AddMinutes(-position) };
            var run = Task_("run", AgentTaskStage.Working, S("检查登录页布局", "Check the login page"), canStop: true);
            var (one, two) = (Result("one", 30, S("审核 PR 12", "Review PR 12")), Result("two", 2, S("审核 PR 15", "Review PR 15")));
            var status = Task_("status", AgentTaskStage.Completed, ended: true);
            // Something that needs the user comes before them.
            var asks = Task_("asks", AgentTaskStage.NeedsUser) with { Submitted = Now.AddMinutes(-50) };
            AgentTaskView[] tasks = [run, asks, Waits("q1", 1), Waits("q2", 2), status, one, two];
            string[] rest = ["run", "q1", "q2"];
            vm.ShowTaskList(tasks, Now);
            await Drawn();
            Assert.Equal(["asks", "two", "one", .. rest], Ids(vm.VisibleTasks));
            Assert.Equal(S("已完成", "Completed"), vm.VisibleTasks[1].AccessibleName.Split(" · ")[0]);
            Assert.False(vm.VisibleTasks[1].Movable);
            Look(window, $"unread-{width}-{language}");

            // Pointing at a card, a refresh in another order and the small view open nothing.
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var report = list.ContainerFromIndex(1)!;
            var badge = Assert.Single(report.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("completedReport"));
            Assert.True(badge.IsEffectivelyVisible);
            Assert.Equal(new Size(24, 24), badge.Bounds.Size);
            Assert.Equal(new CornerRadius(12), badge.CornerRadius);
            Assert.Equal(Color.Parse("#2E2BC28F"), Assert.IsAssignableFrom<ISolidColorBrush>(badge.Background).Color);
            var check = Assert.IsType<PathIcon>(badge.Child);
            Assert.Same(Application.Current!.FindResource("IconCheck"), check.Data);
            Assert.Same(Application.Current!.FindResource("SuccessBrush"), check.Foreground);
            Assert.DoesNotContain(report.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>(), e => e.Classes.Contains("task") && e.IsEffectivelyVisible);
            var title = report.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("taskTitle"));
            Assert.Single(title.TextLayout.TextLines);
            Assert.True(On(badge, report).Right < On(title, report).Left);
            Assert.InRange(report.Bounds.Height - list.ContainerFromIndex(3)!.Bounds.Height, -2, 2);
            window.MouseMove(list.ContainerFromIndex(0)!.TranslatePoint(new Point(30, 10), window)!.Value);
            vm.ShowTaskList([.. tasks.Reverse()], Now.AddMinutes(1));
            vm.IsExpanded = false;
            Assert.DoesNotContain(vm.VisibleTasks, t => t.Unread && t.IsShown);
            vm.IsExpanded = true;
            await Drawn();
            Assert.Equal(["asks", "two", "one", .. rest], Ids(vm.VisibleTasks));

            // A result that cannot be read keeps its card, and nothing opens in its place.
            foreach (var nothing in new AgentTaskContent?[] { null, new("Request", "", true, false) })
            {
                vm.ReadTask = _ => nothing;
                await OpenCard(window, vm, "one");
                Assert.False(vm.HasOpenTask);
                Assert.Equal(["asks", "two", "one", .. rest], Ids(vm.VisibleTasks));
            }
            vm.ReadTask = id => new("Request", "Report " + id, true, true);
            await OpenCard(window, vm, "run");
            vm.CloseTaskCommand.Execute(null);
            await Drawn();
            Assert.Equal(["asks", "two", "one", .. rest], Ids(vm.VisibleTasks));

            using (var seen = new ListRecorder(window))
            {
                await OpenCard(window, vm, "one");
                Assert.Equal(("one", "Report one"), (vm.OpenTask?.Id, vm.TaskMarkdown));
                Assert.True(window.FindControl<Grid>("TaskDetails")!.IsEffectivelyVisible);
                Assert.Equal(["asks", "two", .. rest], Ids(vm.VisibleTasks));
                tasks[5] = one with { Unread = false };
                vm.ShowTaskList(tasks, Now);
                await Drawn();
                // It stays open while the list changes.
                Assert.Equal(("one", "Report one"), (vm.OpenTask?.Id, vm.TaskMarkdown));
                seen.Take();
                vm.CloseTaskCommand.Execute(null);
                await Drawn();
                Assert.DoesNotContain(seen.Take(), s => s.Contains("one"));
            }
            Assert.Equal(["asks", "two", .. rest], Ids(vm.VisibleTasks));
            // Only the card is gone.
            var done = vm.EndedTasks.Single(t => t.Id == "one");
            vm.ShowTaskCommand.Execute(done);
            Assert.Equal("Report one", vm.TaskMarkdown);
            vm.CloseTaskCommand.Execute(null);

            // A card that was read does not come back, and a new one has its own.
            vm.ShowTaskList([.. tasks, Result("three", 1)], Now);
            Assert.Equal(["asks", "three", "two", .. rest], Ids(vm.VisibleTasks));
        }
        finally { vm.ShowTaskList([], Now); window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ADraftIsAboveUnreadResults(bool countdown) => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, 390, "en");
        try
        {
            window.Show();
            vm.IsExpanded = true;
            (vm.Prompt, vm.ReplyText) = ("Question", "Answer");
            var run = Task_("run", AgentTaskStage.Working, canStop: true);
            var draft = Task_("draft", countdown ? AgentTaskStage.PendingDispatch : AgentTaskStage.Draft, canStop: true) with { CanSend = true, NeverSent = true, CountdownLeft = countdown ? TimeSpan.FromSeconds(30) : null };
            vm.ShowTaskList([run, Result("one", 9)], Now);
            await Drawn();
            using var seen = new ListRecorder(window);
            vm.ShowTaskList([run, draft, Result("one", 9)], Now);
            await Drawn();
            Assert.Equal(["draft,one,run"], seen.Take());
            // A result that comes meanwhile has its place below the draft.
            vm.ShowTaskList([run, draft, Result("one", 9), Result("two", 1)], Now);
            await Drawn();
            Assert.Equal(["draft,two,one,run"], seen.Take());
            vm.ShowTaskList([run, Result("one", 9), Result("two", 1)], Now);
            await Drawn();
            Assert.Equal(["two,one,run"], seen.Take());
        }
        finally { vm.ShowTaskList([], Now); window.Close(); }
    });

    [Fact]
    public Task ResultsThatStillNeedTheUserAreOnTopAndNoUnreadCards() => Run((_, vm, _) =>
    {
        vm.IsExpanded = true;
        var merge = Result("merge", 1) with { MergeActions = [new("m", "branch", "Conflict", false, true, false)] };
        var open = Result("open", 1) with { Stage = AgentTaskStage.Unresolved, Attention = "Decide" };
        vm.ShowTaskList([Task_("run", AgentTaskStage.Working) with { Submitted = Now.AddHours(-2) }, merge, open], Now);
        Assert.Equal(["merge", "run"], Ids(vm.VisibleTasks));
        vm.ReadTask = _ => new("Request", "Report", true, true);
        vm.ShowTaskCommand.Execute(vm.VisibleTasks[0]);
        vm.CloseTaskCommand.Execute(null);
        Assert.Equal(["merge", "run"], Ids(vm.VisibleTasks));
        vm.ShowTaskList([], Now);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OpeningOneRealResultReadsOnlyThatOne(bool fromTheConversation) => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("web").FullName;
        UiFakeOther Agent(string app) => new(project, app) { Active = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        UiFakeOther[] workers = [Agent("claude"), Agent("claude@work"), Agent("dsh")];
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.CreateSubdirectory("state").FullName, workers);
        host.Agents = agents;
        const string firstBody = "## Review\n- A stale token still grants access after logout.\n- A retry can charge the same order twice.";
        const string secondBody = "Latency by route\n- Search takes 480 ms on cold start.\n- History takes 82 ms with a full cache.";
        const string routine = "Updated the settings and verified the build.";
        foreach (var (worker, answer) in workers.Zip([firstBody + "\n\nSKYREACH: done | Reviewed.", secondBody + "\nSKYREACH: done | Measured latency.", routine + "\nSKYREACH: done | Settings updated."]))
        {
            var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { project, app = worker.App, message = worker.App, summary = worker.App, work = AgentTools.WorkRead, dispatch = "immediate" }), true, default);
            Assert.False(sent.Error, sent.Text);
            await Until(() => worker.Starts == 1);
            vm.IsExpanded = true;
            vm.RefreshTasks();
            Assert.Contains(vm.VisibleTasks, t => t.IsRunning && t.Summary == worker.App);
            worker.Active!.SetResult(new(true, null, answer));
            await Until(() => agents.Snapshot().Single(t => t.Summary == worker.App).Ended != null);
            var report = Assert.IsType<AgentReport>(agents.NextReport());
            Assert.Equal(answer.Split("\nSKYREACH:")[0].TrimEnd(), report.Body);
            Assert.Equal(answer.Split("done | ")[1], report.Say);
            agents.Reported(report.Id);
        }
        vm.IsExpanded = true;
        vm.RefreshTasks();
        Assert.Equal(["claude@work", "claude"], vm.VisibleTasks.Select(t => t.Summary));
        var first = vm.VisibleTasks[1];
        if (fromTheConversation) vm.ShowReportCommand.Execute(first.Finished! with { Result = firstBody });
        else vm.ShowTaskCommand.Execute(first);
        Assert.Equal(firstBody, vm.TaskMarkdown);
        Assert.Equal(["claude@work"], vm.VisibleTasks.Select(t => t.Summary));
        vm.RefreshTasks();
        vm.CloseTaskCommand.Execute(null);
        vm.RefreshTasks();
        Assert.Equal(["claude@work"], vm.VisibleTasks.Select(t => t.Summary));
        // The task, its result and the other ones are still there.
        Assert.Equal(3, agents.Snapshot().Count);
        Assert.Equal(firstBody, agents.Read(first.Id)?.Text);
        Assert.Single(agents.Snapshot(), t => t.Unread && t.HasDetailedResult);
        var ordinary = vm.EndedTasks.Single(t => t.Summary == "dsh");
        Assert.Equal(routine, agents.Read(ordinary.Id)?.Text);
        vm.ShowReportCommand.Execute(ordinary.Finished! with { Result = routine });
        Assert.Equal(routine, vm.TaskMarkdown);
        Assert.Equal(["claude@work"], vm.VisibleTasks.Select(t => t.Summary));
    });
}

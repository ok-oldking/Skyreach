using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [Fact]
    public Task ManualQueueActionFollowsTheSelectedProjectAndRemainsReachableWhenEmpty() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var one = state.Directory.CreateSubdirectory("first project").FullName;
        var two = state.Directory.CreateSubdirectory("second project").FullName;
        var first = new UiFakeOther(one);
        var second = new UiFakeOther(two, "dsh");
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, first, second);
        host.Agents = agents;
        foreach (var other in new[] { first, second })
        {
            var sent = await agents.CallAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
            {
                project = other.Project, app = other.App, message = "Test " + other.App, summary = "Test " + other.App, dispatch = "confirm"
            }), true, default);
            Assert.False(sent.Error, sent.Text);
        }
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520, Height = 400 };
        try
        {
            window.Show();
            vm.RefreshTasks();
            var a = agents.Snapshot().Single(t => t.App == first.App);
            var b = agents.Snapshot().Single(t => t.App == second.App);
            Assert.True(vm.IsNeedsYouTab);
            vm.SelectTabCommand.Execute(TaskTab.Queue);
            var button = window.FindControl<Button>("QueueAction")!;
            async Task Click(string label)
            {
                await Drawn();
                Assert.True(button.IsEffectivelyVisible && button.Bounds.Height >= 20);
                Assert.Equal(label, Avalonia.Automation.AutomationProperties.GetName(button));
                var point = button.TranslatePoint(new Rect(button.Bounds.Size).Center, window)!.Value;
                Assert.InRange(point.X, 0, window.Bounds.Width);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                await Drawn();
                Assert.Null(vm.OpenTask);
            }
            vm.SelectProjectCommand.Execute(a.ProjectKey);
            await Click("Pause queue");
            vm.SelectProjectCommand.Execute(b.ProjectKey);
            await Click("Pause queue");
            Assert.Equal(("Queue 0 Ⅱ", "Needs you 2"), (vm.QueueTitle, vm.NeedsTitle));
            Assert.True(await agents.SendDraftAsync(a.Id));
            vm.RefreshTasks();
            Assert.Equal(("Queue 1 Ⅱ", "Needs you 1"), (vm.QueueTitle, vm.NeedsTitle));
            Assert.Empty(vm.VisibleTasks);
            await Click("Resume queue");
            agents.Snapshot(out var held);
            Assert.Equal(a.ProjectKey, Assert.Single(held).Key);
            vm.SelectProjectCommand.Execute(a.ProjectKey);
            vm.SelectTabCommand.Execute(TaskTab.Running);
            vm.RefreshTasks();
            vm.SelectTabCommand.Execute(TaskTab.Queue);
            var row = Assert.Single(vm.VisibleTasks);
            Assert.StartsWith("Queue paused", row.Caption);
            Assert.DoesNotContain(a.Project, row.Caption);
            Assert.True(await agents.StopTaskAsync(a.Id));
            Assert.True(await agents.StopTaskAsync(b.Id));
            vm.RefreshTasks();
            Assert.Equal("Queue 0 Ⅱ", vm.QueueTitle);
            Assert.True(vm.EmptyTab);
            await Click("Resume queue");
            Assert.Equal("Queue 0", vm.QueueTitle);
            Assert.Equal(0, first.Starts + second.Starts);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task CancelOnADraftRemovesItsCountWithoutOpeningDetailsOrDispatching() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("project").FullName;
        var other = new UiFakeOther(project);
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, other);
        host.Agents = agents;
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520 };
        try
        {
            window.Show();
            var answer = await agents.CallAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
            {
                project, app = "claude", message = "Test only", summary = "Test only", acceptance = "Cancel", dispatch = "confirm"
            }), true, default);
            Assert.False(answer.Error, answer.Text);
            vm.RefreshTasks();
            await Drawn();
            Assert.Equal(("Needs you 1", "Queue 0"), (vm.NeedsTitle, vm.QueueTitle));
            var cancel = Assert.Single(window.FindControl<ItemsControl>("ActiveTaskItems")!.GetVisualDescendants().OfType<Button>(),
                b => b.IsEffectivelyVisible && b.Content as string == "Cancel");
            Assert.Same(vm.StopTaskCommand, cancel.Command);
            var point = cancel.TranslatePoint(new Rect(cancel.Bounds.Size).Center, window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await Drawn();
            Assert.Null(vm.OpenTask);
            Assert.True(vm.IsNeedsYouTab && vm.EmptyTab);
            Assert.Equal(("Needs you 0", "Queue 0", "Running 0"), (vm.NeedsTitle, vm.QueueTitle, vm.RunningTitle));
            Assert.Equal(0, other.Starts);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task DragAndMessageReorderTheSameGroupedDraftCards() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("project").FullName;
        var other = new UiFakeOther(project);
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, other);
        host.Agents = agents;
        async Task Call(string tool, object input)
        {
            var result = await agents.CallAsync(tool, JsonSerializer.SerializeToElement(input), true, default);
            Assert.False(result.Error, result.Text);
        }
        Task Draft(string name, string group_into = "") => Call(AgentTools.Send,
            new { project, app = "claude", message = name, summary = name, acceptance = "Check " + name,
                dispatch = "confirm", group_into, reason = "Share the fixture" });

        await Draft("First");
        var first = agents.Snapshot().Single().Id;
        await Draft("Added", first);
        await Draft("Second");
        var second = agents.Snapshot().Single(t => t.Id != first).Id;
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.SelectedTab = TaskTab.NeedsYou;
            vm.ComposerText = "Keep expanded";
            (vm.IsContentVisible, vm.IsExpanded) = (true, true);
            vm.RefreshTasks();
            await Drawn();
            Assert.Equal([first, second], vm.ActiveTasks.Select(t => t.Id));
            Assert.Contains("+ Added · Share the fixture", vm.ActiveTasks[0].Notes);
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var handles = list.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("queueHandle") && b.IsEffectivelyVisible).ToList();
            Assert.Equal(2, handles.Count);
            var scroller = window.FindControl<ScrollViewer>("ActiveTaskList")!;
            // Center the gap between the two drop points, even with a short viewport.
            Point Start() => handles[0].TranslatePoint(new Point(8, handles[0].Bounds.Height - 10), window)!.Value;
            Point End() => handles[1].TranslatePoint(new Point(8, handles[1].Bounds.Height / 2 + 8), window)!.Value;
            var middle = scroller.TranslatePoint(new Rect(scroller.Bounds.Size).Center, window)!.Value;
            scroller.Offset += new Vector(0, (Start().Y + End().Y) / 2 - middle.Y);
            await Drawn();
            var (from, to) = (Start(), End());
            var hit = window.InputHitTest(from) as Visual;
            var diagnostic = $"{from} to {to}, hit {hit}, viewport {scroller.Bounds} at {scroller.TranslatePoint(default, window)}, handles {handles[0].Bounds} {handles[1].Bounds}";
            Assert.True(hit?.GetSelfAndVisualAncestors().Contains(handles[0]) == true, diagnostic);
            Assert.True((window.InputHitTest(to) as Visual)?.GetSelfAndVisualAncestors().Contains(handles[1]) == true, diagnostic);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            Assert.True(list.GetVisualDescendants().OfType<Border>().Any(b => b.Classes.Contains("insertAfter")), diagnostic);
            window.MouseUp(to, MouseButton.Left);
            await Drawn();
            Assert.Equal([second, first], agents.Snapshot().Select(t => t.Id));
            Assert.Equal([second, first], vm.ActiveTasks.Select(t => t.Id));
            await Call(AgentTools.Order, new { id = second, action = "after", relative = first });
            vm.RefreshTasks();
            Assert.Equal([first, second], vm.ActiveTasks.Select(t => t.Id));
            vm.ShowTaskCommand.Execute(vm.ActiveTasks[0]);
            Assert.Contains("Check Added", vm.TaskRequest);
            Assert.Equal(0, other.Starts);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task AWaitingRowOnlyTellsWhatWasChosenForIt() => Run(async (_, vm, _) =>
    {
        var chosen = new ModelChoice("claude-opus-5-6", "xhigh");
        var waiting = Task_("plain", AgentTaskStage.Queued) with { Position = 2, Movable = true, Since = Now.AddMinutes(-43), ChoosesBranch = true };
        foreach (var expanded in new[] { true, false })
        {
            vm.IsExpanded = expanded;
            vm.ShowTaskList([
                waiting,
                waiting with { Id = "both", Effective = chosen, Branch = "topic", ChoosesBranch = false },
                waiting with { Id = "effort", Stage = AgentTaskStage.WaitsForTask, WaitsFor = "Other", Effective = new("", "low"), Branch = "master", IsUsualBranch = true, ChoosesBranch = false },
                waiting with { Id = "tier", Effective = new(AgentModels.OfTier(AgentModels.Flagship), "") },
                waiting with { Id = "reset", Stage = AgentTaskStage.WaitsForReset, ResumeAt = Now.AddMinutes(28) },
                Task_("running", AgentTaskStage.Working) with { Clock = new(TimeSpan.Zero, Now.AddMinutes(-43)), Effective = chosen, Branch = "master", IsUsualBranch = true },
                Task_("done", AgentTaskStage.Completed, ended: true) with { Ran = TimeSpan.FromMinutes(12), Branch = "master", IsUsualBranch = true }], Now);
            TaskItem Row(string id) => vm.ActiveTasks.Concat(vm.EndedTasks).Single(t => t.Id == id);
            var name = Row("plain").AppName;
            var project = Row("plain").Place.Split(" · ")[^1];
            Assert.Equal(("#2 · Queued, not in effect yet", $" · {name} · {project}", $" · {name}"), (Row("plain").Stage, Row("plain").Line, Row("plain").ShortPlace));
            Assert.Equal($" · {name} · claude-opus-5-6 · Extra high · {project} · topic", Row("both").Line);
            Assert.Equal($" · {name} · Low · {project}", Row("effort").Line);
            Assert.Equal($" · {name} · Flagship · {project}", Row("tier").Line);
            Assert.Contains("resumes in 28m", Row("reset").Stage);
            Assert.StartsWith($" · {OverlayViewModel.When(new DateTimeOffset(Now.AddMinutes(28), TimeSpan.Zero), Now)} · {name}", Row("reset").Line);
            // What runs or is over keeps its time and its model.
            Assert.Equal($" · 43 min · {name} · claude-opus-5-6 · Extra high · {project}", Row("running").Line);
            Assert.StartsWith($" · 12 min · {name} · ", Row("done").Line);
            Assert.All(vm.ActiveTasks, t => Assert.DoesNotContain("master", t.Tip));
            // The details tell the branch in each case.
            Assert.EndsWith($"{project} · Auto-select at start", Row("plain").FullState);
            Assert.EndsWith($"{project} · topic", Row("both").FullState);
            Assert.EndsWith($"{project} · master", Row("effort").FullState);
            Assert.EndsWith($"{project} · master", Row("running").FullState);
        }
        await InChinese(() =>
        {
            vm.ShowTaskList([waiting], Now);
            Assert.EndsWith(" · 开始时自动选择", vm.ActiveTasks.Single().FullState);
            return Task.CompletedTask;
        });
    });

    [Fact]
    public Task AQueuedCardTellsWhetherItShouldRunInParallelAndTheButtonStartsIt() => Run(async (host, vm, _) =>
    {
        var queued = Task_("a", AgentTaskStage.Queued) with { Movable = true, Position = 2, Blocked = "Waiting for X", Parallel = new(true, true, "Other files") };
        vm.ShowTaskList([queued, queued with { Id = "b", Parallel = new(true, false, "Same files") }, queued with { Id = "c", Parallel = new(false, false, "Existing chat") }, queued with { Id = "d", Parallel = null }], Now);
        Assert.Equal(["Waiting for X · Parallel: recommended. Other files", "Waiting for X · Parallel: better wait. Same files", "Waiting for X · Parallel: not possible. Existing chat", "Waiting for X"], vm.ActiveTasks.Select(t => t.Remark));
        Assert.Equal([true, true, false, false], vm.ActiveTasks.Select(t => t.CanRunParallel));

        using var state = new TempState();
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, new UiFakeOther(state.Directory.FullName));
        host.Agents = agents;
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.SelectedTab = TaskTab.NeedsYou;
            vm.ComposerText = "Keep expanded";
            (vm.IsContentVisible, vm.IsExpanded) = (true, true);
            vm.SelectedTab = TaskTab.Queue;
            vm.ShowTaskList([queued], Now);
            await Drawn();
            var button = Assert.Single(window.FindControl<ItemsControl>("ActiveTaskItems")!.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("runParallel") && b.IsEffectivelyVisible);
            // This one is only in the list, so the click tells that nobody knows it.
            button.Command!.Execute(button.CommandParameter);
            await Drawn();
            Assert.Contains("does not know that task", vm.Status);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TheCombineButtonAddsAWaitingCardToAnotherOne() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("project").FullName;
        var other = new UiFakeOther(project);
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, other);
        host.Agents = agents;
        foreach (var name in new[] { "First", "Second" })
            Assert.False((await agents.CallAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { project, app = "claude", message = name, summary = name, acceptance = "Check " + name, dispatch = "confirm" }), true, default)).Error);
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.SelectedTab = TaskTab.NeedsYou;
            vm.ComposerText = "Keep expanded";
            (vm.IsContentVisible, vm.IsExpanded) = (true, true);
            vm.RefreshTasks();
            await Drawn();
            var button = window.FindControl<ItemsControl>("ActiveTaskItems")!.GetVisualDescendants().OfType<Button>().Last(b => b.Classes.Contains("combineTask") && b.IsEffectivelyVisible);
            var second = Assert.IsType<TaskItem>(button.DataContext);
            Assert.Equal("#1 · First", Assert.Single(second.JoinChoices).Label);
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Drawn();
            second.JoinCommand.Execute(second.JoinChoices[0].Value);
            var card = Assert.Single(agents.Snapshot());
            Assert.Equal(["Check First", "Check Second"], card.Requirements.Select(r => r.Acceptance));
            Assert.False(Assert.Single(vm.ActiveTasks).CanJoin);
            Assert.Equal(0, other.Starts);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ARepairTellsWhatItTakesOverAndWhatIsStillOpenThere() => Run((_, vm, _) => InChinese(async () =>
    {
        var repair = Task_("repair", AgentTaskStage.Working) with { Repairs = "合并：Claude 账号", StillOpen = "• 检查未通过" };
        vm.ShowTaskList([repair], Now);
        var row = Assert.Single(vm.ActiveTasks);
        // It works on that, so nothing asks for the user yet.
        Assert.False(row.IsAttention || row.NeedsUser);
        Assert.Contains("接替：合并：Claude 账号", row.Detail);
        Assert.Contains("完成前仍待解决：\n• 检查未通过", row.Detail);
        vm.ShowTaskList([repair with { Stage = AgentTaskStage.Unresolved, Ended = Now, StillOpen = "", Attention = "1. 检查未通过", Work = new("user", 0, [new(1, "user", "检查未通过")], null) }], Now);
        row = Assert.Single(vm.ActiveTasks);
        Assert.True(row.IsAttention && row.NeedsUser);
        Assert.Contains("检查未通过", row.Detail);
        await Task.CompletedTask;
    }));

    [Fact]
    public Task QueueStatusExplainsWhatIsBlockedAndShowsVerification() => Run((_, vm, _) => InChinese(async () =>
    {
        var blocked = Task_("failed", AgentTaskStage.Failed, ended: true) with { PausedProject = true, CanResumeProject = true };
        var pending = Task_("waiting", AgentTaskStage.Queued) with { Movable = true, Position = 2, Branch = "topic", Blocked = "等待修复" };
        var done = Task_("result", AgentTaskStage.Completed, ended: true) with
        {
            Requirements = [new("r1", "修复登录", "可以登录", Outcome: "pass", Revision: "abc", Configuration: "Debug", Evidence: "LoginTests")]
        };
        vm.ShowTaskList([blocked, pending, done], Now);
        Assert.True(vm.ActiveTasks[0].CanResumeProject);
        Assert.Equal((true, "从列表中移除。队列保持暂停。"), (vm.ActiveTasks[0].CanDismiss, vm.ActiveTasks[0].DismissTip));
        Assert.Contains("队列暂停", vm.ActiveTasks[0].Stage);
        Assert.Contains("#2", vm.ActiveTasks[1].Stage);
        Assert.Contains("topic", vm.ActiveTasks[1].Place);
        Assert.Contains("等待修复", vm.ActiveTasks[1].Remark);
        Assert.Contains("已验证 1/1", vm.EndedTasks.Single().Detail);
        Assert.Contains("abc · Debug · LoginTests", vm.EndedTasks.Single().Requirements);
        await Task.CompletedTask;
    }));
}

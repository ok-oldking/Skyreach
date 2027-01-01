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
            var sent = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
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
            await Drawn();
            Assert.Equal(2, vm.VisibleTasks.Count);
            Assert.Empty(vm.QueueProjects);
            Assert.All(vm.VisibleTasks, t => Assert.True(t.IsDraft && t.CanStop && t.CanSend));
            Picture(window, "drafts");
            vm.SelectTabCommand.Execute(TaskTab.Queue);
            Assert.True(vm.IsNeedsYouTab && !vm.ShowProjects);
            Assert.True(agents.SetQueuePaused(a.ProjectKey, true));
            Assert.True(agents.SetQueuePaused(b.ProjectKey, true));
            vm.RefreshTasks();
            // Paused projects without a task are there as well, so that the same button resumes them.
            Assert.Equal([a.ProjectKey, b.ProjectKey], vm.QueueProjects.Select(p => p.Key).Order());
            Assert.True(vm.HasQueueTab && !vm.ShowProjects);
            var queue = window.FindControl<Button>("QueueTab")!;
            var completed = window.FindControl<Button>("CompletedTab")!;
            var button = window.FindControl<Button>("QueueAction")!;
            async Task Press(Button target)
            {
                Assert.True(target.IsEffectivelyVisible);
                Click(window, target, new Rect(target.Bounds.Size).Center);
                await Drawn();
            }
            await Drawn();
            Assert.False(button.IsEffectivelyVisible);
            await Press(queue);
            Assert.True(vm.IsQueueTab && vm.EmptyTab && button.IsEffectivelyVisible);
            Assert.DoesNotContain(window.FindControl<Control>("TaskTabs")!, button.GetVisualAncestors());
            vm.SelectedTab = TaskTab.NeedsYou;
            Assert.True(await agents.SendDraftAsync(a.Id));
            Assert.True(await agents.SendDraftAsync(b.Id));
            await Until(() => agents.Snapshot().All(t => t.Stage == AgentTaskStage.Queued));
            vm.RefreshTasks();
            Assert.Equal("Queue 2", vm.QueueTitle);
            Assert.Equal(2, vm.QueueProjects.Count);
            Assert.Same(vm.ToggleQueueCommand, button.Command);
            vm.SelectProjectCommand.Execute(b.ProjectKey);
            await Drawn();
            Assert.Equal(("Resume " + b.Project, "Resume the queue of " + b.Project), (vm.QueueAction, Avalonia.Automation.AutomationProperties.GetName(button)));
            Assert.Equal(b.Id, Assert.Single(vm.VisibleTasks).Id);
            Picture(window, "paused-project");
            Assert.True(await agents.StopTaskAsync(b.Id));
            vm.RefreshTasks();
            Assert.Equal("Queue 1", vm.QueueTitle);
            // It is still the selected one, and the button is about it and not about the other project.
            Assert.Equal(b.ProjectKey, Assert.Single(vm.QueueProjects, p => p.Selected).Key);
            Assert.True(vm.EmptyTab && vm.QueueHeld);
            vm.SelectedTab = TaskTab.Queue;
            await Drawn();
            await Press(button);
            Assert.Equal(a.ProjectKey, Assert.Single(vm.QueueProjects).Key);
            agents.Snapshot(out var held);
            Assert.Equal(a.ProjectKey, Assert.Single(held).Key);
            vm.SelectTabCommand.Execute(TaskTab.Running);
            vm.RefreshTasks();
            vm.SelectTabCommand.Execute(TaskTab.Queue);
            var row = Assert.Single(vm.VisibleTasks);
            Assert.Contains("Queue paused", row.Caption);
            Assert.DoesNotContain(a.Project, row.Caption);
            Assert.True(await agents.StopTaskAsync(a.Id));
            vm.RefreshTasks();
            Assert.Equal("Queue 0", vm.QueueTitle);
            Assert.True(vm.IsQueueTab && vm.ShowProjects && vm.ShowQueueAction);
            Assert.Equal(("Resume queue", "Resume the queue of " + a.Project), (vm.QueueAction, vm.QueueActionTip));
            await Drawn();
            Picture(window, "paused-empty");
            Assert.True(button.IsEffectivelyVisible);
            await Press(completed);
            Assert.True(vm.IsCompletedTab && !button.IsEffectivelyVisible);
            Assert.Equal(2, vm.CompletedCount);
            Assert.True(queue.Focus(NavigationMethod.Tab));
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await Drawn();
            Assert.True(vm.IsQueueTab);
            vm.ClearTasksCommand.Execute(null);
            await Drawn();
            Assert.True(vm.IsQueueTab && vm.ShowTaskTabs && button.IsEffectivelyVisible);
            Assert.Equal(0, vm.CompletedCount);
            Picture(window, "paused-no-tabs");
            // The last thing in the list, and the keyboard reaches it.
            Assert.True(button.Focus(NavigationMethod.Tab));
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await Drawn();
            Assert.False(vm.ShowProjects || vm.ShowTasks);
            Assert.Equal("Queue 0", vm.QueueTitle);
            Assert.Equal(0, first.Starts + second.Starts);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ReviewedChecksHaveOneCardWithVisibleNumbersAndStableActions() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var now = DateTime.UtcNow;
        WorkCriterion[] checks = [new(1, "user", "Foreground"), new(2, "user", "Lock screen failed"), new(3, "user", "Home screen failed")];
        AgentTasks.Interrupted Report(string id, int minutes, string? prior = null) =>
            new(id, "claude", "phone", now.AddMinutes(-minutes - 1), now.AddMinutes(-minutes), "completed", "",
                "Check iPhone audio", "", state.Directory.FullName, "Test recording", "Foreground verified", null,
                Attention: "2. Lock screen failed\n3. Home screen failed", ResumesAction: prior, Done: false,
                Work: new(2, checks[1..], [new(now, "other", "partial", checks, "Recorded")]));
        var first = Report("first", 10);
        var last = Report("last", 5, first.Id);
        var done = first with { Id = "read", Chat = "investigation", Summary = "Investigate audio", Done = true, Read = true,
            Work = null, Attention = null, Written = "Cause confirmed" };
        SavedFile.Write(Path.Combine(state.Directory.FullName, "interrupted-tasks.json"), new[] { first, last, done });
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName);
        host.Agents = agents;
        agents.Start();
        var window = new OverlayWindow(host, vm) { Width = 520, KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.RefreshTasks();
            vm.SelectedTab = TaskTab.NeedsYou;
            Assert.Equal(("Needs you 1", "Completed 1"), (vm.NeedsTitle, vm.CompletedTitle));
            var row = Assert.Single(vm.VisibleTasks);
            Assert.Equal(last.Id, row.Id);
            Assert.Equal("1. Your action · Lock screen failed\n2. Your action · Home screen failed", row.Detail);
            await Drawn();
            Picture(window, "checks-two");
            vm.ShowTaskCommand.Execute(row);
            await Drawn();
            Picture(window, "checks-detail");
            vm.CloseTaskCommand.Execute(null);
            async Task Verify(string number, string reminder, string revision)
            {
                var result = await agents.CallAsync(AgentTools.Settle, JsonSerializer.SerializeToElement(new
                {
                    id = last.Id, criteria = number, reminder, revision, evidence = "Recording verified"
                }), true, default);
                Assert.False(result.Error, result.Text);
                vm.RefreshTasks();
                await Drawn();
            }
            await Verify("2", last.Attention!, "2");
            Assert.Equal("1. Your action · Home screen failed", Assert.Single(vm.VisibleTasks).Detail);
            Picture(window, "checks-one");
            await Verify("3", "3. Home screen failed", "3");
            Assert.True(vm.IsCompletedTab);
            Assert.Equal(done.Id, Assert.Single(vm.VisibleTasks).Id);
            Picture(window, "checks-done");
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task RetiredWorkKeepsItsResultsWithoutServingAnAgentBacklog() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var folder = state.Directory.CreateSubdirectory("desktop").FullName;
        var other = new UiFakeOther(folder);
        AgentTasks Open() => new(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, other);
        var now = DateTime.UtcNow;
        var history = Path.Combine(state.Directory.FullName, "interrupted-tasks.json");
        AgentTasks.Interrupted Report(string id, int minutes, string title, string check, string owner = "agent") =>
            new(id, "claude", "chat-" + id, now.AddMinutes(-minutes - 1), now.AddMinutes(-minutes), "completed", "",
                title, "", folder, "Request " + id, "Report " + id, null, Attention: "1. " + check,
                Work: new(1, [new(1, owner, check)], []), Done: false, Actual: new("Sonnet", "high"),
                Development: new(folder, minutes, "", false, Claimed: true, Sending: true, Released: true,
                    Requests: [new(id, title, check, Outcome: "open", Revision: "abc", Configuration: "Debug", Evidence: "Waiting on release")]));
        var first = Report("a24f24db", 20, "Rebalance tests", "After Windows v0.8.0, verify six runs");
        var next = Report("4304333e", 15, "Optimize merge tests", "After release and a24f24db, compare timings");
        var decision = Report("decision", 3, "Choose platform", "Setup failed. Choose Windows or Linux", "user");
        SavedFile.Write(history, new[] { next, first, decision, Report("outside", 2, "Build", "Watch build", "external"),
            Report("optional", 4, "Listen", "Try audio", "optional"), first with { Id = "removed", Hidden = true },
            first with { Id = "dismissed", Dismissed = true } });
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520 };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            vm.SelectedTab = TaskTab.Queue;
            await using (var agents = Open())
            {
                host.Agents = agents;
                agents.Start();
                vm.RefreshTasks();
                Assert.Equal(("Running 0", "Needs you 1", "Queue 0", "Completed 0"),
                    (vm.RunningTitle, vm.NeedsTitle, vm.QueueTitle, vm.CompletedTitle));
                Assert.True(vm.IsNeedsYouTab && !vm.ShowProjects);
                Assert.Equal(decision.Id, Assert.Single(vm.VisibleTasks).Id);
                Assert.Equal("Request a24f24db", agents.Read(first.Id)!.Request);
                Assert.StartsWith("Report 4304333e", agents.Read(next.Id)!.Text);
                await Drawn();
                Picture(window, "retired-work");
            }
            await using var again = Open();
            host.Agents = again;
            again.Start();
            vm.RefreshTasks();
            Assert.Equal(decision.Id, Assert.Single(vm.VisibleTasks).Id);
            Assert.StartsWith("Report 4304333e", again.Read(next.Id)!.Text);
            Assert.Equal(0, other.Starts);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task RetiredWorkDoesNotDisplaceHistoryOrCreateAQueueTab() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var folder = state.Directory.CreateSubdirectory("desktop").FullName;
        var now = DateTime.UtcNow;
        AgentTasks.Saved Done(string id, int minutes) => new(id, "chat-" + id, "", now.AddHours(-1), false,
            Summary: id, Folder: folder, Message: "Request " + id, QueueKey: folder,
            Outcome: new("completed", now.AddMinutes(-minutes), Delivery.Active, null, "Report " + id, null, false, true, null, null));
        var pending = Done("pending", 30);
        var records = Enumerable.Range(1, 12).Select(i => Done("done" + i, i)).ToList();
        records.Add(pending with { Outcome = pending.Outcome! with
        {
            Attention = "Verify later", Done = false, Work = new(1, [new(1, "agent", "Verify later")], [])
        } });
        SavedFile.Write(Path.Combine(state.Directory.FullName, "agent-tasks.json"), records);
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName);
        host.Agents = agents;
        agents.Start();
        Assert.True(agents.SetQueuePaused(folder, true));
        vm.IsExpanded = true;
        vm.SelectedTab = TaskTab.Completed;
        vm.RefreshTasks();
        Assert.Equal(("Queue 0", "Completed 10"), (vm.QueueTitle, vm.CompletedTitle));
        Assert.Equal(records.Take(10).Select(r => r.Id), Ids(vm.VisibleTasks));
        vm.ClearTasksCommand.Execute(null);
        Assert.Equal(["done11", "done12"], Ids(vm.VisibleTasks));
        vm.ClearTasksCommand.Execute(null);
        Assert.Empty(vm.VisibleTasks);
        Assert.True(vm.ShowProjects && vm.ShowQueueAction && vm.QueueHeld && vm.EmptyTab);
        Assert.Equal(folder, Assert.Single(vm.QueueProjects).Key);
        vm.ToggleQueueCommand.Execute(null);
        Assert.False(vm.ShowProjects);
        Assert.Equal(("Queue 0", "Completed 0"), (vm.QueueTitle, vm.CompletedTitle));
        Assert.Equal("Report pending\n\nCompletion notes\nVerify later", agents.Read(pending.Id)!.Text);
    });

    [Fact]
    public Task BusyProjectDraftsReachCardsOnceAndKeepTheirActions() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var busy = new UiFakeOther(state.Directory.CreateSubdirectory("ok-wuthering-waves").FullName)
        {
            Active = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var free = new UiFakeOther(state.Directory.CreateSubdirectory("other").FullName, "dsh");
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, busy, free);
        host.Agents = agents;
        async Task Send(UiFakeOther other, string summary, string dispatch)
        {
            var result = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
            {
                project = other.Project, app = other.App, message = "Instructions for " + summary, summary, dispatch
            }), true, default);
            Assert.False(result.Error, result.Text);
            vm.RefreshTasks();
        }
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520 };
        try
        {
            window.Show();
            await Send(busy, "Active", "immediate");
            await Until(() => busy.Starts == 1);
            await Send(free, "Buffered", "buffered");
            Assert.True(vm.IsRunningTab);
            Assert.Equal(("Running 1", "Needs you 1", "Queue 0"), (vm.RunningTitle, vm.NeedsTitle, vm.QueueTitle));
            Assert.Empty(vm.QueueProjects);
            await Send(busy, "Confirm A", "confirm");
            await Send(busy, "Confirm B", "confirm");
            var snapshot = agents.Snapshot();
            Assert.Equal(2, snapshot.Count(t => t.Stage == AgentTaskStage.Draft && t.Movable));
            Assert.Single(snapshot, t => t.Stage == AgentTaskStage.PendingDispatch);
            Assert.Equal("Needs you 3", vm.NeedsTitle);
            Assert.True(vm.IsNeedsYouTab);
            await Drawn();
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var cards = list.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("task") && b.IsEffectivelyVisible).ToList();
            Assert.Equal(3, cards.Count);
            Assert.Equal(3, cards.Select(b => ((TaskItem)b.DataContext!).Id).Distinct().Count());
            foreach (var card in cards)
            {
                var actions = card.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
                Assert.Contains(actions, b => b.Command == vm.ShowTaskCommand);
                Assert.Contains(actions, b => b.Command == vm.SendDraftCommand);
                Assert.Contains(actions, b => b.Command == vm.StopTaskCommand);
                Assert.DoesNotContain(actions, b => b.Content as string == "Edit");
                Assert.DoesNotContain(actions, b => b.Classes.Contains("editDraft"));
                Assert.Single(actions, b => b.Classes.Contains("draftAgent") && b.Classes.Contains("assigned"));
                Assert.DoesNotContain(card.GetVisualDescendants().OfType<TextBox>(), b => b.IsEffectivelyVisible);
            }
            Picture(window, "busy-drafts");
            var a = vm.VisibleTasks.Single(t => t.Summary == "Confirm A");
            vm.ShowTaskCommand.Execute(a);
            Assert.Contains("Instructions for Confirm A", vm.TaskRequest);
            vm.CloseTaskCommand.Execute(null);
            a.DraftPicker!.Model = new Choice("tier:economy", "Economy");
            vm.RefreshTasks();
            Assert.Contains("Economy", a.Caption);
            await vm.SendDraftCommand.ExecuteAsync(a);
            vm.RefreshTasks();
            Assert.Equal(("Running 1", "Needs you 2", "Queue 1", "Completed 0"), (vm.RunningTitle, vm.NeedsTitle, vm.QueueTitle, vm.CompletedTitle));
            vm.SelectedTab = TaskTab.Queue;
            Assert.Same(a, Assert.Single(vm.VisibleTasks));
            await Drawn();
            var button = window.FindControl<Button>("QueueAction")!;
            async Task Click(string action)
            {
                Assert.Equal(action, vm.QueueAction);
                Assert.StartsWith(action.Split(' ')[0] + " the queue of ", Avalonia.Automation.AutomationProperties.GetName(button));
                var point = button.TranslatePoint(new Rect(button.Bounds.Size).Center, window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                await Drawn();
                Assert.Null(vm.OpenTask);
            }
            await Click("Pause queue");
            Assert.Contains("Queue paused", a.Caption);
            await Click("Resume queue");
            vm.RefreshTasks();
            Assert.True(vm.IsQueueTab);
            Assert.Equal("Pause queue", vm.QueueAction);
            vm.SelectedTab = TaskTab.NeedsYou;
            foreach (var draft in vm.VisibleTasks.ToList()) await vm.StopTaskCommand.ExecuteAsync(draft);
            Assert.Equal(("Needs you 0", "Queue 1"), (vm.NeedsTitle, vm.QueueTitle));
            Assert.True(await agents.StopTaskAsync(a.Id));
            vm.RefreshTasks();
            Assert.Empty(vm.QueueProjects);
            Assert.Equal((1, 0), (busy.Starts, free.Starts));
        }
        finally
        {
            busy.Active.TrySetResult(new(true, null, "Done", ""));
            window.Close();
        }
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
            var answer = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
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
            Assert.True(vm.EmptyTab && !vm.ShowTasks);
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
            var result = await agents.AskAsync(tool, JsonSerializer.SerializeToElement(input), true, default);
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
            // A single expanded draft can fill the viewport. Drag to the edge and scroll
            // until the next card's handle is in reach, keeping the pointer captured.
            Point End() => handles[1].TranslatePoint(new Point(8, handles[1].Bounds.Height / 2 + 8), window)!.Value;
            var from = handles[0].TranslatePoint(new Point(8, 12), window)!.Value;
            var edge = scroller.TranslatePoint(new Point(20, scroller.Bounds.Height - 5), window)!.Value;
            var hit = window.InputHitTest(from) as Visual;
            var diagnostic = $"{from} to {End()}, hit {hit}, viewport {scroller.Bounds} at {scroller.TranslatePoint(default, window)}, handles {handles[0].Bounds} {handles[1].Bounds}";
            Assert.True(hit?.GetSelfAndVisualAncestors().Contains(handles[0]) == true, diagnostic);
            window.MouseDown(from, MouseButton.Left);
            for (int i = 0; i < 10 && End().Y > edge.Y - 16; i++)
            {
                window.MouseMove(edge.WithX(edge.X + i), RawInputModifiers.LeftMouseButton);
                await Drawn();
            }
            var to = End();
            Assert.True(to.Y <= edge.Y, diagnostic);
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
            var project = waiting.Project;
            Assert.Equal(("#2 · Queued, not in effect yet", $" · {project} · {name}", $" · {name}"), (Row("plain").Stage, Row("plain").Line, Row("plain").ShortPlace));
            Assert.Equal($" · {project} · {name} · claude-opus-5-6 · Extra high · topic", Row("both").Line);
            Assert.Equal($" · {project} · {name} · Low", Row("effort").Line);
            Assert.Equal($" · {project} · {name} · Flagship", Row("tier").Line);
            Assert.Contains("resumes in 28m", Row("reset").Stage);
            Assert.StartsWith($" · {OverlayViewModel.When(new DateTimeOffset(Now.AddMinutes(28), TimeSpan.Zero), Now)} · {project} · {name}", Row("reset").Line);
            // What runs or is over keeps its time and its model.
            Assert.Equal($" · 43 min · {project} · {name} · claude-opus-5-6 · Extra high", Row("running").Line);
            Assert.StartsWith($" · 12 min · {project} · {name}", Row("done").Line);
            Assert.All(vm.ActiveTasks, t => Assert.DoesNotContain("master", t.Tip));
            // The details tell the branch in each case.
            Assert.EndsWith($"{project} · {name} · Auto-select at start", Row("plain").FullState);
            Assert.EndsWith($"{project} · {name} · claude-opus-5-6 · Extra high · topic", Row("both").FullState);
            Assert.EndsWith($"{project} · {name} · Low · master", Row("effort").FullState);
            Assert.EndsWith($"{project} · {name} · claude-opus-5-6 · Extra high · master", Row("running").FullState);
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
            Assert.False((await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new { project, app = "claude", message = name, summary = name, acceptance = "Check " + name, dispatch = "confirm" }), true, default)).Error);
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

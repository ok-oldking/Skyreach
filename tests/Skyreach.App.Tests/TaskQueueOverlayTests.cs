using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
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
            Assert.Contains(vm.ActiveTasks, t => t.IsRunning);
            Assert.Equal(("Running 1", "Needs you 1", "Queue 0"), (vm.RunningTitle, vm.NeedsTitle, vm.QueueTitle));
            Assert.Empty(vm.QueueProjects);
            await Send(busy, "Confirm A", "confirm");
            await Send(busy, "Confirm B", "confirm");
            var snapshot = agents.Snapshot();
            Assert.Equal(2, snapshot.Count(t => t.Stage == AgentTaskStage.Draft && t.Movable));
            Assert.Single(snapshot, t => t.Stage == AgentTaskStage.PendingDispatch);
            Assert.Equal("Needs you 3", vm.NeedsTitle);
            Assert.Equal(4, vm.VisibleTasks.Count);
            await Drawn();
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var cards = list.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("task") && b.IsEffectivelyVisible && b.DataContext is TaskItem { CanSend: true }).ToList();
            // The countdown and both questions are there together, above the running task.
            Assert.Equal(["Buffered", "Confirm A", "Confirm B"], cards.Select(c => ((TaskItem)c.DataContext!).Summary));
            Assert.True(vm.VisibleTasks.Last().IsRunning);
            foreach (var card in cards)
            {
                var actions = card.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
                Assert.Contains(actions, b => b.Command == vm.ShowTaskCommand);
                Assert.Contains(actions, b => b.Command == vm.SendDraftCommand);
                Assert.Contains(actions, b => b.Command == vm.StopTaskCommand);
                Assert.DoesNotContain(actions, b => b.Content as string == "Edit");
                Assert.DoesNotContain(actions, b => b.Classes.Contains("editDraft"));
                Assert.Single(actions, b => b.Classes.Contains("assignment"));
                Assert.DoesNotContain(card.GetVisualDescendants(), c => c is ComboBox);
                Assert.DoesNotContain(card.GetVisualDescendants().OfType<TextBox>(), b => b.IsEffectivelyVisible);
            }
            Picture(window, "busy-drafts");
            var a = vm.VisibleTasks.Single(t => t.Summary == "Confirm A");
            vm.ShowTaskCommand.Execute(a);
            Assert.Contains("Instructions for Confirm A", vm.TaskRequest);
            vm.CloseTaskCommand.Execute(null);
            Assert.True(agents.ChangeDraftModel(a.Id, a.App, new("tier:economy", "")));
            vm.RefreshTasks();
            Assert.Contains("Economy", a.Caption);
            await vm.SendDraftCommand.ExecuteAsync(a);
            vm.RefreshTasks();
            Assert.Equal(("Running 1", "Needs you 2", "Queue 1", "Completed 0"), (vm.RunningTitle, vm.NeedsTitle, vm.QueueTitle, vm.CompletedTitle));
            Assert.Single(vm.VisibleTasks, t => t.IsDraft && t.Id != a.Id);
            vm.PauseQueue(a.ProjectKey);
            Assert.Contains("Queue paused", a.Caption);
            foreach (var draft in vm.VisibleTasks.Where(t => t.CanSend).ToList()) await vm.StopTaskCommand.ExecuteAsync(draft);
            Assert.Equal(("Needs you 0", "Queue 1"), (vm.NeedsTitle, vm.QueueTitle));
            Assert.True(await agents.StopTaskAsync(a.Id));
            vm.RefreshTasks();
            var paused = Assert.Single(vm.PausedProjects);
            vm.ResumeQueueCommand.Execute(paused.Key);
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
            Assert.True(!vm.ShowTaskRows && !vm.ShowTasks);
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
                dispatch = "buffered", group_into, reason = "Share the fixture" });

        await Draft("First");
        var first = agents.Snapshot().Single().Id;
        await Draft("Added", first);
        await Draft("Second");
        var second = agents.Snapshot().Single(t => t.Id != first).Id;
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.ComposerText = "Keep expanded";
            (vm.IsContentVisible, vm.IsExpanded) = (true, true);
            vm.RefreshTasks();
            await Drawn();
            Assert.Equal([first, second], vm.ActiveTasks.Select(t => t.Id));
            Assert.Contains("+ Added · Share the fixture", vm.ActiveTasks[0].Notes);
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var cards = list.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("task") && b.IsEffectivelyVisible).ToList();
            Assert.Equal(2, cards.Count);
            var scroller = window.FindControl<ScrollViewer>("ActiveTaskList")!;
            // One expanded draft can fill the viewport. Keep dragging until the lower half of the next one is in reach.
            Point End() => On(cards[1], window).Center + new Vector(0, 8);
            var dot = cards[0].GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Single(d => d.Classes.Contains("task"));
            var from = On(dot, window).Center;
            var edge = scroller.TranslatePoint(new Point(20, scroller.Bounds.Height - 5), window)!.Value;
            Assert.Same(dot, window.InputHitTest(from));
            window.MouseDown(from, MouseButton.Left);
            for (int i = 0; i <= scroller.Extent.Height / 12 && End().Y > edge.Y - 16; i++)
            {
                window.MouseMove(edge.WithX(edge.X + i), RawInputModifiers.LeftMouseButton);
                await Drawn();
            }
            var to = End();
            Assert.True(to.Y <= edge.Y, $"{to} beyond {edge} at {scroller.Offset}");
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            Assert.Contains("insertAfter", cards[1].Classes);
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
    public Task TaskCardSurfaceReordersScrolledRowsAndKeepsClicksAndMenus() => Run(async (host, vm, _) =>
    {
        using var state = new TempState();
        var project = state.Directory.CreateSubdirectory("queue").FullName;
        var other = new UiFakeOther(project);
        await using var agents = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new UiDummyCodex()), state.Directory.FullName, other);
        host.Agents = agents;
        string prerequisite = "";
        foreach (var name in new[] { "One", "Two", "Three", "Four", "Five", "Six" })
        {
            var result = await agents.AskAsync(AgentTools.Send, JsonSerializer.SerializeToElement(new
            {
                project, app = other.App, message = name, summary = name, dispatch = "confirm", after = prerequisite
            }), true, default);
            Assert.False(result.Error, result.Text);
            var draft = agents.Snapshot().Single(t => t.Summary == name);
            if (name == "One") Assert.True(agents.SetQueuePaused(draft.ProjectKey, true));
            if (name == "Five") prerequisite = draft.Id;
            Assert.True(await agents.SendDraftAsync(draft.Id));
        }
        await Until(() => agents.Snapshot().All(t => t.Stage == (t.Summary == "Six" ? AgentTaskStage.WaitsForTask : AgentTaskStage.Queued)));
        host.Settings.ExpandedReplyHeight = 844 - 228 - 88;
        var window = Overlay(host, vm, 700, "en");
        try
        {
            window.Show();
            vm.ComposerText = "Keep expanded";
            (vm.IsContentVisible, vm.IsExpanded) = (true, true);
            vm.RefreshTasks();
            await Drawn();
            var scroll = window.FindControl<ScrollViewer>("ActiveTaskList")!;
            var origin = window.Position;
            Border Card(string name) => scroll.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("task") && b.DataContext is TaskItem t && t.Summary == name);
            Point Text(string name, string style) => On(Card(name).GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Classes.Contains(style)), window).Center;
            Point Action(string name, string style) => On(Card(name).GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains(style) && b.IsEffectivelyVisible), window).Center;
            async Task Drag(Point start, Point end, string? marker, bool back = false)
            {
                Assert.True(On(scroll, window).Contains(start) && On(scroll, window).Contains(end), $"{start} -> {end} outside {On(scroll, window)}");
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                await Drawn();
                if (marker != null) Assert.Contains(marker, Card("Five").Classes);
                else Assert.DoesNotContain(Card("Five").Classes, c => c is "insertBefore" or "insertAfter");
                if (back) window.MouseMove(start, RawInputModifiers.LeftMouseButton);
                window.MouseUp(back ? start : end, MouseButton.Left);
                await Drawn();
                Assert.Equal(origin, window.Position);
                Assert.Null(vm.OpenTask);
                Assert.DoesNotContain(scroll.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("insertBefore") || b.Classes.Contains("insertAfter"));
            }
            void Order(string a, string b)
            {
                string[] names = ["One", "Two", "Three", a, b, "Six"];
                Assert.Equal(names, agents.Snapshot().Select(t => t.Summary));
                Assert.Equal(names, vm.VisibleTasks.Select(t => t.Summary));
            }

            var first = Text("One", "taskTitle");
            window.MouseDown(first, MouseButton.Left);
            window.MouseWheel(first, new Vector(0, -1));
            await Drawn();
            Assert.True(scroll.Offset.Y > 0);
            window.MouseUp(first, MouseButton.Left);
            Assert.Null(vm.OpenTask);
            scroll.ScrollToEnd();
            await Drawn();
            Look(window, "drag-scrolled");
            Assert.True(scroll.Offset.Y > 0);
            var body = Text("Five", "taskState");
            window.MouseDown(Text("Four", "taskTitle"), MouseButton.Left);
            window.MouseMove(body, RawInputModifiers.LeftMouseButton);
            Assert.Contains("insertAfter", Card("Five").Classes);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.DoesNotContain("insertAfter", Card("Five").Classes);
            window.MouseUp(body, MouseButton.Left);
            Order("Four", "Five");
            // A return to the pressed title after a drag must not count as a click.
            await Drag(Text("Four", "taskTitle"), Text("Five", "taskState"), "insertAfter", back: true);
            await Drag(Action("Four", "stopTask"), Text("Five", "taskState"), null);
            Order("Four", "Five");
            // Releasing over a control at the midpoint must neither click it nor change sides when the marker appears.
            var drop = Action("Five", "stopTask").WithY(On(Card("Five"), window).Center.Y);
            Assert.Contains(((Visual)window.InputHitTest(drop)!).GetSelfAndVisualAncestors(), v => v is Button b && b.Classes.Contains("stopTask"));
            await Drag(Text("Four", "taskTitle"), drop, "insertAfter");
            Order("Five", "Four");
            await Drag(Text("Four", "taskState"), Text("Five", "taskTitle"), "insertBefore");
            Order("Four", "Five");
            var padding = On(Card("Four"), window).TopLeft + new Vector(4, 12);
            Assert.Same(Card("Four"), window.InputHitTest(padding));
            await Drag(padding, Text("Five", "taskState"), "insertAfter");
            Order("Five", "Four");

            // Even a valid drop target cannot put Six before its prerequisite.
            await Drag(Text("Six", "taskTitle"), Text("Five", "taskTitle"), "insertBefore");
            Assert.Contains("keep prerequisites first", vm.Status);
            Order("Five", "Four");

            var title = Text("Four", "taskTitle");
            var menu = new List<MenuItem>();
            using var loaded = Control.LoadedEvent.AddClassHandler<MenuItem>((item, _) => menu.Add(item));
            window.MouseDown(title, MouseButton.Right);
            window.MouseUp(title, MouseButton.Right);
            await Drawn();
            Assert.Contains(menu, i => i.Header as string == "Move down");
            menu.Single(i => i.Header as string == "Move up").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Drawn();
            Order("Four", "Five");
            Assert.Null(vm.OpenTask);
            Assert.Equal(0, other.Starts);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TaskCardSurfaceRejectsOtherProjectsAndFixedRowsButAllowsClicks() => Run(async (host, vm, _) =>
    {
        var window = Overlay(host, vm, 520, "en");
        try
        {
            window.Show();
            vm.ComposerText = "Keep expanded";
            (vm.IsContentVisible, vm.IsExpanded) = (true, true);
            vm.ReadTask = _ => new AgentTaskContent("Details", "", false, false);
            var row = Task_("a", AgentTaskStage.Queued, "First") with { ProjectKey = "web", Movable = true };
            vm.ShowTaskList([row, row with { Id = "b", ProjectKey = "desktop" }, row with { Id = "c", Movable = false }], Now);
            await Drawn();
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            var cards = list.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("task"))
                .ToDictionary(b => ((TaskItem)b.DataContext!).Id);
            Point Title(string id) => On(cards[id].GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("taskTitle")), window).Center;
            foreach (var (from, to) in new[] { ("a", "b"), ("a", "c"), ("c", "a") })
            {
                window.MouseDown(Title(from), MouseButton.Left);
                window.MouseMove(Title(to), RawInputModifiers.LeftMouseButton);
                Assert.DoesNotContain("insertBefore", cards[to].Classes);
                Assert.DoesNotContain("insertAfter", cards[to].Classes);
                window.MouseUp(Title(to), MouseButton.Left);
                Assert.Null(vm.OpenTask);
                Assert.Equal(["a", "b", "c"], Ids(vm.VisibleTasks));
            }
            var at = Title("a");
            var nearby = at + new Vector(2, 1);
            window.MouseDown(at, MouseButton.Left);
            window.MouseMove(nearby, RawInputModifiers.LeftMouseButton);
            window.MouseUp(nearby, MouseButton.Left);
            Assert.Equal("a", vm.OpenTask?.Id);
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
            vm.ComposerText = "Keep expanded";
            (vm.IsContentVisible, vm.IsExpanded) = (true, true);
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
            vm.ComposerText = "Keep expanded";
            (vm.IsContentVisible, vm.IsExpanded) = (true, true);
            vm.RefreshTasks();
            await Drawn();
            var button = window.FindControl<ItemsControl>("ActiveTaskItems")!.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("combineTask") && b.IsEffectivelyVisible && b.DataContext is TaskItem { Summary: "First" });
            var first = Assert.IsType<TaskItem>(button.DataContext);
            Assert.Equal("#2 · Second", Assert.Single(first.JoinChoices).Label);
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Drawn();
            first.JoinCommand.Execute(first.JoinChoices[0].Value);
            var card = Assert.Single(agents.Snapshot());
            Assert.Equal(["Check Second", "Check First"], card.Requirements.Select(r => r.Acceptance));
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
        row = Assert.Single(vm.Tasks);
        Assert.True(row.IsAttention && row.NeedsUser);
        Assert.Contains("检查未通过", row.Detail);
        await Task.CompletedTask;
    }));

    [Theory]
    [InlineData(360, "zh")]
    [InlineData(360, "en")]
    [InlineData(390, "zh")]
    [InlineData(390, "en")]
    [InlineData(520, "zh")]
    [InlineData(700, "en")]
    public Task WhatHoldsTheQueueOrAMergeStaysInTheListWithAWayOn(int width, string language) => Run(async (host, vm, _) =>
    {
        string S(string zh, string en) => Say(language, zh, en);
        var window = Overlay(host, vm, width, language);
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            (vm.Prompt, vm.ReplyText) = ("Question", "Answer");
            var failed = Task_("failed", AgentTaskStage.Failed, S("修复登录页", "Fix the login page"), ended: true) with { ProjectKey = "web", PausedProject = true, CanResumeProject = true };
            var later = Task_("later", AgentTaskStage.Queued, S("检查设置", "Check settings"), canStop: true) with { ProjectKey = "web", Position = 2, Movable = true, BlockedByPause = true };
            var merge = Task_("merge:m1", AgentTaskStage.Queued, S("合并：登录页", "Merge: Login page")) with
            {
                Here = true, NeverSent = true, CanResumeProject = true, FreesFolder = true,
                Blocked = S("已暂停的任务 failed 占用主目录，尚有 12 个文件未完成。", "Paused task failed holds the main folder (12 unfinished files).")
            };
            var list = window.FindControl<ItemsControl>("ActiveTaskItems")!;
            Button[] Ways() => list.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && (b.Content as string) is { } text &&
                (text == S("恢复队列", "Resume queue") || text == S("解除占用", "Free the folder"))).ToArray();

            // Something waits behind the failed task.
            vm.ShowTaskList([failed, later], Now);
            await Drawn();
            Assert.Equal(["failed", "later"], Ids(vm.VisibleTasks));
            Assert.Equal(S("恢复队列", "Resume queue"), Assert.Single(Ways()).Content);
            Look(window, $"held-queue-{width}-{language}");

            // Only a merge waits, and the task that holds its folder has ended.
            vm.ShowTaskList([merge, failed with { Stage = AgentTaskStage.Stopped }], Now);
            await Drawn();
            Assert.Equal(["failed", "merge:m1"], Ids(vm.VisibleTasks).Order());
            Assert.Equal(2, Ways().Length);
            Look(window, $"held-merge-{width}-{language}");

            // The user has removed the card of that task.
            vm.ShowTaskList([merge], Now);
            await Drawn();
            var free = Assert.Single(Ways());
            Assert.Equal(S("解除占用", "Free the folder"), free.Content);
            Assert.Contains(S("未完成的文件保持原样", "unfinished files stay"), (string)ToolTip.GetTip(free)!);
            Assert.Contains("12", vm.VisibleTasks.Single().CardReason);
            var card = list.ContainerFromIndex(0)!;
            Assert.InRange(On(free, card).Right, 0, card.Bounds.Width + 0.5);
            Assert.InRange(On(free, window.FindControl<ScrollViewer>("TaskArea")!).Bottom, 0, window.FindControl<ScrollViewer>("TaskArea")!.Bounds.Height + 0.5);

            // An ended task that holds nothing is only history.
            vm.ShowTaskList([failed with { PausedProject = false, CanResumeProject = false }], Now);
            Assert.Empty(vm.VisibleTasks);
        }
        finally { window.Close(); }
    });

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
        Assert.True(vm.Tasks[0].CanResumeProject);
        Assert.Equal((true, "从列表中移除。队列保持暂停。"), (vm.Tasks[0].CanDismiss, vm.Tasks[0].DismissTip));
        Assert.Contains("队列暂停", vm.Tasks[0].Stage);
        Assert.Contains("#2", vm.Tasks[1].Stage);
        Assert.Contains("topic", vm.Tasks[1].Place);
        Assert.Contains("等待修复", vm.Tasks[1].Remark);
        Assert.Contains("已验证 1/1", vm.EndedTasks.Single().Detail);
        Assert.Contains("abc · Debug · LoginTests", vm.EndedTasks.Single().Requirements);
        await Task.CompletedTask;
    }));
}

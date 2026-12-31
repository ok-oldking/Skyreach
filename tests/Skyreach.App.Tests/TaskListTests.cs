using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Themes.Fluent2;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.App.Tests;

/// <summary>The task list, errors with a next step, and shortcuts that collide.</summary>
public partial class CompanionOverlayTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static AgentTaskView Task_(string id, AgentTaskStage stage, string summary = "修复登录页", string note = "", string problem = "", bool ended = false,
        bool canStop = false, bool canRetry = false, string app = "codex", bool followed = false, params AgentTaskChange[] changes) =>
        new(id, app, app == "codex" ? "Codex" : "Antigravity", Guid.NewGuid().ToString(), "chat", "web", summary, stage, note, problem, "准备发布", Now.AddMinutes(-75),
            ended ? Now.AddMinutes(-5) : null, followed, canStop, canRetry, changes) { Ran = ended ? TimeSpan.FromMinutes(70) : null, Clock = ended ? null : new(TimeSpan.Zero, Now.AddMinutes(-75)) };

    [Fact]
    public Task OnlyTheReleaseDecisionStillCountsAfterTheBuildAndTakeover() => Run((_, vm, _) =>
    {
        var build = Task_("7432275c", AgentTaskStage.Unresolved, ended: true) with { Waiting = true, Attention = "GitHub build" };
        var prs = Task_("ceeee8b2", AgentTaskStage.Unresolved, ended: true) with { Attention = "Merge two PRs" };
        var decision = Task_("7ad30ae4", AgentTaskStage.Unresolved, ended: true) with { Attention = "Decide whether to release" };
        vm.ShowTaskList([decision, prs, build], Now);
        Assert.True(vm.Tasks.Single(t => t.Id == build.Id).WaitsForOutside);
        Assert.Empty(vm.EndedTasks);
        Assert.Equal(2, vm.TasksWithNeeds.Count);
        vm.ShowTaskList([decision with { Continues = [prs.Id] }, Task_(build.Id, AgentTaskStage.Completed, ended: true)], Now);
        Assert.True(Assert.Single(vm.EndedTasks).IsDone);
        Assert.Equal(decision.Id, Assert.Single(vm.TasksWithNeeds));
        Assert.True(Assert.Single(vm.ActiveTasks).NeedsUser);
        return Task.CompletedTask;
    });
    [Fact]
    public Task WorkOwnersCountOnlyCurrentUserActions() => Run((_, vm, _) =>
    {
        AgentTaskView Pending(string owner) => Task_(owner, AgentTaskStage.Unresolved, ended: true) with
        {
            Attention = "Check", Waiting = owner == "external",
            Work = new(owner, 1, [new(1, owner, "Check")], owner == "handling" ? "f5d778f7" : null)
        };
        vm.ShowTaskList([Pending("agent"), Pending("optional"), Pending("review"), Pending("external"),
            Pending("handling"), Pending("user"), Task_("done", AgentTaskStage.Completed, ended: true)], Now);
        Assert.Equal("user", Assert.Single(vm.TasksWithNeeds));
        Assert.Equal("user", Assert.Single(vm.ActiveTasks).Id);
        Assert.Equal("done", Assert.Single(vm.EndedTasks).Id);
        Assert.Equal("1 finished", vm.EndedSummary);
        Assert.False(vm.CanClearTasks);
        Assert.Contains("f5d778f7", vm.Tasks.Single(t => t.Id == "handling").Detail);
        // What is not in the list is not done either, and its details still have it.
        Assert.All(vm.Tasks.Where(t => t.Id is not ("user" or "done")), item => Assert.Equal((false, false, true), (item.IsDone, item.NeedsUser, item.Tracked)));
        vm.ReadTask = _ => new("Request", "Result", true, true);
        vm.ShowReportCommand.Execute(new TaskReport("optional", "completed", "Fix it", "Codex", "web", "Request", "Result", "", false) { Attention = "Check" });
        Assert.Equal((false, "1. Optional check · Check"), (vm.OpenTask!.IsDone, vm.OpenTask.Detail));
        vm.CloseTaskCommand.Execute(null);
        // Nothing but follow-ups is no list at all.
        vm.IsExpanded = true;
        vm.ShowTaskList([Pending("agent"), Pending("optional")], Now);
        Assert.False(vm.HasTasks || vm.ShowTasks || vm.ShowEndedTasks);
        return Task.CompletedTask;
    });

    private static async Task InChinese(Func<Task> test)
    {
        Localizer.Instance.SetLanguage("zh");
        try { await test(); }
        finally { Localizer.Instance.SetLanguage("en"); }
    }

    [Fact]
    public Task EveryTaskShowsItsStateAndOnlyWhatCanBeDone() => Run((_, vm, _) => InChinese(async () =>
    {
        await Task.CompletedTask;
        vm.IsExpanded = true;
        vm.ShowTaskList([
            Task_("a", AgentTaskStage.Working, changes: new AgentTaskChange("版本改为 4.0", Delivery.NotSent)) with { Effective = new("gpt-6-luna", "high") },
            Task_("b", AgentTaskStage.WaitsForTask, canStop: true),
            Task_("c", AgentTaskStage.Working, app: "antigravity", canStop: true),
            Task_("d", AgentTaskStage.Failed, problem: "The message was not delivered. stream disconnected before completion", ended: true, canRetry: true)
        ], Now);
        // The change that is not in effect and the message that never arrived need the user. Nothing else does.
        Assert.Equal(["a", "d", "c", "b"], vm.ActiveTasks.Select(t => t.Id));
        Assert.Equal(["2 个需要你处理", "", "1 个进行中 · 1 个等待中", ""], vm.ActiveTasks.Select(t => t.GroupHeader));
        Assert.Empty(vm.EndedTasks);
        var (desktop, waiting, own, failed) = (vm.Tasks[0], vm.Tasks[1], vm.Tasks[2], vm.Tasks[3]);
        Assert.Equal("进行中 · 1 小时 15 分钟 · Codex · gpt-6-luna · 高 · web", desktop.State);
        // Another app runs it, so Skyreach offers no button that would not work.
        Assert.Equal("更正尚未生效：版本改为 4.0\n只有你能在 Codex 中停止它。", desktop.Detail);
        Assert.Equal((false, false, false, true), (desktop.CanStop, desktop.CanRetry, desktop.CanDismiss, desktop.NeedsUser));
        Assert.StartsWith("等“准备发布”完成后开始", waiting.State);
        Assert.Equal((true, "取消"), (waiting.CanStop, waiting.StopLabel));
        Assert.Equal((true, "停止"), (own.CanStop, own.StopLabel));
        Assert.StartsWith("未送达", failed.State);
        Assert.Contains("1 小时 10 分钟", failed.State);
        Assert.Equal("消息未送达。 连接中断。请检查网络后重新发送。", failed.Detail);
        Assert.Equal((true, true, true), (failed.CanRetry, failed.CanDismiss, failed.HasFailed));
    }));

    [Fact]
    public Task WhatATaskLeftOpenIsNoGreenDoneAndOutlivesTheHour() => Run((_, vm, _) => InChinese(async () =>
    {
        await Task.CompletedTask;
        vm.IsExpanded = true;
        AgentTaskView[] tasks = [Task_("a", AgentTaskStage.Unresolved, ended: true) with { Attention = "测试通过，但推送被拒绝" }, Task_("b", AgentTaskStage.Unresolved, ended: true), Task_("c", AgentTaskStage.Completed, ended: true)];
        vm.ShowTaskList(tasks, Now);
        // It is over, but not settled, so it is not among what is finished.
        Assert.Equal(("1 个已结束", true, "2 个需要你处理"), (vm.EndedSummary, vm.TasksDone, vm.ActiveTasks[0].GroupHeader));
        vm.ShowTaskList(tasks, Now.AddDays(2));
        Assert.Equal(["a", "b"], vm.ActiveTasks.Select(t => t.Id));
        var item = vm.ActiveTasks[0];
        Assert.StartsWith("已结束，仍有待处理事项", item.State);
        Assert.Equal("代理报告：测试通过，但推送被拒绝", item.Detail);
        Assert.Equal("", vm.ActiveTasks[1].Detail);
        Assert.Equal((false, true, false, true), (item.IsDone, item.NeedsUser, item.HasFailed, item.CanDismiss));
        // It is over, so it does not open the small view by itself.
        Assert.False(vm.TaskNeedsUser);
        vm.ShowTaskList([], Now);
    }));

    [Theory]
    [InlineData("completed", "构建还在进行", true, "AccentBrush")]
    [InlineData("completed", "推送被拒绝", false, "WarningBrush")]
    [InlineData("failed", null, false, "DangerBrush")]
    public Task TheColourOfAReportTellsWhetherTheUserIsNeeded(string state, string? open, bool waiting, string brush) => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        window.Show();
        vm.IsExpanded = true;
        var report = new TaskReport("gone", state, "Release it", "Codex", "web", "Release it", "Released.", open == null ? "It broke." : "", false) { Attention = open, Waiting = waiting };
        var card = new Skyreach.App.Controls.TaskReportCard { Task = report };
        var content = window.Content;
        window.Content = card;
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        var colour = Colour(Application.Current!.FindResource(brush));
        var detail = card.GetVisualDescendants().OfType<SelectableTextBlock>().Single(t => t.Classes.Contains("open") || t.Classes.Contains("problem"));
        Assert.Equal(open ?? "It broke.", detail.Text);
        Assert.Equal(colour, Colour(detail.Foreground));
        Assert.Equal(colour, Colour(card.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("state")).GetVisualDescendants().OfType<PathIcon>().Single().Foreground));
        window.Content = content;
        if (open == null) { window.Close(); return; }

        // The details and the list say the same.
        vm.ShowReportCommand.Execute(report);
        await Shown("The agent reports: " + open);
        Assert.Equal((false, !waiting, false, waiting), (vm.OpenTask!.IsDone, vm.OpenTask.NeedsUser, vm.OpenTask.IsRunning, vm.OpenTask.WaitsForOutside));
        vm.CloseTaskCommand.Execute(null);
        vm.ShowTaskList([Task_("a", AgentTaskStage.Unresolved, ended: true) with { Attention = open, Waiting = waiting }], Now);
        vm.EndedOpen = true;
        var item = vm.Tasks.Single();
        Assert.Empty(vm.EndedTasks);
        Assert.Equal(!waiting, vm.ActiveTasks.Contains(item));
        if (waiting) Assert.Equal(("", "The agent reports: " + open), (vm.EndedSummary, item.Remark));
        else await Shown("The agent reports: " + open);
        Assert.Equal((false, !waiting, false, waiting), (item.IsDone, item.NeedsUser, item.IsRunning, item.WaitsForOutside));
        Assert.StartsWith(waiting ? "Waiting outside" : "Ended, something is open", item.State);
        vm.ShowTaskList([], Now);
        window.Close();

        async Task Shown(string text)
        {
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(colour, Colour(window.GetVisualDescendants().OfType<SelectableTextBlock>().Single(t => t.IsEffectivelyVisible && t.Text == text).Foreground));
        }
        static Color Colour(object? value) => Assert.IsAssignableFrom<ISolidColorBrush>(value).Color;
    });

    [Fact]
    public Task AFinishedTaskShowsHowLongItRan() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        window.Show();
        vm.IsExpanded = true;
        // It was sent 70 minutes before its end, and most of that was the queue.
        AgentTaskView[] tasks = [Task_("a", AgentTaskStage.Completed, ended: true) with { Ran = TimeSpan.FromMinutes(12.9) }, Task_("b", AgentTaskStage.Completed, ended: true) with { Ran = null },
            Task_("c", AgentTaskStage.Completed, ended: true) with { Ran = TimeSpan.FromSeconds(20) }];
        try
        {
            foreach (var later in new[] { 0, 30 })
            {
                vm.ShowTaskList(tasks, Now.AddMinutes(later));
                vm.EndedOpen = true;
                Dispatcher.UIThread.RunJobs();
                Assert.StartsWith("Done · 12 min · Codex", vm.Tasks[0].State);
                Assert.StartsWith("Done · Codex", vm.Tasks[1].State);
                Assert.StartsWith("Done · under 1 min · Codex", vm.Tasks[2].State);
                var shown = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Inlines?.Text ?? t.Text ?? "").ToList();
                Assert.Contains(shown, t => t.Contains("Done · 12 min · Codex"));
            }
            await InChinese(async () =>
            {
                await Task.CompletedTask;
                vm.ShowTaskList(tasks, Now);
                Assert.StartsWith("已完成 · 12 分钟 · Codex", vm.Tasks[0].State);
            });
        }
        finally { vm.ShowTaskList([], Now); window.Close(); }
    });

    [Fact]
    public Task ARunningTaskShowsItsStepAndWhenNothingComesAnyMore() => Run((host, vm, _) => InChinese(async () =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            AgentTaskView At(string id, string text, int quiet, AgentTaskStage stage = AgentTaskStage.Working) => Task_(id, stage, canStop: true) with { Step = new(text, Now.AddMinutes(-quiet)) };
            vm.ShowTaskList([At("a", "Bash: dotnet test tests/Skyreach.Tests --filter \"FullyQualifiedName~CliProcess\" --logger console", 4), At("b", "Bash: sleep 598", 7),
                Task_("c", AgentTaskStage.Working, canStop: true), At("d", "Read: a.cs", 9, AgentTaskStage.NeedsUser)], Now);
            Assert.Equal(["", "7 分钟没有进展", "", ""], vm.Tasks.OrderBy(t => t.Id).Select(t => t.Stalled));
            Assert.Equal(["", ""], vm.Tasks.Where(t => t.Id is "c" or "d").Select(t => t.Step));
            // It is a hint. The task still counts as running.
            Assert.True(vm.Tasks.Single(t => t.Id == "b") is { IsRunning: true, NeedsUser: false });
            await Drawn();
            TextBlock[] Lines(string id) => window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("taskStep") && t.IsEffectivelyVisible && t.DataContext is TaskItem item && item.Id == id).ToArray();
            Assert.Equal((0, 1, 0), (Lines("a").Length, Lines("b").Length, Lines("c").Length));
            // The step is in the line of the state, in place of the model and the project.
            Assert.StartsWith(" · 1 小时 15 分钟 · Codex · Bash: dotnet test", vm.Tasks.Single(t => t.Id == "a").Line);
            Assert.EndsWith("· web", vm.Tasks.Single(t => t.Id == "c").Line);
            Assert.All(window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("taskState") && t.DataContext is TaskItem { IsAttention: false }), t => Assert.Single(t.TextLayout.TextLines));
            Assert.All(Lines("b"), line => Assert.InRange(line.Bounds.Height, 1, 20));
            if (Environment.GetEnvironmentVariable("SKYREACH_RENDER") is { Length: > 0 } folder)
            {
                using var frame = window.CaptureRenderedFrame()!;
                frame.Save(Path.Combine(folder, "steps.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            }
        }
        finally
        {
            vm.ShowTaskList([], Now);
            window.Close();
        }
    }));

    [Fact]
    public Task TaskUpdatesOutsideCannotReopenTheList() => OnStage(async s =>
    {
        var vm = s.Vm;
        vm.IsConnected = false; // Attention keeps the small view up even after a rapid exit.
        var list = s.Window.FindControl<ScrollViewer>("ActiveTaskList")!;
        var outside = (s.Screen.Width / 2, 5);
        var draft = Task_("d", AgentTaskStage.Draft, canStop: true);
        var pending = draft with { Stage = AgentTaskStage.PendingDispatch, DispatchAt = Now.AddSeconds(15) };
        for (var i = 0; i < 4; i++)
        {
            vm.ShowTaskList([draft], Now);
            var pet = s.PetAt;
            await s.Point((pet.X + 40, pet.Y + 50));
            Assert.True(vm.IsSmallView && list.IsEffectivelyVisible);
            if (i % 2 == 0)
            {
                var row = list.PointToScreen(new Point(list.Bounds.Width / 2, list.Bounds.Height / 2));
                await s.Point((row.X, row.Y));
                Assert.True(vm.IsExpanded && list.IsEffectivelyVisible);
                row = list.PointToScreen(new Point(list.Bounds.Width / 2, list.Bounds.Height / 2));
                await s.Point((row.X, row.Y));
                vm.ShowTaskList([pending], Now);
                Assert.True(vm.ShowTasks);
            }
            // Leave and update in the same UI turn, before the next layout pass.
            s.Cursor = outside;
            s.Window.UpdateView();
            foreach (var task in new[] { pending, draft, draft with { Stage = AgentTaskStage.NeedsUser } })
            {
                vm.ShowTaskList([task], Now);
                Assert.False(vm.ShowTasks);
            }
            await s.Look();
            Assert.True(vm.IsSmallView);
            Assert.False(list.IsEffectivelyVisible);
        }
    });

    [Fact]
    public Task TheListIsUpdatedInPlaceAndTheSmallViewOnlyShowsWhatNeedsTheUser() => Run(async (_, vm, _) =>
    {
        await Task.CompletedTask;
        Assert.False(vm.HasTasks || vm.ShowTasks);
        vm.IsExpanded = false;
        vm.ShowTaskList([Task_("a", AgentTaskStage.Working), Task_("b", AgentTaskStage.Working)], Now);
        var second = vm.Tasks[1];
        Assert.True(vm.HasTasks);
        Assert.False(vm.ShowTasks);
        // The order changes, and the line stays the same one.
        vm.ShowTaskList([Task_("b", AgentTaskStage.NeedsUser, note: "Look at this chat in Claude Code. It may be waiting for your approval."), Task_("a", AgentTaskStage.Working)], Now);
        Assert.Same(second, vm.Tasks[0]);
        Assert.False(vm.ShowTasks);
        vm.OverSmallView = true;
        Assert.True(vm.ShowTasks && vm.TaskNeedsUser);
        Assert.Contains("waiting for your approval", second.Detail);
        // A quiet turn may be a long command, so it is marked but does not interrupt.
        vm.ShowTaskList([Task_("b", AgentTaskStage.Quiet)], Now);
        Assert.False(vm.TaskNeedsUser);
        Assert.True(Assert.Single(vm.Tasks).NeedsUser);
        vm.EndedOpen = true;
        // What went well goes away by itself. What failed stays.
        vm.ShowTaskList([Task_("b", AgentTaskStage.Completed, ended: true), Task_("c", AgentTaskStage.Failed, ended: true)], Now.AddHours(2));
        Assert.Equal("c", Assert.Single(vm.Tasks).Id);
        vm.ShowTaskList([], Now);
        Assert.False(vm.HasTasks || vm.EndedOpen);
    });

    [Fact]
    public Task ActiveTasksCannotBeFoldedAndFinishedOnesCan() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            AgentTaskView[] ended = [Task_("ok", AgentTaskStage.Completed, ended: true), Task_("bad", AgentTaskStage.Failed, ended: true), Task_("off", AgentTaskStage.Stopped, ended: true)];
            vm.ShowTaskList(ended, Now);
            await Drawn();
            var (active, history, fold) = (window.FindControl<ScrollViewer>("ActiveTaskList")!, window.FindControl<ScrollViewer>("EndedTaskList")!, window.FindControl<ToggleButton>("EndedTasksButton")!);
            string[] Entries(Control list) => !list.IsEffectivelyVisible ? [] : list.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("task") && b.IsEffectivelyVisible).Select(b => ((TaskItem)b.DataContext!).Id).ToArray();
            string[] Headers() => active.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("taskGroup") && t.IsEffectivelyVisible).Select(t => t.Text!).ToArray();
            // Folded from the start, with what is in it.
            // What failed is not hidden with them.
            Assert.Equal((false, true, "2 finished"), (vm.EndedOpen, fold.IsEffectivelyVisible, vm.EndedSummary));
            Assert.Equal(["bad"], Entries(active));
            Assert.Empty(Entries(history));

            // New work comes while the finished tasks are folded.
            vm.ShowTaskList([Task_("run", AgentTaskStage.Working, canStop: true), .. ended], Now);
            await Drawn();
            Assert.Equal(["bad", "run"], Entries(active));
            Assert.Empty(Entries(history));
            // One entry of a kind says everything itself.
            Assert.Empty(Headers());

            // Real clicks open and fold the finished ones, and change nothing for the others.
            foreach (var open in new[] { true, false, true })
            {
                var at = fold.TranslatePoint(new Point(10, 10), window)!.Value;
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                await Drawn();
                Assert.Equal(open, vm.EndedOpen);
                Assert.Equal(["bad", "run"], Entries(active));
                Assert.Equal(open ? ["ok", "off"] : [], Entries(history));
            }
            // It is the only control that folds anything.
            Assert.Equal([fold], window.FindControl<StackPanel>("TaskList")!.GetVisualDescendants().OfType<ToggleButton>().Where(b => b.IsEffectivelyVisible));

            // Every kind of work that is not over is active. What needs the user is first.
            vm.EndedOpen = false;
            var line = vm.ActiveTasks[1];
            vm.ShowTaskList([Task_("wait", AgentTaskStage.WaitsForTask), Task_("queue", AgentTaskStage.Queued), Task_("run", AgentTaskStage.Working), Task_("quiet", AgentTaskStage.Quiet),
                Task_("send", AgentTaskStage.Sending), Task_("again", AgentTaskStage.Reconnecting), Task_("ask", AgentTaskStage.NeedsUser), .. ended], Now);
            await Drawn();
            Assert.Equal(["ask", "bad", "run", "quiet", "send", "again", "wait", "queue"], Entries(active));
            Assert.Same(line, vm.ActiveTasks[2]);
            Assert.Equal(["1 need you · 1 issues", "4 running · 2 waiting"], Headers());

            // When it is over, the same entry goes to the finished ones, and back when it is tried again.
            vm.ShowTaskList([Task_("run", AgentTaskStage.Failed, ended: true, canRetry: true), .. ended], Now);
            await Drawn();
            Assert.Equal(["run", "bad"], Entries(active));
            Assert.Same(line, vm.ActiveTasks[0]);
            Assert.False(vm.EndedOpen);
            vm.ShowTaskList([Task_("run", AgentTaskStage.Sending), .. ended], Now);
            await Drawn();
            Assert.Equal(["bad", "run"], Entries(active));
            Assert.Same(line, vm.ActiveTasks[1]);

            // The details of a task take the place of the list, and going back brings it back as it was.
            foreach (var open in new[] { true, false })
            {
                vm.EndedOpen = open;
                await Drawn();
                var room = vm.ReplyMaxHeight;
                vm.ShowTaskCommand.Execute(vm.EndedTasks[0]);
                await Drawn();
                Assert.Empty(Entries(active));
                Assert.Empty(Entries(history));
                Assert.False(fold.IsEffectivelyVisible);
                Assert.True(vm.ReplyMaxHeight > room && window.FindControl<TextBox>("Input")!.IsEffectivelyVisible);
                vm.CloseTaskCommand.Execute(null);
                await Drawn();
                Assert.Equal((open, true, room), (vm.EndedOpen, fold.IsEffectivelyVisible, vm.ReplyMaxHeight));
                Assert.Equal(["bad", "run"], Entries(active));
                Assert.Equal(open ? ["ok", "off"] : [], Entries(history));
            }
            // What changes meanwhile is there afterwards: new work, one that asks, and one that ended.
            vm.EndedOpen = true;
            vm.ShowTaskCommand.Execute(vm.EndedTasks[0]);
            vm.ShowTaskList([Task_("new", AgentTaskStage.Working), Task_("run", AgentTaskStage.NeedsUser), Task_("done", AgentTaskStage.Completed, ended: true), .. ended], Now);
            await Drawn();
            Assert.Empty(Entries(active));
            Assert.Equal("ok", vm.OpenTask?.Id);
            vm.CloseTaskCommand.Execute(null);
            await Drawn();
            Assert.Equal(["run", "bad", "new"], Entries(active));
            Assert.Equal(["done", "ok", "off"], Entries(history));
            Assert.Equal(active.Extent.Height, vm.ActiveTasksHeight, 1.0);
            // Without any, the next ones are folded again.
            vm.ShowTaskList([Task_("run", AgentTaskStage.Working)], Now);
            await Drawn();
            Assert.Equal((false, false), (vm.EndedOpen, fold.IsEffectivelyVisible));
        }
        finally
        {
            vm.ShowTaskList([], Now);
            window.Close();
        }
    });

    [Theory]
    [InlineData(700)]
    [InlineData(520)]
    public Task ActiveTasksAreAllInViewAndTheirPartsDoNotOverlap(int width) => Run(async (host, vm, _) =>
    {
        // A real foreground change collapses the list even with a draft. Keep the desktop still while measuring it.
        var window = new OverlayWindow(host, vm) { Width = width, CursorSource = () => (5, 5), ForegroundSource = () => 0 };
        try
        {
            window.Show();
            await Drawn();
            // Low on the screen, where the user usually has it. It keeps its bottom edge and grows upwards.
            var screen = window.Screens.Primary!.WorkingArea;
            window.Position = new PixelPoint(100, screen.Bottom - (int)window.Bounds.Height - 20);
            vm.ComposerText = "Draft"; // Keeps the full view open without the mouse.
            (vm.IsContentVisible, vm.IsExpanded, window.Width) = (true, true, width);
            const string title = "Fix the login page and add tests for a session that has expired while the user was away";
            vm.ShowTaskList([.. Enumerable.Range(1, 4).Select(i => Task_($"t{i}", AgentTaskStage.Working, title, canStop: true)), Task_("old", AgentTaskStage.Failed, title, ended: true, canRetry: true)], Now);
            vm.EndedOpen = true;
            await Drawn();
            var active = window.FindControl<ScrollViewer>("ActiveTaskList")!;
            Assert.True(window.Position.Y >= screen.Y, $"{window.Position} {window.Bounds} on {screen}");
            // Four are more than the old list of a fixed height could show.
            Assert.True(active.Extent.Height > 0 && active.Extent.Height <= active.Viewport.Height + 0.5);
            Assert.Equal(active.Extent.Height, vm.ActiveTasksHeight, 1.0);
            var cards = window.FindControl<StackPanel>("TaskList")!.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("task") && b.IsEffectivelyVisible).ToList();
            Assert.Equal(5, cards.Count);
            foreach (var card in cards)
            {
                double Left(Visual v) => v.TranslatePoint(default, card)!.Value.X;
                var open = card.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("task"));
                var ring = card.GetVisualDescendants().OfType<Skyreach.App.Controls.UsageRing>().Single();
                var actions = card.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && (b.Classes.Contains("chip") || b.Classes.Contains("icon"))).ToList();
                Assert.NotEmpty(actions);
                Assert.All(actions, a => Assert.InRange(Left(a), Left(open) + open.Bounds.Width, card.Bounds.Width - a.Bounds.Width));
                // From left to right: what can be done, the ring, the arrow. All on one line in the top right corner.
                var controls = actions.SkipLast(1).Append<Control>(ring).Append(actions[^1]).ToList();
                Assert.Contains("openTask", controls[^1].Classes);
                Assert.Equal(card.DataContext is TaskItem { CanStop: true } ? "Stop" : "Retry", ((Button)controls[0]).Content);
                for (var i = 1; i < controls.Count; i++) Assert.True(Left(controls[i - 1]) + controls[i - 1].Bounds.Width <= Left(controls[i]));
                double Middle(Visual v) => v.TranslatePoint(new Point(0, v.Bounds.Height / 2), card)!.Value.Y;
                Assert.All(controls, c => Assert.Equal(Middle(ring), Middle(c), 1.0));
                Assert.Equal(card.Padding.Right, card.Bounds.Width - Left(controls[^1]) - controls[^1].Bounds.Width, 1.0);
                Assert.Equal(card.Padding.Top, controls.Min(c => c.TranslatePoint(default, card)!.Value.Y), 1.5);
                Assert.Single(card.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("taskState")).TextLayout.TextLines);
            }

            // Too many for the screen scroll, and leave room for the conversation.
            vm.ShowTaskList([.. Enumerable.Range(1, 20).Select(i => Task_($"t{i}", AgentTaskStage.Working, title))], Now);
            await Drawn();
            Assert.True(active.Extent.Height > active.Viewport.Height && active.Viewport.Height >= 170);
            Assert.Equal("20 running", vm.ActiveTasks[0].GroupHeader);
            Assert.True(vm.ReplyMaxHeight >= 120);
        }
        finally
        {
            vm.ComposerText = "";
            vm.ShowTaskList([], Now);
            window.Close();
        }
    });

    [Fact]
    public Task TheDotIsBesideTheFirstLineAndPulsesOnlyWhileTheAgentWorks() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true, Width = 520 };
        try
        {
            window.Show();
            vm.ComposerText = "Draft";
            (vm.IsContentVisible, vm.IsExpanded, window.Width) = (true, true, 520);
            const string longTitle = "Fix the login page and add tests for a session that has expired while the user was away from the desk";
            foreach (var (title, lines) in new[] { ("Fix it", 1), (longTitle, 1) })
            {
                vm.ShowTaskList([Task_("a", AgentTaskStage.Working, title, canStop: true)], Now);
                await Drawn();
                var card = window.FindControl<ScrollViewer>("ActiveTaskList")!.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("task"));
                var dot = card.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Single(e => e.Classes.Contains("task"));
                var text = card.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("taskTitle") && t.Text == title);
                Assert.Equal(lines, text.TextLayout.TextLines.Count);
                Assert.Equal(text.TranslatePoint(new Point(0, text.TextLayout.TextLines[0].Height / 2), card)!.Value.Y, dot.TranslatePoint(new Point(0, dot.Bounds.Height / 2), card)!.Value.Y, 1.0);

                async Task<double> LowestAsync()
                {
                    var lowest = 1.0;
                    // A little more than half of the two seconds that it takes.
                    for (var i = 0; i < 60; i++, await Task.Delay(20))
                    {
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        Dispatcher.UIThread.RunJobs();
                        lowest = Math.Min(lowest, dot.Opacity);
                    }
                    return lowest;
                }
                Assert.InRange(await LowestAsync(), 0.3, 0.7);
                // The same card goes on through every other state, and stands still in each.
                foreach (var stage in new[] { AgentTaskStage.Queued, AgentTaskStage.Sending, AgentTaskStage.Reconnecting, AgentTaskStage.NeedsUser, AgentTaskStage.WaitsForReset, AgentTaskStage.PendingDispatch })
                {
                    vm.ShowTaskList([Task_("a", stage, title, canStop: true)], Now);
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(vm.Tasks[0].IsWorking);
                    Assert.DoesNotContain("working", dot.Classes);
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(1, dot.Opacity);
                }
                Assert.Equal(1, await LowestAsync());
                vm.ShowTaskList([Task_("a", AgentTaskStage.Working, title, canStop: true)], Now);
                Assert.InRange(await LowestAsync(), 0.3, 0.7);
                vm.ShowTaskList([Task_("a", AgentTaskStage.Completed, title, ended: true)], Now);
                vm.EndedOpen = true;
                await Drawn();
                Assert.All(window.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Where(e => e.Classes.Contains("task")), e => Assert.Equal(1, e.Opacity));
            }

            // The arrow opens the details, as the text does.
            vm.ReadTask = _ => new AgentTaskContent("Fix it", "", false, false);
            vm.ShowTaskList([Task_("a", AgentTaskStage.Working, "Fix it", canStop: true)], Now);
            await Drawn();
            var arrow = window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("openTask") && b.IsEffectivelyVisible);
            var at = arrow.TranslatePoint(new Point(arrow.Bounds.Width / 2, arrow.Bounds.Height / 2), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            await Drawn();
            Assert.Equal("a", vm.OpenTask?.Id);
        }
        finally
        {
            vm.ComposerText = "";
            vm.ShowTaskList([], Now);
            window.Close();
        }
    });

    private static async Task Drawn()
    {
        for (var i = 0; i < 4; i++, await Task.Delay(20)) Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public Task MessagesAndCollapseLeaveTaskDetailsOpenUntilBack()
    {
        var chat = new PlainChat();
        return Run(async (_, vm, _) =>
        {
            vm.IsExpanded = true;
            vm.ReadTask = _ => new("Request", "Reading this", true, true);
            vm.ShowTaskList([Task_("a", AgentTaskStage.Completed, ended: true)], Now);
            vm.EndedOpen = true;
            var entry = vm.Tasks.Single();
            vm.ShowTaskCommand.Execute(entry);
            vm.ToggleTaskRequestCommand.Execute(null);

            vm.ComposerText = "First";
            await vm.SendCommand.ExecuteAsync(null);
            Assert.Equal("First", chat.Sent.Single().Text);
            Assert.Same(entry, vm.OpenTask);
            chat.Accept();
            chat.Answer("Working");
            await Until(() => vm.ReplyText == "Working");
            Assert.Same(entry, vm.OpenTask);
            await vm.SendKeepingDraftAsync("Second", freeMic: true);
            chat.End();
            await Until(() => chat.Sent.Count == 2);
            Assert.Equal("Second", chat.Sent[1].Text);
            chat.Finish();
            await Until(() => !vm.IsReplyPending);
            Assert.Same(entry, vm.OpenTask);
            Assert.True(vm.ShowTaskRequest);
            Assert.Equal("Reading this", vm.TaskMarkdown);

            vm.CloseTaskCommand.Execute(null);
            Assert.True(vm.IsExpanded && vm.EndedOpen && vm.ShowEndedTasks);
            Assert.Equal(("Second", "Done."), (vm.Prompt, vm.ReplyText));
            vm.ShowTaskCommand.Execute(entry);
            vm.IsExpanded = false;
            Assert.Same(entry, vm.OpenTask);
            // What came meanwhile is there at once.
            vm.ReadTask = _ => new("Request", "Written meanwhile", true, true);
            vm.IsExpanded = true;
            Assert.Same(entry, vm.OpenTask);
            Assert.Equal("Written meanwhile", vm.TaskMarkdown);
            Assert.False(vm.ShowEndedTasks);
            vm.CloseTaskCommand.Execute(null);
            Assert.Null(vm.OpenTask);
            Assert.True(vm.EndedOpen);
            vm.IsExpanded = false;
            vm.IsExpanded = true;
            Assert.Null(vm.OpenTask);
        }, provider: Fake(chat));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Started")]
    public Task TaskDetailsKeepTheTopCardUnderThePointer(string output) => OnStage(async s =>
    {
        var (window, vm) = (s.Window, s.Vm);
        vm.ReadTask = _ => new("Request", output, false, false);
        vm.ShowTaskList([Task_("a", AgentTaskStage.Working)], Now);
        vm.Prompt = "Question";
        vm.ReplyText = string.Join("\n\n", Enumerable.Repeat("A paragraph of the conversation.", 8));
        window.ShowFull();
        await Drawn();
        var main = s.Rect;
        var card = window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("task") && b.IsEffectivelyVisible);
        var pointer = card.PointToScreen(new Point(20, 10));
        await s.Point((pointer.X, pointer.Y));
        var at = window.PointToClient(pointer);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        await Drawn();
        await s.Look();
        Assert.True(vm.IsExpanded && vm.HasOpenTask);
        Assert.Equal(main, s.Rect);
        Assert.True(s.Rect.Contains(pointer));

        output = string.Join("\n\n", Enumerable.Repeat("More progress", 60));
        vm.RefreshOpenTask();
        await Drawn();
        var scroller = window.FindControl<ScrollViewer>("TaskScroller")!;
        Assert.Equal(main, s.Rect);
        Assert.True(scroller.Viewport.Height > 0 && scroller.Extent.Height > scroller.Viewport.Height);
        scroller.ScrollToEnd();
        await Drawn();
        Assert.InRange(scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y, -1, 1);

        var back = window.FindControl<Button>("CloseTaskButton")!;
        at = back.TranslatePoint(new Point(12, 12), window)!.Value;
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        await Drawn();
        Assert.False(vm.HasOpenTask);
        Assert.True(vm.IsExpanded && card.IsEffectivelyVisible);
        Assert.Equal(main, s.Rect);
        await s.Point((main.Center.X, main.Bottom - 45));
        vm.ReplyText = "Short";
        await Drawn();
        Assert.True(vm.IsExpanded && s.Rect.Height < main.Height);
        vm.ShowTaskCommand.Execute(vm.Tasks.Single());
        await Drawn();
        await s.Leave();
        Assert.True(!vm.IsExpanded && vm.HasOpenTask);
    });

    [Fact]
    public Task TaskDetailsAreStillOpenWhenTheFullViewComesBack() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true, CursorSource = () => (5, 5), ForegroundSource = () => 0 };
        try
        {
            window.Show();
            vm.KeepExpanded = true;
            string Lines(int count) => string.Join("\n\n", Enumerable.Range(1, count).Select(i => $"Step {i}"));
            var content = new AgentTaskContent("Request", Lines(60), false, false);
            vm.ReadTask = _ => content;
            vm.ShowTaskList([Task_("a", AgentTaskStage.Working)], Now);
            vm.ShowTaskCommand.Execute(vm.Tasks.Single());
            await Drawn();
            var details = window.FindControl<Grid>("TaskDetails")!;
            var scroller = window.FindControl<ScrollViewer>("TaskScroller")!;
            async Task StillOpen()
            {
                await Drawn();
                Assert.True(vm.IsExpanded && details.IsEffectivelyVisible);
                Assert.Equal("a", vm.OpenTask?.Id);
                // Someone who followed the progress sees the newest, also after it grew out of view.
                Assert.True(scroller.Offset.Y > 0);
                Assert.InRange(scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y, -1, 1);
            }
            window.MouseMove(new Point(10, 10));
            window.MouseMove(new Point(-100, -100));
            window.UpdateView();
            await StillOpen();

            vm.KeepExpanded = false;
            window.UpdateView();
            Assert.False(vm.IsExpanded);
            await Drawn();
            Assert.Equal("a", vm.OpenTask?.Id);
            Assert.False(details.IsEffectivelyVisible);
            foreach (var count in new[] { 70, 80 })
            {
                content = content with { Text = Lines(count) };
                vm.RefreshOpenTask();
                await Drawn();
            }
            window.ShowFull();
            await StillOpen();

            window.WindowState = WindowState.Minimized;
            Assert.False(vm.OverlayShown);
            content = content with { Text = Lines(100) };
            vm.RefreshOpenTask();
            window.WindowState = WindowState.Normal;
            await StillOpen();

            window.Hide();
            Assert.False(vm.OverlayShown);
            content = content with { Text = Lines(120) };
            vm.RefreshOpenTask();
            await Drawn();
            window.Show();
            await StillOpen();

            var back = window.FindControl<Button>("CloseTaskButton")!;
            var at = back.TranslatePoint(new Point(back.Bounds.Width / 2, back.Bounds.Height / 2), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            await Drawn();
            Assert.False(vm.HasOpenTask || details.IsEffectivelyVisible);
            window.UpdateView();
            window.ShowFull();
            await Drawn();
            Assert.False(vm.HasOpenTask || details.IsEffectivelyVisible);

            // A task that is gone by then is not shown again.
            vm.ShowTaskCommand.Execute(vm.Tasks.Single());
            vm.IsExpanded = false;
            vm.ShowTaskList([], Now);
            vm.IsExpanded = true;
            await Drawn();
            Assert.False(vm.HasOpenTask || details.IsEffectivelyVisible);
        }
        finally
        {
            vm.ShowTaskList([], Now);
            window.Close();
        }
    });

    [Fact]
    public Task TheMouseAndTheKeysGoBackFromTaskDetails() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true, CursorSource = () => (5, 5), ForegroundSource = () => 0 };
        try
        {
            window.Show();
            vm.ReadTask = _ => new("Request", "Progress", false, false);
            vm.ShowTaskList([Task_("a", AgentTaskStage.Working), Task_("old", AgentTaskStage.Completed, ended: true)], Now);
            await Drawn();
            var input = window.FindControl<TextBox>("Input")!;
            void Down(PhysicalKey key, RawInputModifiers with = RawInputModifiers.None) => window.KeyPressQwerty(key, with);
            void Up(PhysicalKey key) => window.KeyReleaseQwerty(key, RawInputModifiers.None);
            void Press(PhysicalKey key, RawInputModifiers with = RawInputModifiers.None) { Down(key, with); Up(key); }
            void Click(Control on, MouseButton button = MouseButton.Left)
            {
                var at = on.TranslatePoint(new Point(20, 10), window)!.Value;
                window.MouseDown(at, button);
                window.MouseUp(at, button);
            }
            // As the user does it, from the message box. A finished entry is folded away by that.
            async Task Open(string id = "a")
            {
                vm.EndedOpen = id == "old";
                await Drawn();
                input.Focus();
                Click(window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("task") && b.IsEffectivelyVisible && b.DataContext is TaskItem t && t.Id == id));
                await Drawn();
                Assert.Equal(id, vm.OpenTask?.Id);
                Assert.False(input.IsFocused);
            }

            vm.ComposerText = "Draft";
            foreach (var id in new[] { "a", "old" })
            {
                foreach (var key in new[] { PhysicalKey.ArrowLeft, PhysicalKey.Backspace })
                {
                    await Open(id);
                    Press(key, RawInputModifiers.Control);
                    Assert.True(vm.HasOpenTask);
                    Press(key);
                    Assert.False(vm.HasOpenTask);
                    // Like the button, this opens the finished ones again if they were.
                    Assert.Equal(id == "old", vm.EndedOpen);
                }
                await Open(id);
                Click(window.FindControl<Control>("TaskText")!, MouseButton.XButton2);
                Assert.True(vm.HasOpenTask);
                Click(window.FindControl<Control>("TaskText")!, MouseButton.XButton1);
                Assert.False(vm.HasOpenTask);
            }

            // The message box keeps what still does something there.
            await Open();
            input.Focus();
            input.CaretIndex = 2;
            Press(PhysicalKey.ArrowLeft);
            Assert.Equal((1, "Draft"), (input.CaretIndex, vm.ComposerText));
            Press(PhysicalKey.Backspace);
            Assert.Equal((0, "raft"), (input.CaretIndex, vm.ComposerText));
            input.SelectAll();
            Press(PhysicalKey.ArrowLeft);
            Assert.Equal((input.SelectionStart, "raft"), (input.SelectionEnd, vm.ComposerText));
            input.SelectionStart = 4;
            input.SelectionEnd = 0;
            Press(PhysicalKey.Backspace);
            Assert.Equal("", vm.ComposerText);
            Assert.True(vm.HasOpenTask);

            // A held key empties the box and does nothing more, until it is pressed again.
            vm.ComposerText = "ab";
            input.CaretIndex = 2;
            for (var i = 0; i < 5; i++) Down(PhysicalKey.Backspace);
            Assert.Equal("", vm.ComposerText);
            Assert.True(vm.HasOpenTask);
            Up(PhysicalKey.Backspace);
            Press(PhysicalKey.Backspace);
            Assert.False(vm.HasOpenTask);
            await Open();
            input.Focus();
            Press(PhysicalKey.ArrowLeft);
            Assert.False(vm.HasOpenTask);

            // A shortcut of Skyreach only does its own work.
            (host.Settings.HotkeyTalk, host.Settings.HotkeyFreeMic) = ("Left", "Ctrl+Backspace");
            await Open();
            Press(PhysicalKey.ArrowLeft);
            Assert.True(vm.HasOpenTask);
            Press(PhysicalKey.Backspace);
            Assert.False(vm.HasOpenTask);

            // Without details, nothing takes them from the box or from whatever else gets them.
            var passed = 0;
            window.KeyDown += (_, e) => { if (!e.Handled) passed++; };
            window.PointerPressed += (_, e) => { if (!e.Handled) passed++; };
            vm.ComposerText = "xyz";
            input.Focus();
            input.CaretIndex = 3;
            Press(PhysicalKey.ArrowLeft);
            Press(PhysicalKey.Backspace);
            Assert.Equal((1, "xz"), (input.CaretIndex, vm.ComposerText));
            window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("task") && b.IsEffectivelyVisible).Focus();
            Press(PhysicalKey.ArrowLeft);
            Press(PhysicalKey.Backspace);
            Click(window.FindControl<Control>("ActiveTaskList")!, MouseButton.XButton1);
            Assert.Equal((3, true, false), (passed, vm.IsExpanded, vm.HasOpenTask));

            // In the small view they are open, but not in view.
            await Open();
            vm.IsExpanded = false;
            Press(PhysicalKey.ArrowLeft);
            Press(PhysicalKey.Backspace);
            Assert.True(vm.HasOpenTask);
        }
        finally
        {
            vm.ShowTaskList([], Now);
            window.Close();
        }
    });

    [Fact]
    public Task TheMouseAndTheKeysGoForwardToTheLastTask() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true, CursorSource = () => (5, 5), ForegroundSource = () => 0 };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            var known = true;
            vm.ReadTask = id => known ? new("Request of " + id, "Progress", false, false) : null;
            var other = Task_("b", AgentTaskStage.Working);
            vm.ShowTaskList([Task_("a", AgentTaskStage.Working), other], Now);
            await Drawn();
            var input = window.FindControl<TextBox>("Input")!;
            void Down(PhysicalKey key, RawInputModifiers with = RawInputModifiers.None) => window.KeyPressQwerty(key, with);
            void Up(PhysicalKey key) => window.KeyReleaseQwerty(key, RawInputModifiers.None);
            void Press(PhysicalKey key, RawInputModifiers with = RawInputModifiers.None) { Down(key, with); Up(key); }
            void Forward()
            {
                var at = window.FindControl<Control>("ActiveTaskList")!.TranslatePoint(new Point(20, 10), window)!.Value;
                window.MouseDown(at, MouseButton.XButton2);
                window.MouseUp(at, MouseButton.XButton2);
            }
            // Nothing was open yet.
            input.Focus();
            Press(PhysicalKey.ArrowRight);
            Forward();
            Assert.False(vm.HasOpenTask);

            foreach (var forward in new[] { () => Press(PhysicalKey.ArrowRight), Forward })
            {
                vm.ShowTaskCommand.Execute(vm.Tasks.Single(t => t.Id == "a"));
                await Drawn();
                Press(PhysicalKey.ArrowRight);
                Assert.Equal("a", vm.OpenTask?.Id);
                Press(PhysicalKey.ArrowLeft);
                Assert.False(vm.HasOpenTask);
                await Drawn();
                // Its state is the one that it has now.
                vm.ShowTaskList([Task_("a", AgentTaskStage.NeedsUser), other], Now);
                forward();
                Assert.Equal(("a", true, "Request of a"), (vm.OpenTask?.Id, vm.OpenTask?.NeedsUser, vm.TaskRequest));
                // The button is another way to close them.
                vm.CloseTaskCommand.Execute(null);
                await Drawn();
                forward();
                Assert.Equal("a", vm.OpenTask?.Id);
                vm.CloseTaskCommand.Execute(null);
                vm.ShowTaskList([Task_("a", AgentTaskStage.Working), other], Now);
                await Drawn();
            }

            // A text field keeps the key while it does something there, and so does a modifier. A held key acts once.
            vm.ComposerText = "ab";
            input.Focus();
            input.CaretIndex = 1;
            Press(PhysicalKey.ArrowRight);
            Assert.Equal((2, false), (input.CaretIndex, vm.HasOpenTask));
            input.SelectAll();
            Press(PhysicalKey.ArrowRight);
            Assert.Equal((input.SelectionStart, false), (input.SelectionEnd, vm.HasOpenTask));
            Press(PhysicalKey.ArrowRight, RawInputModifiers.Control);
            Assert.False(vm.HasOpenTask);
            input.CaretIndex = 1;
            for (var i = 0; i < 4; i++) Down(PhysicalKey.ArrowRight);
            Assert.Equal((2, false), (input.CaretIndex, vm.HasOpenTask));
            Up(PhysicalKey.ArrowRight);
            Press(PhysicalKey.ArrowRight);
            Assert.Equal("a", vm.OpenTask?.Id);
            Press(PhysicalKey.ArrowLeft);
            Assert.Equal((true, 1), (vm.HasOpenTask, input.CaretIndex));
            vm.CloseTaskCommand.Execute(null);
            vm.ComposerText = "";
            // A shortcut of Skyreach only does its own work.
            host.Settings.HotkeyTalk = "Right";
            Press(PhysicalKey.ArrowRight);
            Assert.False(vm.HasOpenTask);
            host.Settings.HotkeyTalk = "F9";

            // What went on with the task is the same entry.
            vm.ShowTaskList([Task_("next", AgentTaskStage.Working) with { Continues = ["a"] }, other], Now);
            Press(PhysicalKey.ArrowRight);
            Assert.Equal("next", vm.OpenTask?.Id);
            vm.CloseTaskCommand.Execute(null);
            // In the small view they stay closed.
            vm.IsExpanded = false;
            Press(PhysicalKey.ArrowRight);
            Assert.False(vm.HasOpenTask);
            vm.IsExpanded = true;
            await Drawn();
            // Nobody has it any more.
            known = false;
            Press(PhysicalKey.ArrowRight);
            Assert.False(vm.HasOpenTask);
            known = true;

            // From a report in the conversation, also for a task that is not in the list.
            vm.ShowReportCommand.Execute(new TaskReport("gone", "completed", "Fix it", "Codex", "web", "The request", "The result", "", false));
            known = false;
            Assert.Equal("gone", vm.OpenTask?.Id);
            Press(PhysicalKey.ArrowLeft);
            Assert.False(vm.HasOpenTask);
            await Drawn();
            Forward();
            Assert.Equal(("gone", "The request", "The result"), (vm.OpenTask?.Id, vm.TaskRequest, vm.TaskMarkdown));
            vm.CloseTaskCommand.Execute(null);
            // The conversation went away with its reports, and the list does not have the task.
            vm.ShowTaskList([other], Now);
            vm.ShowTaskCommand.Execute(vm.Tasks[0]);
            vm.CloseTaskCommand.Execute(null);
            vm.ShowTaskList([], Now);
            Press(PhysicalKey.ArrowRight);
            Assert.False(vm.HasOpenTask);
        }
        finally
        {
            vm.ShowTaskList([], Now);
            window.Close();
        }
    });

    [Fact]
    public Task TheTimeOfARunningTaskIsOnlyWorkAndTheDetailsTellTheQueue() => Run(async (_, vm, _) =>
    {
        await Task.CompletedTask;
        vm.IsExpanded = true;
        // Sent 56 minutes ago, and 50 of them were the queue.
        var running = Task_("a", AgentTaskStage.Working) with { Since = Now.AddMinutes(-56), Clock = new(TimeSpan.Zero, Now.AddMinutes(-6)), InQueue = TimeSpan.FromMinutes(50) };
        vm.ShowTaskList([running], Now);
        var item = vm.ActiveTasks.Single();
        Assert.StartsWith("In progress · 6 min · Codex", item.State);
        Assert.DoesNotContain("queue", item.State + item.Line + item.Remark);
        Assert.Contains("Waited 50 min in the queue", item.FullState);
        // It stands still while the task waits for an approval, says so, and goes on from there.
        foreach (var later in new[] { 0, 30 })
        {
            vm.ShowTaskList([running with { Stage = AgentTaskStage.NeedsUser, Clock = new(TimeSpan.FromMinutes(6), null) }], Now.AddMinutes(later));
            Assert.StartsWith("Needs you · 6 min · Codex", item.State);
        }
        vm.ShowTaskList([running with { Clock = new(TimeSpan.Zero, Now.AddMinutes(24)) }], Now.AddMinutes(34));
        Assert.StartsWith("In progress · 10 min · Codex", item.State);
        vm.ShowTaskList([running with { Stage = AgentTaskStage.Completed, Clock = null, Ran = TimeSpan.FromMinutes(10), Ended = Now.AddMinutes(34) }], Now.AddMinutes(50));
        Assert.StartsWith("Done · 10 min · Codex", item.State);
        Assert.Contains("Waited 50 min in the queue", item.FullState);
        // No time is better than a wrong one.
        vm.ShowTaskList([running with { Clock = null, InQueue = null }], Now);
        Assert.StartsWith("In progress · Codex", vm.Tasks.Single().State);
        Assert.DoesNotContain("queue", vm.Tasks.Single().FullState);
        vm.ShowTaskList([], Now);
    });

    [Fact]
    public Task TheSmallViewIsTheSameWhileATaskStaysOpen()
    {
        var chat = new PlainChat();
        return Run(async (host, vm, _) =>
        {
            var window = new OverlayWindow(host, vm) { KeepPosition = true, CursorSource = () => (5, 5), ForegroundSource = () => 0 };
            try
            {
                window.Show();
                vm.ReadTask = _ => new("Request", string.Join("\n\n", Enumerable.Range(1, 60)), false, false);
                vm.ShowTaskList([Task_("a", AgentTaskStage.NeedsUser) with { Attention = "Choose a colour" }], Now);
                var entry = vm.Tasks.Single();
                Assert.NotEmpty(entry.Detail);
                await vm.SendKeepingDraftAsync("Question", freeMic: false);
                chat.Accept();
                await Drawn();

                async Task<(Size Window, Size Panel, Size Subtitle, Size Tasks, string Texts)> Small()
                {
                    vm.IsExpanded = false;
                    vm.IsContentVisible = vm.OverSmallView = true;
                    await Drawn();
                    Assert.True(window.FindControl<Control>("SmallView")!.IsEffectivelyVisible && window.FindControl<Control>("ActiveTaskList")!.IsEffectivelyVisible);
                    Assert.False(window.FindControl<Control>("FullView")!.IsEffectivelyVisible);
                    var texts = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Bounds.Height > 0).Select(t => t.Text);
                    return (window.ClientSize, window.FindControl<Control>("Panel")!.Bounds.Size, window.FindControl<Control>("Subtitle")!.Bounds.Size,
                        window.FindControl<Control>("ActiveTaskList")!.Bounds.Size, string.Join("\n", texts));
                }
                async Task Open()
                {
                    vm.IsExpanded = true;
                    vm.ShowTaskCommand.Execute(entry);
                    await Drawn();
                    Assert.False(vm.ShowTasks);
                }

                // While the prompt waits for its reply, and with the reply.
                foreach (var reply in new[] { "", "The answer" })
                {
                    if (reply.Length > 0)
                    {
                        chat.Answer(reply);
                        await Until(() => vm.ReplyText == reply);
                    }
                    vm.CloseTaskCommand.Execute(null);
                    var without = await Small();
                    Assert.Contains(reply.Length > 0 ? reply : "Question", without.Texts);
                    Assert.Contains(entry.Detail, without.Texts);
                    await Open();
                    var with = await Small();
                    Assert.Same(entry, vm.OpenTask);
                    Assert.True(entry.ShowDetail);
                    Assert.Equal(without, with);
                }

                // What was answered meanwhile is in view after going back to the conversation.
                var answer = string.Join("\n\n", Enumerable.Range(1, 80).Select(i => $"Line {i}"));
                chat.Answer(answer);
                await Until(() => vm.ReplyText == answer);
                chat.End();
                await Until(() => !vm.IsReplyPending);
                await Drawn();
                window.ShowFull();
                await Drawn();
                Assert.Same(entry, vm.OpenTask);
                vm.CloseTaskCommand.Execute(null);
                await Drawn();
                var conversation = window.FindControl<ScrollViewer>("ReplyScroller")!;
                Assert.True(conversation.IsEffectivelyVisible && conversation.Offset.Y > 0);
                Assert.InRange(conversation.Extent.Height - conversation.Viewport.Height - conversation.Offset.Y, -1, 1);
            }
            finally
            {
                vm.ShowTaskList([], Now);
                window.Close();
            }
        }, provider: Fake(chat));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheTasksAreAboveTheChatWhichStaysAtItsEnd(bool light) => Run(async (host, vm, _) =>
    {
        // A switch to another app closes the full view even with a draft.
        var window = new OverlayWindow(host, vm) { RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark, CursorSource = () => (5, 5), ForegroundSource = () => 0 };
        try
        {
            window.Show();
            await Drawn();
            var screen = window.Screens.Primary!.WorkingArea;
            // A test window does not get higher than 1080, although the screen is.
            window.Position = new PixelPoint(100, Math.Min(screen.Bottom, 1060) - (int)window.Bounds.Height - 20);
            vm.ComposerText = "Draft"; // Keeps the full view open without the mouse.
            for (var i = 1; i <= 12; i++) vm.History.Add(new ChatMessage(i % 2 == 1 ? "user" : "assistant", $"Message {i}\n\nWith a second paragraph.\n\nAnd a third one."));
            (vm.Prompt, vm.ReplyText) = ("The latest question", "The latest answer");
            window.ShowFull();
            await Drawn();
            var chat = window.FindControl<ScrollViewer>("ReplyScroller")!;
            var (tasks, active, fold, ended, input) = (window.FindControl<Control>("TaskList")!, window.FindControl<Control>("ActiveTaskList")!, window.FindControl<Control>("EndedTasksButton")!, window.FindControl<Control>("EndedTaskList")!, window.FindControl<TextBox>("Input")!);
            double Top(Visual v) => v.TranslatePoint(default, window)!.Value.Y;
            double Bottom(Visual v) => Top(v) + v.Bounds.Height;
            void AtEnd() => Assert.InRange(chat.Extent.Height - chat.Viewport.Height - chat.Offset.Y, -1, 1);
            async Task Look(string name)
            {
                await Drawn();
                Assert.True(vm.IsExpanded, name);
                // Windows changes the size of the window by itself, which takes longer on a busy computer.
                for (var until = DateTime.UtcNow.AddSeconds(10); Bottom(input) > window.Bounds.Height && DateTime.UtcNow < until;)
                {
                    await Drawn();
                    Assert.True(vm.IsExpanded, name);
                }
                Picture(window, $"main-{name}-{(light ? "light" : "dark")}");
                AtEnd();
                Assert.True(chat.Viewport.Height >= 115, $"{chat.Viewport}");
                Assert.True(Bottom(chat) <= Top(input) && Bottom(input) <= window.Bounds.Height, $"{name}: chat {Top(chat)}-{Bottom(chat)}, input {Top(input)}-{Bottom(input)}, window {window.Bounds}, {window.Position}, most {vm.ReplyMaxHeight}");
            }
            chat.ScrollToEnd();
            await Look("none");
            // No gap where the list would be.
            Assert.False(tasks.IsVisible);
            var header = window.FindControl<Control>("Header")!;
            Assert.InRange(Top(window.FindControl<Control>("Conversation")!) - Bottom(header), 0, 8);

            AgentTaskView[] some = [Task_("ask", AgentTaskStage.NeedsUser, "Choose the colours") with { Attention = "Light or dark?" }, Task_("run", AgentTaskStage.Working, "Fix the login page", canStop: true),
                Task_("ok", AgentTaskStage.Completed, "Update the packages", ended: true), Task_("off", AgentTaskStage.Stopped, "Try another font", ended: true)];
            vm.ShowTaskList(some, Now);
            await Look("few");
            Assert.True(Bottom(header) <= Top(active) && Bottom(active) <= Top(fold) && Bottom(fold) <= Top(chat));
            vm.EndedOpen = true;
            await Look("few-ended-open");
            Assert.True(Bottom(fold) <= Top(ended) && Bottom(ended) <= Top(chat));
            // One changes, one ends, and all are over.
            vm.ShowTaskList([some[0] with { Stage = AgentTaskStage.Working }, .. some[1..]], Now);
            await Look("changed");
            vm.ShowTaskList([.. some[..2].Select(t => t with { Stage = AgentTaskStage.Completed, Ended = Now }), .. some[2..]], Now);
            await Look("over");
            Assert.False(active.IsEffectivelyVisible);

            vm.ShowTaskList([.. Enumerable.Range(1, 20).Select(i => Task_($"t{i}", AgentTaskStage.Working, $"Task {i}")), .. Enumerable.Range(1, 12).Select(i => Task_($"e{i}", AgentTaskStage.Completed, $"Finished {i}", ended: true))], Now);
            await Look("many");
            Assert.True(Bottom(active) <= Top(fold) && Bottom(ended) <= Top(chat));
            Assert.True(window.Position.Y >= screen.Y, $"{window.Position} {window.Bounds} on {screen}");
            // Someone who reads further up stays there.
            chat.Offset = new Vector(0, 100);
            await Drawn();
            vm.ShowTaskList(some, Now);
            await Drawn();
            Assert.Equal(100, chat.Offset.Y);
        }
        finally
        {
            vm.ComposerText = "";
            vm.ShowTaskList([], Now);
            window.Close();
        }
    });

    /// <summary>Set SKYREACH_LOOK to a folder to look at the pictures.</summary>
    [Fact]
    public Task TheSmallViewShowsTasksBelowTheReply() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true, CursorSource = () => (5, 5), ForegroundSource = () => 0 };
        try
        {
            window.Show();
            (vm.Prompt, vm.ReplyText) = ("Question", "The answer");
            vm.IsExpanded = false;
            foreach (var (name, tasks, status) in new[] { ("plain", false, ""), ("status", false, "Something to know"), ("tasks", true, ""), ("tasks-status", true, "Something to know") })
            {
                vm.ShowTaskList(!tasks ? [] : [Task_("a", AgentTaskStage.NeedsUser) with { Attention = "Choose a colour" }, Task_("b", AgentTaskStage.Working), Task_("c", AgentTaskStage.Completed, ended: true)], Now);
                vm.Status = status;
                vm.IsContentVisible = vm.OverSmallView = true;
                await Drawn();
                var (list, words) = (window.FindControl<ScrollViewer>("ActiveTaskList")!, window.FindControl<Control>("SmallView")!);
                Assert.Equal(tasks, list.IsEffectivelyVisible);
                if (tasks) Assert.True(list.TranslatePoint(default, window)!.Value.Y >= words.TranslatePoint(new Point(0, words.Bounds.Height), window)!.Value.Y);
                Picture(window, "small-" + name);
            }
        }
        finally
        {
            vm.ShowTaskList([], Now);
            window.Close();
        }
    });

    [Fact]
    public Task DetailsShowTheLatestStepsApartFromTheTextAndTheResult() => Run((host, vm, _) => InChinese(async () =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var now = DateTime.UtcNow;
            AgentTaskStep Step(int i, bool runs = false) => new($"{i}", $"Step {i}", now.AddSeconds(-125), runs ? null : now.AddSeconds(-122), runs);
            var earlier = new AgentTaskAttempt("Fix the page", "Half done", "");
            var content = new AgentTaskContent("Go on", "", false, false) { Earlier = [earlier], Steps = [Step(1), Step(2, runs: true)] };
            vm.ReadTask = _ => content;
            vm.ShowTaskList([Task_("a", AgentTaskStage.Working, "Fix it")], Now);
            vm.ShowTaskCommand.Execute(vm.Tasks[0]);
            await Drawn();
            var steps = window.FindControl<Control>("TaskSteps")!;
            var scroller = window.FindControl<ScrollViewer>("TaskScroller")!;
            List<string> Drawn_() => steps.GetVisualDescendants().OfType<TextBlock>().Where(b => b.IsEffectivelyVisible).Select(b => b.Text ?? "").ToList();
            Assert.Equal("还没有文字内容，最近的步骤见下方。", vm.TaskTextLabel);
            Assert.Equal("最近步骤", Drawn_()[0]);
            var time = now.AddSeconds(-125).ToLocalTime().ToString("T", System.Globalization.CultureInfo.CurrentCulture);
            Assert.Equal([time, "Step 1", "3 秒"], Drawn_().Skip(1).Take(3));
            Assert.Equal([time, "Step 2"], Drawn_().Skip(4).Take(2));
            Assert.StartsWith("进行中，已运行 2 分", Drawn_()[6]);
            // Only the one that runs stands out.
            Assert.Equal([false, true], steps.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Select(e => e.Classes.Contains("working")));

            // The same row goes on, and only its time changes.
            var row = vm.TaskSteps[1];
            vm.FillTaskSteps(content.Steps, now.AddMinutes(1));
            Assert.Same(row, vm.TaskSteps[1]);
            Assert.Equal("进行中，已运行 3 分 5 秒", row.State);
            content = content with { Steps = [Step(2), Step(3, runs: true)] };
            vm.RefreshOpenTask();
            Assert.Same(row, vm.TaskSteps[0]);
            Assert.Equal((false, "3 秒"), (row.IsRunning, row.State));
            Assert.Equal(["Step 2", "Step 3"], vm.TaskSteps.Select(s => s.Text));

            // The agent's own text stays apart. The steps follow it, and someone who reads the end goes on seeing the newest one.
            content = content with { Text = string.Join("\n\n", Enumerable.Repeat("My own words", 60)) };
            vm.RefreshOpenTask();
            await Drawn();
            Assert.Equal("目前进展", vm.TaskTextLabel);
            Assert.DoesNotContain("Step", vm.TaskPlainText);
            Assert.True(steps.TranslatePoint(default, window)!.Value.Y >= window.FindControl<Control>("TaskText")!.TranslatePoint(new Point(0, window.FindControl<Control>("TaskText")!.Bounds.Height), window)!.Value.Y);
            scroller.ScrollToEnd();
            await Drawn();
            content = content with { Steps = [.. Enumerable.Range(2, 8).Select(i => Step(i, i == 9))] };
            vm.RefreshOpenTask();
            await Drawn();
            Assert.InRange(scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y, -1, 1);
            // Someone who scrolled up is left alone.
            scroller.Offset = new Vector(0, 100);
            await Drawn();
            content = content with { Steps = [.. Enumerable.Range(2, 9).Select(i => Step(i, i == 10))] };
            vm.RefreshOpenTask();
            await Drawn();
            Assert.Equal(100, scroller.Offset.Y);

            Assert.Equal("Half done", vm.TaskEarlier.Single().Text);
            content = new("Go on", "Fixed.", true, true) { Earlier = [earlier] };
            vm.ShowTaskList([Task_("a", AgentTaskStage.Completed, "Fix it", ended: true)], Now);
            await Drawn();
            Assert.Equal(("结果", "Fixed.", "Half done"), (vm.TaskTextLabel, vm.TaskPlainText, vm.TaskEarlier.Single().Text));
            Assert.Empty(vm.TaskSteps);
            Assert.False(steps.IsEffectivelyVisible);
        }
        finally { vm.ShowTaskList([], Now); window.Close(); }
    }));

    [Fact]
    public Task DetailsOfAMergeTellTheQuietTimeAndKeepItsSteps() => Run((host, vm, _) => InChinese(async () =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            await Drawn();
            var now = DateTime.UtcNow;
            var step = new AgentTaskStep("merge-1", "Check", now.AddSeconds(-125), null, true);
            var content = new AgentTaskContent("", "```\nline 1\nline 2\n```", false, false) { Steps = [step], Output = new(now, true) };
            vm.ReadTask = _ => content;
            vm.ShowTaskList([Task_("merge:a", AgentTaskStage.Working, "Merge")], Now);
            vm.ShowTaskCommand.Execute(vm.Tasks[0]);
            await Drawn();
            var quiet = window.FindControl<TextBlock>("TaskQuiet")!;
            Assert.False(quiet.IsVisible);
            Assert.Contains("line 1\nline 2", vm.TaskPlainText.ReplaceLineEndings("\n"));

            content = content with { Output = new(now.AddSeconds(-90), true) };
            vm.RefreshOpenTask();
            await Drawn();
            Assert.True(quiet.IsEffectivelyVisible);
            Assert.Matches("^1 分 3\\d 秒前有最后输出$", quiet.Text);
            Assert.Equal("已有 40 秒没有输出", OverlayViewModel.QuietFor(new(now.AddSeconds(-40), false), now));

            // More lines arrive while it runs.
            content = content with { Text = "```\nline 2\nline 3\n```", Output = new(DateTime.UtcNow, true) };
            vm.RefreshOpenTask();
            await Drawn();
            Assert.Contains("line 3", vm.TaskPlainText);
            Assert.False(quiet.IsVisible);

            content = new("", "```\nline 3\n```", true, false) { Steps = [step with { Text = "Check passed", Ended = now, Runs = false }] };
            vm.ShowTaskList([Task_("merge:a", AgentTaskStage.Completed, "Merge", ended: true)], Now);
            await Drawn();
            Assert.False(quiet.IsVisible);
            Assert.Equal(("Check passed", "2 分 5 秒", false), (vm.TaskSteps.Single().Text, vm.TaskSteps.Single().State, vm.TaskSteps.Single().IsRunning));
        }
        finally { vm.ShowTaskList([], Now); window.Close(); }
    }));

    [Fact]
    public Task DetailsFollowATaskFromItsProgressToItsResult() => Run(async (host, vm, _) =>
    {
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            var content = new AgentTaskContent("Fix the page", "", false, false);
            vm.ReadTask = _ => content;
            // A low conversation does not make a result hard to read.
            host.Settings.ExpandedReplyHeight = 80;
            vm.ShowTaskList([Task_("a", AgentTaskStage.Working, "Fix it"), Task_("b", AgentTaskStage.Working, "Other"), Task_("old", AgentTaskStage.Completed, "Old", ended: true)], Now);
            vm.EndedOpen = true;
            await Settle();
            var scroller = window.FindControl<ScrollViewer>("TaskScroller")!;
            var details = window.FindControl<Grid>("TaskDetails")!;
            string Shown() => string.Join("\n", window.FindControl<Control>("TaskText")!.GetVisualDescendants().OfType<SelectableTextBlock>().Select(b => b.Text ?? b.Inlines?.Text));
            bool AtEnd() => scroller.Offset.Y > 0 && scroller.Offset.Y >= scroller.Extent.Height - scroller.Viewport.Height - 1;

            // A real click on the entry.
            var mainSize = window.Bounds.Size;
            var entry = window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("task") && b.IsEffectivelyVisible);
            var at = entry.TranslatePoint(new Point(20, 10), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            await Settle();
            Assert.Equal(mainSize, window.Bounds.Size);
            Assert.Equal(("a", true), (vm.OpenTask?.Id, details.IsEffectivelyVisible));
            // They take the room of the whole list.
            Assert.False(vm.ShowTasks || vm.ShowEndedTasks || window.FindControl<ScrollViewer>("ActiveTaskList")!.IsEffectivelyVisible);
            Assert.Equal(2, vm.ActiveTasks.Count);
            var request = window.FindControl<ScrollViewer>("TaskRequestScroller")!;
            Assert.False(vm.TaskRequestOpen || request.IsEffectivelyVisible);

            // Someone who reads the end sees what is new. Someone who scrolled up is left alone.
            string Lines(int count) => string.Join("\n\n", Enumerable.Range(1, count).Select(i => $"Step {i}"));
            content = content with { Text = Lines(60) };
            await Settle(vm);
            Assert.Equal(("Progress so far", false), (vm.TaskTextLabel, vm.TaskRequestOpen));
            scroller.ScrollToEnd();
            content = content with { Text = Lines(80) };
            await Settle(vm);
            Assert.Contains("Step 80", Shown());
            Assert.True(AtEnd());
            // Real clicks on the button and on the title. The end of the text stays in view.
            async Task Click(string name)
            {
                var control = window.FindControl<Control>(name)!;
                var point = control.TranslatePoint(new Point(12, 12), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                await Settle();
            }
            await Click("TaskRequestButton");
            Assert.True(request.IsEffectivelyVisible && AtEnd());
            Assert.Equal("Hide what was asked", vm.TaskRequestTip);
            // It starts where the title does.
            Assert.Equal(window.FindControl<Control>("TaskTitle")!.TranslatePoint(default, window)!.Value.X, window.FindControl<Control>("TaskRequestText")!.TranslatePoint(default, window)!.Value.X);
            await Click("TaskTitle");
            Assert.False(request.IsEffectivelyVisible);
            await Click("TaskRequestButton");
            scroller.Offset = new Vector(0, 100);
            content = content with { Text = Lines(100) };
            await Settle(vm);
            Assert.Equal(100, scroller.Offset.Y);

            // The result takes the place of the progress and starts at its first line, which a long request does not push out of view.
            content = new(Lines(40), "## Fixed\n\n" + Lines(70), true, true);
            vm.ShowTaskList([Task_("b", AgentTaskStage.Working, "Other"), Task_("a", AgentTaskStage.Completed, "Fix it", ended: true)], Now);
            await Settle();
            Assert.Equal(("a", "Result", 0d), (vm.OpenTask?.Id, vm.TaskTextLabel, scroller.Offset.Y));
            Assert.StartsWith("Done", vm.OpenTask!.State);
            Assert.StartsWith("Fixed", Shown());
            // What the user opened stays open.
            vm.ReplyMaxHeight = 400; // The test's screen leaves less than a real one.
            await Settle();
            Assert.True(vm.TaskRequestOpen && request.Extent.Height > request.Viewport.Height);
            Assert.InRange(window.FindControl<Control>("TaskText")!.TranslatePoint(default, scroller)!.Value.Y, 0, scroller.Viewport.Height - 44);
            Assert.True(scroller.Extent.Height > scroller.Viewport.Height);
            Assert.True(details.Bounds.Height <= vm.ReplyMaxHeight);

            // Opening a task folds it again. Without a message there is nothing to show.
            vm.RefreshOpenTask();
            Assert.True(vm.TaskRequestOpen);
            vm.ShowTaskCommand.Execute(vm.OpenTask);
            Assert.False(vm.TaskRequestOpen);
            content = content with { Request = "" };
            await Settle(vm);
            Assert.False(window.FindControl<Control>("TaskRequestButton")!.IsEffectivelyVisible);
            await Click("TaskTitle");
            Assert.False(vm.TaskRequestOpen);

            // It is not taken away while it is read, although such an entry leaves the list after an hour.
            vm.ShowTaskList([Task_("a", AgentTaskStage.Completed, "Fix it", ended: true)], Now.AddHours(2));
            Assert.True(vm.HasOpenTask);
            window.FindControl<Control>("TaskTranscript")!.Focus();
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            await Settle();
            Assert.Equal((false, true, false), (vm.HasOpenTask, vm.EndedOpen, details.IsEffectivelyVisible));
            Assert.Equal(80, vm.ReplyHeight);

            // What is no longer in the list has no details.
            vm.ShowTaskCommand.Execute(vm.Tasks[0]);
            Assert.True(vm.HasOpenTask);
            vm.ShowTaskList([], Now);
            Assert.False(vm.HasOpenTask);
        }
        finally
        {
            window.Close();
        }

        static async Task Settle(OverlayViewModel? again = null)
        {
            again?.RefreshOpenTask();
            for (var i = 0; i < 4; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(20);
            }
        }
    });

    [Fact]
    public Task AContinuedTaskKeepsItsLineAndShowsWhatCameBefore() => Run(async (_, vm, _) =>
    {
        await Task.CompletedTask;
        AgentTaskAttempt before = new("Fix the page", "Half **done**.", "Skyreach was closed before this task finished. Its chat shows how far it got.");
        vm.ReadTask = id => id == "a" ? new("Fix the page", "Half **done**.", true, false) : new("Go on", "", false, false) { Earlier = [before] };
        vm.ShowTaskList([Task_("a", AgentTaskStage.Failed, ended: true), Task_("x", AgentTaskStage.Failed, ended: true)], Now);
        var line = vm.Tasks[0];
        vm.ShowTaskCommand.Execute(line);
        Assert.Empty(vm.TaskEarlier);
        vm.ShowTaskList([Task_("b", AgentTaskStage.Working) with { Continues = ["a"] }, Task_("x", AgentTaskStage.Failed, ended: true)], Now);
        Assert.Equal((2, "b"), (vm.Tasks.Count, line.Id));
        Assert.Same(line, vm.Tasks[0]);
        Assert.Same(line, vm.OpenTask);
        Assert.StartsWith("In progress · continued · ", line.State);
        Assert.Equal("Go on", vm.TaskRequest);
        var earlier = Assert.Single(vm.TaskEarlier);
        Assert.Equal(("Before the interruption", "Fix the page", "Half done."), (earlier.Title, earlier.Request, earlier.Text));
        Assert.NotEmpty(earlier.Problem);
        // Refreshing does not build it again, so an opened part stays open.
        var shown = vm.TaskEarlier;
        vm.RefreshOpenTask();
        Assert.Same(shown, vm.TaskEarlier);
    });

    [Fact]
    public Task AUsedUpLimitAlwaysNamesItsAgent() => Run(async (host, vm, _) =>
    {
        const string limit = "You've hit your 5-hour limit · resets 3pm";
        foreach (var (id, name) in new[] { ("codex", "Codex"), ("claude", "Claude Code"), ("antigravity", "Antigravity") })
        {
            Assert.True(host.SwitchProvider(ChatProviders.All.Single(p => p.Name == name)));
            // The main chat, with and without a part of the answer.
            vm.ReplyText = "";
            vm.IsReplyPending = true;
            vm.OnResponseFinished(false, limit);
            Assert.StartsWith($"{name} has reached its usage limit.", vm.Status);
            Assert.Equal(limit, vm.StatusDetails);
            vm.ReplyText = "Half";
            vm.IsReplyPending = true;
            vm.OnResponseFinished(false, limit);
            Assert.StartsWith($"The answer above may be incomplete. {name} has reached", vm.ChatNotice);
            // A task can belong to another agent than the chat.
            Assert.True(host.SwitchProvider(ChatProviders.All.First(p => p.Name != name)));
            vm.ShowTaskList([Task_(id, AgentTaskStage.Failed, problem: "The message was not delivered. " + limit, ended: true) with { App = id, AppName = name }], Now);
            Assert.Contains($"{name} has reached its usage limit.", vm.Tasks[0].Detail);
            vm.ShowTaskList([], Now);
            vm.ShowReportCommand.Execute(new TaskReport("gone", "failed", "Fix it", name, "web", "Fix it", "", limit, false));
            Assert.StartsWith($"{name} has reached its usage limit.", vm.OpenTask!.Detail);
            vm.CloseTaskCommand.Execute(null);
            var card = new Skyreach.App.Controls.TaskReportCard { Task = new TaskReport("gone", "failed", "Fix it", name, "web", "Fix it", "", limit, false) };
            Assert.Contains(card.GetLogicalDescendants().OfType<SelectableTextBlock>(), t => t.Text!.StartsWith($"{name} has reached its usage limit."));
        }
        // Only Codex reads aloud by itself, whoever answers.
        vm.ShowError(Skyreach.Core.Voice.CodexReadAloud.LimitedAtStart);
        Assert.StartsWith("Codex has reached its usage limit, so it could not read", vm.Status);
        vm.ShowError(limit, agent: "Claude Code");
        await InChinese(async () =>
        {
            for (var i = 0; i < 100 && !vm.Status.StartsWith("Claude Code 的用量额度已用完。"); i++, await Task.Delay(10)) Dispatcher.UIThread.RunJobs();
            Assert.StartsWith("Claude Code 的用量额度已用完。", vm.Status);
        });
    });

    [Fact]
    public Task AnErrorAfterAnAnswerDoesNotLookLikeAFailedAnswer() => Run((_, vm, _) => InChinese(async () =>
    {
        await Task.CompletedTask;
        const string error = "Invalid prompt: your prompt was flagged as potentially violating our usage policy.";
        vm.IsReplyPending = true;
        vm.ReplyText = "完整的回答";
        vm.OnResponseFinished(false, error);
        Assert.False(vm.StatusIsError);
        Assert.Equal("", vm.Status);
        Assert.Equal("上面的回答可能不完整。服务方拒绝了这条消息，因为它可能违反使用政策。请换一种说法再发送。", vm.ChatNotice);

        vm.ReplyText = vm.ChatNotice = "";
        vm.IsReplyPending = true;
        vm.OnResponseFinished(false, error);
        Assert.True(vm.StatusIsError);
        Assert.StartsWith("服务方拒绝了这条消息", vm.Status);
        Assert.Equal(error, vm.StatusDetails);
        vm.ShowError("Wait for the chat to be ready");
        Assert.Null(vm.StatusDetails);
    }));

    [Fact]
    public Task OneKeyCannotBeBothShortcuts() => Run(async (host, _, _) =>
    {
        var settings = new SettingsViewModel(host);
        try
        {
            settings.HotkeyFreeMic = "Right Alt";
            await UntilAsync(() => settings.HotkeyError.Length > 0);
            Assert.Contains("Hold to talk", settings.HotkeyError);
            Assert.Equal(("Right Ctrl", "Right Ctrl"), (settings.HotkeyFreeMic, host.Settings.HotkeyFreeMic));
            settings.HotkeyTalk = "right ctrl";
            await UntilAsync(() => settings.HotkeyTalk == "Right Alt");
            Assert.Equal("Right Alt", host.Settings.HotkeyTalk);
            settings.HotkeyFreeMic = "F9";
            Assert.Equal(("F9", ""), (host.Settings.HotkeyFreeMic, settings.HotkeyError));
            // The reset sets both at once, also from the earlier defaults, where one key changes sides.
            settings.HotkeyTalk = "Right Ctrl";
            settings.HotkeyFreeMic = "ScrollLock";
            settings.ResetHotkeysCommand.Execute(null);
            Assert.Equal(("Right Alt", "Right Ctrl", ""), (settings.HotkeyTalk, settings.HotkeyFreeMic, settings.HotkeyError));
            Assert.Equal(["Right Alt", "Right Ctrl"], host.HotkeyBindings().Values);
        }
        finally { settings.Detach(); }
        // They can collide in older settings.
        host.Settings.HotkeyFreeMic = host.Settings.HotkeyTalk;
        var again = new SettingsViewModel(host);
        Assert.Contains("same key", again.HotkeyError);
        again.Detach();
    });

    private static async Task UntilAsync(Func<bool> done)
    {
        for (var until = DateTime.UtcNow.AddSeconds(5); !done(); await Task.Delay(10)) Assert.True(DateTime.UtcNow < until);
    }

    [Theory]
    [InlineData("Right Ctrl", "Right Ctrl", true)]
    [InlineData("Enter", "Return", true)]
    [InlineData("Ctrl+F8", "Ctrl+F8", true)]
    [InlineData("Ctrl", "Right Ctrl", true)]
    [InlineData("Ctrl+F8", "F8", false)]
    [InlineData("Right Ctrl", "ScrollLock", false)]
    [InlineData("Left Ctrl", "Right Ctrl", false)]
    [InlineData("Right Alt", "Right Ctrl", false)]
    [InlineData("Right Alt", "Left Ctrl", false)]
    [InlineData("Right Alt", "Alt", true)]
    [InlineData("", "", false)]
    public void ShortcutsCollideWhenOnePressTriggersBoth(string first, string second, bool collide) =>
        Assert.Equal(collide, new Skyreach.Platform.Windows.WindowsHotkeyService().Conflict(first, second));
}

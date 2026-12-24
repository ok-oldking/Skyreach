using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Themes.Fluent2;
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
            ended ? Now.AddMinutes(-5) : null, followed, canStop, canRetry, changes);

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
            Task_("a", AgentTaskStage.Working, changes: new AgentTaskChange("版本改为 4.0", Delivery.NotSent)),
            Task_("b", AgentTaskStage.WaitsForTask, canStop: true),
            Task_("c", AgentTaskStage.Working, app: "antigravity", canStop: true),
            Task_("d", AgentTaskStage.Failed, problem: "The message was not delivered. stream disconnected before completion", ended: true, canRetry: true)
        ], Now);
        Assert.Equal("任务 · 2 个进行中 · 1 个等待中 · 1 个未成功", vm.TaskSummary);
        var (desktop, waiting, own, failed) = (vm.Tasks[0], vm.Tasks[1], vm.Tasks[2], vm.Tasks[3]);
        Assert.Equal("进行中 · Codex · web · 1 小时 15 分钟", desktop.State);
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
        Assert.True(vm.ShowTasks && vm.TaskNeedsUser);
        Assert.Contains("waiting for your approval", second.Detail);
        // A quiet turn may be a long command, so it is marked but does not interrupt.
        vm.ShowTaskList([Task_("b", AgentTaskStage.Quiet)], Now);
        Assert.False(vm.TaskNeedsUser);
        Assert.True(Assert.Single(vm.Tasks).NeedsUser);
        vm.TasksOpen = true;
        // What went well goes away by itself. What failed stays.
        vm.ShowTaskList([Task_("b", AgentTaskStage.Completed, ended: true), Task_("c", AgentTaskStage.Failed, ended: true)], Now.AddHours(2));
        Assert.Equal("c", Assert.Single(vm.Tasks).Id);
        vm.ShowTaskList([], Now);
        Assert.False(vm.HasTasks || vm.TasksOpen);
    });

    [Fact]
    public Task DetailsFollowATaskFromItsProgressToItsResult() => Run(async (host, vm, _) =>
    {
        if (!Application.Current!.Styles.OfType<Fluent2Theme>().Any()) Application.Current.Styles.Add(new Fluent2Theme());
        var theme = new Avalonia.Markup.Xaml.Styling.StyleInclude((Uri?)null) { Source = new Uri("avares://Skyreach/Styles/Theme.axaml") };
        Application.Current.Styles.Add(theme);
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            var content = new AgentTaskContent("Fix the page", "", false, false);
            vm.ReadTask = _ => content;
            // A low conversation does not make a result hard to read.
            host.Settings.ExpandedReplyHeight = 80;
            vm.TasksOpen = true;
            vm.ShowTaskList([Task_("a", AgentTaskStage.Working, "Fix it"), Task_("b", AgentTaskStage.Working, "Other")], Now);
            await Settle();
            var scroller = window.FindControl<ScrollViewer>("TaskScroller")!;
            var details = window.FindControl<Grid>("TaskDetails")!;
            string Shown() => string.Join("\n", window.FindControl<Control>("TaskText")!.GetVisualDescendants().OfType<SelectableTextBlock>().Select(b => b.Text ?? b.Inlines?.Text));
            bool AtEnd() => scroller.Offset.Y > 0 && scroller.Offset.Y >= scroller.Extent.Height - scroller.Viewport.Height - 1;

            // A real click on the entry.
            var entry = window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("task") && b.IsEffectivelyVisible);
            var at = entry.TranslatePoint(new Point(20, 10), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            await Settle();
            Assert.True(double.IsNaN(vm.ReplyHeight));
            Assert.Equal(("a", false, true), (vm.OpenTask?.Id, vm.TasksOpen, details.IsEffectivelyVisible));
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
            Assert.Equal((false, true, false), (vm.HasOpenTask, vm.TasksOpen, details.IsEffectivelyVisible));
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
            Application.Current.Styles.Remove(theme);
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

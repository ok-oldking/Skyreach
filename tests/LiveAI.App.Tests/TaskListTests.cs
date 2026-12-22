using LiveAI.App.ViewModels;
using LiveAI.Core.Chat;
using LiveAI.Core.Localization;

namespace LiveAI.App.Tests;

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
        // Codex Desktop runs it, so LiveAI offers no button that would not work.
        Assert.Equal("更正尚未生效：版本改为 4.0\n只有你能在 Codex 中停止它。", desktop.Detail);
        Assert.Equal((false, false, false, true), (desktop.CanStop, desktop.CanRetry, desktop.CanDismiss, desktop.NeedsUser));
        Assert.StartsWith("等“准备发布”完成后开始", waiting.State);
        Assert.Equal((true, "取消"), (waiting.CanStop, waiting.StopLabel));
        // Nothing opens a single chat of Antigravity.
        Assert.Equal((true, "停止", false), (own.CanStop, own.StopLabel, own.CanOpen));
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
        vm.ShowTaskList([Task_("b", AgentTaskStage.NeedsUser, note: "Open this chat in Claude. It may be waiting for your approval."), Task_("a", AgentTaskStage.Working)], Now);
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
        Assert.Equal(collide, new LiveAI.Platform.Windows.WindowsHotkeyService().Conflict(first, second));

    [Theory]
    [InlineData("codex", "11111111-1111-1111-1111-111111111111", "codex://threads/11111111-1111-1111-1111-111111111111")]
    [InlineData("claude", "11111111-1111-1111-1111-111111111111", "claude://resume?session=11111111-1111-1111-1111-111111111111")]
    [InlineData("claude", "x&run=1", null)]
    [InlineData("antigravity", "11111111-1111-1111-1111-111111111111", null)]
    public void OnlyRealChatsOfAppsWithALinkCanBeOpened(string app, string chat, string? link) =>
        Assert.Equal(link, LiveAI.Platform.Windows.WindowsDesktop.ChatLink(app, chat));
}

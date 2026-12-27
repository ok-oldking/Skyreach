using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.App.Tests;

/// <summary>Overlay task card, local notifications (no main-chat LLM), and EN/ZH localization for quota-reset auto-resume.</summary>
public partial class CompanionOverlayTests
{
    [Fact]
    public Task WaitingForResetTaskStaysActiveWithCountdownCancelButtonAndLocalizedText() => Run(async (host, vm, _) =>
    {
        var now = new DateTime(2026, 12, 25, 10, 54, 0, DateTimeKind.Utc);
        var resumeAt = now.AddMinutes(28);
        var waiting = Task_("q1", AgentTaskStage.WaitsForReset, "Fix login page", canStop: true, app: "claude") with
        {
            AppName = "Claude Code",
            ResumeAt = resumeAt
        };
        var retryWaiting = waiting with { Id = "q2", ResumeAt = now.AddMinutes(4), ResumeRetry = 1 };

        vm.IsExpanded = true;
        vm.ShowTaskList([waiting, retryWaiting], now);
        Assert.Equal(2, vm.ActiveTasks.Count);
        Assert.Empty(vm.EndedTasks);
        Assert.False(vm.TaskNeedsUser);
        Assert.Equal("2 waiting", vm.ActiveTasks[0].GroupHeader);

        var first = vm.ActiveTasks[0];
        Assert.Equal((true, "Cancel", false, true), (first.CanStop, first.StopLabel, first.IsRunning, first.IsWaitingForReset));
        Assert.Equal("Waiting for limit reset · resumes in 28m", first.Stage);
        Assert.Contains("Claude Code reached its usage limit. Will resume automatically at", first.Detail);
        Assert.Contains("unless you cancel.", first.Detail);
        // Nothing is needed for it, so the entry only says when it goes on. The details and the tip have the rest.
        Assert.Equal((false, false, ""), (first.IsAttention, first.ShowDetail, first.Remark));
        Assert.Equal($" · {OverlayViewModel.When(new DateTimeOffset(resumeAt), now)} · Claude Code · Default · Default · web", first.Line);
        Assert.Contains("unless you cancel.", first.Tip);

        var second = vm.ActiveTasks[1];
        Assert.Contains("is still at its usage limit. Will retry automatically at", second.Detail);

        // Task details show dedicated waiting/progress labels
        vm.ReadTask = _ => new("Fix login page", "Checked auth flow.", false, false);
        vm.ShowTaskCommand.Execute(first);
        Assert.Equal("Progress before the usage limit", vm.TaskTextLabel);
        vm.ReadTask = _ => new("Fix login page", "", false, false);
        vm.RefreshOpenTask();
        Assert.Equal("Waiting for the usage limit to reset. It will resume automatically.", vm.TaskTextLabel);
        vm.CloseTaskCommand.Execute(null);

        // Chinese localization
        await InChinese(async () =>
        {
            await Task.CompletedTask;
            vm.ShowTaskList([waiting, retryWaiting], now);
            Assert.Equal("2 个等待中", vm.ActiveTasks[0].GroupHeader);
            Assert.Equal("等待额度重置 · 28 分钟后继续", vm.ActiveTasks[0].Stage);
            Assert.Equal("取消", vm.ActiveTasks[0].StopLabel);
            Assert.Contains("Claude Code 的用量额度已用完。将在", vm.ActiveTasks[0].Detail);
            Assert.Contains("自动继续，除非你取消。", vm.ActiveTasks[0].Detail);
            Assert.Contains("仍处于用量限额中。将在", vm.ActiveTasks[1].Detail);
            vm.ReadTask = _ => new("修复登录页", "", false, false);
            vm.ShowTaskCommand.Execute(vm.ActiveTasks[0]);
            Assert.Equal("正在等待用量额度重置，重置后将自动继续。", vm.TaskTextLabel);
            vm.CloseTaskCommand.Execute(null);
        });
    });

    [Fact]
    public Task AutoResumeNoticesNotifyLocallyWithoutInvokingMainChatModel()
    {
        var chat = new PlainChat();
        return Run(async (_, vm, _) =>
        {
            var now = DateTime.UtcNow;
            var resumeAt = now.AddMinutes(28);
            var waitNotice = new TaskNotice("q1", "claude", "Claude Code", "Fix login page", TaskNoticeKind.WaitingForReset, resumeAt, 0);
            vm.OnTaskNotice(waitNotice);

            Assert.Contains("Claude Code hit its usage limit on “Fix login page”.", vm.ChatNotice);
            Assert.Contains("Will resume automatically at", vm.ChatNotice);
            Assert.Contains("unless you cancel.", vm.ChatNotice);
            Assert.Empty(chat.Sent);
            Assert.False(vm.IsReplyPending);

            var resumedNotice = new TaskNotice("q2", "claude", "Claude Code", "Fix login page", TaskNoticeKind.Resumed, null, 1);
            vm.OnTaskNotice(resumedNotice);
            Assert.Equal("Resumed “Fix login page” in Claude Code after the usage limit reset.", vm.ChatNotice);
            Assert.Empty(chat.Sent);
            Assert.False(vm.IsReplyPending);

            await InChinese(async () =>
            {
                await Task.CompletedTask;
                var zhWait = OverlayViewModel.FormatTaskNotice(waitNotice, now);
                Assert.Contains("Claude Code 在“Fix login page”上达到用量限额", zhWait);
                Assert.Contains("自动继续，除非你取消。", zhWait);
                var zhResumed = OverlayViewModel.FormatTaskNotice(resumedNotice, now);
                Assert.Equal("用量额度已重置，已在 Claude Code 中自动继续“Fix login page”。", zhResumed);
            });
        }, provider: Fake(chat));
    }

    [Fact]
    public Task WaitingForResetCardRendersUncollapsedAndKeepsItsLineOnContinuation() => Run(async (host, vm, _) =>
    {
        AddTheme();
        var window = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            vm.IsExpanded = true;
            var now = DateTime.UtcNow;
            var waiting = Task_("q1", AgentTaskStage.WaitsForReset, "Fix login page", canStop: true, app: "claude") with
            {
                AppName = "Claude Code",
                ResumeAt = now.AddMinutes(25)
            };
            var ended = Task_("done1", AgentTaskStage.Completed, "Old task", ended: true);

            vm.ShowTaskList([waiting, ended], now);
            await Drawn();

            var active = window.FindControl<ScrollViewer>("ActiveTaskList")!;
            var history = window.FindControl<ScrollViewer>("EndedTaskList")!;
            Assert.True(active.IsEffectivelyVisible);
            Assert.False(vm.EndedOpen);
            Assert.False(history.IsEffectivelyVisible);

            var cards = active.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("task") && b.IsEffectivelyVisible).ToList();
            var card = Assert.Single(cards);
            var cancelButton = card.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Classes.Contains("chip"));
            Assert.Equal("Cancel", cancelButton.Content);

            var line = vm.ActiveTasks[0];
            // Transitioning to the continued task keeps the exact same TaskItem in ActiveTasks
            vm.ShowTaskList([Task_("q2", AgentTaskStage.Working, "Fix login page", canStop: true, app: "claude") with { AppName = "Claude Code", Continues = ["q1"] }, ended], now.AddMinutes(25));
            await Drawn();
            Assert.Same(line, Assert.Single(vm.ActiveTasks));
            Assert.Equal("q2", line.Id);
            Assert.StartsWith("In progress · continued", line.State);
        }
        finally
        {
            vm.ShowTaskList([], Now);
            window.Close();
        }
    });
}

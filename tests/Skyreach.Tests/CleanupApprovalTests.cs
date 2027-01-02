using System.Collections.Concurrent;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed partial class AgentTasksTests
{
    /// <summary>A task that made <see cref="Build"/> in this turn. The test makes the folder itself.</summary>
    private async Task<(SafeRun Run, ConcurrentQueue<TaskNotice> Notices)> MadeAsync(Func<string, bool, string>? inspect = null, bool on = true)
    {
        Directory.CreateDirectory(Path.Combine(_wow, ".cache"));
        var run = await new SafeRun(this).StartAsync(on, inspect: inspect ?? ((_, all) => all ? "tree" : "folder"));
        var notices = new ConcurrentQueue<TaskNotice>();
        run.Tasks.TaskNotice += notice => { if (notice.Kind == TaskNoticeKind.CleanupApproved) notices.Enqueue(notice); };
        void Event(bool done) => run.Codex.Notify(done ? "item/completed" : "item/started", new
        {
            threadId = ChatId, turnId = "own",
            item = new { type = "commandExecution", id = "create", cwd = _wow, command = SafeCommandTests.Shown($"New-Item -ItemType Directory -Path '{Build}'"), status = done ? "completed" : "inProgress", exitCode = 0 }
        });
        Event(false);
        if (on)
        {
            // A harmless request shows that the event before it was read.
            var before = run.Ask("Get-Location");
            await run.Assess();
            Assert.Equal("accept", await SafeRun.Decision(before));
        }
        Directory.CreateDirectory(Path.Combine(_wow, Build));
        Event(true);
        return (run, notices);
    }

    [Fact]
    public async Task ACleanupWithProofNeedsNoMainChatAndIsToldOnceAfterTheAnswerIsSent()
    {
        var (run, notices) = await MadeAsync();
        await using var _ = run;
        run.Tasks.MainReviewer = () => null;
        var sending = new TaskCompletionSource();
        var answers = new ConcurrentQueue<object>();
        var request = LocalCommand(50, SafeCommandTests.Shown(Cleanup));
        var reply = run.Codex.Reviews.ReplyAsync(request, answer => { answers.Enqueue(answer); return sending.Task; });
        await UntilAsync(() => answers.Count == 1);
        Assert.Equal("""{"decision":"accept"}""", Json(answers.Single()).Prop("result").GetRawText());
        Assert.Empty(notices);
        sending.SetResult();
        await reply.WaitAsync(Timeout);
        var notice = Assert.Single(notices);
        Assert.Equal((Path.GetFileName(_wow), Path.GetFileName(Build)), (notice.Cleanup.Project, notice.Cleanup.Item));
        await run.Codex.Reviews.ReplyAsync(request, answer => { answers.Enqueue(answer); return Task.CompletedTask; }).WaitAsync(Timeout);
        Assert.Equal((1, 1), (answers.Count, notices.Count));
        Assert.Null(run.Tasks.NextReport());
        Assert.Contains(Path.GetFileName(Build), run.Decisions[^1].Text);
        Assert.DoesNotContain(_wow, run.Decisions[^1].Text);
    }

    [Fact]
    public async Task AnAnswerThatDoesNotReachCodexIsNotTold()
    {
        var (run, notices) = await MadeAsync();
        await using var _ = run;
        await Assert.ThrowsAsync<IOException>(() => run.Codex.Reviews.ReplyAsync(LocalCommand(50, SafeCommandTests.Shown(Cleanup)), _ => throw new IOException()).WaitAsync(Timeout));
        Assert.Empty(notices);
    }

    [Fact]
    public async Task WhatTheUserRefusedIsNotApprovedByProof()
    {
        var (run, notices) = await MadeAsync();
        await using var _ = run;
        var other = run.Ask("Remove-Item notes.txt");
        await run.Assess();
        await run.LeftToUser(other, CommandConcern.Deleting);
        var pending = run.Ask(Cleanup);
        await run.LeftToUser(pending, CommandConcern.Refused);
        Assert.False(run.Guardian.Called.Task.IsCompleted);
        Assert.Empty(notices);
    }

    [Fact]
    public async Task WithTheSettingOffACleanupGoesToTheUser()
    {
        var (run, notices) = await MadeAsync(on: false);
        await using var _ = run;
        var pending = run.Ask(Cleanup);
        var report = await ReportAsync(run.Tasks);
        run.Tasks.Reported(report.Id);
        Assert.False(pending.IsCompleted);
        run.Tasks.AnswerCommand(report, true);
        Assert.Equal("accept", await SafeRun.Decision(pending));
        // The user said so, and needs no message about it.
        Assert.Empty(notices);
    }

    [Theory]
    [InlineData("turned off")]
    [InlineData("withdrawn")]
    [InlineData("new work")]
    public async Task AChangeDuringTheCheckIsNeitherApprovedNorTold(string scenario)
    {
        SafeRun? run = null;
        var changed = false;
        var (started, notices) = await MadeAsync((_, all) =>
        {
            if (!all || changed) return all ? "tree" : "folder";
            changed = true;
            if (scenario == "turned off") run!.Tasks.ApproveSafeCommands = false;
            if (scenario == "withdrawn") run!.Codex.Reviews.Observe("turn/completed", Json(new { threadId = ChatId, turn = new { id = "own" } }));
            if (scenario == "new work") run!.Codex.Notify("item/started", new { threadId = ChatId, turnId = "own", item = new { type = "commandExecution", id = "other", cwd = _wow, command = "x", status = "inProgress" } });
            // The event is read by a loop of its own.
            if (scenario == "new work") Thread.Sleep(200);
            return "tree";
        });
        run = started;
        await using var _ = run;
        var pending = run.Ask(Cleanup);
        if (scenario == "withdrawn") Assert.Null(await pending.WaitAsync(Timeout));
        else
        {
            await run.Assess();
            await run.LeftToUser(pending, CommandConcern.Changed);
        }
        Assert.Empty(notices);
    }
}

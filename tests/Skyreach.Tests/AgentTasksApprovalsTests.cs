using System.Text.Json;
using System.Text.RegularExpressions;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Tests;

public sealed partial class AgentTasksTests
{
    private static JsonElement Command(object id, string threadId = ChatId, string turnId = "own", string[]? choices = null) =>
        Json(new
        {
            id, method = CodexCommandReview.Method,
            @params = new
            {
                threadId, turnId, itemId = "item", approvalId = $"callback-{id}", command = "Write-Output check",
                cwd = @"C:\example", reason = "Test ```", availableDecisions = choices
            }
        });

    private static string Key(AgentReport report)
    {
        Assert.NotNull(report.CommandReview);
        Assert.Contains("Write-Output check", report.CommandReview);
        Assert.DoesNotContain("Write-Output", report.Say);
        Assert.NotNull(report.CommandReview);
        var key = Regex.Match(report.CommandReview, @"/approve ([\w-]+)").Groups[1].Value;
        Assert.NotEmpty(key);
        Assert.Contains("/deny " + key, report.CommandReview);
        return key;
    }

    [Fact]
    public async Task ManualQueuePauseAndResumeLeaveTheCurrentApprovalForTheUser()
    {
        var codex = new Codex(_wow) { Picked = false, RunsHere = true };
        await using var tasks = Tasks(codex);
        await Call(tasks, "send_task", new { chat = ChatId, message = "Check" });
        await UntilAsync(() => codex.Called("thread/queue/start") != null);
        var command = codex.Reviews.ReplyAsync(Command(41));
        var report = await ReportAsync(tasks);
        tasks.Reported(report.Id);
        var project = Assert.Single(tasks.Snapshot()).ProjectKey;
        foreach (var paused in new[] { true, false })
        {
            Assert.True(tasks.SetQueuePaused(project, paused));
            Assert.Equal(AgentTaskStage.NeedsUser, Assert.Single(tasks.Snapshot()).Stage);
            Assert.False(command.IsCompleted);
        }
        tasks.AnswerCommand("/approve " + Key(report));
        await command.WaitAsync(Timeout);
        Assert.Equal(AgentTaskStage.Working, Assert.Single(tasks.Snapshot()).Stage);
    }

    [Fact]
    public async Task TheTimeOfATaskStandsStillWhileACommandWaitsForItsApproval()
    {
        var clock = new HandClock(DateTimeOffset.UtcNow);
        var codex = new Codex(_wow) { Picked = false, RunsHere = true };
        await using var tasks = Tasks(codex, clock: clock);
        TimeSpan? Time() => tasks.Snapshot().Single().Clock?.At(clock.Utc);
        await Call(tasks, "send_task", new { chat = ChatId, message = "Check" });
        await UntilAsync(() => tasks.Snapshot().Single().Clock != null);
        clock.Advance(TimeSpan.FromMinutes(6));
        var command = codex.Reviews.ReplyAsync(Command(41));
        var report = await ReportAsync(tasks);
        tasks.Reported(report.Id);
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal((AgentTaskStage.NeedsUser, TimeSpan.FromMinutes(6)), (tasks.Snapshot().Single().Stage, Time()));
        tasks.AnswerCommand("/approve " + Key(report));
        await command.WaitAsync(Timeout);
        Assert.Equal((AgentTaskStage.Working, TimeSpan.FromMinutes(6)), (tasks.Snapshot().Single().Stage, Time()));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(TimeSpan.FromMinutes(8), Time());
    }

    [Fact]
    public async Task CommandReviewBindsEachDecisionToOneCallbackAndContinuesTheSameTurn()
    {
        var codex = new Codex(_wow) { Picked = false, RunsHere = true };
        await using var tasks = Tasks(codex);
        await Call(tasks, "send_task", new { chat = ChatId, message = "Check" });
        await UntilAsync(() => codex.Called("thread/queue/start") != null);
        var resume = codex.Called("thread/resume")!.Value;
        Assert.Equal(("on-request", "user", "danger-full-access"), (resume.Str("approvalPolicy"), resume.Str("approvalsReviewer"), resume.Str("sandbox")));
        var first = codex.Reviews.ReplyAsync(Command(41, choices: ["accept", "cancel"]));
        var second = codex.Reviews.ReplyAsync(Command("41", choices: ["accept", "acceptForSession", "decline", "cancel"]));
        var report = await ReportAsync(tasks);
        var key = Key(report);
        Assert.Contains("entire turn", report.CommandReview);
        tasks.Reported(report.Id);
        var another = await ReportAsync(tasks);
        var other = Key(another);
        Assert.DoesNotContain("entire turn", another.CommandReview);
        tasks.Reported(another.Id);
        Assert.NotEqual(key, other);
        Assert.Null(tasks.NextReport());
        Assert.Equal(AgentTaskStage.NeedsUser, tasks.Snapshot().Single().Stage);
        Assert.Null(tasks.AnswerCommand("yes"));
        Assert.Null(tasks.AnswerCommand("The agent said /approve " + key));
        tasks.AnswerCommand("/approve " + key + " extra");
        tasks.AnswerCommand("/approve wrong-" + key);
        Assert.False(first.IsCompleted || second.IsCompleted);

        tasks.AnswerCommand("/deny " + other);
        var denied = Json((await second.WaitAsync(Timeout))!);
        Assert.Equal("41", denied.Prop("id").GetString());
        Assert.Equal("decline", denied.Prop("result").Str("decision"));
        Assert.False(first.IsCompleted);
        tasks.AnswerCommand("/approve " + key);
        var accepted = Json((await first.WaitAsync(Timeout))!);
        Assert.Equal(41, accepted.Prop("id").GetInt32());
        Assert.Equal("accept", accepted.Prop("result").Str("decision"));
        Assert.Equal(AgentTaskStage.Working, tasks.Snapshot().Single().Stage);

        var third = codex.Reviews.ReplyAsync(Command("fresh"));
        var last = await ReportAsync(tasks);
        Assert.NotEqual(key, Key(last));
        tasks.AnswerCommand("/approve " + key);
        Assert.False(third.IsCompleted);
        codex.Reviews.Observe("serverRequest/resolved", Json(new { threadId = ChatId, requestId = "fresh" }));
        Assert.Null(await third.WaitAsync(Timeout));
        Assert.Null(tasks.NextReport());
        codex.Say("answer", "Finished the original turn.");
        codex.Notify("turn/completed", new { threadId = ChatId, turn = new { id = "own", status = "completed" } });
        Assert.Contains("Finished the original turn.", (await ReportAsync(tasks)).Text);
        Assert.Single(codex.Calls, c => c.Method == "thread/queue/add");
        Assert.Single(codex.Calls, c => c.Method == "thread/queue/start");
        Assert.DoesNotContain(codex.Calls, c => c.Method == "turn/steer");
    }

    [Fact]
    public async Task CommandReviewCancelsOnlyWhenDeclineIsNotOffered()
    {
        var codex = new Codex(_wow) { Picked = false, RunsHere = true };
        await using var tasks = Tasks(codex);
        await Call(tasks, "send_task", new { chat = ChatId, message = "Check" });
        await UntilAsync(() => codex.Called("thread/queue/start") != null);
        var reply = codex.Reviews.ReplyAsync(Command("command", choices: ["accept", "cancel"]));
        var prompt = await ReportAsync(tasks);
        tasks.Reported(prompt.Id);
        Assert.Contains("cancellation", tasks.AnswerCommand("/deny " + Key(prompt)));
        Assert.Equal("cancel", Json((await reply.WaitAsync(Timeout))!).Prop("result").Str("decision"));
        codex.Notify("turn/completed", new { threadId = ChatId, turn = new { id = "own", status = "interrupted" } });
        Assert.Null((await ReportAsync(tasks)).CommandReview);
        Assert.Equal(AgentTaskStage.Stopped, tasks.Snapshot().Single().Stage);
        Assert.False(tasks.Snapshot().Single().CanContinue);
        Assert.Single(codex.Calls, c => c.Method == "thread/queue/add");
    }

    [Fact]
    public async Task ApprovalTimeoutContinuesOnceInTheSameChatBeforeBothDependents()
    {
        var clock = new HandClock(DateTimeOffset.UtcNow);
        var connections = new System.Collections.Concurrent.ConcurrentQueue<Codex>();
        await using var tasks = new AgentTasks(_ =>
        {
            var server = new Codex(_wow) { Picked = false, RunsHere = true, Reviews = new(clock) };
            connections.Enqueue(server);
            return Task.FromResult<ICodexAppServer>(server);
        }, _state);
        Codex[] Started() => connections.Where(c => c.Called("thread/queue/start") != null).ToArray();
        async Task<Codex> Run(int count)
        {
            await UntilAsync(() => Started().Length == count);
            return Started()[count - 1];
        }
        static void End(Codex server, string status = "completed")
        {
            if (status == "completed")
                server.Notify("item/completed", new { threadId = NewId, turnId = "own",
                    item = new { type = "agentMessage", id = "a", text = "Checked.\nSKYREACH: done | Verified.", phase = "final_answer" } });
            server.Notify("turn/completed", new { threadId = NewId, turn = new { id = "own", status } });
        }

        var first = Id(await Call(tasks, "send_task", new { project = _wow, message = "Desktop", when = "now" }));
        var original = await Run(1);
        var second = Id(await Call(tasks, "send_task", NextIn(_wow, first)));
        var third = Id(await Call(tasks, "send_task", new { project = _wow, message = "Publish", after = second, when = "now" }));
        var reply = original.Reviews.ReplyAsync(Command(42, NewId, choices: ["accept", "cancel"]));
        var prompt = await ReportAsync(tasks);
        tasks.Reported(prompt.Id);
        clock.Advance(TimeSpan.FromSeconds(299));
        Assert.False(reply.IsCompleted);
        var logged = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Record(LogLevel level, string message)
        {
            if (message.Contains(first)) logged.Enqueue(message);
        }
        Log.Written += Record;
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal("cancel", Json((await reply.WaitAsync(Timeout))!).Prop("result").Str("decision"));
        }
        finally { Log.Written -= Record; }
        Assert.Contains(logged, line => line.Contains("timed out after five minutes (cancel turn)") && !line.Contains("Write-Output"));
        End(original, "interrupted");
        var report = await ReportAsync(tasks);
        tasks.Reported(report.Id);
        var stopped = tasks.Snapshot().Single(t => t.Id == first);
        Assert.True(stopped.ApprovalTimedOut && stopped.CanContinue);
        Assert.False(stopped.CanRetry);
        Assert.Equal(2, tasks.Snapshot().Count(t => t.Stage == AgentTaskStage.WaitsForTask));
        Assert.True(await tasks.ContinueFailedAsync(first));
        var resumed = await Run(2);
        Assert.Equal(NewId, resumed.Called("thread/resume")!.Value.Str("threadId"));
        Assert.False(await tasks.ContinueFailedAsync(first));
        Assert.Equal(2, tasks.Snapshot().Count(t => t.Stage == AgentTaskStage.WaitsForTask));
        End(resumed);
        var review = await Run(3);
        Assert.Equal("Review the fix in git", review.Sent);
        Assert.Equal(AgentTaskStage.WaitsForTask, tasks.Snapshot().Single(t => t.Id == third).Stage);
        End(review);
        var publish = await Run(4);
        Assert.Equal("Publish", publish.Sent);
        End(publish);
        await UntilAsync(() => tasks.Snapshot().Count(t => (t.Id == second || t.Id == third) && t.Stage == AgentTaskStage.Completed) == 2);
        Assert.Equal(4, Started().Length);
    }

    [Fact]
    public async Task ApprovalTimeoutThatOnlyDeclinesDoesNotExplainALaterStop()
    {
        var clock = new HandClock(DateTimeOffset.UtcNow);
        var codex = new Codex(_wow) { Picked = false, RunsHere = true, Reviews = new(clock) };
        await using var tasks = Tasks(codex);
        await Call(tasks, "send_task", new { chat = ChatId, message = "Check" });
        await UntilAsync(() => codex.Called("thread/queue/start") != null);
        var reply = codex.Reviews.ReplyAsync(Command(42, choices: ["accept", "decline", "cancel"]));
        tasks.Reported((await ReportAsync(tasks)).Id);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal("decline", Json((await reply.WaitAsync(Timeout))!).Prop("result").Str("decision"));
        codex.Notify("turn/completed", new { threadId = ChatId, turn = new { id = "own", status = "interrupted" } });
        await ReportAsync(tasks);
        var stopped = Assert.Single(tasks.Snapshot());
        Assert.Equal("Stopped", stopped.Problem);
        Assert.False(stopped.CanContinue);
    }

    [Fact]
    public async Task CommandReviewDoesNotTurnAPolicyBlockOrAnotherTurnIntoAQuestion()
    {
        var codex = new Codex(_wow) { Picked = false, RunsHere = true };
        await using var tasks = Tasks(codex);
        await Call(tasks, "send_task", new { chat = ChatId, message = "Check" });
        await UntilAsync(() => codex.Called("thread/queue/start") != null);
        Assert.Contains("blocked by policy", codex.Whole);
        foreach (var request in new[] { Command(1, NewId), Command(2, turnId: "other") })
        {
            var response = await codex.Reviews.ReplyAsync(request).WaitAsync(Timeout);
            Assert.Equal("decline", Json(response!).Prop("result").Str("decision"));
        }
        Assert.Null(tasks.NextReport());
        codex.Notify("turn/completed", new { threadId = ChatId, turn = new { id = "own", status = "failed", error = new { message = "CreateProcess rejected: blocked by policy" } } });
        var result = await ReportAsync(tasks);
        Assert.Null(result.CommandReview);
        Assert.Contains("no pending approval", result.Text);
        Assert.Single(codex.Calls, c => c.Method == "thread/queue/add");
    }

    [Fact]
    public async Task CommandReviewRequiresTheChosenReviewerOnResume()
    {
        var codex = new Codex(_wow) { Picked = false, RunsHere = true, Reviewer = "auto_review" };
        await using var tasks = Tasks(codex);
        var sent = await Call(tasks, "send_task", new { chat = ChatId, message = "Check" });
        Assert.Contains(CodexAppServerBackend.NoUserReview, await FailureAsync(tasks, sent));
        var update = Assert.Single(codex.Calls, c => c.Method == "thread/settings/update").Params;
        Assert.Equal(("on-request", "user", "dangerFullAccess"), (update.Str("approvalPolicy"), update.Str("approvalsReviewer"), update.Prop("sandboxPolicy").Str("type")));
        Assert.NotNull(codex.Called("thread/queue/delete"));
        Assert.Null(codex.Called("thread/queue/start"));
    }

    [Fact]
    public async Task CommandReviewIsRevokedWhenTaskAccessIsDisabled()
    {
        var codex = new Codex(_wow) { Picked = false, RunsHere = true };
        await using var tasks = Tasks(codex);
        await Call(tasks, "send_task", new { chat = ChatId, message = "Check" });
        await UntilAsync(() => codex.Called("thread/queue/start") != null);
        var reply = codex.Reviews.ReplyAsync(Command("pending"));
        var prompt = await ReportAsync(tasks);
        tasks.Allow(false);
        Assert.Equal("decline", Json((await reply.WaitAsync(Timeout))!).Prop("result").Str("decision"));
        tasks.Allow(true);
        Assert.Contains("No matching", tasks.AnswerCommand("/approve " + Key(prompt)));
        Assert.Null(tasks.NextReport());
    }

    [Fact]
    public async Task CommandReviewNeverGrantsBroaderPermissionsAndWithdrawsOnDisconnect()
    {
        var reviews = new CodexCommandReviews();
        CodexCommandReview? pending = null;
        reviews.Requested = request => pending = request;
        foreach (var request in new[]
        {
            Command(1, choices: ["acceptForSession", "decline"]),
            Json(new { id = 2, @params = new { threadId = ChatId, turnId = "own", itemId = "item", command = "test", additionalPermissions = new { network = new { enabled = true } } } }),
            Json(new { id = 3, @params = new { threadId = ChatId, turnId = "own", itemId = "item", command = "test", kind = "stdin" } })
        })
        {
            var reply = await reviews.ReplyAsync(request).WaitAsync(Timeout);
            Assert.Equal(-32601, Json(reply!).Prop("error").Prop("code").GetInt32());
            Assert.Null(pending);
        }
        var waiting = reviews.ReplyAsync(Command("pending"));
        reviews.Close();
        Assert.Null(await waiting.WaitAsync(Timeout));
        Assert.False(pending!.Decide(true));
    }
}

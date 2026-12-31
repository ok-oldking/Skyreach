using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.Tests;

/// <summary>What becomes of a task when the API of its provider fails for a moment.</summary>
[Collection("Language")]
public sealed class TaskRecoveryTests : QueuedAgents
{
    private const string Chat = "5b1c1f0e-3b0e-4c53-9e0e-000000000001";
    private static readonly TurnFailure Overloaded = new(true, "HTTP 529, server_error", Settled: true, Untouched: false);
    private static readonly TimeSpan First = AgentTasks.RecoverAfter[0];

    private Task<string> Edit(AgentTasks tasks, string message) => SendAsync(tasks, new { project = _project, app = "claude", message, summary = message, dispatch = "immediate" });

    private async Task PassAsync(TimeSpan wait)
    {
        await UntilAsync(() => _clock.WaitsFor(wait));
        _clock.Advance(wait);
    }

    [Fact]
    public async Task ATemporaryErrorGoesOnInTheSameChatAndKeepsItsPlaceInTheQueue()
    {
        await using var tasks = Tasks(Account("claude"));
        var id = await Edit(tasks, "Fix the list");
        var start = await RunAsync(1);
        var next = await Edit(tasks, "Next one");
        start.Fail(Overloaded.Message, Overloaded);
        await UntilAsync(() => _clock.WaitsFor(First));

        var waiting = View(tasks, id);
        Assert.Equal((AgentTaskStage.Working, "claude", start.Chat, true), (waiting.Stage, waiting.App, waiting.ChatId, waiting.CanStop));
        Assert.Contains("HTTP 529", waiting.Step!.Text);
        Assert.Contains("try 1 of 3", (await Call(tasks, AgentTools.Status, new { id })).Text);
        Assert.True(tasks.OwnsRunningTask);
        Assert.Equal(AgentTaskStage.Queued, View(tasks, next).Stage);
        Assert.Single(_runs);

        _clock.Advance(First);
        var again = await RunAsync(2);
        // The task's own message is never sent a second time.
        Assert.Equal((false, start.Chat, "claude", AgentTasks.RecoverPrompt), (again.New, again.Chat, again.App, again.Message));
        Assert.Null(View(tasks, id).Step);
        Assert.Equal("Fix the list", tasks.Read(id)!.Request);
        Assert.Equal(AgentTaskStage.Queued, View(tasks, next).Stage);
        again.Finish("Fixed.");
        Assert.Equal((true, "Next one"), ((await RunAsync(3)) is var third && third.New, third.Message));
        Assert.Equal(AgentTaskStage.Completed, View(tasks, id).Stage);
        Assert.Equal("Fixed.", tasks.Read(id)!.Text);
        // Both turns count.
        Assert.Equal(220, View(tasks, id).Tokens!.Total);
        Assert.Equal(3, _runs.Count);
    }

    [Fact]
    public async Task ItGivesUpAfterThreeTimesAndTellsTheCause()
    {
        await using var tasks = Tasks(Account("claude"));
        var id = await Edit(tasks, "Fix the list");
        (await RunAsync(1)).Fail(Overloaded.Message, Overloaded);
        for (var i = 0; i < AgentTasks.RecoverAfter.Length; i++)
        {
            await PassAsync(AgentTasks.RecoverAfter[i]);
            (await RunAsync(i + 2)).Fail(Overloaded.Message, Overloaded);
        }
        await UntilAsync(() => View(tasks, id).Ended != null);
        var failed = View(tasks, id);
        Assert.Equal(AgentTaskStage.Failed, failed.Stage);
        Assert.Equal(AgentTasks.RecoverGaveUp + " " + Overloaded.Message, failed.Problem);
        // Sending the task again from the start would repeat what it has done.
        Assert.False(failed.CanRetry);
        Assert.Equal(1 + AgentTasks.RecoverAfter.Length, _runs.Count);
        Assert.Contains("Wrote 1", tasks.Read(id)!.Text);
        Assert.Contains("HTTP 529, server_error", tasks.NextReport()!.Text);
        try
        {
            Localizer.Instance.SetLanguage("en");
            Assert.Equal(failed.Problem, UserErrors.Explain(failed.Problem, "Claude Code"));
            Localizer.Instance.SetLanguage("zh");
            var told = UserErrors.Explain(failed.Problem, "Claude Code");
            Assert.Contains("HTTP 529", told);
            Assert.DoesNotContain("provider", told);
        }
        finally { Localizer.Instance.SetLanguage("en"); }
    }

    [Theory]
    [InlineData("running command")]
    [InlineData("not classified")]
    [InlineData("other error")]
    [InlineData("not delivered")]
    [InlineData("unsure")]
    public async Task NothingIsRepeatedWhenThatIsNotSafe(string reason)
    {
        await using var tasks = Tasks(Account("claude"));
        var id = await Edit(tasks, "Fix the list");
        var run = await RunAsync(1);
        run.Result.SetResult(reason switch
        {
            "running command" => new(true, Overloaded.Message, "", Failure: Overloaded with { Settled = false }),
            "not classified" => new(true, ClaudeCli.Failed, ""),
            "other error" => new(true, ClaudeCli.Failed, "", Failure: Overloaded with { Temporary = false, Cause = "HTTP 400, invalid_request" }),
            "not delivered" => new(false, Overloaded.Message, "", Failure: Overloaded),
            _ => new(true, Overloaded.Message, "", Unsure: true, Failure: Overloaded)
        });
        await UntilAsync(() => View(tasks, id).Ended != null);
        Assert.False(_clock.WaitsFor(First));
        Assert.Single(_runs);
        Assert.Equal(reason == "running command", View(tasks, id).Problem.StartsWith(AgentTasks.RecoverUnsafe, StringComparison.Ordinal));
        Assert.Equal(reason == "unsure" ? AgentTaskStage.Unconfirmed : AgentTaskStage.Failed, View(tasks, id).Stage);
    }

    [Fact]
    public async Task ARejectedContinuationCannotStartAnotherTurnOrReplayTheOriginal()
    {
        await using var tasks = Tasks(Account("claude"));
        var id = await Edit(tasks, "Fix the list");
        (await RunAsync(1)).Fail(Overloaded.Message, Overloaded);
        await PassAsync(First);
        (await RunAsync(2)).Fail(Overloaded.Message, Overloaded, sent: false);
        await UntilAsync(() => View(tasks, id).Ended != null);
        Assert.False(View(tasks, id).CanRetry);
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task ARecoveryStaysOnTheChosenAccountEvenWhenTheQuotaAndSettingsChange()
    {
        Left("claude", 50); Left(Work, 90);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        tasks.Choose(Work, new("model-a", "high"));
        await Edit(tasks, "First");
        var first = await RunAsync(1);
        var id = await SendAsync(tasks, new { project = _project, app = Work, message = "Fix the list", summary = "Fix", dispatch = "immediate" });
        first.Finish();
        var run = await RunAsync(2);
        Assert.Equal((Work, "model-a/high"), (run.App, run.Model));
        run.Fail(Overloaded.Message, Overloaded);
        await UntilAsync(() => _clock.WaitsFor(First));
        Left("claude", 90); Left(Work, 0);
        tasks.Choose(Work, new("model-a", "low"));
        _clock.Advance(First);
        var retry = await RunAsync(3);
        Assert.Equal((Work, run.Chat, run.Model, AgentTasks.RecoverPrompt), (retry.App, retry.Chat, retry.Model, retry.Message));
        retry.Finish();
        await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.Completed);
    }

    [Fact]
    public async Task StoppingWhileItWaitsEndsIt()
    {
        await using var tasks = Tasks(Account("claude"));
        var id = await Edit(tasks, "Fix the list");
        (await RunAsync(1)).Fail(Overloaded.Message, Overloaded);
        await UntilAsync(() => _clock.WaitsFor(First));
        Assert.True(await tasks.StopTaskAsync(id));
        Assert.Equal(AgentTaskStage.Stopped, View(tasks, id).Stage);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await Task.Delay(100);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task AQuotaWaitAndRestartDoNotResetTheRecoveryBudget()
    {
        var agent = Account("claude");
        await using (var tasks = Tasks(agent))
        {
            var id = await Edit(tasks, "Fix the list");
            (await RunAsync(1)).Fail(Overloaded.Message, Overloaded);
            await PassAsync(First);
            (await RunAsync(2)).Fail("Claude Code usage limit. Resets in 1h.", new(false, "rate_limit", true, true));
            await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.WaitsForReset);
        }
        await using var after = Tasks(agent);
        after.Start();
        _clock.Advance(TimeSpan.FromMinutes(63));
        after.CheckResumes();
        _clock.Advance(TimeSpan.FromSeconds(20));
        after.CheckResumes();
        var resumed = await RunAsync(3);
        Assert.Equal(_runs.First().Chat, resumed.Chat);
        resumed.Fail(Overloaded.Message, Overloaded);
        await PassAsync(AgentTasks.RecoverAfter[1]);
        (await RunAsync(4)).Finish();
        await UntilAsync(() => after.Snapshot().Any(t => t.Stage == AgentTaskStage.Completed));
    }

    [Fact]
    public async Task ALimitAfterThatStillWaitsForItsReset()
    {
        await using var tasks = Tasks(Account("claude"));
        var id = await Edit(tasks, "Fix the list");
        (await RunAsync(1)).Fail(Overloaded.Message, Overloaded);
        await PassAsync(First);
        (await RunAsync(2)).Fail("Claude Code usage limit. Resets in 1h.", new(false, "rate_limit", true, true));
        await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.WaitsForReset);
        Assert.Equal(_clock.Utc.AddMinutes(62), View(tasks, id).ResumeAt);
        Assert.Equal(2, _runs.Count);
    }

    // What Claude Code printed in task 4b59da36, as far as its chat tells: a command that worked, a request, and the same request again 19 seconds later.
    private static void RunCommand(ClaudeStream stream)
    {
        stream.Accept(Json(new { type = "system", subtype = "init", session_id = Chat, model = "claude-opus-5-6" }));
        stream.Accept(Json(new { type = "assistant", session_id = Chat, message = new { model = "claude-opus-5-6", content = new[] { new { type = "tool_use", id = "t1", name = "Bash", input = new { command = "git status" } } } } }));
        stream.Accept(Json(new { type = "user", session_id = Chat, message = new { content = new[] { new { type = "tool_result", tool_use_id = "t1", content = "clean" } } } }));
    }
    private static JsonElement Retry(string error, int? status) => Json(new { type = "system", subtype = "api_retry", session_id = Chat, attempt = 1, max_retries = 10, retry_delay_ms = 500, error_status = status, error });

    [Fact]
    public void ARetryOfClaudeCodeItselfDoesNotEndTheTask()
    {
        var (answer, input) = ("", new ClaudeInput());
        var stream = new ClaudeStream(Chat, () => { }, text => answer = text, joins: true, input: input);
        RunCommand(stream);
        input.Steps.Claude(Json(new { type = "assistant", message = new { content = new[] { new { type = "tool_use", id = "t1", name = "Read", input = new { file_path = "a.cs" } } } } }));
        foreach (var row in new[] { Retry("server_error", 500), Retry("overloaded", 529), Retry("unknown", null) })
        {
            input.Steps.Claude(row);
            stream.Accept(row);
        }
        Assert.Contains("retry 1 of 10", input.Steps.Now!.Text);
        var goesOn = Json(new { type = "assistant", session_id = Chat, message = new { content = new[] { new { type = "text", text = "Fixed." } } } });
        input.Steps.Claude(goesOn);
        Assert.Equal("Read: a.cs", input.Steps.Now.Text);
        stream.Accept(goesOn);
        stream.Accept(Json(new { type = "result", subtype = "success", session_id = Chat, result = "Fixed." }));
        Assert.Equal((true, "Fixed."), (stream.Finished, answer));
    }

    [Theory]
    // The kind that ends the turn, its text, whether Claude Code had retried, and what that means.
    [InlineData("server_error", "API Error: 529 Overloaded", false, true, "HTTP 529, server_error")]
    [InlineData("server_error", "", true, true, "HTTP 503, server_error")]
    [InlineData("unknown", "Connection error.", true, true, "HTTP 503, overloaded")]
    [InlineData("unknown", "Connection error.", false, false, "unknown")]
    [InlineData("invalid_request", "API Error: 400 private text", true, false, "HTTP 400, invalid_request")]
    [InlineData("billing_error", "", false, false, "billing_error")]
    [InlineData("rate_limit", "You've hit your session limit", false, false, "rate_limit")]
    [InlineData("Private Text 1", "", false, false, "unknown")]
    [InlineData("PrivateGatewayValue", "", false, false, "unknown")]
    [InlineData("unknown", "API Error: 501 Not Implemented", false, false, "HTTP 501, unknown")]
    public void OnlyWhatClaudeCodeCallsTemporaryIsTemporary(string kind, string text, bool retried, bool temporary, string cause)
    {
        var stream = new ClaudeStream(Chat, () => { }, _ => { }, joins: true);
        RunCommand(stream);
        if (retried) stream.Accept(Retry("overloaded", 503));
        var failure = Assert.Throws<ClaudeError>(() => stream.Accept(Json(new { type = "assistant", session_id = Chat, error = kind, message = new { content = new[] { new { type = "text", text } } } }))).Failure!;
        Assert.Equal(new TurnFailure(temporary, cause, Settled: true, Untouched: false), failure);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("")]
    public void AnUnclassifiedProviderRetryIsNotEvidenceToContinueTheTurn(string kind)
    {
        var stream = new ClaudeStream(Chat, () => { }, _ => { }, joins: true);
        RunCommand(stream);
        stream.Accept(Retry("unknown", null));
        var failure = Assert.Throws<ClaudeError>(() => stream.Accept(Json(new { type = "result", session_id = Chat, is_error = true, error = kind, result = "" })));
        Assert.Equal(new TurnFailure(false, "unknown", true, false), failure.Failure);
        Assert.Empty(stream.Written);
    }

    [Theory]
    [InlineData("command")]
    [InlineData("background")]
    [InlineData("launched")]
    [InlineData("start")]
    public void TheFailureTellsWhatWasCertainlyDone(string state)
    {
        var stream = new ClaudeStream(Chat, () => { }, _ => { }, joins: true);
        stream.Accept(Json(new { type = "system", subtype = "init", session_id = Chat }));
        if (state == "command") stream.Accept(Json(new { type = "assistant", session_id = Chat, message = new { content = new[] { new { type = "tool_use", id = "t2", name = "Bash" } } } }));
        if (state == "background") stream.Accept(Json(new { type = "system", subtype = "background_tasks_changed", session_id = Chat, tasks = new[] { new { id = "b" } } }));
        if (state == "launched")
        {
            stream.Accept(Json(new { type = "assistant", message = new { content = new[] { new { type = "tool_use", id = "t2", input = new { run_in_background = true } } } } }));
            stream.Accept(Json(new { type = "user", message = new { content = new[] { new { type = "tool_result", tool_use_id = "t2" } } } }));
        }
        var failure = Assert.Throws<ClaudeError>(() => stream.Accept(Json(new { type = "result", session_id = Chat, is_error = true, api_error_status = 500, result = "x" }))).Failure!;
        Assert.Equal((true, state == "start", state == "start"), (failure.Temporary, failure.Settled, failure.Untouched));
    }

    [Fact]
    public async Task TheRelayOfClaudeCodePassesTheCauseOn()
    {
        var home = Folder(".claude");
        await using var relay = new ClaudeTasks(new ClaudeSessions(home), () => "claude.exe", (_, _, id, sent, update, _) =>
        {
            var stream = new ClaudeStream(id, sent, update, joins: true);
            stream.Accept(Json(new { type = "system", subtype = "init", session_id = id }));
            stream.Accept(Json(new { type = "assistant", session_id = id, error = "server_error", message = new { content = new[] { new { type = "text", text = "API Error: 500 {\"request_id\":\"private\"}" } } } }));
            return Task.CompletedTask;
        }).NewRelay();
        var result = await ((IOtherRelay)relay).StartAsync(_project, "Title", "task", "Fix it", default);
        Assert.Equal(new(true, "The provider's API failed temporarily (HTTP 500, server_error).", "", Failure: new(true, "HTTP 500, server_error", true, true)), result);
    }

    [Theory]
    [InlineData("collabAgentToolCall", "completed")]
    [InlineData("commandExecution", "inProgress")]
    public void AFailedCodexTurnCanStillHaveOutstandingWork(string type, string status)
    {
        var turn = Json(new { status = "failed", error = new { codexErrorInfo = "serverOverloaded" }, items = new[] { new { type, status } } });
        Assert.False(CodexThreads.Failure(turn, settled: true, untouched: false)!.Settled);
    }

    [Theory]
    [InlineData("\"serverOverloaded\"", true, "serverOverloaded")]
    [InlineData("{\"responseStreamDisconnected\":{\"httpStatusCode\":null}}", true, "responseStreamDisconnected")]
    [InlineData("{\"responseTooManyFailedAttempts\":{\"httpStatusCode\":503}}", true, "HTTP 503, responseTooManyFailedAttempts")]
    [InlineData("{\"responseTooManyFailedAttempts\":{\"httpStatusCode\":429}}", false, "HTTP 429, responseTooManyFailedAttempts")]
    [InlineData("{\"responseTooManyFailedAttempts\":{}}", false, "responseTooManyFailedAttempts")]
    [InlineData("{\"serverOverloaded\":{\"httpStatusCode\":401}}", false, "HTTP 401, serverOverloaded")]
    [InlineData("\"usageLimitExceeded\"", false, "usageLimitExceeded")]
    [InlineData("\"unauthorized\"", false, "unauthorized")]
    [InlineData("null", false, "unknown")]
    public void CodexTellsItsOwnKindOfError(string info, bool temporary, string cause)
    {
        var turn = JsonSerializer.Deserialize<JsonElement>($"{{\"status\":\"failed\",\"error\":{{\"message\":\"x\",\"codexErrorInfo\":{info}}}}}");
        Assert.Equal(new TurnFailure(temporary, cause, true, false), CodexThreads.Failure(turn, settled: true, untouched: false));
        Assert.Null(CodexThreads.Failure(Json(new { status = "interrupted" }), true, false));
    }
}

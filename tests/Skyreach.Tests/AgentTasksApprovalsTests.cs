using System.Text.Json;
using System.Text.RegularExpressions;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed partial class AgentTasksTests
{
    private static JsonElement Elicitation(string mode = "form", object? fields = null, string? turn = "own",
        string kind = "mcp_tool_call", object? persist = null, bool strict = false, bool input = false, object? meta = null) =>
        Json(new
        {
            id = "rpc", method = "mcpServer/elicitation/request",
            @params = new
            {
                threadId = ChatId, turnId = turn, serverName = "example", mode, message = "Publish? ```",
                requestedSchema = new { type = "object", properties = fields ?? new { } },
                _meta = meta ?? new
                {
                    codex_request_type = "approval_request", codex_approval_kind = kind, persist,
                    codex_strict_auto_review = strict, codex_requires_user_input = input,
                    tool_name = "publish", tool_params = new { branch = "sample-branch" }
                }
            }
        });

    [Fact]
    public async Task McpReviewIsLocalAndBoundToTheActiveTurn()
    {
        var codex = new Codex(_wow) { Picked = false, RunsHere = true };
        await using var tasks = Tasks(codex);
        await Call(tasks, "send_task", new { chat = ChatId, message = "Check" });
        await UntilAsync(() => codex.Called("thread/queue/start") != null);
        var mismatch = await codex.Reviews.ReplyAsync(Elicitation(turn: "other")).WaitAsync(Timeout);
        Assert.Equal("cancel", Json(mismatch!).Prop("result").Str("action"));
        Assert.Null(tasks.NextReport());

        var pending = codex.Reviews.ReplyAsync(Elicitation());
        var report = await ReportAsync(tasks);
        Assert.Contains("sample-branch", report.CommandReview);
        Assert.Contains("Publish? \\u0060", report.CommandReview);
        Assert.DoesNotContain("sample-branch", report.Say);
        Assert.Empty(report.News);
        Assert.Null(report.Check);
        tasks.Reported(report.Id);
        codex.Reviews.Observe("item/completed", Json(new { threadId = ChatId, turnId = "own", item = new { } }));
        Assert.False(pending.IsCompleted);
        tasks.AnswerCommand(report, false);
        var response = Json((await pending.WaitAsync(Timeout))!);
        Assert.Equal("rpc", response.Str("id"));
        Assert.Equal("decline", response.Prop("result").Str("action"));
        Assert.Equal(JsonValueKind.Null, response.Prop("result").Prop("content").ValueKind);
    }

    [Fact]
    public async Task McpReviewTreatsNativePersistenceChoicesAsOffersOnly()
    {
        CodexCommandReview? shown = null;
        var reviews = new CodexCommandReviews { Requested = request => shown = request };
        var native = new { codex_approval_kind = "mcp_tool_call", tool_name = "publish", tool_params = new { } };
        foreach (var request in new[] { Elicitation(meta: native), Elicitation(persist: "session"),
            Elicitation(persist: "always"), Elicitation(persist: new[] { "session", "always" }) })
        {
            shown = null;
            var pending = reviews.ReplyAsync(request);
            Assert.NotNull(shown);
            Assert.False(pending.IsCompleted);
            Assert.True(shown.Decide(true));
            var result = Json((await pending.WaitAsync(Timeout))!).Prop("result");
            Assert.Equal("accept", result.Str("action"));
            Assert.Equal("{}", result.Prop("content").GetRawText());
            Assert.False(result.TryGetProperty("_meta", out _));
        }
    }

    [Fact]
    public async Task McpReviewRefusesUnsupportedFormsAndCannotBeReplayed()
    {
        var reviews = new CodexCommandReviews();
        Assert.False(reviews.Handles("mcpServer/elicitation/request"));
        CodexCommandReview? shown = null;
        reviews.Requested = request => shown = request;
        Assert.True(reviews.Handles("mcpServer/elicitation/request"));
        Assert.False(reviews.Handles("item/permissions/requestApproval"));
        foreach (var request in new[] { Elicitation("url"), Elicitation("openai/form"), Elicitation(turn: null),
            Elicitation(fields: new { name = new { type = "string" } }), Elicitation(kind: "browser_auth"),
            Elicitation(persist: "unknown"), Elicitation(persist: new[] { "session", "unknown" }), Elicitation(persist: true),
            Elicitation(persist: new object[] { "session", true }),
            Elicitation(meta: new { codex_request_type = "other", codex_approval_kind = "mcp_tool_call", tool_name = "publish", tool_params = new { } }),
            Elicitation(meta: new { codex_approval_kind = "mcp_tool_call", tool_name = "publish" }),
            Elicitation(strict: true), Elicitation(input: true) })
        {
            var reply = await reviews.ReplyAsync(request).WaitAsync(Timeout);
            Assert.Equal(-32601, Json(reply!).Prop("error").Prop("code").GetInt32());
            Assert.Null(shown);
        }
        var pending = reviews.ReplyAsync(Elicitation());
        Assert.Null(await reviews.ReplyAsync(Elicitation()));
        reviews.Observe("serverRequest/resolved", Json(new { threadId = ChatId, requestId = "rpc" }));
        Assert.Null(await pending.WaitAsync(Timeout));
        Assert.False(shown!.Decide(true));
        pending = reviews.ReplyAsync(Elicitation());
        reviews.Observe("turn/completed", Json(new { threadId = ChatId, turn = new { id = "own" } }));
        Assert.Null(await pending.WaitAsync(Timeout));
        Assert.False(shown!.Decide(true));
        pending = reviews.ReplyAsync(Elicitation());
        reviews.Close();
        Assert.Null(await pending.WaitAsync(Timeout));
        Assert.False(shown!.Decide(true));
    }

    [Fact]
    public async Task McpReviewTimesOutAsCancelWithoutAUserDecision()
    {
        CodexCommandReview? shown = null;
        var reviews = new CodexCommandReviews { ReviewTimeout = TimeSpan.FromMilliseconds(30), Requested = r => shown = r };
        var reply = await reviews.ReplyAsync(Elicitation()).WaitAsync(Timeout);
        Assert.Equal("cancel", Json(reply!).Prop("result").Str("action"));
        Assert.False(shown!.Decide(true));
    }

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
        Assert.Empty(report.News);
        var key = Regex.Match(report.CommandReview, @"/approve ([\w-]+)").Groups[1].Value;
        Assert.NotEmpty(key);
        Assert.Contains("/deny " + key, report.CommandReview);
        return key;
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
        Assert.Single(codex.Calls, c => c.Method == "thread/queue/add");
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

using System.Text.Json;
using Skyreach.Core.Chat;
using Wait = Skyreach.Core.Chat.CodexActivity.Wait;

namespace Skyreach.Tests;

/// <summary>The rows have the shape that Codex 0.179 saves.</summary>
public sealed class CodexActivityTests : IDisposable
{
    private static readonly TimeSpan After = TimeSpan.FromSeconds(30);
    private readonly string _file = Path.GetTempFileName();
    public void Dispose() => File.Delete(_file);

    internal static string Row(string type, object payload, double secondsAgo = 60) =>
        JsonSerializer.Serialize(new { timestamp = DateTime.UtcNow.AddSeconds(-secondsAgo).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), type, payload }) + "\n";
    internal static string Turn(object policy, string reviewer = "user") =>
        Row("event_msg", new { type = "task_started", turn_id = "t" }) + Row("turn_context", new { turn_id = "t", approval_policy = policy, approvals_reviewer = reviewer });
    internal static string Exec(string id, string input, double secondsAgo = 60) =>
        Row("response_item", new { type = "custom_tool_call", status = "completed", call_id = id, name = "exec", input }, secondsAgo);
    internal static string Output(string id) => Row("response_item", new { type = "custom_tool_call_output", call_id = id, output = "ok" });
    internal const string Commit = "text(await tools.exec_command({cmd:load('commit'),sandbox_permissions:\"require_escalated\",justification:\"Allow Git to commit?\"}))",
        Search = "text(await tools.web_search({query:'Skyreach'}))";
    private static readonly string Reasoning = Row("response_item", new { type = "reasoning" });

    private Wait Read(params string[] rows)
    {
        File.WriteAllText(_file, string.Concat(rows));
        return new CodexActivity(_file).Read(After);
    }

    [Theory]
    [InlineData("never")]
    [InlineData("on-request")]
    [InlineData("untrusted")]
    public void WritingAnAnswerAfterResearchWaitsForNobody(string policy) =>
        Assert.Equal(Wait.None, Read(Turn(policy), Exec("1", Search), Output("1"), Exec("2", Search), Output("2"), Reasoning));

    [Fact]
    public void AChatThatNeverAsksDoesNotWaitDuringALongStep() => Assert.Equal(Wait.None, Read(Turn("never"), Exec("1", Commit)));

    [Fact]
    public void AnotherReviewerIsAskedInsteadOfTheUser() => Assert.Equal(Wait.None, Read(Turn("on-request", "auto_review"), Exec("1", Commit)));

    [Fact]
    public void AStepThatNeedsAnApprovalIsFoundUntilItHasItsResult()
    {
        File.WriteAllText(_file, Turn("on-request") + Exec("1", Commit));
        var activity = new CodexActivity(_file);
        Assert.Equal(Wait.Approval, activity.Read(After));
        File.AppendAllText(_file, Output("1"));
        Assert.Equal(Wait.None, activity.Read(After));
    }

    [Theory]
    [InlineData("on-request", "sandbox_permissions:'with_additional_permissions'", Wait.Approval)]
    [InlineData("on-request", "{\"cmd\":\"git push\",\"sandbox_permissions\":\"require_escalated\"}", Wait.Approval)]
    [InlineData("on-request", "rg require_escalated docs", Wait.Possible)] // It is only about approvals.
    [InlineData("on-request", "dotnet test", Wait.Possible)]
    [InlineData("untrusted", "dotnet test", Wait.Approval)]
    public void ALongStepIsNotTakenForAnApproval(string policy, string input, object expected) => Assert.Equal((Wait)expected, Read(Turn(policy), Exec("1", input)));

    [Fact]
    public void GranularApprovalsCanAsk() =>
        Assert.Equal(Wait.Approval, Read(Turn(new { granular = new { sandbox_approval = true, rules = true } }), Exec("1", Commit)));

    [Fact]
    public void AQuestionToTheUserCanWaitInAnyChat() => Assert.Equal(Wait.Question,
        Read(Turn("never"), Row("response_item", new { type = "function_call", call_id = "1", name = "request_user_input", arguments = "{}" }, 0)));

    [Fact]
    public void AStepThatHasJustStartedDoesNotCount() => Assert.Equal(Wait.None, Read(Turn("on-request"), Exec("1", Commit, secondsAgo: 5)));

    [Fact]
    public void OnlyTheRunningTurnCounts()
    {
        Assert.Equal(Wait.None, Read(Turn("on-request"), Exec("1", Commit), Row("event_msg", new { type = "turn_aborted" })));
        Assert.Equal(Wait.None, Read(Turn("on-request"), Exec("1", Commit), Row("event_msg", new { type = "turn_aborted" }), Turn("on-request"), Reasoning));
        Assert.Equal(Wait.Approval, Read(Turn("never"), Row("event_msg", new { type = "task_complete" }), Turn("on-request"), Exec("1", Commit)));
    }

    [Fact]
    public void AnUnreadableOrUnknownFileIsNoSignOfAnApproval()
    {
        Assert.Equal(Wait.Unknown, Read("{\"type\":\"something_new\"}\n"));
        Assert.Equal(Wait.Unknown, new CodexActivity(_file + ".missing").Read(After));
    }
}

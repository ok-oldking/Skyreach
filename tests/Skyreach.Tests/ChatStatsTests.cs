using System.Text;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Antigravity;

namespace Skyreach.Tests;

/// <summary>What a conversation used and how long it was active, from files and Skyreach's own notes only.</summary>
public sealed class ChatStatsTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Directory.CreateTempSubdirectory("skyreach-stats-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private static DateTime At(double minutes) => T0.AddMinutes(minutes);
    private static ActiveSpan Span(double from, double to) => new(At(from), At(to));
    private static double Minutes(params ActiveSpan[] spans) => ActiveTime.Total(spans).TotalMinutes;

    [Fact]
    public void OverlapsCountOnceAndShortBreaksCount()
    {
        Assert.Equal(0, Minutes());
        // One inside another, one that overlaps, in any order.
        Assert.Equal(12, Minutes(Span(8, 12), Span(0, 10), Span(2, 3)));
        // Exactly three minutes still belong to it, and more does not.
        Assert.Equal(10, Minutes(Span(0, 2), Span(5, 10)));
        Assert.Equal(6.9, Minutes(Span(0, 2), Span(5.1, 10)), 6);
        // The break is measured from the last end, not from the end of the one before.
        Assert.Equal(22, Minutes(Span(0, 20), Span(1, 2), Span(21, 22)));
        // Short breaks one after another add up. The long one between is left out.
        Assert.Equal(9, Minutes(Span(0, 1), Span(3, 4), Span(6, 7), Span(60, 62)));
        // A clock that was set back does not take time away.
        Assert.Equal(1, Minutes(Span(0, 1), Span(9, 5)));
    }

    [Theory]
    [InlineData(300_000, 90, 200_000L)]
    [InlineData(1_000, 1, 60_000L)]
    [InlineData(1_000, 0.9, null)]
    [InlineData(1_000, 0, null)]
    [InlineData(0, 60, 0L)]
    public void TokensPerHourNeedAMinute(long tokens, double minutes, long? rate) => Assert.Equal(rate, ActiveTime.PerHour(tokens, TimeSpan.FromMinutes(minutes)));

    private static AgentTaskView Task_(string id, AgentTaskStage stage, double since, double? ended = null, TokenUse? tokens = null) =>
        new(id, "codex", "Codex", "", "", "", id, stage, "", "", "", At(since), ended is { } end ? At(end) : null, false, true, false, []) { Tokens = tokens, OwnTokens = tokens };

    [Fact]
    public void AConversationHasItsTasksAlsoAfterARestart()
    {
        var log = new ChatLog(_root, T0);
        log.Active("codex:a", Span(0, 1));
        log.Tasks("codex:a", [Task_("t1", AgentTaskStage.Working, 1), Task_("w", AgentTaskStage.WaitsForTask, 1)], At(2));
        // The user goes on in another chat. The task stays with the one that gave it.
        log.Tasks("codex:b", [Task_("t1", AgentTaskStage.Completed, 1, 11, new(100, 800, 100)) with { Usage = new(73, 100, 0, 2) }, Task_("w", AgentTaskStage.Working, 1), Task_("t2", AgentTaskStage.Working, 11)], At(11));
        ChatUse use = new(new(1_000, 8_000, 1_000), [Span(0.5, 2)], ["a"]);
        var stats = log.Stats(["codex:a"], use, ["t1"], At(21));
        Assert.Equal(new TokenUse(1_100, 8_800, 1_100), stats.Tokens);
        Assert.Equal(1_000, stats.Tasks!.Total);
        Assert.Equal(use.Tokens, stats.Chat);
        Assert.Equal(stats.Tokens!.Total, stats.Chat!.Total + stats.Tasks.Total);
        var tasksOnly = log.Stats(["codex:a"], null, [], At(21));
        Assert.Null(tasksOnly.Chat);
        Assert.True(tasksOnly.Tokens!.AtLeast);
        Assert.Equal(tasksOnly.Tasks!.Total, tasksOnly.Tokens.Total);
        // Until 11 for the first one. The second one waited until then and still runs.
        Assert.Equal((21, false), (stats.Active.TotalMinutes, stats.Missing));
        Assert.Equal(11_000 * 60 / 21, stats.PerHour!.Value, 1.0);
        Assert.Equal(10, log.Stats(["codex:b"], null, [], At(21)).Active.TotalMinutes);
        log.Save(At(21));

        var again = new ChatLog(_root, At(100));
        Assert.Equal(new TokenUse(100, 800, 100), again.TokensOf("t1"));
        Assert.Equal(new ApiUsage(73, 100, 0, 2), again.FinalUsageOf("t1"));
        Assert.Null(again.FinalUsageOf("w"));
        // Nobody knows what became of the second one, so it counts until it was last seen.
        Assert.Equal(11, again.Stats(["codex:a"], use, ["t1"], At(100)).Active.TotalMinutes);
        // A copy of the chat has the part of the first one too.
        Assert.Equal(1_000, again.Stats(["codex:copy", "codex:a"], null, [], At(100)).Tasks!.Total);
        Assert.False(again.Knows("old"));
        Assert.True(again.Stats(["codex:a"], use, ["old"], At(100)) is { Missing: true, Tokens.AtLeast: true });
        Assert.Null(new ChatLog(_root, At(0).AddDays(91)).TokensOf("t1"));
    }

    [Fact]
    public void OnlyWorkOfTheConversationCounts()
    {
        var log = new ChatLog(_root, T0);
        // What was never sent, what the user did elsewhere, and a task that goes on with an interrupted one.
        log.Tasks("", [Task_("never", AgentTaskStage.Failed, 0, 5) with { NeverSent = true }, Task_("followed", AgentTaskStage.Working, 0, tokens: new(9, 9, 9)) with { Followed = true },
            Task_("first", AgentTaskStage.Failed, 0, 2, new(10, 0, 0))], At(5));
        Assert.Null(log.Stats(["codex:a"], null, [], At(5)).Tokens);
        // The chat had no name yet.
        log.Tasks("codex:a", [Task_("first", AgentTaskStage.Failed, 0, 2, new(10, 0, 0))], At(6));
        log.Tasks("codex:a", [Task_("second", AgentTaskStage.Completed, 10, 12, new(30, 0, 0)) with { OwnTokens = new(20, 0, 0), Continues = ["first"] }], At(12));
        var stats = log.Stats(["codex:a"], new(new(1, 0, 0), [], ["a"]), [], At(12));
        Assert.Equal((31, 4), (stats.Tokens!.Total, stats.Active.TotalMinutes));
        Assert.Equal(30, log.TokensOf("second")!.Total);
        Assert.False(log.Knows("never") || log.Knows("followed"));
    }

    private ChatUseReader Reader => new(_root, new ClaudeSessions(_root), AntigravityStore.OfCli(_root));
    private static string Rows(params object[] rows) => string.Concat(rows.Select(r => JsonSerializer.Serialize(r) + "\n"));

    [Fact]
    public void ACodexChatGoesOnOverItsFiles()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "sessions", "2026", "01", "05")).FullName;
        object Event(double at, object payload) => new { timestamp = At(at), type = "event_msg", payload };
        object Count(double at, int input, int cached, int output) => Event(at, new { type = "token_count", info = new { total_token_usage = new { input_tokens = input, cached_input_tokens = cached, output_tokens = output } } });
        var first = Rows(new { timestamp = At(0), type = "session_meta", payload = new { id = "chat" } }, Event(0, new { type = "task_started" }), Count(1, 100, 80, 10), Event(2, new { type = "task_complete" }));
        // The new file goes on before this turn, which was taken back.
        File.WriteAllText(Path.Combine(folder, "rollout-1-first.jsonl"), first + Rows(Event(30, new { type = "task_started" }), Count(39, 900, 0, 90), Event(40, new { type = "task_complete" })));
        var last = Path.Combine(folder, "rollout-2-second.jsonl");
        File.WriteAllText(last, Rows(new { timestamp = At(50), type = "session_meta", payload = new { id = "copy", history_base = new { thread_id = "first", end_byte_offset = Encoding.UTF8.GetByteCount(first) } } },
            Event(50, new { type = "task_started" }), Count(54, 300, 200, 30)));
        var reader = Reader;
        var use = reader.Read("codex", "copy")!;
        Assert.Equal(new TokenUse(100, 200, 30), use.Tokens);
        // The last turn still runs.
        Assert.Equal([Span(0, 2), Span(50, 54)], use.Spans.OrderBy(s => s.Start));
        Assert.Equal(["copy", "chat"], use.Ids);
        File.AppendAllText(last, Rows(Count(55, 400, 250, 40), Event(56, new { type = "turn_aborted" })));
        use = reader.Read("codex", "copy")!;
        Assert.Equal(new TokenUse(150, 250, 40), use.Tokens);
        Assert.Contains(Span(50, 56), use.Spans);
        Assert.Null(reader.Read("codex", "none"));
        Assert.Null(reader.Read("other", "copy"));
    }

    [Fact]
    public void AClaudeChatCountsEachTurnToItsLastAnswer()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "projects", "p")).FullName;
        object Says(double at, string id, int output) => new { type = "assistant", timestamp = At(at), message = new { id, usage = new { input_tokens = 5, cache_read_input_tokens = 100, output_tokens = output }, content = new[] { new { type = "text", text = "x" } } } };
        File.WriteAllText(Path.Combine(folder, "c.jsonl"), Rows(
            new { type = "user", timestamp = At(0), message = new { content = "Hi" } }, Says(1, "m1", 10), Says(1, "m1", 10),
            // A tool that takes long is still the same turn.
            new { type = "user", timestamp = At(9), message = new { content = new[] { new { type = "tool_result" } } } }, Says(10, "m2", 20),
            new { type = "user", timestamp = At(60), message = new { content = "Again" } }, Says(61, "m3", 30)));
        var use = Reader.Read("claude", "c")!;
        Assert.Equal(new TokenUse(15, 300, 60), use.Tokens);
        Assert.Equal([Span(0, 10), Span(60, 61)], use.Spans);
        Assert.Null(Reader.Read("claude", "none"));
    }
}

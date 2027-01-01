using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class ApiUsageTests
{
    private static JsonElement Row(object data) => JsonSerializer.SerializeToElement(data);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WeightedCacheSurvivesCompactionAndReplayButNotGaps(bool codex)
    {
        ApiUsage Read(ApiUsageTracker tracker, string id, long input, long read, long total) => codex
            ? tracker.Codex(Row(new { total = new { inputTokens = total }, last = new { inputTokens = input, cachedInputTokens = read } }), id)
            : tracker.Claude(Row(new { type = "assistant", message = new { id, usage = new { input_tokens = 0,
                cache_creation_input_tokens = input - read, cache_read_input_tokens = read } } }), out _)!;
        var task = new ApiUsageTracker();
        var parallel = new ApiUsageTracker();
        var first = Read(task, "a", 1000, 0, 1000);
        Assert.Equal(0m, first.Average);
        Assert.Equal(0m, task.Compact("cut")!.Average);
        var last = Read(task, "b", 9000, 9000, 10000);
        Assert.Equal(.90m, last.Average);
        Assert.Equal(1m, last.CacheHit);
        Assert.Equal(last, Read(task, "a", 1000, 0, 1000));
        Assert.Equal(1m, Read(parallel, "b", 9000, 9000, 10000).Average);
        Assert.Null(Read(new(false), "partial", 1000, 0, 1000).Average);
        Assert.Null(Read(new(), "empty", 0, 0, 0).Average);
        Assert.Null(Read(task, "b", 9000, 1, 10000).Average);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            var ledger = new ConversationLedger(path);
            var line = ledger.Open(null, "work", "session", "start", false, true);
            ledger.Report("work", "session", first);
            ledger.Compact("work", "session", "cut");
            ledger = new(path);
            ledger.Report("work", "session", last);
            ledger.Report("work", "session", first);
            ledger.Open(line, "personal", "session", "switched", true);
            ledger.Report("personal", "session", last);
            var parts = new ConversationLedger(path).Get(line)!.Parts;
            Assert.Equal(.90m, parts[0].Cache!.Average);
            Assert.Equal(1m, parts[0].LastHit);
            Assert.Null(parts[1].Cache);
            if (codex)
            {
                ledger.Open(line, "third", "new", "start", false, true);
                ledger.Report("third", "new", last);
                Assert.Null(ledger.Get(line)!.Parts[2].Cache);
                Assert.Equal(1m, ledger.Get(line)!.Parts[2].LastHit);
            }
            Assert.Equal(1m, parts[1].LastHit);
            ledger.Use("work", "session", DateTimeOffset.UtcNow);
            ledger.FinishUsage("work", "session");
            ledger.Report("work", "session", last);
            Assert.Null(ledger.Get(line)!.Parts[0].Cache);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void CodexLastIsIndependentOfCumulativeBilling()
    {
        var stream = new ApiUsageTracker();
        var usage = stream.Codex(Row(new { last = new { totalTokens = 32, inputTokens = 30, cachedInputTokens = 12 },
            total = new { totalTokens = 900 }, modelContextWindow = 256 }));
        Assert.Equal(new ApiUsage(32, 256, 0.4m, 0), usage);
        Assert.Equal(new ApiUsage(Compactions: 0), stream.Codex(Row(new { total = new { totalTokens = 980 } })));
        Assert.Equal(new ApiUsage(0, null, null, 0), stream.Codex(Row(new { last = new { totalTokens = 0, inputTokens = 0, cachedInputTokens = 0 } })));
        Assert.Null(stream.Codex(Row(new { last = new { inputTokens = 1, cachedInputTokens = 2 } })).CacheHit);
        Assert.Equal(0m, stream.Codex(Row(new { last = new { inputTokens = 5, cachedInputTokens = 0 } })).CacheHit);
        Assert.Equal(1, stream.Compact("turn/first")!.Compactions);
        Assert.Null(stream.Compact("turn/first"));
        Assert.Null(stream.Compact("")!.Compactions);
        Assert.Null(new ApiUsageTracker(false).Compact("later")!.Compactions);
    }

    [Fact]
    public void ClaudeSeparatesWritesAndReadsAndIgnoresSidechains()
    {
        var stream = new ApiUsageTracker();
        var message = new { usage = new { input_tokens = 30, cache_read_input_tokens = 60, cache_creation_input_tokens = 10, output_tokens = 3 } };
        Assert.Equal(new ApiUsage(103, null, .6m, 0), stream.Claude(Row(new { type = "assistant", message }), out _));
        Assert.Null(stream.Claude(Row(new { type = "assistant", parent_tool_use_id = "nested", message }), out _));
        Assert.Null(stream.Claude(Row(new { type = "system", subtype = "compact_boundary", isSidechain = true }), out _));
        var compact = Row(new { type = "system", subtype = "compact_boundary", uuid = "event", compact_metadata = new { post_tokens = 15 } });
        Assert.Equal(new ApiUsage(15, null, null, 1), stream.Claude(compact, out var key));
        Assert.Equal("event", key);
        Assert.Null(stream.Claude(compact, out _));
        Assert.Equal(new ApiUsage(Compactions: 1), stream.Claude(Row(new { type = "assistant", message = new { usage = new { input_tokens = 3 } } }), out _));
    }

    [Fact]
    public void TwoExecutionsInOneClaudeSessionStartAtTheirOwnMessage()
    {
        foreach (var id in new[] { "one", "two" })
        {
            var input = new ClaudeInput { Reused = true };
            var stream = new ClaudeStream("same", () => { }, _ => { }, message: id, input: input);
            JsonElement Event(string key) => Row(new { session_id = "same", type = "system", subtype = "compact_boundary", uuid = key });
            stream.Accept(Event("previous"));
            Assert.Null(input.Usage.Latest);
            stream.Accept(Row(new { type = "command_lifecycle", command_uuid = id, state = "started" }));
            stream.Accept(Event(id));
            stream.Accept(Event(id));
            Assert.Equal(1, input.Usage.Latest!.Compactions);
        }
    }

    [Fact]
    public void OnlyCompleteConversationRecordsHaveACount()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            var ledger = new ConversationLedger(file);
            var line = ledger.Open(null, "codex", "first", "start", false, true);
            ledger.Compact("codex", "first", "item");
            ledger = new(file);
            ledger.Compact("codex", "first", "item");
            ledger.Open(line, "claude", "first", "switched", false, true);
            ledger.Open(line, "claude", "old", "switched", true);
            ledger.Compact("claude", "old", "later");
            var parts = ledger.Get(line)!.Parts;
            Assert.Single(parts[0].CompactionIds!);
            Assert.Empty(parts[1].CompactionIds!);
            Assert.Null(parts[2].CompactionIds);
            ledger.Compact("codex", "first", "");
            Assert.Null(ledger.Get(line)!.Parts[0].CompactionIds);
        }
        finally { File.Delete(file); }
    }
}

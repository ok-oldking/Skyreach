using System.Diagnostics;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using Xunit.Abstractions;

namespace Skyreach.Tests;

public sealed class HistoryIndexTests(ITestOutputHelper output) : IDisposable
{
    // Log.Written is shared across tests. Only collect calls in this async flow.
    private sealed class Events : IDisposable
    {
        private readonly AsyncLocal<bool> _ours = new();
        internal readonly List<string> Lines = [];
        public Events() { _ours.Value = true; Log.Written += Add; }
        private void Add(LogLevel level, string text)
        {
            if (_ours.Value && level == LogLevel.Info && text.StartsWith("history ")) Lines.Add(text);
        }
        public void Dispose() { Log.Written -= Add; _ours.Value = false; }
    }

    private readonly string _folder = Directory.CreateTempSubdirectory("history-index").FullName;
    private static readonly DateTime At = DateTime.UnixEpoch;
    private static JsonElement Args(object value) => JsonSerializer.SerializeToElement(value);
    public void Dispose() => Directory.Delete(_folder, true);

    private sealed class Sources : IPastChats
    {
        internal readonly Dictionary<string, PastChat> Chats = [];
        internal readonly List<string> Calls = [];
        public bool Fail;
        public Task<PastChat> ReadAsync(string app, string chat, CancellationToken token)
        {
            Calls.Add(chat);
            if (Fail) throw new IOException("secret-provider-error");
            return Task.FromResult(Chats.GetValueOrDefault(chat) ?? PastChat.Without(PastState.Missing));
        }
    }

    private (Sources, ConversationHistory) Open()
    {
        var ledger = new ConversationLedger(Path.Combine(_folder, "ledger.json"));
        var line = ledger.Open(null, "codex", "private-session", "start", true);
        ledger.Open(line, "codex@secret-account", "active", "switched", true);
        var sources = new Sources();
        sources.Chats["active"] = new(PastState.Read, [new("now", At.AddDays(1), new("user", "hidden"))]);
        sources.Chats["private-session"] = new(PastState.Read, [new("one", At, new("user", "private-message"))]);
        var history = new ConversationHistory(ledger, sources);
        history.Show(line, "codex@secret-account", "active");
        return (sources, history);
    }

    private static async Task<JsonElement> Search(ConversationHistory h, string words) =>
        JsonSerializer.Deserialize<JsonElement>((await h.CallAsync(HistoryTools.Search, Args(new { query = words }), default)).Text);

    [Fact]
    public async Task CorrectionReplacesRecognitionAndMissingSessionRevokesReads()
    {
        var (sources, history) = Open();
        var original = (await Search(history, "private-message")).Items("matches").Single().Str("ref");
        var corrected = new ChatMessage("user", "Typed").Spoken("数据库 SQLite", "private-message");
        sources.Chats["private-session"] = new(PastState.Read, [new("one", At, corrected)]);
        Assert.Empty((await Search(history, "private-message")).Items("matches"));
        Assert.True((await history.CallAsync(HistoryTools.Read, Args(new { @ref = original }), default)).Error);
        var hit = Assert.Single((await Search(history, "数据库 SQLite")).Items("matches"));
        Assert.Equal("数据库 SQLite Typed", hit.Str("text"));
        var read = Args(new { @ref = hit.Str("ref"), around = 0 });
        sources.Calls.Clear();
        var exact = await history.CallAsync(HistoryTools.Read, read, default);
        Assert.False(exact.Error);
        Assert.Equal("数据库 SQLite\nTyped", JsonSerializer.Deserialize<JsonElement>(exact.Text).Items("messages").Single().Str("text"));
        Assert.Equal(["private-session"], sources.Calls);
        sources.Chats.Remove("private-session");
        Assert.True((await history.CallAsync(HistoryTools.Read, read, default)).Error);
        Assert.Empty((await Search(history, "SQLite")).Items("matches"));
    }

    [Fact]
    public async Task ProjectCanOnlyReadItsOwnContinuation()
    {
        Assert.Null(AgentTasks.ProjectExcerpts("A", "B", "secret", "no", At, At));
        var a = AgentTasks.ProjectExcerpts("A", "A", "数据库", "Use SQLite", At, At)!;
        var b = AgentTasks.ProjectExcerpts("B", "B", "other", "Use SQLite", At, At)!;
        using var events = new Events();
        var logs = events.Lines;
        var hit = Assert.Single((await Search(a, "sqlite")).Items("matches"));
        var args = Args(new { @ref = hit.Str("ref"), around = 3 });
        Assert.True((await b.CallAsync(HistoryTools.Read, args, default)).Error);
        Assert.Empty((await Search(b, "数据库")).Items("matches"));
        var read = await a.CallAsync(HistoryTools.Read, args, default);
        Assert.Contains("数据库", read.Text);
        Assert.DoesNotContain("other", read.Text);
        Assert.Equal(4, logs.Count);
        Assert.All(logs, log => Assert.Contains("scope=project", log));
        await using var host = new CodexMcpHost { History = a };
        Assert.Contains("linked earlier task only", host.Instructions(null));
        Assert.DoesNotContain("whole conversation", host.Instructions(null));
    }

    [Fact]
    public async Task ExactlyOneBoundedOutcomePerCall()
    {
        var (sources, history) = Open();
        using var events = new Events();
        var logs = events.Lines;
        async Task<ToolResult> Check(string tool, object args, string outcome, int count, CancellationToken stop = default)
        {
            logs.Clear();
            try { return await history.CallAsync(tool, Args(args), stop); }
            finally
            {
                Assert.Matches($@"^history tool={tool} scope=main elapsed_ms=\d+ count={count} outcome={outcome}$", Assert.Single(logs));
            }
        }
        var args = new { query = "private-message" };
        var found = await Check(HistoryTools.Search, args, "success", 1);
        var read = new { @ref = JsonSerializer.Deserialize<JsonElement>(found.Text).Items("matches").Single().Str("ref") };
        await Check(HistoryTools.Read, read, "success", 1);
        await Check(HistoryTools.Search, new { query = "secret" }, "empty", 0);
        await Check(HistoryTools.Read, new { @ref = "secret" }, "empty", 0);
        sources.Chats["private-session"] = sources.Chats["private-session"] with { State = PastState.Partly };
        await Check(HistoryTools.Search, args, "partial", 1);
        await Check(HistoryTools.Read, read, "partial", 1);
        sources.Fail = true;
        foreach (var tool in new[] { HistoryTools.Search, HistoryTools.Read })
        {
            object input = tool == HistoryTools.Read ? read : args;
            Assert.True((await Check(tool, input, "failure", 0)).Error);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Check(tool, input, "cancellation", 0, new(true)));
        }
        history.Patience = TimeSpan.Zero;
        await Check(HistoryTools.Search, args, "timeout", 0);
        await Check(HistoryTools.Read, read, "timeout", 0);
    }

    [Fact]
    public async Task MultilingualCostAndRanking()
    {
        var (sources, history) = Open();
        var rows = Enumerable.Range(0, 10000).Select(i => new PastMessage(i.ToString(), At.AddSeconds(i),
            new ChatMessage("user", $"消息 {i} 测试文件 Database migration ID-{i:D5} status pending"))).ToArray();
        string[] facts = ["数据库迁移", "SQLite cache", "链接SQLite数据库", "HistoryTools.cs", "微信支付回调", "port", "订单同步", "API endpoint"];
        string[] queries = ["数据库迁移", "ＳＱＬｉｔｅ cache", "链接SQLite数据库", "historytools.cs", "微信支付回调", "port", "订单同步", "API endpoint"];
        for (int i = 0; i < facts.Length; i++) rows[i] = new($"fact{i}", At.AddSeconds(i), new("user", facts[i]));
        rows[^1] = new("distractor", At.AddHours(5), new("assistant", "reporting ports endpoint API cache SQLite"));
        sources.Chats["private-session"] = new(PastState.Read, rows);
        long Disk() => Directory.GetFiles(_folder).Sum(f => new FileInfo(f).Length);
        long disk = Disk();
        var watch = Stopwatch.StartNew();
        await Search(history, queries[0]);
        var cold = watch.Elapsed.TotalMilliseconds;
        var samples = new List<double>();
        var reads = new List<double>();
        int readTokens = 0;
        int first = 0, topFive = 0, tokens = 0;
        for (int i = 0; i < 80; i++)
        {
            var at = i % queries.Length;
            watch.Restart();
            var found = await Search(history, queries[at]);
            samples.Add(watch.Elapsed.TotalMilliseconds);
            var texts = found.Items("matches").Select(m => m.Str("text")).ToList();
            if (texts.FirstOrDefault() == facts[at]) first++;
            if (texts.Contains(facts[at])) topFive++;
            tokens += ConversationHistory.Weight(found.GetRawText());
            var args = Args(new { @ref = found.Items("matches").First().Str("ref"), around = 1 });
            watch.Restart();
            var window = await history.CallAsync(HistoryTools.Read, args, default);
            reads.Add(watch.Elapsed.TotalMilliseconds);
            Assert.False(window.Error);
            readTokens += ConversationHistory.Weight(window.Text);
        }
        samples.Sort();
        reads.Sort();
        watch.Restart();
        var common = await Search(history, "测试文件 migration");
        output.WriteLine($"Common mixed query={watch.Elapsed.TotalMilliseconds:F2}ms, read p95={reads[75]:F3}ms estimated mean read tokens={readTokens / 80.0:F1}");
        Assert.Equal(5, common.Items("matches").Count());
        Assert.True(common.Bool("more"));
        output.WriteLine($"10000 messages, 8 queries x 10. Top1={first}/80 top5={topFive}/80 cold={cold:F2}ms warm median={samples[39]:F3}ms p95={samples[75]:F3}ms estimated mean search tokens={tokens / 80.0:F1} disk delta={Disk() - disk} bytes");
        Assert.Equal(80, first);
        Assert.Equal(disk, Disk());
        Assert.Equal(rows.Length, history.Indexed);
        sources.Chats["private-session"] = new(PastState.Read, [.. rows, new("last", At.AddDays(1), new("user", "append"))]);
        await Search(history, "append");
        Assert.Equal(rows.Length + 1, history.Indexed);
    }
}

using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class UsageTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-usage-");
    public void Dispose() => _root.Delete(recursive: true);
    [Theory]
    [InlineData("")]
    [InlineData("tier:flagship")]
    [InlineData("gemini-carbon-high")]
    public void AntigravityAvailabilityIgnoresUnrelatedExhaustion(string model)
    {
        var now = DateTime.UtcNow;
        var read = new AgentLimits("antigravity", [
            new("Gemini Models", 300, 88, now.AddHours(3)),
            new("Gemini Models", 10080, 95, now.AddDays(4)),
            new("Claude and GPT models", 300, 0, now.AddHours(2)),
            new("Claude and GPT models", 10080, 0, now.AddMinutes(-1))], now);
        var budget = AgentTasks.Remaining(read, model, now, 15);
        Assert.Equal(88d, budget.Left);
        Assert.Equal(88d, budget.FiveHour);
        Assert.Null(budget.InsufficientFiveHour);
        Assert.Null(LimitReset.FromLimits(read.ForModel(model).Limits, "", model, now));
        Assert.Equal(0d, AgentTasks.Remaining(read with { Limits = read.Limits.Take(3).ToArray() }, "gpt-oss", now).Left);
    }

    private sealed class Clock : TimeProvider, ITimer
    {
        public DateTime Now { get; private set; } = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private Action? _tick;
        private DateTime _next;
        private TimeSpan _period;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _tick = () => callback(state);
            Change(dueTime, period);
            return this;
        }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            (_next, _period) = (Now + dueTime, period);
            return true;
        }
        public void Advance(int minutes)
        {
            Now = Now.AddMinutes(minutes);
            while (_tick != null && Now >= _next)
            {
                _next += _period;
                _tick();
            }
        }
        public void Dispose() => _tick = null;
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }

    [Fact]
    public async Task RefreshStartsImmediatelySharesReadsBacksOffAndStops()
    {
        var clock = new Clock();
        int reads = 0, failures = 0, slow = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limits = new UsageLimits(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
        {
            ["ok"] = _ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 90 - Interlocked.Increment(ref reads), null)]),
            ["failed"] = _ => { Interlocked.Increment(ref failures); throw new IOException(); },
            ["slow"] = async token =>
            {
                Interlocked.Increment(ref slow);
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return [];
            }
        }) { Now = () => clock.Now };
        limits.StartRefreshing(clock);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var first = await limits.ReadAsync("ok");
        Assert.Equal(UsageLimits.Failed, (await limits.ReadAsync("failed")).Problem);
        Assert.Equal((1, 1, 1), (reads, failures, slow));
        clock.Advance(9);
        Assert.Same(first, limits.Known("ok"));
        clock.Advance(1);
        var second = await limits.RefreshAsync("ok");
        Assert.Equal(first.Read, second.Previous?.Read);
        Assert.Equal((2, 1, 1), (reads, failures, slow));
        var pending = limits.ReadAsync("slow");
        clock.Advance(10);
        Assert.Same(pending, limits.ReadAsync("slow"));
        await limits.ReadAsync("ok");
        await limits.ReadAsync("failed");
        await limits.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(pending.IsCompleted);
        clock.Advance(10);
        Assert.Equal((3, 2, 1), (reads, failures, slow));
    }

    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    /// <summary>
    /// The numbers of a real turn in a resumed chat, with one subagent. "modelUsage" still had 2859 tokens of an earlier turn, and "usage" left out the subagent.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)] // Its file is missing, so the count says that it is not complete.
    public void AResumedClaudeTurnCountsItselfAndItsSubagents(bool saved, bool atLeast)
    {
        const string first = """{"type":"assistant","message":{"id":"m1","usage":{"input_tokens":2,"cache_creation_input_tokens":12420,"cache_read_input_tokens":15155,"output_tokens":4},"content":[{"type":"tool_use","id":"t1","name":"Agent"}]}}""";
        if (saved)
        {
            File.WriteAllText(Path.Combine(_root.FullName, "agent-1.meta.json"), """{"toolUseId":"t1","finished":true}""");
            File.WriteAllText(Path.Combine(_root.FullName, "agent-1.jsonl"), """{"type":"assistant","message":{"id":"s1","usage":{"input_tokens":2,"cache_creation_input_tokens":23771,"cache_read_input_tokens":0,"output_tokens":4}}}""" + "\n");
        }
        // One of an earlier turn.
        File.WriteAllText(Path.Combine(_root.FullName, "agent-0.meta.json"), """{"toolUseId":"t0","finished":true}""");
        File.WriteAllText(Path.Combine(_root.FullName, "agent-0.jsonl"), """{"type":"assistant","message":{"id":"s0","usage":{"input_tokens":9999}}}""" + "\n");
        var tokens = new ClaudeTokens(saved: false);
        tokens.Accept(Json(first));
        tokens.Accept(Json(first));
        Assert.Equal(new TokenUse(12422, 15155, 4, true), tokens.Use);
        tokens.Accept(Json("""
            {"type":"result","usage":{"input_tokens":4,"cache_creation_input_tokens":12957,"cache_read_input_tokens":42730,"output_tokens":271},
             "modelUsage":{"m":{"inputTokens":8,"outputTokens":285,"cacheReadInputTokens":44983,"cacheCreationInputTokens":37322}}}
            """));
        Assert.Equal(new TokenUse(12961, 42730, 271), tokens.Use);
        Assert.Equal(saved ? new TokenUse(12961 + 23773, 42730, 275) : new TokenUse(12961, 42730, 271, atLeast), tokens.WithAgents(_root.FullName));
        Assert.True(tokens.WithAgents(null)!.AtLeast);
        // A joined message can bring another result, which is about its own part.
        tokens.Accept(Json("""{"type":"result","usage":{"input_tokens":1,"output_tokens":1}}"""));
        Assert.Equal(new TokenUse(12962, 42730, 272), tokens.Use);
    }

    /// <summary>The turn starts further from the end of the file than the first look reaches.</summary>
    [Fact]
    public void ACodexFileTellsTheTokensOfOneTurn()
    {
        var path = Path.Combine(_root.FullName, "rollout.jsonl");
        static string Started(string turn) => $$$"""{"type":"event_msg","payload":{"type":"task_started","turn_id":"{{{turn}}}"}}""";
        static string Count(int input, int cached, int output, int lastInput, int lastCached, int lastOutput) => JsonSerializer.Serialize(new { type = "event_msg", payload = new { type = "token_count", info = new
        {
            total_token_usage = new { input_tokens = input, cached_input_tokens = cached, output_tokens = output },
            last_token_usage = new { input_tokens = lastInput, cached_input_tokens = lastCached, output_tokens = lastOutput }
        } } });
        File.WriteAllLines(path, [Started("a"), Count(1000, 0, 10, 1000, 0, 10), Started("b"), """{"type":"event_msg","payload":{"type":"token_count","info":null}}""", Count(3000, 900, 30, 2000, 900, 20),
            new string('x', 5 * 1024 * 1024), Count(6000, 2900, 70, 3000, 2000, 40), Started("c"), Count(7000, 3900, 80, 1000, 1000, 10)]);
        Assert.Equal(new TokenUse(2100, 2900, 60), CodexTokens.FromFile(path, "b"));
        Assert.Equal(new TokenUse(0, 1000, 10), CodexTokens.FromFile(path, "c"));
        Assert.Null(CodexTokens.FromFile(path, "d"));
        Assert.Null(CodexTokens.FromFile(path + ".gone", "b"));
    }

    [Fact]
    public void CodexLimitsKeepTheWindowsOfThePlan()
    {
        var limits = UsageLimits.OfCodex(Json("""
            {"rateLimits":{"limitId":"codex","primary":{"usedPercent":1}},"rateLimitsByLimitId":{
              "other":{"limitId":"other","limitName":"Other model","primary":{"usedPercent":100,"windowDurationMins":1440,"resetsAt":null},"secondary":null},
              "codex":{"limitId":"codex","limitName":null,"primary":{"usedPercent":32,"windowDurationMins":300,"resetsAt":1800000000},"secondary":{"usedPercent":59,"windowDurationMins":10080,"resetsAt":1800500000}}}}
            """));
        Assert.Equal([new("", 300, 68, DateTimeOffset.FromUnixTimeSeconds(1800000000).UtcDateTime), new("", 10080, 41, DateTimeOffset.FromUnixTimeSeconds(1800500000).UtcDateTime), new("Other model", 1440, 0, null)], limits);
        // A plan with a weekly limit only.
        Assert.Equal([new UsageLimit("", 10080, 90, null)], UsageLimits.OfCodex(Json("""{"rateLimits":{"limitId":"codex","primary":{"usedPercent":10,"windowDurationMins":10080},"secondary":null}}""")));
        Assert.Empty(UsageLimits.OfCodex(Json("{}")));
    }

    [Fact]
    public void ClaudeAndAntigravityLimitsAreAlsoWhatIsLeft()
    {
        var claude = UsageLimits.OfClaude(Json("""
            {"rate_limits_available":true,"rate_limits":{"five_hour":{"utilization":9,"utilization_precise":8.5,"resets_at":"2026-12-24T17:00:00+00:00"},"seven_day":{"utilization":43,"resets_at":null},"seven_day_opus":null,
             "limits":[{"kind":"session","percent":9},{"kind":"weekly_scoped","percent":20,"resets_at":null,"scope":{"model":{"display_name":"Opus"}}},{"kind":"weekly_scoped","percent":20,"scope":null}]}}
            """));
        Assert.Equal([new("", 300, 91.5, new DateTime(2026, 12, 24, 17, 0, 0, DateTimeKind.Utc)), new("", 10080, 57, null), new("Opus", 10080, 80, null)], claude);
        Assert.Equal(UsageLimits.NoLimits, Assert.Throws<AgentError>(() => UsageLimits.OfClaude(Json("""{"rate_limits_available":false,"rate_limits":null}"""))).Message);
        Assert.Equal(UsageLimits.Failed, Assert.Throws<AgentError>(() => UsageLimits.OfClaude(Json("""{"rate_limits_available":true,"rate_limits":null}"""))).Message);

        var antigravity = UsageLimits.OfAntigravity(Json("""
            {"status":"SUCCESS","command":{"data":{"groups":[{"name":"Gemini","buckets":[{"window":"weekly","remaining_fraction":0.72,"reset_time":"2026-12-30T10:00:00Z"},{"window":"5h","remaining_fraction":1}]},
             {"name":"Others","buckets":[{"window":"new","remaining_fraction":0.5},{"window":"daily"}]}]}}}
            """));
        Assert.Equal([new("Gemini", 300, 100, null), new("Gemini", 10080, 72, new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc)), new("Others", 0, 50, null)], antigravity);
    }

    [Fact]
    public async Task LimitsAreOnlyReadWhenTheyAreOldAndSurviveAFailure()
    {
        var (now, asked) = (new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc), 0);
        var resets = now.AddMinutes(3);
        var gate = new TaskCompletionSource();
        Exception? fails = null;
        var limits = new UsageLimits(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
        {
            ["codex"] = async _ =>
            {
                asked++;
                await gate.Task;
                return fails == null ? [new("", 300, 50, resets)] : throw fails;
            }
        }) { Now = () => now };
        // Two that ask at the same time get one answer.
        var both = new[] { limits.ReadAsync("codex"), limits.ReadAsync("codex", again: true) };
        gate.SetResult();
        Assert.Same((await both[0]), await both[1]);
        await limits.ReadAsync("codex");
        Assert.Equal(1, asked);
        await limits.ReadAsync("codex", again: true);
        Assert.Equal(2, asked);
        // The window started again before the answer was old.
        (now, resets) = (now.AddMinutes(4), now.AddHours(5));
        await limits.ReadAsync("codex");
        Assert.Equal(3, asked);
        var read = now;
        now = now.AddMinutes(6);
        fails = new IOException("user@example.com");
        var kept = await limits.ReadAsync("codex");
        Assert.Equal((UsageLimits.Failed, read, 1), (kept.Problem, kept.Read, kept.Limits.Count));
        // Without a sign-in, the old numbers are about nobody.
        fails = new CodexAppServerException("chatgpt authentication required to read rate limits", refused: true);
        Assert.Same(kept, await limits.ReadAsync("codex"));
        now = now.AddMinutes(15);
        var gone = await limits.ReadAsync("codex");
        Assert.Equal((UsageLimits.NoLimits, 0), (gone.Problem, gone.Limits.Count));
        Assert.Equal(5, asked);
    }
}

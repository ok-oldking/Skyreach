using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Reading and using the manual resets of Codex accounts, only with a server that is made up.</summary>
public sealed class ManualResetTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-resets-");
    private readonly IDisposable _accounts;
    private readonly FakeResets _main = new(), _other = new();

    public ManualResetTests()
    {
        foreach (var name in new[] { ".codex", ".codex-other", ".codex-key" })
            File.WriteAllText(Path.Combine(_root.CreateSubdirectory(name).FullName, "config.toml"), name == ".codex-key" ? "model_provider = \"relay\"" : "");
        _accounts = CodexAccounts.UseForTest(_root.FullName, Path.Combine(_root.FullName, ".codex"));
    }

    public void Dispose()
    {
        _accounts.Dispose();
        _root.Delete(recursive: true);
    }

    private AgentTasks Tasks(TimeProvider? clock = null, Func<CodexAccount, Task<ICodexAppServer>>? connect = null) =>
        new((account, _) => connect?.Invoke(account) ?? Task.FromResult<ICodexAppServer>(account.IsDefault ? _main : _other), _root.CreateSubdirectory("state").FullName, clock ?? TimeProvider.System);
    private static UsageLimits Limits(AgentTasks tasks) => new((app, token) => tasks.CodexLimitsAsync(app, token), (app, token) => tasks.CodexResetsAsync(app, token));
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    [Fact]
    public void TheAnswerOfCodexTellsTheCountAndTheDetails()
    {
        // The live answer of an account without any.
        var none = ManualResets.Of(Json("""{"rateLimits":{},"rateLimitResetCredits":{"availableCount":0,"credits":null}}"""))!;
        Assert.Equal((0, 0), (none.Available, none.Known.Count));
        Assert.Null(ManualResets.Of(Json("""{"rateLimits":{}}""")));
        Assert.Null(ManualResets.Of(Json("""{"rateLimitResetCredits":null}""")));
        Assert.Null(ManualResets.Of(Json("""{"rateLimitResetCredits":{"availableCount":"many"}}""")));
        // Only the ones that can be used, also when the list is shorter than the count.
        var some = ManualResets.Of(Json("""
            {"rateLimitResetCredits":{"availableCount":5,"credits":[
              {"id":"a","status":"available","resetType":"codexRateLimits","grantedAt":1,"expiresAt":1800000000},
              {"id":"b","status":"redeemed","expiresAt":1800000000},{"id":"c","status":"redeeming","expiresAt":1800000000},{"id":"d","status":"unknown","expiresAt":1800000000},
              {"id":"e","status":"available","expiresAt":null}]}}
            """))!;
        Assert.Equal(5, some.Available);
        Assert.Equal([new("a", DateTimeOffset.FromUnixTimeSeconds(1800000000).UtcDateTime), new("e", null)], some.Known);
    }

    [Theory]
    [InlineData(2, 50, 50, null, false)] // Neither is used up.
    [InlineData(2, 0.4, 50, null, false)]
    [InlineData(2, 0, 50, null, true)]
    [InlineData(2, 50, 0, null, true)]
    [InlineData(0, 0, 0, 5d, false)] // There is none.
    [InlineData(2, 50, 50, 24d, true)]
    [InlineData(2, 50, 50, 24.1, false)]
    [InlineData(2, 50, 50, 0d, false)] // Expired.
    public void AResetIsWorthUsingWhenALimitIsUsedUpOrItExpiresSoon(int available, double left5Hours, double leftWeek, double? expiresIn, bool expected)
    {
        List<ManualReset> known = [new("never", null)];
        if (expiresIn is { } hours) known.Add(new("soon", Now.AddHours(hours)));
        var limits = new AgentLimits("codex", [new("", 300, left5Hours, Now.AddHours(1)), new("", 10080, leftWeek, Now.AddDays(2)), new("Other model", 300, 0, null)], Now) { ManualResets = new(available, known) };
        Assert.Equal(expected, limits.CanUseReset(Now));
        // Old numbers do not count, except for an attempt that the user confirmed before.
        Assert.False((limits with { Problem = UsageLimits.Failed }).CanUseReset(Now));
        Assert.Equal(expected, (limits with { Problem = UsageLimits.Failed }).CanUseReset(Now, retry: true));
        Assert.False((limits with { ManualResets = null }).CanUseReset(Now));
    }

    [Fact]
    public void AWindowThatStartedAgainIsNotUsedUpAndTheFirstToExpireComesFirst()
    {
        var limits = new AgentLimits("codex", [new("", 300, 0, Now.AddHours(1))], Now) { ManualResets = new(3, []) };
        Assert.True(limits.CanUseReset(Now));
        Assert.False(limits.CanUseReset(Now.AddHours(1)));
        var resets = new ManualResets(3, [new("late", Now.AddHours(20)), new("gone", Now.AddHours(-1)), new("first", Now.AddHours(3)), new("never", null)]);
        Assert.Equal("first", resets.Expiring(Now)?.Id);
        Assert.Equal("late", resets.Expiring(Now.AddHours(4))?.Id);
    }

    [Fact]
    public async Task EachAccountCarriesItsOwnCountAndDetailsAreOnlyReadWhenThereAreSome()
    {
        await using var tasks = Tasks();
        await using var limits = Limits(tasks);
        (_main.Available, _other.Available, _other.Credits) = (0, 3, [("x", "available", Now)]);
        Assert.Equal(0, (await limits.ReadAsync("codex")).ManualResets?.Available);
        Assert.Equal([false], _main.Reads);
        var other = (await limits.ReadAsync("codex@other")).ManualResets!;
        Assert.Equal((3, "x"), (other.Available, Assert.Single(other.Known).Id));
        Assert.Equal([false, true], _other.Reads);
        // An account with an API key is not asked.
        Assert.Null((await limits.ReadAsync("codex@key")).ManualResets);

        _main.Available = null;
        Assert.Null((await limits.ReadAsync("codex", again: true)).ManualResets);
        // Without details, the count and the limits stay.
        _other.NoDetails = true;
        var read = await limits.ReadAsync("codex@other", again: true);
        Assert.Equal(("", 3, 0, 2), (read.Problem, read.ManualResets!.Available, read.ManualResets.Known.Count, read.Limits.Count));
        // A failed read keeps what was known.
        _other.NoLimits = true;
        read = await limits.ReadAsync("codex@other", again: true);
        Assert.Equal((UsageLimits.Failed, 3), (read.Problem, read.ManualResets?.Available));
        // Reading never uses one.
        Assert.Empty(_main.Requests.Concat(_other.Requests));
    }

    [Theory]
    [InlineData("reset", ManualResetOutcome.Reset)]
    [InlineData("alreadyRedeemed", ManualResetOutcome.AlreadyRedeemed)]
    [InlineData("nothingToReset", ManualResetOutcome.NothingToReset)]
    [InlineData("noCredit", ManualResetOutcome.NoCredit)]
    [InlineData("somethingNew", ManualResetOutcome.Unknown)]
    [InlineData("", ManualResetOutcome.Unknown)]
    public async Task EveryAnswerIsToldAndOnlyTheChosenAccountIsAsked(string answer, ManualResetOutcome expected)
    {
        await using var tasks = Tasks();
        _other.Next.Enqueue(FakeResets.Says(answer));
        Assert.Equal(expected, await tasks.UseManualResetAsync("codex@other", "key", "credit"));
        Assert.Equal([("key", "credit")], _other.Requests);
        Assert.Empty(_main.Requests);
        // Without a choice, the provider chooses.
        Assert.Equal(ManualResetOutcome.Reset, await tasks.UseManualResetAsync("codex", "key 2", null));
        Assert.Equal([("key 2", null)], _main.Requests);
        Assert.Single(_other.Requests);
    }

    [Fact]
    public async Task ALostAnswerIsAskedForAgainWithTheSameKeyAndUsesOneReset()
    {
        await using var tasks = Tasks();
        _main.Next.Enqueue(FakeResets.UsesButFails());
        Assert.Equal(ManualResetOutcome.AlreadyRedeemed, await tasks.UseManualResetAsync("codex", "key", "credit"));
        Assert.Equal([("key", "credit"), ("key", "credit")], _main.Requests);
        Assert.Equal((1, 1), (_main.Available, _main.Spent.Count));
    }

    [Fact]
    public async Task ATimeoutIsTriedOnceMoreWithTheSameKeyAndThenUnknown()
    {
        var clock = new Impatient();
        await using var tasks = Tasks(clock);
        for (var i = 0; i < 2; i++)
            _main.Next.Enqueue(async (_, token) =>
            {
                clock.PassPatience();
                await Task.Delay(Timeout.Infinite, token);
                return "";
            });
        Assert.Equal(ManualResetOutcome.Unknown, await tasks.UseManualResetAsync("codex", "key", null).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal([("key", null), ("key", null)], _main.Requests);
    }

    [Theory]
    [InlineData(-32600, null, ManualResetOutcome.Refused, 1)] // Such as a missing sign-in. Codex asked nobody.
    [InlineData(-32601, null, ManualResetOutcome.Refused, 1)]
    [InlineData(-32603, -32603, ManualResetOutcome.Unknown, 2)] // Its own request timed out, or failed on the way.
    [InlineData(-32603, -32600, ManualResetOutcome.Unknown, 2)] // The refusal is only about the second request.
    public async Task AnErrorOnlyMeansThatNothingWasUsedWhenCodexAskedNobody(int first, int? second, ManualResetOutcome expected, int requests)
    {
        await using var tasks = Tasks();
        _main.Next.Enqueue(FakeResets.Fails(first));
        if (second != null) _main.Next.Enqueue(FakeResets.Fails(second));
        Assert.Equal(expected, await tasks.UseManualResetAsync("codex", "key", null));
        Assert.Equal(requests, _main.Requests.Count);
        Assert.Single(_main.Requests.Select(r => r.Key).Distinct());
    }

    [Fact]
    public async Task ARefusalAfterALostAnswerOnAnOpenConnectionIsUnknown()
    {
        await using var tasks = Tasks();
        // The connection is open already, so it repeats the request by itself.
        await tasks.CodexLimitsAsync("codex", CancellationToken.None);
        _main.Next.Enqueue(FakeResets.UsesButFails());
        _main.Next.Enqueue(FakeResets.Fails(-32600));
        Assert.Equal(ManualResetOutcome.Unknown, await tasks.UseManualResetAsync("codex", "key", null));
        Assert.Equal([("key", null), ("key", null)], _main.Requests);
        Assert.Single(_main.Spent);
    }

    [Fact]
    public async Task WithoutAConnectionNothingIsSent()
    {
        await using var tasks = Tasks(connect: _ => throw new CodexAppServerException("No Codex here"));
        Assert.Equal(ManualResetOutcome.NotSent, await tasks.UseManualResetAsync("codex", "key", null));
        Assert.Equal(ManualResetOutcome.NotSent, await tasks.UseManualResetAsync("codex@gone", "key", null));
        Assert.Empty(_main.Requests.Concat(_other.Requests));
    }

    [Fact]
    public async Task TheReadAfterwardsDoesNotReuseOneThatBeganBefore()
    {
        var (gate, reads) = (new TaskCompletionSource(), 0);
        var limits = new UsageLimits(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
        {
            ["codex"] = async _ =>
            {
                var read = Interlocked.Increment(ref reads);
                if (read == 1) await gate.Task;
                return read == 2 ? throw new IOException() : [new("", 300, read, null)];
            }
        });
        var before = limits.ReadAsync("codex");
        var after = limits.ReadAnewAsync("codex");
        Assert.False(after.IsCompleted);
        gate.SetResult();
        await before;
        Assert.Equal(UsageLimits.Failed, (await after).Problem);
        // The pause after a failure does not hold it up either.
        Assert.Equal(3d, Assert.Single((await limits.ReadAnewAsync("codex")).Limits).Left);
    }

    /// <summary>The time for a try is over when the test says so.</summary>
    private sealed class Impatient : TimeProvider
    {
        private readonly Lock _gate = new();
        private Action? _over;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != AgentTasks.ResetPatience) return base.CreateTimer(callback, state, dueTime, period);
            lock (_gate) _over = () => callback(state);
            return base.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        public void PassPatience()
        {
            lock (_gate) _over!();
        }
    }
}

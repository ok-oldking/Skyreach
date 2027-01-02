using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>What a card shows of the quota of each account, and in which order.</summary>
public sealed class AccountRankTests : QueuedAgents
{
    private static readonly string[] All = ["antigravity", "claude", Work, "codex", "dsh"];

    private async Task<string> DraftAsync(AgentTasks tasks, string app = "claude")
    {
        var id = await SendAsync(tasks, new { project = _project, app, message = "Work", summary = "Work", dispatch = "confirm" });
        await ReadAsync(tasks);
        return id;
    }

    private async Task ReadAsync(AgentTasks tasks)
    {
        foreach (var app in _quota.Keys) await tasks.UsageLimits!.ReadAsync(app);
    }

    private static string[] Order(AgentTasks.AccountQuota[] ranked) => [.. ranked.Select(r => r.App)];

    [Fact]
    public async Task EnoughComesBeforeTooLittleBeforeUnknownBeforeUsedUp()
    {
        Left("claude", 3); Left(Work, 70); Left("codex", 1); _quota["dsh"] = []; Left("antigravity", 40);
        await using var tasks = Tasks(Account("claude"), Account(Work), Account("dsh"), Account("antigravity"));
        var id = await DraftAsync(tasks);
        var asked = _asked.Count;
        var ranked = tasks.RankAccounts(id, All);
        Assert.Equal([Work, "antigravity", "claude", "dsh", "codex"], Order(ranked));
        Assert.Equal([70, 40, 3, null, 1], ranked.Select(r => r.Left));
        Assert.Equal([false, false, false, false, true], ranked.Select(r => r.IsUsedUp));
        Assert.Equal(_clock.Utc.AddMinutes(120), ranked[^1].Window!.Resets);
        // A card only looks at what is known. It never waits, and never changes the task.
        Assert.Equal(asked, _asked.Count);
        Assert.Equal("claude", View(tasks, id).App);
    }

    [Theory]
    [InlineData(80, 60, 120, 120)]
    [InlineData(30, 90, 120, 120)]
    // The quota that ends sooner can be worth more than a larger one.
    [InlineData(60, 70, 20, 280)]
    [InlineData(70, 60, 280, 20)]
    public async Task TheFirstOneIsTheOneThatSkyreachWouldChoose(int claude, int work, int claudeReset, int workReset)
    {
        Left("claude", claude, claudeReset); Left(Work, work, workReset);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        var id = await DraftAsync(tasks);
        var first = tasks.RankAccounts(id, ["claude", Work])[0].App;
        Assert.Equal(first, tasks.RankAccounts(id, [Work, "claude"])[0].App);
        tasks.PreferQuota = true;
        var sent = await SendAsync(tasks, new { project = _project, message = "Next", summary = "Next", dispatch = "confirm" });
        Assert.Equal(first, View(tasks, sent).App);
    }

    [Fact]
    public async Task AFailedReadingIsUnknownUnlessNothingWasLeftUntilAReset()
    {
        Left("claude", 50); Left(Work, 0);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        var id = await DraftAsync(tasks);
        (_quota["claude"], _quota[Work]) = ([], []);
        _clock.Advance(TimeSpan.FromMinutes(20));
        await ReadAsync(tasks);
        AgentTasks.AccountQuota[] Ranked() => tasks.RankAccounts(id, ["claude", Work]);
        Assert.Equal([("claude", null, false), (Work, 0d, true)], Ranked().Select(r => (r.App, r.Left, r.IsUsedUp)));
        // Its window has begun again, so nobody knows.
        _clock.Advance(TimeSpan.FromMinutes(101));
        Assert.All(Ranked(), r => Assert.Equal((null, false), (r.Left, r.IsUsedUp)));
        Left("claude", 20); Left(Work, 100);
        _clock.Advance(TimeSpan.FromMinutes(40));
        await ReadAsync(tasks);
        Assert.Equal([(Work, 90d), ("claude", 20d)], Ranked().Select(r => (r.App, r.Left!.Value)));
    }

    [Fact]
    public async Task NumbersStayUntilTheNextReadingButNotForLong()
    {
        Left("claude", 50);
        await using var tasks = Tasks(Account("claude"));
        var id = await DraftAsync(tasks);
        _clock.Advance(TimeSpan.FromMinutes(12));
        Assert.Equal(50, tasks.RankAccounts(id, ["claude"])[0].Left);
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Null(tasks.RankAccounts(id, ["claude"])[0].Left);
        Assert.Equal([null, null], tasks.RankAccounts("gone", ["claude", "codex"]).Select(r => r.Left));
    }
}

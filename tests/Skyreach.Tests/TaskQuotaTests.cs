using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class TaskQuotaTests : QueuedAgents
{
    private IDisposable OnlyDefaultCodex() => CodexAccounts.UseForTest(Folder("profile"), Folder("profile/.codex"));

    [Theory]
    [InlineData("comparable", "claude")]
    [InlineData("refill", Work)]
    [InlineData("reset", Work)]
    [InlineData("different effort", Work)]
    [InlineData("different token mix", Work)]
    [InlineData("partial", Work)]
    [InlineData("different workload", Work)]
    [InlineData("inconsistent", Work)]
    public async Task OnlyComparableWorkCanOutweighALargerPercentage(string scenario, string expected)
    {
        using var profile = OnlyDefaultCodex();
        var reset = _clock.Utc.AddDays(6);
        _quota["claude"] = [new("", 10080, 54, reset)];
        _quota[Work] = [new("", 10080, 70, reset)];
        var other = Account(Work);
        if (scenario == "different token mix") other.Usage = new(10, 90, 10);
        if (scenario == "partial") other.Usage = other.Usage with { AtLeast = true };
        await using var tasks = Tasks(Account("claude"), other);
        foreach (var app in new[] { "claude", Work })
        {
            tasks.Choose(app, new("model-a", "high"));
            await tasks.UsageLimits!.ReadAsync(app);
            for (var n = 1; n <= 2; n++)
            {
                var id = await SendAsync(tasks, new { project = _project, app, message = $"Example {app} {n}", dispatch = "immediate" });
                var run = await RunAsync(app == Work ? n + 2 : n);
                _clock.Advance(TimeSpan.FromMinutes(2));
                run.Finish();
                await UntilAsync(() => View(tasks, id).Ended != null);
                double left = app == Work ? 70 - 6 * n : 54 - 2 * n;
                if (app == "claude" && scenario == "inconsistent" && n == 1) left = 53;
                _quota[app] = [new("", 10080, left, reset)];
                await tasks.UsageLimits.ReadAsync(app, again: true);
            }
        }
        if (scenario == "different effort") tasks.Choose("claude", new("model-a", "low"));
        if (scenario == "refill") _quota["claude"] = [new("", 10080, 51, reset)];
        if (scenario == "reset") _quota["claude"] = [new("", 10080, 50, reset.AddDays(1))];
        await tasks.UsageLimits!.ReadAsync("claude", again: true);
        var draft = View(tasks, await SendAsync(tasks, new { project = _project, message = "Compare", dispatch = "confirm",
            workload = scenario == "different workload" ? "medium" : "small" }));
        Assert.Equal(expected, draft.App);
        if (scenario == "comparable") Assert.Contains("25 similar tasks", draft.Selection);
        else Assert.DoesNotContain("measured", draft.Selection);
    }

    [Fact]
    public async Task ProposalUsesTheRequestedModelAndKeepsAnEmptyWindowBinding()
    {
        using var profile = OnlyDefaultCodex();
        _quota["claude"] = [new("", 300, 99, null), new("model-b", 10080, 0, null)];
        _quota[Work] = [new("", 300, 42, null), new("model-b", 10080, 79, null)];
        var primary = Account("claude");
        var other = Account(Work);
        primary.Model = other.Model = "model-b";
        await using var tasks = Tasks(primary, other);
        tasks.Choose("claude", new("model-a"));
        var id = await SendAsync(tasks, new { project = _project, message = "Scoped", model = "model-b", dispatch = "confirm" });
        Assert.Equal(Work, View(tasks, id).App);
        Assert.Contains("0% below estimated", View(tasks, id).Selection);
        Assert.Equal(new ModelChoice("model-a"), tasks.Choice("claude"));
    }

    [Fact]
    public async Task PassingOneResetDoesNotReleaseAnExhaustedSiblingWithNoResetTime()
    {
        using var profile = OnlyDefaultCodex();
        _quota["codex"] = [new("", 10080, 99, _clock.Utc), new("", 300, 0, null)];
        Left("claude", 0);
        await using var tasks = Tasks(Account("claude"));
        var result = await Call(tasks, AgentTools.Send, new { project = _project, message = "No refill", dispatch = "confirm" });
        Assert.True(result.Error, result.Text);
        Assert.Contains("Last known quota insufficient", result.Text);
        Assert.Empty(tasks.Snapshot());
    }

    [Theory]
    [InlineData(60, 48, 2, 8, 6)]
    [InlineData(60, 48, 10, 2, 6)]
    [InlineData(60, 48, 2, 2, 24)]
    public void WorkAndWasteRespectBothWindows(int shortLeft, int weeklyLeft, int shortCost, int weeklyCost, int work)
    {
        var now = _clock.Utc;
        var shortLimit = new UsageLimit("", 300, shortLeft, now.AddMinutes(10));
        var week = new UsageLimit("", 10080, weeklyLeft, now.AddDays(6));
        var costs = new Dictionary<UsageLimit, double> { [shortLimit] = shortCost, [week] = weeklyCost };
        var budget = AgentTasks.Remaining(new("codex", [shortLimit, week], now), "", now, 15, costs: costs);
        Assert.Equal(work, budget.Work);
        Assert.InRange(budget.Priority, 0.01, work / 10d);
        Assert.Equal(shortLimit, budget.Expiring);
    }

    [Theory]
    [InlineData(0, 79)]
    [InlineData(42, 1)]
    [InlineData(12, 79)]
    [InlineData(42, 14)]
    public void NeitherMeasuredCapacityNorANoticeRelaxesAdmission(int shortLeft, int weeklyLeft)
    {
        var now = _clock.Utc;
        var shortLimit = new UsageLimit("", 300, shortLeft, now.AddHours(3));
        var week = new UsageLimit("", 10080, weeklyLeft, now.AddDays(6));
        var notice = new GlobalReset(now.AddMinutes(1), GlobalResets.Site, GlobalResets.Url);
        var budget = AgentTasks.Remaining(new("codex", [shortLimit, week], now), "", now, 15, notice,
            new Dictionary<UsageLimit, double> { [shortLimit] = 1, [week] = 1 });
        Assert.Equal(shortLeft < 15 ? shortLimit : week, budget.Short);
        Assert.Equal(budget.Short!.Resets, budget.Until);
        Assert.Null(budget.Possible);
    }

    [Fact]
    public async Task RankingSharesOnlyFreshNoticesWithTheDisplayAndConfirmedWasteComesFirst()
    {
        using var profile = OnlyDefaultCodex();
        var site = new ResetSite(ResetSite.At(_clock.Utc.AddMinutes(1086)));
        var notices = new GlobalResets(new HttpClient(site)) { Now = () => _clock.Utc };
        _quota["codex"] = [new("", 10080, 70, _clock.Utc.AddDays(6))];
        _quota["claude"] = [new("", 10080, 80, _clock.Utc.AddDays(6))];
        await using var tasks = Tasks(Account("claude"));
        tasks.AnnouncedReset = notices.Known;
        async Task<AgentTaskView> Propose(string message) => View(tasks, await SendAsync(tasks,
            new { project = _project, message, dispatch = "confirm" }));
        Assert.Equal("claude", (await Propose("No notice")).App);
        Assert.Empty(site.Requests);
        var notice = await notices.ReadAsync("codex");
        var draft = await Propose("Tentative");
        Assert.Equal("codex", draft.App);
        Assert.Contains("Possible earlier global reset", draft.Selection);
        Assert.Contains(GlobalResets.Site, draft.Selection);
        Assert.DoesNotContain("resets in", draft.Selection);
        var now = _clock.Utc;
        var own = new UsageLimit("", 10080, 40, now.AddMinutes(90));
        Assert.Null(AgentTasks.Remaining(new("codex", [own], now), "", now, 8, notice).Possible);
        Assert.Null(AgentTasks.Remaining(new("claude", _quota["claude"], now), "", now, 8, notice).Possible);
        _quota["claude"] = [own];
        await tasks.UsageLimits!.ReadAsync("claude", again: true);
        Assert.Equal("claude", (await Propose("Confirmed")).App);
        _clock.Advance(TimeSpan.FromMinutes(6));
        _quota["claude"] = [own with { Left = 80, Resets = now.AddDays(6) }];
        Assert.Equal("claude", (await Propose("Stale")).App);
        Assert.Single(site.Requests);
    }

    [Fact]
    public async Task AnAdditionInheritsTheProviderAndItsWorkloadReachesTheQueue()
    {
        using var profile = OnlyDefaultCodex();
        Left("codex", 99); Left("claude", 0); Left(Work, 0);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        await SendAsync(tasks, new { project = _project, app = "claude", message = "Busy", dispatch = "immediate" });
        var first = await RunAsync(1);
        var id = await SendAsync(tasks, new { project = _project, app = "claude", message = "Original", dispatch = "immediate" });
        var result = await Call(tasks, AgentTools.Send, new { project = _project, message = "Additional", dispatch = "immediate",
            group_into = id, workload = "large", reason = "Shared code", acceptance = "Pass tests" });
        Assert.False(result.Error, result.Text);
        Assert.Contains("inherited", result.Text);
        Assert.Empty(_asked);
        Assert.Equal(2, View(tasks, id).Requirements.Count);
        Assert.Equal(2, View(tasks, id).Position);
        Left("claude", 8); Left(Work, 42);
        first.Finish();
        Assert.Equal(Work, (await RunAsync(2)).App);
        Assert.Contains("8% below estimated 15%", View(tasks, id).Selection);
        Assert.Contains("inherit", View(tasks, id).Selection);
        Assert.DoesNotContain("codex", _asked);
    }

    [Fact]
    public async Task IncompatibleAdditionGetsItsOwnRankingAndLeavesTheNamedProviderAlone()
    {
        using var profile = OnlyDefaultCodex();
        Left("codex", 99); Left("claude", 0);
        await using var tasks = Tasks(Account("claude"));
        var id = await SendAsync(tasks, new { project = _project, app = "claude", message = "Original", dispatch = "confirm" });
        Assert.Contains("Your choice", View(tasks, id).Selection);
        var separate = await SendAsync(tasks, new { project = _project, message = "Separate", dispatch = "buffered",
            group_into = id, reason = "Same code", acceptance = "Run tests" });
        Assert.NotEqual(id, separate);
        Assert.Equal("claude", View(tasks, id).App);
        Assert.Equal("codex", View(tasks, separate).App);
        Assert.Contains("99%", View(tasks, separate).Selection);
        Assert.DoesNotContain("inherit", View(tasks, separate).Selection);
    }
}

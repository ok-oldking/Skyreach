using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class SingleAgentTests : QueuedAgents
{
    private static AgentRoster Only(string app) => AgentRoster.From([(app, AgentReadiness.Ready)]);

    [Fact]
    public async Task DiscoveryCountsAccountsAndNeverTreatsAnEmptyWindowAsRemoval()
    {
        Left("claude", 35); Left(Work, 80); Left("codex", 100);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        tasks.UpdateAccounts(AgentRoster.From([("codex", AgentReadiness.Missing), ("claude", AgentReadiness.SignedOut)]));
        var empty = await Call(tasks, AgentTools.Send, new { project = _project, message = "Plan", dispatch = "confirm" });
        Assert.True(empty.Error);
        Assert.Contains("sign in", empty.Text);
        Assert.Empty(_asked);

        tasks.UpdateAccounts(Only("claude"));
        var draft = await Call(tasks, AgentTools.Send, new { project = _project, message = "Plan", dispatch = "confirm" });
        Assert.False(draft.Error, draft.Text);
        Assert.DoesNotContain("selection_reason", draft.Text);
        Assert.DoesNotContain("Claude Code", draft.Text);
        var first = Assert.Single(tasks.Snapshot());
        Assert.True(first.CanSend);
        Assert.Empty(tasks.TargetsForDraft(first.Id)!.Choices);
        Assert.Equal(("claude", ""), (first.App, first.Selection));
        Assert.Empty(_asked);

        tasks.UpdateAccounts(AgentRoster.From([("claude", AgentReadiness.Ready), (Work, AgentReadiness.Ready)]));
        Assert.Equal(Work, Assert.Single(tasks.TargetsForDraft(first.Id)!.Choices).App);
        var ranked = View(tasks, await SendAsync(tasks, new { project = _project, message = "Review", dispatch = "confirm" }));
        Assert.Equal(Work, ranked.App);
        Assert.Contains("80%", ranked.Selection);
        Assert.Equal(new[] { "claude", Work }, _asked.Order());
        Left(Work, 0);
        await tasks.UsageLimits!.ReadAsync(Work, again: true);
        var limited = View(tasks, await SendAsync(tasks, new { project = _project, message = "Inspect", dispatch = "confirm" }));
        Assert.Equal("claude", limited.App);
        Assert.NotEmpty(limited.Selection);
        tasks.UpdateAccounts(Only("claude"));
        Assert.Empty(View(tasks, limited.Id).Selection);
        Assert.Equal(Work, View(tasks, ranked.Id).App);
        Assert.Empty(_runs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueuedDirectRouteDoesNotReadQuotaUntilAnActualLimit(bool preferQuota)
    {
        Left("claude", 90); Left(Work, 50); Left("codex", 100);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        tasks.PreferQuota = preferQuota;
        tasks.UpdateAccounts(Only(Work));
        var notices = new System.Collections.Concurrent.ConcurrentQueue<TaskNotice>();
        tasks.TaskNotice += notices.Enqueue;
        await SendAsync(tasks, new { project = _project, message = "First", dispatch = "immediate" });
        var first = await RunAsync(1);
        var id = await SendAsync(tasks, new { project = _project, message = "Second", dispatch = "immediate" });
        Assert.Equal((AgentTaskStage.Queued, Work, ""), (View(tasks, id).Stage, View(tasks, id).App, View(tasks, id).Selection));
        first.Finish();
        var second = await RunAsync(2);
        Assert.Equal(Work, second.App);
        Assert.Empty(_asked);
        Left(Work, 0, 60);
        second.Fail("You've hit your session limit. Resets in 1h.", new(false, "rate_limit", Settled: true, Untouched: true), sent: false);
        await UntilAsync(() => notices.Any(n => n.Kind == TaskNoticeKind.WaitingForReset));
        var waiting = View(tasks, id);
        Assert.NotNull(waiting.ResumeAt);
        Assert.False(waiting.CanSwitchAtLimit);
        Assert.Empty(waiting.SwitchOffers);
        Assert.Empty(Assert.Single(notices).Alternatives);
        Assert.Equal([Work], _asked);
    }

    [Fact]
    public async Task KnownExhaustionAndProjectRestrictionsDoNotTriggerFallback()
    {
        Left("claude", 0); Left(Work, 90);
        var account = Account("claude");
        await using var tasks = Tasks(account, Account(Work));
        tasks.UpdateAccounts(Only("claude"));
        await tasks.UsageLimits!.ReadAsync("claude");
        var request = new { project = _project, message = "Review", dispatch = "confirm" };
        var exhausted = await Call(tasks, AgentTools.Send, request);
        Assert.True(exhausted.Error);
        Assert.Contains("Quota exhausted", exhausted.Text);
        _clock.Advance(TimeSpan.FromHours(3));
        account.Problem = "Cannot start in this project";
        var blocked = await Call(tasks, AgentTools.Send, request);
        Assert.True(blocked.Error);
        Assert.Equal(account.Problem, blocked.Text);
        Assert.Equal(["claude"], _asked);
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task AnUnavailableAccountStillCountsAndDoesNotReceiveWork()
    {
        Left("claude", 90);
        await using var tasks = Tasks(Account("claude"));
        tasks.UpdateAccounts(AgentRoster.From([("claude", AgentReadiness.Unusable), ("codex", AgentReadiness.Missing)]));
        var result = await Call(tasks, AgentTools.Send, new { project = _project, message = "Review", dispatch = "confirm" });
        Assert.True(result.Error);
        Assert.Contains("Unavailable", result.Text);
        Assert.Empty(_asked);
        tasks.UpdateAccounts(AgentRoster.From([("claude", AgentReadiness.Unusable), (Work, AgentReadiness.Ready)]));
        Assert.True(tasks.Roster.Multiple);
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task QueuedWorkWaitsForAKnownResetWithoutStartingOrSeekingAlternatives()
    {
        Left("claude", 80); Left(Work, 50);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        tasks.UpdateAccounts(Only("claude"));
        await SendAsync(tasks, new { project = _project, message = "First", dispatch = "immediate" });
        var first = await RunAsync(1);
        var id = await SendAsync(tasks, new { project = _project, message = "Second", dispatch = "immediate" });
        Left("claude", 0, 60);
        await tasks.UsageLimits!.ReadAsync("claude");
        first.Finish();
        await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.WaitsForReset);
        Assert.Equal(_clock.Utc.AddMinutes(62), View(tasks, id).ResumeAt);
        Assert.All(_asked, app => Assert.Equal("claude", app));
        Assert.Single(_runs);
    }

    [Fact]
    public async Task AProjectCanStartOnTheOnlyAccountWithoutRegisteringWithCodex()
    {
        Left(Work, 90);
        await using var tasks = Tasks(Account(Work));
        tasks.UpdateAccounts(Only(Work));
        var parent = Folder("projects");
        var created = await Call(tasks, AgentTools.Create, new { name = "new-project", parent });
        Assert.False(created.Error, created.Text);
        var project = Path.Combine(parent, "new-project");
        var id = await SendAsync(tasks, new { project, message = "Plan", dispatch = "confirm" });
        Assert.Equal(Work, View(tasks, id).App);
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task ExplicitTargetsAndExistingChatsRetainTheirAccount()
    {
        Left("claude", 80); Left(Work, 90);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        tasks.UpdateAccounts(Only(Work));
        var named = await SendAsync(tasks, new { project = _project, message = "Explicit", app = "claude", dispatch = "confirm" });
        var chat = await SendAsync(tasks, new { chat = "claude-0", message = "Continue", dispatch = "confirm" });
        Assert.Equal("claude", View(tasks, named).App);
        Assert.Equal(("claude", "claude-0"), (View(tasks, chat).App, View(tasks, chat).ChatId));
        Assert.Empty(_asked);
    }
}

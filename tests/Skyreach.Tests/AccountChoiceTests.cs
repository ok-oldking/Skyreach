using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Which account a task gets: when it is sent, and for a Claude task in the queue when its turn comes.</summary>
public sealed class AccountChoiceTests : QueuedAgents
{
    private static readonly TurnFailure AtStart = new(false, "rate_limit", Settled: true, Untouched: true);
    private const string Limit = "You've hit your session limit. Resets in 2h.";

    private Task<string> Edit(AgentTasks tasks, string message, string app = "claude") =>
        SendAsync(tasks, new { project = _project, app, message, summary = message, dispatch = "immediate" });

    /// <summary>Another task holds the queue, so what is sent next has to wait.</summary>
    private async Task<Run> OccupyAsync(AgentTasks tasks)
    {
        await Edit(tasks, "First");
        return await RunAsync(1);
    }

    /// <summary>Longer than a reading of the quota counts as current.</summary>
    private void Later() => _clock.Advance(TimeSpan.FromMinutes(3));

    [Theory]
    [InlineData("claude@work", "claude")]
    [InlineData("claude", "claude@work")]
    public async Task AQueuedTaskGetsAnAccountWithQuotaWhenItsTurnComes(string set, string other)
    {
        Left("claude", 80); Left(Work, 80); Left("codex", 100);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        tasks.Choose(set, new("model-a", "high"));
        tasks.Choose(other, new("model-a", "low"));
        var first = await OccupyAsync(tasks);
        var id = await Edit(tasks, "Second", set);
        var last = await Edit(tasks, "Third", set);
        var queued = View(tasks, id);
        Assert.Equal((AgentTaskStage.Queued, "Claude Code", 2), (queued.Stage, queued.AppName, queued.Position));
        Assert.Contains("chosen when the task starts", queued.Selection);
        Assert.Contains("chosen when the task starts", (await Call(tasks, AgentTools.Status, new { id })).Text);

        // The account had quota when the task was sent, and has none now.
        Later();
        Left(set, 2); Left(other, 60);
        first.Finish();
        var run = await RunAsync(2);
        Assert.Equal((other, true, "Second", "model-a/high"), (run.App, run.New, run.Message, run.Model));
        var started = View(tasks, id);
        Assert.Equal((other, 1), (started.App, started.Position));
        Assert.Contains("60%", started.Selection);
        Assert.Contains("below estimated", started.Selection);
        Assert.Equal((AgentTaskStage.Queued, 2), (View(tasks, last).Stage, View(tasks, last).Position));
        // Work that has begun stays where it is.
        Left(other, 0);
        run.Fail("You've hit your session limit. Resets in 2h.", AtStart with { Untouched = false });
        await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.WaitsForReset);
        Assert.Equal((other, run.Chat), (View(tasks, id).App, View(tasks, id).ChatId));
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task EvenARecentReadingCanPredateThePreviousTaskUsingUpItsQuota()
    {
        Left("claude", 90); Left(Work, 50);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        tasks.Choose(Work, new("model-a", "low"));
        var first = await OccupyAsync(tasks);
        var id = await SendAsync(tasks, new { project = _project, app = "claude", message = "Second", summary = "Second", dispatch = "immediate",
            acceptance = "Preserve the selection", model = "model-a", workload = "medium" });
        var requirements = View(tasks, id).Requirements;
        Assert.Single(requirements);
        await tasks.UsageLimits!.ReadAsync("claude");
        Left("claude", 6);
        first.Finish();
        var run = await RunAsync(2);
        Assert.Equal((Work, "model-a/"), (run.App, run.Model));
        Assert.Equal(new ModelChoice("model-a", "low"), tasks.Choice(Work));
        var started = View(tasks, id);
        Assert.Equal(requirements, started.Requirements);
        Assert.Contains("6% below estimated 8%", started.Selection);
        Assert.Equal(2, _asked.Count(a => a == "claude"));
    }

    [Fact]
    public async Task ASingleQueuedAccountWaitsWithoutSendingWhenItCannotCoverTheTask()
    {
        Left("claude", 90);
        await using var tasks = Tasks(Account("claude"));
        var first = await OccupyAsync(tasks);
        var id = await Edit(tasks, "Second");
        Left("claude", 0, 60);
        first.Finish();
        await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.WaitsForReset);
        Assert.Equal(_clock.Utc.AddMinutes(62), View(tasks, id).ResumeAt);
        Assert.Single(_runs);
    }

    [Theory]
    [InlineData("card")]
    [InlineData("words")]
    public async Task AQueuedTaskThatWaitsForQuotaCanGoToAnotherAccountAtOnce(string way)
    {
        Left("claude", 90); Left(Work, 90);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        var first = await OccupyAsync(tasks);
        var id = await Edit(tasks, "Second");
        Left("claude", 0, 60); Left(Work, 0, 90);
        Later();
        first.Finish();
        await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.WaitsForReset);
        var waiting = View(tasks, id);
        Assert.Equal(("claude", true), (waiting.App, waiting.CanEditQueue));
        if (way == "card") Assert.Null(tasks.SaveAssignment(waiting, Work, new("model-a", "high"), picked: true));
        else
        {
            var changed = await Call(tasks, AgentTools.Steer, new { id, app = Work, model = "model-a", effort = "high" });
            Assert.False(changed.Error, changed.Text);
        }
        _clock.Advance(TimeSpan.FromSeconds(20));
        tasks.CheckResumes();
        _clock.Advance(TimeSpan.FromSeconds(20));
        tasks.CheckResumes();
        // The user's choice counts, whatever the quota says.
        var run = await RunAsync(2);
        Assert.Equal((Work, true, "Second", "model-a/high"), (run.App, run.New, run.Message, run.Model));
        tasks.CheckResumes();
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task AnAccountThatTheUserNamesForAQueuedTaskIsNotReplacedByQuota()
    {
        Left("claude", 90); Left(Work, 90);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        var first = await OccupyAsync(tasks);
        var id = await Edit(tasks, "Second");
        Assert.Equal("Claude Code", View(tasks, id).AppName);
        Assert.False((await Call(tasks, AgentTools.Steer, new { id, app = Work })).Error);
        Assert.Equal((Work, 2), (View(tasks, id).App, View(tasks, id).Position));
        Assert.DoesNotContain("chosen when the task starts", View(tasks, id).Selection);
        Later();
        Left(Work, 20); Left("claude", 95);
        first.Finish();
        Assert.Equal(Work, (await RunAsync(2)).App);
    }

    [Fact]
    public async Task APickerChoiceSurvivesTheQueueAndUsesTheSelectedAccountsModel()
    {
        Left("claude", 95); Left(Work, 80);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        tasks.Choose(Work, new("model-a", "low"));
        var first = await OccupyAsync(tasks);
        var id = await SendAsync(tasks, new { project = _project, app = "claude", message = "Second", dispatch = "confirm" });
        Assert.True(tasks.ChangeDraftModel(id, "claude", new("model-a", "high")));
        Assert.True(tasks.ChangeDraftAgent(id, Work));
        Assert.True(await tasks.SendDraftAsync(id));
        Assert.Equal(AgentTaskStage.Queued, View(tasks, id).Stage);
        Later();
        Left(Work, 2);
        first.Finish();
        var run = await RunAsync(2);
        Assert.Equal((Work, true, "Second", "model-a/low"), (run.App, run.New, run.Message, run.Model));
        run.Finish();
    }

    [Fact]
    public async Task ANamedAccountStaysWhenItHasEnoughOrWhenItsTaskDoesNotWait()
    {
        Left("claude", 95); Left(Work, 40);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        var first = await OccupyAsync(tasks);
        var id = await Edit(tasks, "Second", Work);
        first.Finish();
        var run = await RunAsync(2);
        Assert.Equal(Work, run.App);
        Assert.Contains("40%", View(tasks, id).Selection);
        run.Finish();
        await UntilAsync(() => View(tasks, id).Ended != null);
        // Nothing is in its way, so this is what the user asked for right now.
        Later();
        Left(Work, 0);
        await Edit(tasks, "Third", Work);
        Assert.Equal(Work, (await RunAsync(3)).App);
    }

    [Fact]
    public async Task ALimitRightAtTheStartMovesTheTaskOnceAndKeepsItsPlace()
    {
        Left("claude", 50); Left(Work, 90);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        var first = await OccupyAsync(tasks);
        var id = await Edit(tasks, "Second", Work);
        var last = await Edit(tasks, "Third", Work);
        first.Finish();
        var refused = await RunAsync(2);
        Assert.Equal(Work, refused.App);
        refused.Fail(Limit, AtStart);
        var run = await RunAsync(3);
        Assert.Equal(("claude", true, "Second"), (run.App, run.New, run.Message));
        var moved = View(tasks, id);
        Assert.Equal(("claude", run.Chat, 1), (moved.App, moved.ChatId, moved.Position));
        Assert.Contains("Claude Code (work) hit its limit before any work was done", moved.Selection);
        Assert.Equal(AgentTaskStage.Queued, View(tasks, last).Stage);
        // Both accounts have refused it now, so it waits instead of going back.
        run.Fail("You've hit your session limit. Resets in 3h.", AtStart);
        await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.WaitsForReset);
        var waiting = View(tasks, id);
        Assert.Equal((Work, _clock.Utc.AddMinutes(122), 1), (waiting.App, waiting.ResumeAt, waiting.Position));
        Assert.Contains("resets first", waiting.Selection);
        Assert.Equal([View(tasks, last).Summary], waiting.QuotaBlocks);
        Assert.True(tasks.SetQueuePaused(waiting.ProjectKey, true));
        Assert.Single(View(tasks, id).QuotaBlocks);
        Assert.True(await tasks.StopTaskAsync(last));
        await UntilAsync(() => View(tasks, id).QuotaBlocks.Length == 0);
        tasks.Snapshot(out var pauses);
        Assert.Contains(waiting.ProjectKey, pauses.Keys);
        Assert.Equal(3, _runs.Count);
    }

    [Fact]
    public async Task ARefusalWithoutAResetCanWaitForAnotherAccountsKnownReset()
    {
        Left("claude", 0, 40); Left(Work, 90);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        var first = await OccupyAsync(tasks);
        var id = await Edit(tasks, "Second", Work);
        first.Finish();
        (await RunAsync(2)).Fail("Claude Code usage limit.", AtStart);
        await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.WaitsForReset);
        Assert.Equal(_clock.Utc.AddMinutes(42), View(tasks, id).ResumeAt);
        Assert.Equal(2, _runs.Count);
        Left("claude", 80); Left(Work, 0);
        _clock.Advance(TimeSpan.FromMinutes(43));
        tasks.CheckResumes();
        _clock.Advance(TimeSpan.FromSeconds(20));
        tasks.CheckResumes();
        var resumed = await RunAsync(3);
        Assert.Equal(("claude", true, "Second"), (resumed.App, resumed.New, resumed.Message));
    }

    [Theory]
    [InlineData("work")]
    [InlineData("unknown")]
    [InlineData("background")]
    public async Task ALimitAfterWorkOrWithoutEvidenceNeverMovesTheTask(string state)
    {
        Left("claude", 50); Left(Work, 90);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        var first = await OccupyAsync(tasks);
        var id = await Edit(tasks, "Second", Work);
        first.Finish();
        (await RunAsync(2)).Fail(Limit, state switch
        {
            "work" => AtStart with { Untouched = false },
            "background" => AtStart with { Settled = false },
            _ => null
        });
        await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.WaitsForReset);
        Assert.Equal((Work, 2), (View(tasks, id).App, _runs.Count));
    }

    [Fact]
    public async Task WithoutQuotaAnywhereItWaitsForTheFirstResetAlsoAfterARestart()
    {
        Left("claude", 90, 200); Left(Work, 90, 90); Left("codex", 100);
        string id;
        await using (var tasks = Tasks(Account("claude"), Account(Work)))
        {
            var first = await OccupyAsync(tasks);
            id = await Edit(tasks, "Second");
            Later();
            Left("claude", 1, 200); Left(Work, 0, 90);
            var reset = _clock.Utc.AddMinutes(90);
            first.Finish();
            await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.WaitsForReset);
            var waiting = View(tasks, id);
            Assert.Equal((Work, "", reset.AddMinutes(2), true), (waiting.App, waiting.ChatId, waiting.ResumeAt, waiting.NeverSent));
            Assert.Single(_runs);
        }
        await using var after = Tasks(Account("claude"), Account(Work));
        after.Start();
        // By then the other one has quota again as well, and more of it.
        _clock.Advance(TimeSpan.FromMinutes(93));
        Left("claude", 95); Left(Work, 30);
        after.CheckResumes();
        _clock.Advance(TimeSpan.FromSeconds(20));
        after.CheckResumes();
        var run = await RunAsync(2);
        Assert.Equal(("claude", true, "Second"), (run.App, run.New, run.Message));
        run.Finish();
        await UntilAsync(() => after.Snapshot().First(t => t.Summary == "Second").Stage == AgentTaskStage.Completed);
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task TheUserCanStillStopItOrTurnTheChoiceOff()
    {
        Left("claude", 80); Left(Work, 0);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        tasks.PreferQuota = false;
        var first = await OccupyAsync(tasks);
        var stopped = await Edit(tasks, "Second", Work);
        var id = await Edit(tasks, "Third", Work);
        Assert.Equal("Claude Code (work)", View(tasks, id).AppName);
        Assert.True(await tasks.StopTaskAsync(stopped));
        first.Finish();
        Assert.Equal((Work, "Third"), ((await RunAsync(2)) is var run ? run.App : "", run.Message));
    }

    // Automatic selection for a new task

    private int _proposed;
    private async Task<AgentTaskView> ProposeAsync(AgentTasks tasks, string app = "", string dispatch = "buffered") =>
        View(tasks, await SendAsync(tasks, new { project = _project, app, message = $"Review {++_proposed}", summary = "Review", dispatch }));

    private IDisposable NoOtherCodex() => CodexAccounts.UseForTest(Folder("profile"), Folder("profile/.codex"));

    [Fact]
    public async Task EveryClaudeAccountTakesPartWithItsOwnQuota()
    {
        using var _ = NoOtherCodex();
        Left("codex", 30); Left("claude", 50); Left(Work, 90);
        var agents = new[] { Account("claude"), Account(Work) };
        await using var tasks = Tasks(agents);
        var draft = await ProposeAsync(tasks);
        Assert.Equal(Work, draft.App);
        Assert.Equal(["claude", Work, "codex"], _asked.Order());
        Assert.Equal("Claude Code (work)", draft.AppName);
        Assert.Contains("90%", draft.Selection);
        // A choice of the user is not looked at again.
        Assert.Equal("claude", (await ProposeAsync(tasks, "claude")).App);
        // Another reset window decides as well: what would expire soon goes first.
        Later();
        _quota["claude"] = [new("", 300, 60, _clock.Utc.AddMinutes(20))];
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal("claude", (await ProposeAsync(tasks)).App);
        // Without a reading or a sign-in, an account cannot win over one that is known.
        _clock.Advance(TimeSpan.FromMinutes(6));
        Left("claude", 50); _quota[Work] = [];
        Assert.Equal("claude", (await ProposeAsync(tasks)).App);
        agents[1].Problem = "Not signed in";
        Assert.Equal("claude", (await ProposeAsync(tasks)).App);
    }

    [Fact]
    public async Task ALittleQuotaThatResetsInDaysIsNotLikelyToGoUnused()
    {
        var profile = Folder("profile");
        foreach (var (id, config) in new[] { ("personal", ""), ("zhongzhuan", "model_provider = \"zhongzhuan\"\n[model_providers.zhongzhuan]\nname = \"zhongzhuan\"\nbase_url = \"https://example.invalid\"\n") })
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(profile, ".codex-" + id)).FullName, "config.toml"), config);
        using var _ = CodexAccounts.UseForTest(profile, Path.Combine(profile, ".codex"));
        Left("codex", 2); Left("codex@personal", 0);
        // Enough for the task, and used too fast for anything of it to expire.
        void Claude() => _quota["claude"] = [new("", 300, 30, _clock.Utc.AddMinutes(120)), new("", 10080, 40, _clock.Utc.AddDays(5))];
        Claude();
        void Antigravity(double left) => _quota["antigravity"] = [new("Gemini Models", 300, 100, null), new("Gemini Models", 10080, left, new DateTime(2026, 12, 31, 13, 0, 0, DateTimeKind.Utc).AddMinutes(6354 + 6))];
        Antigravity(4.4);
        await using var tasks = Tasks(Account("claude"), Account("antigravity"));
        // Two equal readings some minutes apart looked as if nothing would be used for days.
        await tasks.UsageLimits!.ReadAsync("antigravity");
        _clock.Advance(TimeSpan.FromMinutes(6));
        Claude();
        var draft = await ProposeAsync(tasks);
        Assert.Equal("claude", draft.App);
        Assert.Contains("antigravity: Quota 4.4% below estimated 8%", draft.Selection);
        Assert.Contains("5h quota 2% below estimated 8%", draft.Selection);
        Assert.Contains("5h quota 0% below estimated 8%", draft.Selection);
        Assert.Contains("Codex (zhongzhuan): Quota unknown", draft.Selection);
        Assert.DoesNotContain("Quota likely to go unused", draft.Selection);
        Assert.DoesNotContain("4.4% left", draft.Selection);
        // Also where the task needs less than that, it gives no reason to prefer the account.
        var read = await tasks.UsageLimits.ReadAsync("antigravity");
        Assert.NotNull(read.Previous);
        var budget = AgentTasks.Remaining(read, "", _clock.Utc, 3);
        Assert.Equal((4.4, 0d, null, null), (budget.Left, budget.Priority, budget.Expiring, budget.Short));
    }
}

using System.Collections.Concurrent;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>A task that waits for a usage limit offers who could do it instead. Only the user switches it, and without an answer it waits and goes on as before.</summary>
public sealed class LimitOfferTests : QueuedAgents
{
    private const string Other = "antigravity";
    private readonly IDisposable _noOtherCodex;
    private readonly ConcurrentQueue<TaskNotice> _notices = new();

    public LimitOfferTests()
    {
        _noOtherCodex = CodexAccounts.UseForTest(Folder("profile"), Folder("profile/.codex"));
        Left("claude", 90); Left(Other, 80); Left("codex", 0);
    }

    public override void Dispose()
    {
        _noOtherCodex.Dispose();
        // The writer fixture creates read-only Git objects on Windows.
        var objects = new DirectoryInfo(Path.Combine(_project, ".git", "objects"));
        if (objects.Exists)
            foreach (var file in objects.EnumerateFiles("*", SearchOption.AllDirectories)) file.IsReadOnly = false;
        base.Dispose();
    }

    private AgentTasks Watched(params Agent[] agents)
    {
        var tasks = Tasks(agents);
        tasks.TaskNotice += notice => { if (notice.Kind is TaskNoticeKind.WaitingForReset or TaskNoticeKind.LimitReached) _notices.Enqueue(notice); };
        return tasks;
    }

    private Task<string> Edit(AgentTasks tasks, string message) => SendAsync(tasks, new { project = _project, app = "claude", message, summary = message, dispatch = "immediate" });

    /// <summary>The second task finds its account used up when its turn comes, before anything is sent.</summary>
    private async Task<string> HeldAsync(AgentTasks tasks, int resets = 60)
    {
        await Edit(tasks, "First");
        var first = await RunAsync(1);
        var id = await Edit(tasks, "Second");
        _clock.Advance(TimeSpan.FromMinutes(3));
        Left("claude", 0, resets);
        first.Finish("Done.\nSKYREACH: done | Done.");
        await UntilAsync(() => _notices.Count == 1);
        return id;
    }

    /// <summary>Past the time at which it resumes, and past the calm after such a jump.</summary>
    private void Reset(AgentTasks tasks, int minutes = 63)
    {
        _clock.Advance(TimeSpan.FromMinutes(minutes));
        tasks.CheckResumes();
        _clock.Advance(TimeSpan.FromSeconds(20));
        tasks.CheckResumes();
    }

    private void Tick(AgentTasks tasks) => Reset(tasks, 0);
    private static string[] Offers(AgentTasks tasks, string id) => [.. View(tasks, id).SwitchOffers.Select(o => o.App)];

    [Theory]
    [InlineData("card")]
    [InlineData("words")]
    public async Task AnAccountWithQuotaIsOfferedOnceAndOnlyTheUserSwitches(string way)
    {
        await using var tasks = Watched(Account("claude"), Account(Other));
        var id = await HeldAsync(tasks);
        var held = View(tasks, id);
        Assert.Equal((AgentTaskStage.WaitsForReset, "claude"), (held.Stage, held.App));
        // Codex has nothing left, so it is not named.
        Assert.Equal([Other], Offers(tasks, id));
        Assert.Equal([Other], Assert.Single(_notices).Alternatives);
        Tick(tasks);
        // The agent can only pass the question on.
        var unasked = await tasks.CallAsync(AgentTools.Steer, Json(new { id, app = Other }), true, default);
        Assert.True(unasked.Error, unasked.Text);
        Assert.Equal(("claude", AgentTaskStage.WaitsForReset), (View(tasks, id).App, View(tasks, id).Stage));
        Assert.Single(_runs);
        Assert.Contains("can_switch_to", (await Call(tasks, AgentTools.Status, new { id })).Text);

        if (way == "card") Assert.Null(await tasks.SwitchAtLimitAsync(id, Other));
        else Assert.False((await Call(tasks, AgentTools.Steer, new { id, app = Other })).Error);
        Assert.NotNull(await tasks.SwitchAtLimitAsync(id, Other));
        Tick(tasks);
        var run = await RunAsync(2);
        Assert.Equal((Other, true, "Second"), (run.App, run.New, run.Message));
        Reset(tasks);
        Assert.Equal(2, _runs.Count);
        Assert.Single(_notices);
        Assert.Empty(tasks.Snapshot().SelectMany(t => t.SwitchOffers));
    }

    [Theory]
    [InlineData("used up")]
    [InlineData("too little")]
    [InlineData("unknown")]
    [InlineData("unavailable")]
    [InlineData("missing")]
    public async Task WithoutAnEligibleAccountItOnlyWaits(string why)
    {
        var other = Account(Other);
        if (why == "used up") Left(Other, 0);
        if (why == "too little") Left(Other, 2);
        if (why == "unknown") _quota[Other] = [];
        if (why == "unavailable") other.Problem = "Not signed in";
        await using var tasks = why == "missing" ? Watched(Account("claude")) : Watched(Account("claude"), other);
        var id = await HeldAsync(tasks);
        Assert.Empty(Offers(tasks, id));
        Assert.Empty(Assert.Single(_notices).Alternatives);
        Assert.NotNull(await tasks.SwitchAtLimitAsync(id, Other));
        Left("claude", 90);
        Reset(tasks);
        Assert.Equal("claude", (await RunAsync(2)).App);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhoeverWaitsIsNotAskedAgainAndTheTaskResumesByItself(bool declines)
    {
        string id;
        await using (var tasks = Watched(Account("claude"), Account(Other)))
        {
            id = await HeldAsync(tasks);
            if (declines) tasks.KeepWaiting(id);
            Assert.Equal(declines ? [] : [Other], Offers(tasks, id));
        }
        await using var later = Watched(Account("claude"), Account(Other));
        later.Start();
        Assert.Equal(declines ? [] : [Other], Offers(later, id));
        Assert.Equal(AgentTaskStage.WaitsForReset, View(later, id).Stage);
        Left("claude", 90);
        Reset(later);
        Assert.Equal(("claude", "Second"), ((await RunAsync(2)) is var run ? run.App : "", run.Message));
        Reset(later);
        Assert.Equal(2, _runs.Count);
        Assert.Single(_notices);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSameLimitAfterItsResetAsksNoSecondTime(bool declines)
    {
        await using var tasks = Watched(Account("claude"), Account(Other));
        var id = await HeldAsync(tasks);
        if (declines) tasks.KeepWaiting(id);
        // When it resumes, the account still reports the old window for some seconds.
        _quota["claude"] = [new("", 300, 0, _clock.Utc.AddMinutes(64))];
        Left(Other, 80, 300);
        Reset(tasks);
        await UntilAsync(() => _notices.Count == 2);
        var again = tasks.Snapshot().Single(t => t.Stage == AgentTaskStage.WaitsForReset);
        Assert.Empty(_notices.Last().Alternatives);
        Assert.Equal(declines ? [] : [Other], Offers(tasks, again.Id));
        Assert.Single(_runs);
    }

    [Fact]
    public async Task AnOfferThatLostItsQuotaIsNotUsed()
    {
        var other = Account(Other);
        await using var tasks = Watched(Account("claude"), other);
        var id = await HeldAsync(tasks);
        _clock.Advance(TimeSpan.FromMinutes(3));
        Left(Other, 0);
        Assert.Contains(Other, await tasks.SwitchAtLimitAsync(id, Other));
        Assert.Empty(Offers(tasks, id));
        Assert.Equal(("claude", AgentTaskStage.WaitsForReset), (View(tasks, id).App, View(tasks, id).Stage));
        Left("claude", 90);
        Reset(tasks);
        Assert.Equal("claude", (await RunAsync(2)).App);
    }

    [Fact]
    public async Task AnAgentThatCannotStartAnyMoreIsNotShown()
    {
        var other = Account(Other);
        await using var tasks = Watched(Account("claude"), other);
        var id = await HeldAsync(tasks);
        other.Problem = "Not signed in";
        Assert.Empty(Offers(tasks, id));
        Assert.NotNull(await tasks.SwitchAtLimitAsync(id, Other));
        Assert.Equal("claude", View(tasks, id).App);
    }

    [Fact]
    public async Task TheResetAndASwitchAtTheSameMomentStartItOnce()
    {
        for (var round = 0; round < 12; round++)
        {
            _runs.Clear();
            _notices.Clear();
            Left("claude", 90); Left(Other, 80, 300);
            await using var tasks = Watched(Account("claude"), Account(Other));
            var id = await HeldAsync(tasks);
            _clock.Advance(TimeSpan.FromMinutes(63));
            tasks.CheckResumes();
            Left("claude", 90);
            _clock.Advance(TimeSpan.FromSeconds(20));
            using var both = new Barrier(2);
            var change = Task.Run(async () => { both.SignalAndWait(); return await tasks.SwitchAtLimitAsync(id, Other); });
            var resume = Task.Run(() => { both.SignalAndWait(); Thread.SpinWait(round * 400); tasks.CheckResumes(); });
            await resume;
            var refused = await change;
            Tick(tasks);
            var run = await RunAsync(2);
            Assert.Equal(refused == null ? Other : "claude", run.App);
            Tick(tasks);
            Assert.Equal(2, _runs.Count);
            run.Finish("Done.\nSKYREACH: done | Done.");
            await UntilAsync(() => tasks.Snapshot().All(t => t.Ended != null));
        }
    }

    [Fact]
    public async Task WorkThatArrivedOffersNothingAndCannotSwitchWithoutANewUserTurn()
    {
        await using var tasks = Watched(Account("claude"), Account(Other));
        var id = await Edit(tasks, "First");
        (await RunAsync(1)).Fail("You've hit your session limit. Resets in 2h.");
        await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.WaitsForReset);
        Assert.Empty(Offers(tasks, id));
        Assert.NotNull(await tasks.SwitchAtLimitAsync(id, Other));
        Assert.True((await tasks.CallAsync(AgentTools.Steer, Json(new { id, app = Other }), true, default)).Error);
        Assert.Equal("claude", View(tasks, id).App);
        Assert.DoesNotContain(_notices, n => n.Alternatives.Count > 0);
    }

    private async Task<AgentTaskView> InterruptedAsync(AgentTasks tasks)
    {
        var id = await SendAsync(tasks, new { project = _project, app = Work, message = "Finish the export", summary = "Export", acceptance = "Check the output", dispatch = "immediate" });
        var run = await RunAsync(1);
        Assert.Equal(Work, run.App);
        Assert.False(View(tasks, id).CanSwitchAtLimit);
        Assert.NotNull(tasks.SaveAssignment(View(tasks, id), "claude", new(), picked: true));
        Assert.True((await Call(tasks, AgentTools.Steer, new { id, app = "claude" })).Error);
        Left(Work, 0, 60);
        run.Fail("You've hit your 5-hour limit. Resets in 1h.");
        await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.WaitsForReset);
        var held = View(tasks, id);
        Assert.True(held.CanSwitchAtLimit && !held.CanEditQueue);
        Assert.Null(tasks.QueuedRequests(id));
        Assert.Empty(held.SwitchOffers);
        return held;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedWorkResumesOnTheChosenAccountOnceAfterRestart(bool card)
    {
        Left(Work, 90);
        string after;
        AgentTaskView held;
        await using (var tasks = Watched(Account(Work), Account("claude")))
        {
            held = await InterruptedAsync(tasks);
            after = await SendAsync(tasks, new { project = _project, app = "claude", message = "Publish", after = held.Id, dispatch = "immediate" });
            Assert.True(View(tasks, after).CanEditQueue);
            if (card) Assert.Null(tasks.SaveAssignment(held, "claude", new(), picked: true));
            else
            {
                var result = await Call(tasks, AgentTools.Steer, new { id = held.Id, app = "claude" });
                Assert.False(result.Error, result.Text);
            }
            Assert.NotNull(tasks.SaveAssignment(held, "claude", new(), picked: true));
            Assert.Equal("claude", View(tasks, held.Id).App);
        }
        await using var later = Watched(Account(Work), Account("claude"));
        later.Start();
        Assert.Equal("claude", View(later, held.Id).App);
        Tick(later);
        var next = await RunAsync(2);
        Assert.Equal(("claude", true, "Finish the export"), (next.App, next.New, next.Message));
        Assert.NotEqual(held.ChatId, next.Chat);
        Assert.Contains("Wrote 1", next.FullMessage);
        Assert.Contains("Check the output", next.FullMessage);
        Assert.DoesNotContain(AgentTasks.ResumePrompt, next.FullMessage);
        Assert.Equal(AgentTaskStage.WaitsForTask, View(later, after).Stage);
        var current = later.Snapshot().Single(t => t.ChatId == next.Chat);
        Assert.Equal(held.Requirements, current.Requirements);
        Assert.Equal((held.Branch, held.ProjectFolder), (current.Branch, current.ProjectFolder));
        Reset(later);
        Assert.Equal(2, _runs.Count);
        next.Finish($"Done.\nSKYREACH-CHECK {held.Id} | pass | abc123 | Debug | Verified export\nSKYREACH: done | Done.");
        Assert.Equal("Publish", (await RunAsync(3)).Message);
    }

    [Fact]
    public async Task SameAccountUnavailableAndRefusedHandoffPreserveOriginalReset()
    {
        Left(Work, 90);
        var target = Account("claude");
        await using var tasks = Watched(Account(Work), target);
        var held = await InterruptedAsync(tasks);
        Assert.Null(tasks.SaveAssignment(held, Work, new(), picked: true));
        target.Problem = "Signed out";
        Assert.NotNull(tasks.SaveAssignment(held, "claude", new(), picked: true));
        Assert.Equal(held.ResumeAt, View(tasks, held.Id).ResumeAt);
        target.Problem = null;
        using (new FileStream(Path.Combine(_state, "agent-tasks.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.NotNull(tasks.SaveAssignment(held, "claude", new(), picked: true));
        Assert.Equal((Work, held.ResumeAt, held.ChatId), (View(tasks, held.Id).App, View(tasks, held.Id).ResumeAt, View(tasks, held.Id).ChatId));
        Assert.Null(tasks.SaveAssignment(held, "claude", new(), picked: true));
        target.Problem = "Signed out";
        Tick(tasks);
        await UntilAsync(() => tasks.Snapshot().Any(t => t.Id == held.Id && t.ResumeAt == held.ResumeAt && t.App == Work));
        Left(Work, 90);
        Reset(tasks);
        var retry = await RunAsync(2);
        Assert.Equal((Work, held.ChatId, AgentTasks.ResumePrompt), (retry.App, retry.Chat, retry.Message));
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task NoRetryOnEitherAccountWhenDeliveryIsUncertain()
    {
        Left(Work, 90);
        await using var tasks = Watched(Account(Work), Account("claude"));
        var held = await InterruptedAsync(tasks);
        Assert.Null(tasks.SaveAssignment(held, "claude", new(), picked: true));
        Tick(tasks);
        var run = await RunAsync(2);
        run.Result.SetResult(new(false, "Lost connection", "", Unsure: true));
        await UntilAsync(() => tasks.Snapshot().Any(t => t.Stage == AgentTaskStage.Unconfirmed));
        Assert.DoesNotContain(tasks.Snapshot(), t => t.CanSwitchAtLimit || t.ResumeAt != null);
        Reset(tasks);
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task InterruptedWorkHasOneWinnerBetweenTheEditorAndTheReset()
    {
        Left(Work, 90);
        await using var tasks = Watched(Account(Work), Account("claude"));
        var held = await InterruptedAsync(tasks);
        _clock.Advance(TimeSpan.FromMinutes(63));
        tasks.CheckResumes();
        _clock.Advance(TimeSpan.FromSeconds(20));
        using var both = new Barrier(2);
        var change = Task.Run(() => { both.SignalAndWait(); return tasks.SaveAssignment(held, "claude", new(), picked: true); });
        var resume = Task.Run(() => { both.SignalAndWait(); tasks.CheckResumes(); });
        await resume;
        var error = await change;
        Tick(tasks);
        Assert.Equal(error == null ? "claude" : Work, (await RunAsync(2)).App);
        Assert.NotNull(tasks.SaveAssignment(held, "claude", new(), picked: true));
        Reset(tasks);
        Assert.Equal(2, _runs.Count);
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("uncertain")]
    [InlineData("private")]
    [InlineData("unsettled")]
    public async Task AStoredWaitKeepsItsAdditionsAndApprovalHistoryButNeverTransfersAccess(string scenario)
    {
        Left(Work, 0);
        const string id = "held1234";
        var now = _clock.Utc;
        var saved = new AgentTasks.Saved(id, Work + "-0", "place", now, true, Work, Summary: "Export", Folder: _project,
            Message: "Finish the export", Written: "First file ready", ResumeDelivered: true, ResumeAt: now.AddHours(1),
            Added: [new("Also CSV", scenario == "uncertain" ? Delivery.Unconfirmed : Delivery.Queued, "Include a CSV file")],
            Decisions: [new("approval", "Allowed once in old session", null, now, false)],
            Pc: scenario == "private", LimitLocked: scenario == "unsettled");
        File.WriteAllText(Path.Combine(_state, "agent-tasks.json"), System.Text.Json.JsonSerializer.Serialize(new[] { saved }));
        await using var tasks = Watched(Account(Work), Account("claude"));
        tasks.Start();
        var held = View(tasks, id);
        if (scenario != "queued")
        {
            Assert.False(held.CanSwitchAtLimit);
            Assert.NotNull(tasks.SaveAssignment(held, "claude", new(), picked: true));
            Assert.True((await Call(tasks, AgentTools.Steer, new { id, app = "claude" })).Error);
            Assert.Equal(saved.ResumeAt, View(tasks, id).ResumeAt);
            Assert.Empty(_runs);
            return;
        }
        Assert.Null(tasks.SaveAssignment(held, "claude", new(), picked: true));
        Tick(tasks);
        var run = await RunAsync(1);
        Assert.Contains("Include a CSV file", run.FullMessage);
        Assert.Contains("First file ready", run.FullMessage);
        Assert.DoesNotContain("Allowed once", run.FullMessage);
        var current = tasks.Snapshot().Single(t => t.ChatId == run.Chat);
        Assert.Equal(held.Changes, current.Changes);
        Assert.Contains(tasks.Read(current.Id)!.Steps, s => s.Id == "approval");
        Assert.Empty(current.PendingActions);
    }

    [Fact]
    public async Task APausedSwitchWaitsForTheQueueAndCannotBeSubmittedAgainAfterDelivery()
    {
        Left(Work, 90);
        await using (var tasks = Watched(Account(Work), Account("claude")))
        {
            var held = await InterruptedAsync(tasks);
            Assert.True(tasks.SetQueuePaused(held.ProjectKey, true));
            Assert.Null(tasks.SaveAssignment(held, "claude", new(), picked: true));
            Reset(tasks);
            Assert.Single(_runs);
            Assert.Equal("claude", View(tasks, held.Id).App);
            Assert.True(tasks.SetQueuePaused(held.ProjectKey, false));
            Tick(tasks);
            var run = await RunAsync(2);
            await UntilAsync(() => tasks.Snapshot().Any(t => t.ChatId == run.Chat && t.Stage == AgentTaskStage.Working));
        }
        await using var later = Watched(Account(Work), Account("claude"));
        later.Start();
        Reset(later);
        await UntilAsync(() => later.Snapshot().All(t => t.Ended != null));
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task InterruptedWriterKeepsItsBranchAndUncommittedProgress()
    {
        Task<string> Git(params string[] args) => RepoWorktrees.MustAsync(_project, default, args);
        await Git("init", "-q", "-b", "main");
        await Git("-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "--no-gpg-sign", "--allow-empty", "-m", "Start");
        Left(Work, 90);
        await using var tasks = Watched(Account(Work), Account("claude"));
        var held = await InterruptedAsync(tasks);
        var path = Path.Combine(_project, "export.txt");
        File.WriteAllText(path, "progress");
        Assert.Null(tasks.SaveAssignment(held, "claude", new(), picked: true));
        Tick(tasks);
        var next = await RunAsync(2);
        var row = tasks.Snapshot().Single(t => t.ChatId == next.Chat);
        Assert.Equal("main", (await Git("branch", "--show-current")).Trim());
        Assert.Equal(held.Branch, row.Branch);
        Assert.Equal(_project, tasks.Read(row.Id)!.Folder, ignoreCase: true);
        Assert.Equal("progress", File.ReadAllText(path));
    }

    [Fact]
    public async Task ALimitThatIsTooFarAwayForWaitingStillNamesWhoCouldDoIt()
    {
        await using var tasks = Watched(Account("claude"), Account(Other));
        var id = await HeldAsync(tasks, resets: 20 * 60);
        var notice = Assert.Single(_notices);
        Assert.Equal((TaskNoticeKind.LimitReached, id), (notice.Kind, notice.TaskId));
        Assert.Equal([Other], notice.Alternatives);
        await UntilAsync(() => View(tasks, id).Ended != null);
        Assert.Single(_runs);
    }
}

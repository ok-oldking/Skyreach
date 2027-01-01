using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>A new request is compared with the queue before the user sees its card. The agents and the queue are simulated.</summary>
public sealed class TaskFitTests : QueuedAgents
{
    private const string Cards = "Show queued task cards in two lines", Finished = "Show finished cards like queued ones", Why = "Same card template and the same overlay tests";

    private static Task<ToolResult> Raw(AgentTasks tasks, string tool, object args) => tasks.CallAsync(tool, Json(args), true, default);
    private static string IdOf(ToolResult result) => JsonSerializer.Deserialize<JsonElement>(result.Text[(result.Text.LastIndexOf('\n') + 1)..]).Str("id");
    private static bool Shown(AgentTasks tasks, string id) => tasks.Snapshot().Any(t => t.Id == id);

    private Task<ToolResult> Ask(AgentTasks tasks, string message, string dispatch = "", string app = "", string files = "", string after = "", bool manual = false, string into = "", string reason = "", string risk = "safe", bool newReply = true)
    {
        if (newReply)
        {
            tasks.BeginTurn();
            tasks.UserSaid(message);
        }
        return Raw(tasks, AgentTools.Send, new { project = _project, app, message, when = "now", summary = message, acceptance = "Check: " + message, dispatch, files, after, manual, group_into = into, reason,
            assessment = new { risk, intent = "clear", requirements = "complete" } });
    }

    private static Task<ToolResult> Judge(AgentTasks tasks, string id, string into, string reason = Why, string dispatch = "") =>
        Raw(tasks, AgentTools.Steer, new { id, group_into = into, reason, dispatch });

    private Task<string> Queue(AgentTasks tasks, string message, string app = "claude", bool manual = false, string files = "") =>
        SendAsync(tasks, new { project = _project, app, message, summary = message, acceptance = "Check: " + message, manual, files, dispatch = "immediate" });

    /// <summary>One task runs, and another one waits behind it.</summary>
    private async Task<(Run Running, string Waiting)> BusyAsync(AgentTasks tasks, string waiting = Cards, string files = "")
    {
        await Queue(tasks, "Running");
        var run = await RunAsync(1);
        return (run, await Queue(tasks, waiting, files: files));
    }

    private static object[] Rows(AgentTasks tasks, string without) =>
        [.. tasks.Snapshot().Where(t => t.Id != without).Select(t => (t.Id, t.Position, t.Stage, t.App, string.Join('|', t.Requirements.Select(r => r.Id + r.Message + r.Acceptance))))];

    [Fact]
    public async Task TheFirstCardAlreadyRecommendsTheWaitingTaskAndAClickCombinesThem()
    {
        await using var tasks = Tasks(Account("claude"));
        var (running, waiting) = await BusyAsync(tasks);
        var before = Rows(tasks, "");
        List<AgentTaskView> seen = [];
        tasks.Changed += () => { lock (seen) seen.AddRange(tasks.Snapshot().Where(t => t.Summary == Finished)); };

        var asked = await Ask(tasks, Finished);
        var id = IdOf(asked);
        Assert.False(asked.Error);
        foreach (var part in new[] { waiting, "\"request\":\"" + Cards, "Check: " + Cards, "AGENTS.md is no reason" }) Assert.Contains(part, asked.Text);
        Assert.Empty(seen);
        Assert.False(Shown(tasks, id));
        Assert.False(tasks.HasPendingDispatch);

        var judged = await Judge(tasks, id, waiting);
        Assert.False(judged.Error, judged.Text);
        Assert.Contains(Why, judged.Text);
        Assert.Equal(new TaskFit(waiting, 2, Cards, Why), seen[0].Fit);
        Assert.True(seen[0].CanSend);
        Assert.Equal(before, Rows(tasks, id));
        Assert.Single(_runs);

        Assert.Null(tasks.JoinRecommended(id, waiting));
        Assert.False(Shown(tasks, id));
        var card = View(tasks, waiting);
        Assert.Equal((2, AgentTaskStage.Queued), (card.Position, card.Stage));
        Assert.Equal([(waiting, "Check: " + Cards), (id, "Check: " + Finished)], card.Requirements.Select(r => (r.Id, r.Acceptance)));
        Assert.Equal((Finished, Why), (card.Requirements[1].Message, card.Requirements[1].Reason));
        // A second click changes nothing more.
        Assert.NotNull(tasks.JoinRecommended(id, waiting));
        Assert.False(await tasks.SendDraftAsync(id));
        Assert.Single(_runs);
        running.Finish();
        Assert.Equal(Cards, (await RunAsync(2)).Message);
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task SentSeparatelyItLeavesTheRecommendedTaskAlone()
    {
        await using var tasks = Tasks(Account("claude"));
        var (_, waiting) = await BusyAsync(tasks);
        var before = Rows(tasks, "");
        var clicked = IdOf(await Ask(tasks, Finished, dispatch: "confirm"));
        await Judge(tasks, clicked, waiting);
        Assert.True(await tasks.SendDraftAsync(clicked));
        Assert.NotNull(tasks.JoinRecommended(clicked, waiting));
        Assert.Equal((3, AgentTaskStage.Queued, null), (View(tasks, clicked).Position, View(tasks, clicked).Stage, View(tasks, clicked).Fit));
        Assert.Equal(before, Rows(tasks, clicked));
        Assert.Single(_runs);
    }

    [Fact]
    public async Task TheCountdownStartsWithTheCardAndNeverCombines()
    {
        await using var tasks = Tasks(Account("claude"));
        var (_, waiting) = await BusyAsync(tasks);
        var id = IdOf(await Ask(tasks, Finished));
        _clock.Advance(TimeSpan.FromSeconds(40));
        tasks.CheckPendingDispatches();
        Assert.False(Shown(tasks, id));
        Assert.Contains("sent separately when its countdown ends", (await Judge(tasks, id, waiting)).Text);
        Assert.Equal((AgentTaskStage.PendingDispatch, _clock.Utc.AddSeconds(30)), (View(tasks, id).Stage, View(tasks, id).DispatchAt));
        _clock.Advance(TimeSpan.FromSeconds(31));
        tasks.CheckPendingDispatches();
        Assert.Equal((AgentTaskStage.Queued, 3), (View(tasks, id).Stage, View(tasks, id).Position));
        Assert.Single(View(tasks, waiting).Requirements);
    }

    [Fact]
    public async Task TasksThatOnlyShareAGeneralFileGetAnOrdinaryCard()
    {
        await using var tasks = Tasks(Account("claude"));
        var (_, waiting) = await BusyAsync(tasks, "Note the release steps in AGENTS.md", files: "AGENTS.md");
        var before = Rows(tasks, "");
        var id = IdOf(await Ask(tasks, "Describe the phone pairing in AGENTS.md", files: "AGENTS.md", risk: "risky"));
        // The same file decides nothing by itself.
        Assert.False(Shown(tasks, id));
        Assert.False((await Judge(tasks, id, "none", "")).Error);
        Assert.Equal((AgentTaskStage.Draft, null), (View(tasks, id).Stage, View(tasks, id).Fit));
        Assert.NotNull(tasks.JoinRecommended(id, waiting));
        Assert.Equal(before, Rows(tasks, id));
    }

    [Fact]
    public async Task WithoutATaskThatCouldTakeItInTheCardAppearsAtOnce()
    {
        await using var tasks = Tasks(Account("claude"), Account("antigravity"));
        // Nothing waits, then only work that runs, a draft, or work of another agent.
        var first = IdOf(await Ask(tasks, "First", dispatch: "confirm", app: "claude"));
        Assert.True(Shown(tasks, first));
        Assert.True(await tasks.SendDraftAsync(first));
        await RunAsync(1);
        Assert.True(Shown(tasks, IdOf(await Ask(tasks, "Second", dispatch: "confirm", app: "claude"))));
        Assert.True(Shown(tasks, IdOf(await Ask(tasks, "Third", dispatch: "confirm", app: "claude"))));
        var other = await Queue(tasks, "For another agent", app: "antigravity");
        Assert.True(Shown(tasks, IdOf(await Ask(tasks, "Fourth", app: "claude"))));
        // The user chose the position of one, or what it follows.
        var waiting = await Queue(tasks, Cards);
        Assert.True(Shown(tasks, IdOf(await Ask(tasks, "Fifth", app: "claude", manual: true))));
        Assert.True(Shown(tasks, IdOf(await Ask(tasks, "Sixth", app: "claude", after: waiting))));
        await Queue(tasks, "The user wants this next", manual: true);
        Assert.True(Shown(tasks, IdOf(await Ask(tasks, "Seventh", app: "claude"))));
        Assert.All(tasks.Snapshot(), t => Assert.Null(t.Fit));
        Assert.Single(_runs);
        Assert.Single(View(tasks, other).Requirements);
    }

    [Fact]
    public async Task WithoutAnAnswerTheRequestStillGetsItsCardOnce()
    {
        await using var tasks = Tasks(Account("claude"));
        var (_, waiting) = await BusyAsync(tasks);
        var before = Rows(tasks, "");
        // The reply ends, the next one begins, or it goes on without a word about it.
        var ended = IdOf(await Ask(tasks, "Ended"));
        tasks.ShowUndecided();
        Assert.Equal(AgentTaskStage.PendingDispatch, View(tasks, ended).Stage);
        Assert.True(await tasks.StopTaskAsync(ended));
        var replaced = IdOf(await Ask(tasks, "Replaced", risk: "risky"));
        tasks.BeginTurn();
        Assert.Equal((AgentTaskStage.Draft, null), (View(tasks, replaced).Stage, View(tasks, replaced).Fit));
        var silent = IdOf(await Ask(tasks, "Silent", risk: "risky"));
        _clock.Advance(AgentTasks.WeighLimit - TimeSpan.FromSeconds(1));
        tasks.CheckPendingDispatches();
        Assert.False(Shown(tasks, silent));
        _clock.Advance(TimeSpan.FromSeconds(1));
        tasks.CheckPendingDispatches();
        Assert.Null(View(tasks, silent).Fit);
        // A late answer still reaches the card.
        Assert.False((await Judge(tasks, silent, waiting)).Error);
        Assert.Equal(waiting, View(tasks, silent).Fit!.Into);
        Assert.Equal(before, tasks.Snapshot().Where(t => t.Id != silent && t.Id != replaced).Select(t => Rows(tasks, "").Single(r => r.ToString()!.Contains(t.Id))));
        Assert.Single(_runs);
    }

    [Fact]
    public async Task ARepeatedOrHastyCallNeitherDoublesNorSendsTheHiddenDraft()
    {
        await using var tasks = Tasks(Account("claude"));
        var (_, waiting) = await BusyAsync(tasks);
        tasks.ConfirmationMode = TaskConfirmation.Always;
        var id = IdOf(await Ask(tasks, Finished));
        var again = await Ask(tasks, Finished, newReply: false);
        Assert.Equal(id, IdOf(again));
        Assert.Contains("already exists", again.Text);
        Assert.Contains(waiting, again.Text);
        Assert.True((await Judge(tasks, id, waiting, dispatch: "immediate")).Error);
        Assert.True((await Raw(tasks, AgentTools.Steer, new { id, dispatch = "immediate" })).Error);
        // A change keeps the question open.
        Assert.Contains("Waiting: ", (await Raw(tasks, AgentTools.Steer, new { id, message = Finished + " too" })).Text);
        Assert.False(Shown(tasks, id));
        // Neither does an answer that cannot be used lose it.
        var wrong = await Judge(tasks, id, "nothing");
        Assert.True(wrong.Error);
        Assert.Contains(waiting, wrong.Text);
        Assert.True((await Judge(tasks, id, waiting, reason: "")).Error);
        Assert.False(Shown(tasks, id));
        Assert.False((await Judge(tasks, id, waiting)).Error);
        Assert.Equal(waiting, View(tasks, id).Fit!.Into);
        Assert.Equal(3, tasks.Snapshot().Count);
        Assert.Single(View(tasks, waiting).Requirements);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task AnAgentThatAlreadyKnowsTheQueueRecommendsWithItsFirstCall()
    {
        await using var tasks = Tasks(Account("claude"));
        var (_, waiting) = await BusyAsync(tasks);
        var id = IdOf(await Ask(tasks, Finished, into: waiting, reason: Why));
        Assert.NotEqual(waiting, id);
        Assert.Equal((waiting, Why), (View(tasks, id).Fit!.Into, View(tasks, id).Fit!.Reason));
        // A target that it remembers wrongly is asked about again.
        var stale = await Ask(tasks, "Something else", into: "gone", reason: Why);
        Assert.False(Shown(tasks, IdOf(stale)));
        Assert.Contains("gone cannot take it in", stale.Text);
        // The word of the user confirms it as well as a click.
        tasks.BeginTurn();
        tasks.UserSaid("Yes, do both together");
        Assert.False((await Judge(tasks, id, waiting, dispatch: "immediate")).Error);
        Assert.Equal(2, View(tasks, waiting).Requirements.Count);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task ATargetThatStartsFirstLeavesTheRequestOnItsOwnCard()
    {
        await using var tasks = Tasks(Account("claude"));
        var (running, waiting) = await BusyAsync(tasks);
        var judgedLate = IdOf(await Ask(tasks, "Judged late", risk: "risky"));
        var clickedLate = IdOf(await Ask(tasks, "Clicked late", risk: "risky", into: waiting, reason: Why, newReply: false));
        Assert.Equal(waiting, View(tasks, clickedLate).Fit!.Into);
        running.Finish();
        await RunAsync(2);
        var late = await Judge(tasks, judgedLate, waiting);
        Assert.Contains("already started", late.Text);
        Assert.NotNull(tasks.JoinRecommended(clickedLate, waiting));
        foreach (var id in new[] { judgedLate, clickedLate })
        {
            Assert.Equal((AgentTaskStage.Draft, null, true), (View(tasks, id).Stage, View(tasks, id).Fit, View(tasks, id).CanSend));
            Assert.DoesNotContain("late", _runs.Last().Message);
        }
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task AChangedOrCancelledRequestTakesTheRecommendationBack()
    {
        await using var tasks = Tasks(Account("claude"), Account("antigravity"));
        var (_, waiting) = await BusyAsync(tasks);
        async Task<string> Recommended(string message)
        {
            var id = IdOf(await Ask(tasks, message, risk: "risky", into: waiting, reason: Why));
            Assert.NotNull(View(tasks, id).Fit);
            return id;
        }
        async Task Stale(string id, AgentTaskStage stage = AgentTaskStage.Draft)
        {
            var before = Rows(tasks, "");
            Assert.Null(View(tasks, id).Fit);
            Assert.NotNull(tasks.JoinRecommended(id, waiting));
            Assert.Equal(before, Rows(tasks, ""));
            Assert.Equal(stage, View(tasks, id).Stage);
            await Raw(tasks, AgentTools.Stop, new { id });
        }
        // The user chose another agent, its text changed, or the target did.
        var agent = await Recommended("Agent");
        Assert.True(tasks.ChangeDraftAgent(agent, "antigravity"));
        await Stale(agent);
        var text = await Recommended("Text");
        Assert.Contains("taken back", (await Raw(tasks, AgentTools.Steer, new { id = text, message = "Another text", assessment = new { risk = "risky", intent = "clear", requirements = "complete" } })).Text);
        await Stale(text);
        var target = await Recommended("Target");
        await Raw(tasks, AgentTools.Steer, new { id = waiting, message = Cards + " and colours" });
        await Stale(target);
        // A cancelled draft leaves nothing behind, and a cancelled target keeps the draft.
        var cancelled = await Recommended("Cancelled");
        var kept = await Recommended("Kept");
        Assert.True(await tasks.StopTaskAsync(cancelled));
        Assert.NotNull(tasks.JoinRecommended(cancelled, waiting));
        Assert.Single(View(tasks, waiting).Requirements);
        Assert.True(await tasks.StopTaskAsync(waiting));
        await Stale(kept);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task CombiningAndSendingAtTheSameMomentHandsItOverOnce()
    {
        await using var tasks = Tasks(Account("claude"));
        var (_, waiting) = await BusyAsync(tasks);
        for (var i = 0; i < 20; i++)
        {
            var id = IdOf(await Ask(tasks, "Request " + i, risk: "risky", into: waiting, reason: Why));
            Assert.NotNull(View(tasks, id).Fit);
            using var start = new Barrier(3);
            var joins = Enumerable.Range(0, 2).Select(_ => Task.Run(() => { start.SignalAndWait(); return tasks.JoinRecommended(id, waiting) == null; })).ToArray();
            var sends = Task.Run(() => { start.SignalAndWait(); return tasks.SendDraftAsync(id); });
            var done = (await Task.WhenAll(joins)).Count(j => j) + (await sends ? 1 : 0);
            Assert.Equal(1, done);
            Assert.Equal(1, tasks.Snapshot().Sum(t => t.Requirements.Count(r => r.Id == id)));
            if (tasks.Snapshot().Any(t => t.Id == id)) Assert.True(await tasks.StopTaskAsync(id));
        }
        Assert.Single(_runs);
    }

    [Fact]
    public async Task ARestartKeepsTheRequestAndARecommendationThatStillCounts()
    {
        string waiting, recommended, hidden;
        await using (var tasks = Tasks(Account("claude")))
        {
            (_, waiting) = await BusyAsync(tasks);
            // Nothing starts by itself after the restart.
            Assert.True(tasks.SetQueuePaused(View(tasks, waiting).ProjectKey, true));
            recommended = IdOf(await Ask(tasks, Finished, into: waiting, reason: Why));
            hidden = IdOf(await Ask(tasks, "Not judged yet", newReply: false));
            Assert.False(Shown(tasks, hidden));
        }
        await using var later = Tasks(Account("claude"));
        later.Start();
        Assert.Equal((AgentTaskStage.Draft, null), (View(later, hidden).Stage, View(later, hidden).Fit));
        Assert.Equal((AgentTaskStage.Draft, Why), (View(later, recommended).Stage, View(later, recommended).Fit!.Reason));
        Assert.Null(later.JoinRecommended(recommended, waiting));
        Assert.Equal([waiting, recommended], View(later, waiting).Requirements.Select(r => r.Id));
    }
}

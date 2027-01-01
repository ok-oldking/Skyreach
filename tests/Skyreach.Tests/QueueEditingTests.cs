using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>What can change about work before it starts: its text, its place and the card it belongs to.</summary>
public sealed class QueueEditingTests : ParallelWork
{
    private Task<ToolResult> Request(AgentTasks tasks, string message, string dispatch = "immediate", string app = "claude", string after = "", string branch = "", string project = "", string model = "", bool manual = false, string group = "") =>
        Call(tasks, AgentTools.Send, new { project = project.Length > 0 ? project : _project, app, message, summary = message, dispatch, after, branch, model, manual, acceptance = "Verify " + message, group_into = group, reason = group.Length > 0 ? "Shared tests" : "" });

    private async Task<string> Edit(AgentTasks tasks, string message, string dispatch = "immediate", string app = "claude", string after = "", string branch = "", string model = "", bool manual = false)
    {
        var result = await Request(tasks, message, dispatch, app, after, branch, "", model, manual);
        Assert.False(result.Error, result.Text);
        return Details(result).Str("id");
    }

    private static Task<ToolResult> Attach(AgentTasks tasks, string id, string into, string dispatch = "", bool manual = false, string reason = "Shared tests") =>
        Call(tasks, AgentTools.Steer, new { id, group_into = into, reason, dispatch, manual });

    private static AgentTaskView View(AgentTasks tasks, string id) => tasks.Snapshot().Single(t => t.Id == id);
    private static string[] Queue(AgentTasks tasks) => tasks.Snapshot().Where(t => t.Movable).Select(t => t.Id).ToArray();

    /// <summary>It ends with evidence for each requirement, so the queue goes on.</summary>
    private static void Pass(Run run)
    {
        var checks = System.Text.RegularExpressions.Regex.Matches(run.Whole, "^([0-9a-f]{8}) .* · Acceptance: ", System.Text.RegularExpressions.RegexOptions.Multiline);
        run.Answer = "Passed.\n" + string.Concat(checks.Select(m => $"SKYREACH-CHECK {m.Groups[1].Value} | pass | abc | Debug | all tests\n")) + "SKYREACH: done | All good.";
        run.Finish();
    }

    private async Task<Run> BusyAsync(AgentTasks tasks)
    {
        await SendAsync(tasks, new { project = _project, app = "claude", message = "Busy", summary = "Busy" });
        return await StartedAsync("Busy");
    }

    [Fact]
    public async Task TwoQueuedTasksBecomeOneCardWithAllRequirementsAlsoAfterARestart()
    {
        string a, b, c, then;
        await using (var tasks = Tasks())
        {
            await BusyAsync(tasks);
            (a, b, c) = (await Edit(tasks, "A"), await Edit(tasks, "B"), await Edit(tasks, "C"));
            then = await Edit(tasks, "Then", after: c);
            // The user chose this place, and it stays the third one.
            Assert.True(tasks.MoveTask(b, a, after: true));
            var joined = await Attach(tasks, c, b);
            Assert.False(joined.Error, joined.Text);
            Assert.Equal([a, b, then], Queue(tasks));
            var row = View(tasks, b);
            Assert.Equal(3, row.Position);
            Assert.Equal([b, c], row.Requirements.Select(r => r.Id));
            Assert.Equal(["Verify B", "Verify C"], row.Requirements.Select(r => r.Acceptance));
            Assert.Equal(("C", "Shared tests"), (row.Requirements[1].Message, row.Requirements[1].Reason));
            Assert.Equal("B", View(tasks, then).WaitsFor);
            // Its old ID now means its part of the card.
            Assert.Contains(b, (await Call(tasks, AgentTools.Stop, new { id = c })).Text);
            Assert.False((await Call(tasks, AgentTools.Steer, new { id = c, message = "C and more" })).Error);
            Assert.Equal(["", "C and more"], View(tasks, b).Requirements.Select(r => r.Message));
            Assert.Equal("B", tasks.Read(b)!.Request);
            Assert.Single(_runs);
        }
        await using var later = Tasks();
        later.Start();
        Assert.Equal([a, b, then], Queue(later));
        Assert.False((await Call(later, AgentTools.Steer, new { id = c, acceptance = "Verify C twice" })).Error);
        Pass(await StartedAsync("Busy"));
        Pass(await StartedAsync("A"));
        var run = await StartedAsync("B");
        Assert.Contains("C and more", run.Whole);
        Assert.Contains("Verify B", run.Whole);
        Assert.Contains("Verify C twice", run.Whole);
        Pass(run);
        Pass(await StartedAsync("Then"));
        Assert.DoesNotContain(_runs, r => r.Message is "C" or "C and more");
    }

    [Fact]
    public async Task ADraftJoinsAQueuedTaskOnlyWithTheConsentOfTheUser()
    {
        await using var tasks = Tasks();
        var busy = await BusyAsync(tasks);
        var queued = await Edit(tasks, "Queued");
        var draft = await Edit(tasks, "Large", dispatch: "confirm");
        // Without that, the card only recommends it.
        var recommended = await Attach(tasks, draft, queued);
        Assert.False(recommended.Error, recommended.Text);
        Assert.Contains("Nothing is combined yet", recommended.Text);
        Assert.Equal((queued, "Shared tests"), (View(tasks, draft).Fit!.Into, View(tasks, draft).Fit!.Reason));
        Assert.Single(View(tasks, queued).Requirements);
        // What is approved never disappears into something that still has to be confirmed.
        var backwards = await Attach(tasks, queued, draft);
        Assert.True(backwards.Error);
        Assert.Equal((AgentTaskStage.Draft, AgentTaskStage.Queued), (View(tasks, draft).Stage, View(tasks, queued).Stage));
        Assert.Equal([queued], View(tasks, draft).Joins.Select(j => j.Id));

        Assert.False((await Attach(tasks, draft, queued, dispatch: "immediate")).Error);
        Assert.Equal([queued], Queue(tasks));
        Assert.Single(_runs);

        // Two drafts stay one draft.
        var first = await Edit(tasks, "First", dispatch: "confirm");
        var second = await Edit(tasks, "Second", dispatch: "confirm");
        Assert.False((await Attach(tasks, second, first)).Error);
        Assert.True(View(tasks, first).CanSend);
        // A click is the consent.
        Assert.Null(tasks.JoinTasks(first, queued));
        Assert.Equal(["Queued", "Large", "First", "Second"], View(tasks, queued).Requirements.Select(r => r.Summary));
        Pass(busy);
        Assert.Contains("Second", (await StartedAsync("Queued")).Whole);
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task WhatDoesNotFitStaysAsItIsAndSaysWhy()
    {
        Git(_project, "branch", "topic");
        await using var tasks = Tasks();
        var busy = await BusyAsync(tasks);
        var running = tasks.Snapshot().Single().Id;
        var target = await Edit(tasks, "Target");
        async Task Refused(string id, string into, string why, bool manual = false, string reason = "Shared tests")
        {
            var before = tasks.Snapshot().Select(t => (t.Id, t.Position, t.Stage, t.Requirements.Count)).ToList();
            var result = await Attach(tasks, id, into, manual: manual, reason: reason);
            Assert.True(result.Error);
            Assert.Contains(why, result.Text);
            Assert.Equal(before, tasks.Snapshot().Select(t => (t.Id, t.Position, t.Stage, t.Requirements.Count)));
        }
        await Refused(target, running, "already started");
        await Refused(running, target, "already started");
        await Refused(target, target, "itself");
        await Refused(target, "nothing", "Unknown");
        await Refused(await Edit(tasks, "Agent", app: "antigravity"), target, "different agents");
        await Refused(await Edit(tasks, "Model", model: "sonnet"), target, "different models");
        await Refused(await Edit(tasks, "Branch", branch: "topic"), target, "different branches");
        var needs = await Edit(tasks, "Needs", after: target);
        await Refused(needs, target, "prerequisites");
        await Refused(target, needs, "needs the result");
        var chosen = await Edit(tasks, "Chosen", manual: true);
        await Refused(chosen, target, "position");
        await Refused(await Edit(tasks, "Reason"), target, "reason", reason: "");
        Assert.False((await Attach(tasks, chosen, target, manual: true)).Error);
        Assert.True((await Call(tasks, AgentTools.Steer, new { id = target, group_into = needs, reason = "x" }, maySend: false)).Error);
        Pass(busy);
        // The race: the target has just started.
        await StartedAsync("Target");
        var late = await Edit(tasks, "Late");
        await Refused(late, target, "already started");
        Assert.Contains(late, Queue(tasks));
    }

    [Fact]
    public async Task NothingIsLostWhenItCannotBeSaved()
    {
        await using var tasks = Tasks();
        var busy = await BusyAsync(tasks);
        var (a, b) = (await Edit(tasks, "A"), await Edit(tasks, "B"));
        var draft = await Edit(tasks, "Draft", dispatch: "confirm");
        using (new FileStream(Path.Combine(_state, "agent-tasks.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.True((await Attach(tasks, b, a)).Error);
            Assert.True((await Attach(tasks, draft, a, dispatch: "immediate")).Error);
            Assert.True((await Call(tasks, AgentTools.Steer, new { id = a, message = "Other", summary = "Other" })).Error);
        }
        Assert.Equal([a, b, draft], Queue(tasks));
        Assert.Equal(("A", "A", 1), (View(tasks, a).Summary, tasks.Read(a)!.Request, View(tasks, a).Requirements.Count));
        Assert.True(View(tasks, draft).CanSend);
        Pass(busy);
        Pass(await StartedAsync("A"));
        await StartedAsync("B");
        Assert.Equal(3, _runs.Count);
    }

    [Fact]
    public async Task AttachingAndStartingAtTheSameTimeNeverSendsTwiceOrLosesARequest()
    {
        await using var tasks = Tasks();
        for (var round = 0; round < 8; round++)
        {
            var busy = "Busy" + round;
            await Edit(tasks, busy);
            var run = await StartedAsync(busy);
            var (a, b) = (await Edit(tasks, "A" + round), await Edit(tasks, "B" + round));
            var attach = Task.Run(() => Attach(tasks, b, a));
            Pass(run);
            var joined = !(await attach).Error;
            var first = await StartedAsync("A" + round);
            Assert.Equal(joined, first.Whole.Contains("B" + round));
            Pass(first);
            if (!joined) Pass(await StartedAsync("B" + round));
            await UntilAsync(() => tasks.Snapshot().All(t => t.Ended != null), "round " + round);
            Assert.Equal(joined ? 0 : 1, _runs.Count(r => r.Message == "B" + round));
        }
    }

    [Fact]
    public async Task QueuedWorkCanBeEditedInItsPlaceUntilItStarts()
    {
        await using var tasks = Tasks();
        var busy = await BusyAsync(tasks);
        var (a, b) = (await Edit(tasks, "A"), await Edit(tasks, "B"));
        var edited = await Call(tasks, AgentTools.Steer, new { id = a, message = "A better", summary = "Better", acceptance = "Verify better", app = "antigravity", effort = "high" });
        Assert.False(edited.Error, edited.Text);
        var row = View(tasks, a);
        Assert.Equal(("Better", "antigravity", 2, AgentTaskStage.Queued, "high"), (row.Summary, row.App, row.Position, row.Stage, row.Effective.Effort));
        Assert.Equal("Verify better", row.Requirements.Single().Acceptance);
        Assert.Equal([a, b], Queue(tasks));
        // It is approved, so it does not go back to a draft.
        Assert.True((await Call(tasks, AgentTools.Steer, new { id = a, dispatch = "confirm" })).Error);
        Assert.False((await Call(tasks, AgentTools.Steer, new { id = a, effort = "default" })).Error);
        Assert.Single(_runs);
        Pass(busy);
        var run = await StartedAsync("A better");
        Assert.Equal("antigravity", run.App);
        Assert.Contains("Verify better", run.Whole);
        // It has started, so this is a correction for the running turn, which this agent cannot take.
        await Call(tasks, AgentTools.Steer, new { id = a, message = "Too late" });
        Assert.Equal("A better", tasks.Read(a)!.Request);
        Pass(run);
        await StartedAsync("B");
    }

    [Fact]
    public async Task ABusyProjectDoesNotSkipTheCountdownAndAQueuedTaskHasNone()
    {
        await using var tasks = Tasks();
        // Nothing runs, so there is time for a second thought.
        var free = await Edit(tasks, "Free", dispatch: "buffered");
        Assert.Equal(AgentTaskStage.PendingDispatch, View(tasks, free).Stage);
        var second = await Edit(tasks, "Second", dispatch: "buffered");
        Assert.True(await tasks.SendDraftAsync(free));
        var run = await StartedAsync("Free");
        // The time for second thoughts is the user's, whether or not something runs.
        tasks.CheckPendingDispatches();
        var medium = await Request(tasks, "Medium", dispatch: "buffered");
        var id = Details(medium).Str("id");
        Assert.All([second, id], each => Assert.Equal((AgentTaskStage.PendingDispatch, true), (View(tasks, each).Stage, View(tasks, each).DispatchAt != null)));
        Assert.True(await tasks.SendDraftAsync(second));
        Assert.True(await tasks.SendDraftAsync(id));
        Assert.Equal((AgentTaskStage.Queued, 3, null, true), (View(tasks, id).Stage, View(tasks, id).Position, View(tasks, id).DispatchAt, View(tasks, id).CanEditQueue));
        var large = await Edit(tasks, "Large", dispatch: "confirm");
        Assert.Equal(AgentTaskStage.Draft, View(tasks, large).Stage);
        Assert.False(tasks.HasPendingDispatch);
        Assert.False((await Call(tasks, AgentTools.Steer, new { id = large, dispatch = "buffered" })).Error);
        Assert.Equal(AgentTaskStage.PendingDispatch, View(tasks, large).Stage);
        Assert.True(await tasks.SendDraftAsync(large));
        Assert.Equal([second, id, large], Queue(tasks));
        Assert.Single(_runs);
        Pass(run);
        await StartedAsync("Second");
    }

    [Fact]
    public async Task EveryNewTaskShowsAllThatHasNotStartedForAReview()
    {
        await using var tasks = Tasks();
        Assert.DoesNotContain("Unstarted:", (await Request(tasks, "Busy")).Text);
        await StartedAsync("Busy");
        Assert.DoesNotContain("Unstarted:", (await Request(tasks, "A")).Text);
        var a = Queue(tasks).Single();
        Assert.True(tasks.MoveTask(await Edit(tasks, "Moved"), a, after: false));
        var added = (await Request(tasks, "B", app: "antigravity")).Text;
        Assert.Contains("tell the user your conclusion", added);
        Assert.Contains("\"summary\":\"A\"", added);
        Assert.Contains("\"user_position\":true", added);
        Assert.Contains("different agents", added);
        Assert.DoesNotContain("\"summary\":\"Busy\"", added[added.IndexOf("Unstarted:")..added.LastIndexOf('\n')]);
        // Another project has its own queue.
        Assert.DoesNotContain("Unstarted:", (await Request(tasks, "Elsewhere", project: Plain("other"))).Text);
        Assert.Contains("different agents", (await Request(tasks, "C", app: "antigravity", group: a)).Text);
    }

    [Fact]
    public async Task OptimizingNeverChangesAPositionOfTheUser()
    {
        await using var tasks = Tasks();
        await BusyAsync(tasks);
        var (a, b, c, d) = (await Edit(tasks, "A"), await Edit(tasks, "B"), await Edit(tasks, "C"), await Edit(tasks, "D"));
        Assert.True(tasks.MoveTask(b, a, after: true));
        async Task<bool> Optimize(string id, string action, string relative) => !(await Call(tasks, AgentTools.Order, new { id, action, relative, optimize = true })).Error;
        Assert.False(await Optimize(b, "before", a));
        Assert.False(await Optimize(d, "before", a));
        Assert.True(await Optimize(d, "before", c));
        Assert.Equal([a, b, d, c], Queue(tasks));
        Assert.Equal([b], tasks.Snapshot().Where(t => t.Movable).Select(t => t.Id).Where(id => Details(Call(tasks, AgentTools.Status, new { id }).Result).GetRawText().Contains("\"manual\":true")));
        // The user can still move all of them.
        Assert.False((await Call(tasks, AgentTools.Order, new { id = c, action = "before", relative = a })).Error);
        Assert.Equal([c, a, b, d], Queue(tasks));
    }

    [Fact]
    public async Task OnlyAnUnusualBranchStandsOut()
    {
        Git(_project, "branch", "master");
        Git(_project, "branch", "topic");
        await using var tasks = Tasks();
        var usual = await Edit(tasks, "Usual");
        var run = await StartedAsync("Usual");
        Assert.Equal(("master", true, false), (View(tasks, usual).Branch, View(tasks, usual).IsUsualBranch, View(tasks, usual).ChoosesBranch));
        var open = await Edit(tasks, "Open");
        Assert.Equal(("", false, true), (View(tasks, open).Branch, View(tasks, open).IsUsualBranch, View(tasks, open).ChoosesBranch));
        var topic = await Edit(tasks, "Topic", branch: "topic");
        var named = await Edit(tasks, "Named", branch: "master");
        await UntilAsync(() => View(tasks, named).IsUsualBranch, "usual branch known");
        Assert.Equal(("topic", false, false), (View(tasks, topic).Branch, View(tasks, topic).IsUsualBranch, View(tasks, topic).ChoosesBranch));
        run.Finish();
    }
}

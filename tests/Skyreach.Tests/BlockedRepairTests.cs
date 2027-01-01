using System.Text.RegularExpressions;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>A task that replaces or repairs blocked work takes its card over once it has started, and keeps it until the work is settled.</summary>
[Collection("Merges 2")]
public sealed class BlockedRepairTests : ParallelWork
{
    // Main itself fails as long as this file is there.
    private const string Check = "if exist broken.txt (echo main is broken & exit 1) else (exit 0)";
    private const string Attention = "SKYREACH-ITEM user | Palette failed. Choose a color\nSKYREACH: attention | A color is needed.";

    private Task<ToolResult> Request(AgentTasks tasks, string message, string repairs = "", string dispatch = "", string continues = "") =>
        Call(tasks, AgentTools.Send, new { project = _project, app = "claude", message, summary = message, repairs, dispatch, continues });

    private async Task<string> Edit(AgentTasks tasks, string message, string repairs = "", string dispatch = "", string continues = "")
    {
        var sent = await Request(tasks, message, repairs, dispatch, continues);
        Assert.False(sent.Error, sent.Text);
        return Details(sent).Str("id");
    }

    private static AgentTaskView? Card(AgentTasks tasks, string id) => tasks.Snapshot().SingleOrDefault(t => t.Id == id);
    private static AgentTaskView View(AgentTasks tasks, string id) => tasks.Snapshot().Single(t => t.Id == id);

    private void Break()
    {
        Write(_project, "broken.txt", "x\n");
        Commit(_project, "Break main", "broken.txt");
    }

    private void Fix()
    {
        Git(_project, "rm", "-q", "broken.txt");
        Git(_project, "commit", "-q", "-m", "Fix main");
    }

    /// <summary>Finished work whose merge is blocked, because main fails its own check.</summary>
    private async Task<(string Id, string Card, string Commit)> BlockedMergeAsync(AgentTasks tasks)
    {
        var (id, run) = await BesideAsync(tasks, "Accounts");
        Break();
        Write(run.Folder, "accounts.txt", "accounts\n");
        var commit = Commit(run.Folder, "Accounts", "accounts.txt");
        End(run);
        await MergeAsync(tasks, id, MergeState.Blocked, MergeNeed.Baseline);
        return (id, AgentTasks.MergePrefix + id, commit);
    }

    [Fact]
    public async Task ASeparateChatThatRepairsMainTakesTheBlockedMergeOverAndItsSuccessSettlesBoth()
    {
        await using var tasks = Merging(check: Check);
        tasks.Start();
        var (id, card, commit) = await BlockedMergeAsync(tasks);
        Assert.Equal(AgentTaskStage.Unresolved, View(tasks, card).Stage);
        // Something else that runs hides nothing, and neither does a repair that still waits.
        await Edit(tasks, "Unrelated");
        var unrelated = await StartedAsync("Unrelated");
        var repair = await Edit(tasks, "Repair main", repairs: id);
        Assert.Equal((AgentTaskStage.Queued, AgentTaskStage.Unresolved), (View(tasks, repair).Stage, View(tasks, card).Stage));
        Assert.Contains("Accounts", View(tasks, repair).Repairs);
        End(unrelated);
        var run = await StartedAsync("Repair main");
        await UntilAsync(() => Card(tasks, card) == null, "the merge gives its card away");
        Assert.Equal(AgentTaskStage.Working, View(tasks, repair).Stage);
        Assert.Equal(MergeState.Blocked, tasks.Merges.Find(id)!.State);
        Fix();
        End(run);
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.True(InMain(commit));
        await UntilAsync(() => View(tasks, repair) is { Stage: AgentTaskStage.Completed, Attention: "" }, "settled");
    }

    [Fact]
    public async Task OnlyTheRepairShowsThatTheMergeStillFailsAlsoAfterARestart()
    {
        string id, card, repair, own;
        await using (var tasks = Merging(check: Check))
        {
            tasks.Start();
            (id, card, _) = await BlockedMergeAsync(tasks);
            repair = await Edit(tasks, "Repair main", repairs: card);
            var run = await StartedAsync("Repair main");
            // The repair did something, but not enough.
            Write(_project, "more.txt", "more\n");
            Commit(_project, "Half a repair", "more.txt");
            End(run);
            // The new state of main is checked again and fails again.
            await UntilAsync(() => tasks.Merges.Find(id) is { State: MergeState.Blocked } m && m.On == Main, "the merge fails again");
            await UntilAsync(() => Card(tasks, repair) is { Stage: AgentTaskStage.Unresolved, Work.Owner: "user" }, "the repair asks for attention");
            Assert.Null(Card(tasks, card));
            Assert.Contains("fails on main already", View(tasks, repair).Attention);
            Assert.Contains("main is broken", tasks.Read(repair)!.Text);
            Assert.Contains($"\"taken_over_by\":\"{repair}\"", (await Call(tasks, AgentTools.Status, new { })).Text.Replace(" ", ""));
            await ReportAsync(tasks, repair);
        }
        // Weeks later it is still there.
        var path = Path.Combine(_state, "interrupted-tasks.json");
        var saved = System.Text.Json.JsonSerializer.Deserialize<AgentTasks.Interrupted[]>(File.ReadAllText(path))!;
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(saved.Select(i => i with { Created = i.Created.AddDays(-30), EndedAt = i.EndedAt.AddDays(-30) })));
        await using var later = Merging(check: Check);
        later.Start();
        await UntilAsync(() => Card(later, repair) is { Stage: AgentTaskStage.Unresolved }, "still open after the restart");
        Assert.Null(Card(later, card));
        // Another chat goes on, by the name of the first repair.
        var second = await Edit(later, "Repair it again", repairs: repair);
        var again = await StartedAsync("Repair it again");
        await UntilAsync(() => Card(later, repair) == null && Card(later, card) == null, "one card is left");
        Fix();
        End(again);
        await MergeAsync(later, id, MergeState.Merged);
        await UntilAsync(() => View(later, second) is { Stage: AgentTaskStage.Completed, Attention: "" }, "settled");
        own = Assert.Single(later.Snapshot(), t => t.Id == repair || t.Id == card || t.Id == second).Id;
        Assert.Equal(second, own);
    }

    [Fact]
    public async Task ACheckThatFailsBecauseOfTheTaskItselfIsTriedAgainAfterTheRepair()
    {
        var fixedNow = Path.Combine(_root.FullName, "fixed.txt");
        await using var tasks = Merging(check: $"if exist \"{fixedNow}\" (exit 0) else if exist *.own (exit 1) else (exit 0)");
        tasks.Start();
        var (id, run) = await BesideAsync(tasks, "Accounts");
        Write(run.Folder, "it.own", "x\n");
        var commit = Commit(run.Folder, "Accounts", "it.own");
        End(run);
        await MergeAsync(tasks, id, MergeState.Blocked, MergeNeed.Check);
        var repair = await Edit(tasks, "Repair the test", repairs: id);
        var fix = await StartedAsync("Repair the test");
        File.WriteAllText(fixedNow, "");
        End(fix);
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.True(InMain(commit));
        await UntilAsync(() => View(tasks, repair) is { Stage: AgentTaskStage.Completed, Attention: "" }, "settled");
    }

    [Fact]
    public async Task AReplacementOfAFailedTaskTakesItsPlaceInTheQueueWhenItStarts()
    {
        await using var tasks = Merging();
        var first = await Edit(tasks, "First");
        (await StartedAsync("First")).Finish("It broke");
        await UntilAsync(() => View(tasks, first).PausedProject, "paused");
        var next = await Edit(tasks, "Next");
        // Not linked, it only waits and hides nothing.
        Assert.Contains("First", View(tasks, next).Blocked);
        var draft = await Edit(tasks, "Replacement", repairs: first, dispatch: "confirm");
        Assert.Equal(AgentTaskStage.Failed, View(tasks, first).Stage);
        Assert.False((await Call(tasks, AgentTools.Steer, new { id = draft, dispatch = "immediate" })).Error);
        var run = await StartedAsync("Replacement");
        await UntilAsync(() => Card(tasks, first) == null, "the failed card goes");
        Assert.Contains("Replacement", View(tasks, next).Blocked);
        // Its own failure holds the queue again, and only it shows that.
        run.Finish("It broke as well");
        await UntilAsync(() => Card(tasks, draft) is { Stage: AgentTaskStage.Failed, PausedProject: true }, "paused by the replacement");
        Assert.Null(Card(tasks, first));
        Assert.DoesNotContain(_runs, r => r.Message == "Next");
        var last = await Edit(tasks, "Another try", repairs: first);
        End(await StartedAsync("Another try"));
        await StartedAsync("Next");
        Assert.Equal(AgentTaskStage.Completed, View(tasks, last).Stage);
        Assert.Null(Card(tasks, first));
        Assert.Null(Card(tasks, draft));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatWasOpenStaysOpenOnTheNewCardUntilThereIsEvidence(bool evidence)
    {
        string first, repair;
        await using (var tasks = Merging())
        {
            first = await Edit(tasks, "Paint it");
            End(await StartedAsync("Paint it"), "Painted.\n" + Attention);
            await UntilAsync(() => View(tasks, first).Stage == AgentTaskStage.Unresolved, "open");
            repair = await Edit(tasks, "Repair the paint", repairs: first);
            var run = await StartedAsync("Repair the paint");
            await UntilAsync(() => Card(tasks, first) == null, "taken over");
            var key = Regex.Match(run.Whole, $"^({first}/[0-9A-F]+) \\|", RegexOptions.Multiline).Groups[1].Value;
            Assert.NotEqual("", key);
            End(run, evidence ? $"Did it.\nSKYREACH-RESOLVED {key} | MET 1 | The user chose blue\nSKYREACH: done | It is blue." : DoneLine);
            await UntilAsync(() => View(tasks, repair).Ended != null, "ended");
            Check(tasks);
            await ReportAsync(tasks, repair);
            await CheckStatusAsync(tasks);
        }
        await using var later = Merging();
        later.Start();
        await CheckStatusAsync(later);
        if (evidence) Assert.Null(Card(later, first));
        else
        {
            Check(later);
            // Taking the one card away takes away all that it stands for.
            Assert.True(later.ResumeProject(repair));
            later.Dismiss(repair);
            Assert.Null(Card(later, first));
            Assert.Null(Card(later, repair));
        }

        // The agent of the chat has to learn of the decision too, with what it needs to settle it.
        async Task CheckStatusAsync(AgentTasks tasks)
        {
            var status = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>((await Call(tasks, AgentTools.Status, new { })).Text);
            Assert.Equal(evidence ? [] : [(first, "user", repair)], status.Items("need_decision").Select(t => (t.Str("id"), t.Str("owner"), t.Str("taken_over_by"))));
        }

        void Check(AgentTasks tasks)
        {
            Assert.Null(Card(tasks, first));
            var view = View(tasks, repair);
            Assert.Equal(evidence ? AgentTaskStage.Completed : AgentTaskStage.Unresolved, view.Stage);
            Assert.Equal(evidence ? [] : ["Palette failed. Choose a color"], view.Work?.Criteria.Select(c => c.Text) ?? []);
        }
    }

    [Fact]
    public async Task ARepairThatNeverStartsGivesNothingUp()
    {
        await using var tasks = Merging(check: Check);
        tasks.Start();
        var (id, card, _) = await BlockedMergeAsync(tasks);
        await Edit(tasks, "Serial");
        var serial = await StartedAsync("Serial");
        var repair = await Edit(tasks, "Repair main", repairs: id);
        Assert.Equal(AgentTaskStage.Unresolved, View(tasks, card).Stage);
        Assert.True(await tasks.StopTaskAsync(repair));
        Assert.Equal(AgentTaskStage.Unresolved, View(tasks, card).Stage);
        End(serial);
    }

    [Fact]
    public async Task TheAgentLearnsWhatIsBlockedAndCanLinkItLater()
    {
        await using var tasks = Merging(check: Check);
        tasks.Start();
        var (id, card, _) = await BlockedMergeAsync(tasks);
        var sent = await Request(tasks, "Look into main");
        Assert.Contains("replaces or repairs one of these blocked items", sent.Text);
        Assert.Contains(card, sent.Text);
        var task = Details(sent).Str("id");
        await StartedAsync("Look into main");
        // Without a link nothing is guessed from what it says.
        Assert.NotNull(Card(tasks, card));
        Assert.True((await Call(tasks, AgentTools.Steer, new { id = task, repairs = "nothing" })).Error);
        Assert.True((await Call(tasks, AgentTools.Steer, new { id = task, repairs = task })).Error);
        Assert.True((await Request(tasks, "Other", repairs: task)).Error);
        Assert.False((await Call(tasks, AgentTools.Steer, new { id = task, repairs = id })).Error);
        Assert.Null(Card(tasks, card));
        Assert.True((await Request(tasks, "Twice", repairs: id)).Error);
        Assert.True((await Call(tasks, AgentTools.Steer, new { id = task, repairs = "none" })).Error);
        Assert.DoesNotContain(_runs, r => r.Message is "Other" or "Twice");
    }

    [Fact]
    public async Task AContinuationNeedsNoLink()
    {
        await using var tasks = Merging();
        var first = await Edit(tasks, "First");
        (await StartedAsync("First")).Finish("It broke");
        await UntilAsync(() => View(tasks, first).PausedProject, "paused");
        var next = await Edit(tasks, "Go on", continues: first);
        End(await StartedAsync("Go on"));
        await UntilAsync(() => View(tasks, next).Stage == AgentTaskStage.Completed, "done");
        Assert.Null(Card(tasks, first));
    }
}

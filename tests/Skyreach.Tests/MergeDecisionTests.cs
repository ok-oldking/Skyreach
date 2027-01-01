using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;

namespace Skyreach.Tests;

/// <summary>Automatic merging: which work may be merged, and what stops it.</summary>
[Collection("Merges 3")]
public sealed class MergeDecisionTests : ParallelWork
{
    [Fact]
    public async Task WhatIsNotCommittedStopsTheMergeUntilItIs()
    {
        await using var tasks = Merging();
        tasks.Start();
        var (id, run) = await BesideAsync(tasks);
        Write(run.Folder, "a.txt", "a\n");
        Commit(run.Folder, "One", "a.txt");
        Write(run.Folder, "forgotten.txt", "forgotten\n");
        var before = Main;
        End(run);
        Assert.Contains("forgotten.txt", (await MergeAsync(tasks, id, MergeState.Blocked, MergeNeed.Commit)).Text);
        Assert.Equal(before, Main);
        var rest = Commit(run.Folder, "Rest", "forgotten.txt");
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.True(InMain(rest));
    }

    [Fact]
    public async Task AConflictIsSolvedOnTheTasksBranchAndThenMerged()
    {
        await using var tasks = Merging();
        var (id, run) = await BesideAsync(tasks);
        Change(run.Folder, "two", "two by the task");
        Commit(run.Folder, "Task", "shared.txt");
        Change(_project, "two", "two by the user");
        var mine = Commit(_project, "User", "shared.txt");
        End(run);
        // Its chat gets the conflict by itself.
        await UntilAsync(() => _runs.Count(r => r.Chat == run.Chat) == 2, "the conflict is back in its chat");
        var again = _runs.Last();
        Assert.Contains("shared.txt", again.Message);
        Assert.Equal((mine, ""), (Main, Git(_project, "status", "--porcelain")));

        Assert.Equal(MergeState.Working, tasks.Merges.Find(id)!.State);
        Assert.Throws<Xunit.Sdk.TrueException>(() => Git(run.Folder, "merge", "-q", "main"));
        Write(run.Folder, "shared.txt", ReadFile(_project, "shared.txt").Replace("two by the user", "two by both"));
        var solved = Commit(run.Folder, "Merge main", "shared.txt");
        End(again);
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.True(InMain(solved));
        Assert.Contains("two by both", ReadFile(_project, "shared.txt"));
    }

    [Fact]
    public async Task AHoldDuringPreparationStopsTheMove()
    {
        string id = "";
        AgentTasks? active = null;
        await using var tasks = Merging(step: step =>
        {
            if (step == "land") Assert.Null(active!.HoldMerge(id));
            return Task.CompletedTask;
        });
        active = tasks;
        (id, var run) = await BesideAsync(tasks);
        Write(run.Folder, "held.txt", "work");
        var commit = Commit(run.Folder, "Held", "held.txt");
        End(run);
        await MergeAsync(tasks, id, MergeState.Blocked, MergeNeed.Hold);
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Id == AgentTasks.MergePrefix + id);
        Assert.False(InMain(commit));
    }

    [Theory]
    [InlineData("Look.\nSKYREACH-HOLD Choose one of the two\nSKYREACH: done | Look at it.", MergeNeed.Hold)]
    [InlineData("SKYREACH: attention | Tests fail.", MergeNeed.Task)]
    [InlineData("Done", MergeNeed.Task)]
    [InlineData(null, MergeNeed.Task)]
    [InlineData("sent", MergeNeed.Hold)]
    public async Task OnlyClearlyFinishedAndWantedWorkIsMergedWithoutTheUser(string? answer, MergeNeed need)
    {
        await using var tasks = Merging();
        var (id, run) = await BesideAsync(tasks, extra: answer == "sent" ? new { project = _project, app = "claude", message = "Change", when = "now", summary = "Change", merge = "hold" } : null);
        Write(run.Folder, "a.txt", "a\n");
        var commit = Commit(run.Folder, "One", "a.txt");
        if (answer == null) run.Finish("It broke.");
        else End(run, answer == "sent" ? DoneLine : answer);
        Assert.DoesNotContain("SKYREACH-HOLD", await ReportAsync(tasks, id));
        await MergeAsync(tasks, id, MergeState.Blocked, need);
        await Task.Delay(200);
        Assert.False(InMain(commit));
        // A report from another agent is no wish of the user.
        Assert.True((await Call(tasks, AgentTools.Integrate, new { id }, maySend: false)).Error);
        Assert.False(InMain(commit));
        Assert.False((await Call(tasks, AgentTools.Integrate, new { id })).Error);
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.True(InMain(commit));
    }

    [Fact]
    public async Task ReleaseWaitingOnThisMergeDoesNotBlockItOrReportTestsPassed()
    {
        await using var tasks = Merging();
        var (id, run) = await BesideAsync(tasks);
        Write(run.Folder, "release.txt", "ready");
        var commit = Commit(run.Folder, "Ready", "release.txt");
        End(run, "SKYREACH-ITEM external | Release waits for merge.\nSKYREACH: waiting | Release waits for merge.");
        var merged = await MergeAsync(tasks, id, MergeState.Merged);
        Assert.True(InMain(commit));
        Assert.Equal(RegressionState.None, merged.Regression);
        Assert.Empty(merged.Passed);
    }

    [Fact]
    public async Task CommitsOfOtherWorkAreNotMergedAlong()
    {
        await using var tasks = Merging();
        Git(_project, "branch", "feature");
        var side = Path.Combine(_root.FullName, "feature");
        Git(_project, "worktree", "add", "-q", side, "feature");
        Write(side, "other.txt", "other\n");
        var foreign = Commit(side, "Other", "other.txt");
        var (id, run) = await BesideAsync(tasks);
        Git(run.Folder, "merge", "-q", "--ff-only", "feature");
        Write(run.Folder, "a.txt", "a\n");
        Commit(run.Folder, "One", "a.txt");
        End(run);
        Assert.Contains("feature", (await MergeAsync(tasks, id, MergeState.Blocked, MergeNeed.Manual)).Text);
        Assert.False(InMain(foreign));
    }

    [Fact]
    public async Task AFollowUpInTheSameWorktreeIsMergedWithItAndAnotherBranchStaysManual()
    {
        await using var tasks = Merging();
        var firstId = await NewAsync(tasks, "antigravity", "Busy");
        var busy = await StartedAsync("Busy");
        var id = await NewAsync(tasks, "claude", "Change");
        var run = await StartedAsync("Change");
        await SendAsync(tasks, new { project = _project, app = "claude", message = "Then", when = "now", summary = "Then", after = id });
        busy.Finish();
        await ReportAsync(tasks, firstId);
        Write(run.Folder, "a.txt", "a\n");
        var one = Commit(run.Folder, "One", "a.txt");
        End(run);
        var then = await StartedAsync("Then");
        Assert.Equal(run.Folder, then.Folder);
        await Task.Delay(200);
        Assert.False(InMain(one));
        Write(run.Folder, "b.txt", "b\n");
        var two = Commit(run.Folder, "Two", "b.txt");
        End(then);
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.True(InMain(one) && InMain(two));

        Git(_project, "checkout", "-q", "-b", "feature");
        var (other, _) = await BesideAsync(tasks, "On a feature branch");
        Assert.Null(tasks.Merges.Find(other));
    }
}

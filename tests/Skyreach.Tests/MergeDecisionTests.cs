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
    public async Task AFailedCheckKeepsMainAndTellsWhoseFailureItIs()
    {
        await using var tasks = Merging(check: "git ls-files --error-unmatch \"o*.txt\"");
        var (id, run) = await BesideAsync(tasks);
        Git(run.Folder, "rm", "-q", "old.txt");
        Git(run.Folder, "commit", "-q", "-m", "Remove");
        var before = Main;
        End(run);
        var failed = await MergeAsync(tasks, id, MergeState.Blocked, MergeNeed.Check);
        Assert.Contains("o*.txt", failed.Output);
        Assert.Contains("o*.txt", tasks.Read(AgentTasks.MergePrefix + id)!.Text);
        Assert.Equal((before, "old\n"), (Main, ReadFile(_project, "old.txt")));

        // Broken before the task already. It goes on when the main branch is repaired.
        Assert.Null(tasks.ConfirmMergeCommand(_project, "git ls-files --error-unmatch \"r*.txt\""));
        await tasks.ReleaseMergeAsync(id);
        await MergeAsync(tasks, id, MergeState.Blocked, MergeNeed.Baseline);
        Assert.Equal(before, Main);
        Write(_project, "repaired.txt", "x\n");
        Commit(_project, "Repair", "repaired.txt");
        tasks.SetAutoMerge(true);
        await MergeAsync(tasks, id, MergeState.Merged);
    }

    [Fact]
    public async Task AMergeThatIsHeldDuringItsCheckGetsNoSecondTryAndNoCheckOfMain()
    {
        var count = Path.Combine(_root.FullName, "checks.txt");
        var id = "";
        AgentTasks? tasks = null;
        await using (tasks = Merging(check: $"echo x>>\"{count}\" & exit 1", step: step =>
        {
            if (step == "check") Assert.Null(tasks!.HoldMerge(id));
            return Task.CompletedTask;
        }))
        {
            (id, var run) = await BesideAsync(tasks);
            Write(run.Folder, "a.txt", "a\n");
            Commit(run.Folder, "One", "a.txt");
            End(run);
            await MergeAsync(tasks, id, MergeState.Blocked, MergeNeed.Hold);
            await UntilAsync(() => File.Exists(count), "the check runs");
            // The next one in the queue is only checked when this one is over.
            Assert.Null(await tasks.ReleaseMergeAsync(id));
            await UntilAsync(() => File.ReadAllLines(count).Length == 2 && tasks.Merges.Find(id)!.Hold != null, "the second check runs");
        }
        Assert.Equal(2, File.ReadAllLines(count).Length);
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
    public async Task ATaskCannotChangeWhatTheConfirmedCommandRuns()
    {
        Write(_project, "tools/check.cmd", "@exit /b 0\r\n");
        Commit(_project, "Check", "tools/check.cmd");
        await using var tasks = Merging(check: OperatingSystem.IsWindows() ? "call tools\\check.cmd" : "true tools/check.cmd");
        var (id, run) = await BesideAsync(tasks);
        Write(run.Folder, "tools/check.cmd", "@rem changed\r\n@exit /b 0\r\n");
        var commit = Commit(run.Folder, "Change the check", "tools/check.cmd");
        End(run);
        await MergeAsync(tasks, id, MergeState.Blocked, MergeNeed.Script);
        Assert.False(InMain(commit));
        Assert.Contains("tools/check.cmd", await tasks.ReleaseMergeAsync(id));
        Assert.False(InMain(commit));
        Assert.Null(await tasks.ReleaseMergeAsync(id, looked: true));
        await MergeAsync(tasks, id, MergeState.Merged);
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

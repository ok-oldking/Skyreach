using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;

namespace Skyreach.Tests;

/// <summary>Automatic merging: how checked commits get into the local main branch, also across a crash, without touching anything else.</summary>
[Collection("Merges 1")] // These classes start many processes. More than three at once leave too little for the tests with real speech.
public sealed class MergeLandingTests : ParallelWork
{
    [Fact]
    public async Task FinishedCommitsReachMainWithoutACheckAndNothingElseIsTouched()
    {
        Write(_project, "staged.txt", "staged\n");
        Git(_project, "add", "staged.txt");
        Write(_project, "old.txt", "edited by the user\n");
        Write(_project, "untracked.txt", "untracked\n");
        Write(_project, "my.secret", "ignored\n");
        var status = Git(_project, "status", "--porcelain", "--ignored");
        await using var tasks = Merging();
        tasks.Start();
        var (id, run) = await BesideAsync(tasks);

        // Only what is committed is there.
        Assert.Equal("old\n", ReadFile(run.Folder, "old.txt"));
        Assert.Equal("", Git(run.Folder, "status", "--porcelain", "--ignored"));
        Assert.Contains("staged.txt", run.Whole);
        Assert.Contains("SKYREACH-HOLD", run.Whole);
        Write(run.Folder, "a.cs", "a\n");
        var one = Commit(run.Folder, "One", "a.cs");
        Change(run.Folder, "two", "two by the task");
        var two = Commit(run.Folder, "Two", "shared.txt");
        var before = Main;
        End(run);
        Assert.Contains("by itself", await ReportAsync(tasks, id));

        var merge = await MergeAsync(tasks, id, MergeState.Merged);
        Assert.Equal(merge.Candidate, Main);
        Assert.Equal($"{before} {two}", Git(_project, "show", "-s", "--format=%P", "main"));
        Assert.True(InMain(one) && InMain(two));
        Assert.Equal("a\n", ReadFile(_project, "a.cs"));
        Assert.Equal(status, Git(_project, "status", "--porcelain", "--ignored"));
        Assert.Equal(("edited by the user\n", "ignored\n"), (ReadFile(_project, "old.txt"), ReadFile(_project, "my.secret")));
        Assert.Contains("skyreach/" + id, Git(_project, "branch", "--list"));
        Assert.True(Directory.Exists(run.Folder));
        Assert.Contains(tasks.Snapshot(), t => t.Id == AgentTasks.MergePrefix + id && t.Stage == AgentTaskStage.Completed);
    }

    [Fact]
    public async Task SimultaneousRequestsShareOneIntegratedRegression()
    {
        List<string> runs = [];
        await using var tasks = Merging(regression: (revision, _) =>
        {
            runs.Add(revision);
            return Task.FromResult<(bool, string?)>((true, "Tests complete"));
        });
        var busyId = await NewAsync(tasks, "antigravity", "Busy");
        var busy = await StartedAsync("Busy");
        var ids = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => NewAsync(tasks, i % 2 == 0 ? "claude" : "antigravity", "Task " + i)));
        List<string> commits = [];
        for (var i = 0; i < 4; i++)
        {
            var run = await StartedAsync("Task " + i);
            Write(run.Folder, $"file{i}.txt", i + "\n");
            commits.Add(Commit(run.Folder, "Commit " + i, $"file{i}.txt"));
        }
        // The one in the project's folder commits there meanwhile.
        Write(_project, "direct.txt", "direct\n");
        commits.Add(Commit(_project, "Direct", "direct.txt"));
        for (var i = 0; i < 4; i++) End(await StartedAsync("Task " + i), "SKYREACH-REGRESSION\n" + DoneLine);
        foreach (var id in ids) await MergeAsync(tasks, id, MergeState.Waiting);
        Assert.Empty(runs);
        Assert.False(File.Exists(Path.Combine(_project, "file0.txt")));
        busy.Finish();
        foreach (var id in ids) await MergeAsync(tasks, id, MergeState.Merged);
        Assert.All(commits, c => Assert.True(InMain(c)));
        Assert.Equal("4", Git(_project, "rev-list", "--count", "--merges", "main"));
        Assert.Equal("", Git(_project, "status", "--porcelain"));
        await UntilAsync(() => ids.All(id => tasks.Merges.Find(id)?.Regression == RegressionState.Passed), "results saved");
        Assert.Equal([Main], runs);
        Assert.All(ids, id => Assert.Equal(Main, tasks.Merges.Find(id)!.TestedRevision));
    }

    [Fact]
    public async Task MatchingParentsAloneDoNotAuthorizeASavedTree()
    {
        var merge = OldMerge("cafe0001", "ready.txt", MergeState.Queued, MergeNeed.None);
        var wrong = Git(_project, "commit-tree", Main + "^{tree}", "-p", Main, "-p", merge.Commit, "-m", "Wrong tree");
        var next = await BranchMerges.CombineAsync(merge with { On = Main, Candidate = wrong }, default);
        Assert.NotEqual(wrong, next.Candidate);
        Assert.Equal("x", Git(_project, "show", next.Candidate + ":ready.txt").Trim());
        Assert.Equal(next.Candidate, (await BranchMerges.CombineAsync(next, default)).Candidate);
    }

    [Fact]
    public async Task WhenMainMovesBeforeLandingTheCandidateIsRebuilt()
    {
        string? late = null;
        await using var tasks = Merging(step: step =>
        {
            if (step == "land" && late == null)
            {
                Write(_project, "late.txt", "late\n");
                late = Commit(_project, "Late", "late.txt");
            }
            return Task.CompletedTask;
        });
        var (id, run) = await BesideAsync(tasks);
        Write(run.Folder, "a.txt", "a\n");
        var commit = Commit(run.Folder, "One", "a.txt");
        End(run);
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.Empty(tasks.Merges.Find(id)!.Passed);
        Assert.Equal($"{late} {commit}", Git(_project, "show", "-s", "--format=%P", "main"));
    }

    [Fact]
    public async Task FilesOfTheUserInTheWayAreKeptAndTheMergeWaits()
    {
        await using var tasks = Merging();
        tasks.Start();
        var (id, run) = await BesideAsync(tasks);
        Change(run.Folder, "two", "two by the task");
        Write(run.Folder, "my.secret", "of the task\n");
        Commit(run.Folder, "One", "shared.txt", "my.secret");
        Write(_project, "my.secret", "of the user\n");
        Change(_project, "eight", "eight by the user");
        var before = Main;
        End(run);
        Assert.Contains("shared.txt", (await MergeAsync(tasks, id, MergeState.Waiting, MergeNeed.Folder)).Text);
        Assert.Contains("eight by the user", ReadFile(_project, "shared.txt"));
        Commit(_project, "User", "shared.txt");
        await UntilAsync(() => tasks.Merges.Find(id)!.Text.Contains("my.secret"), "the ignored file is noticed");
        Assert.Equal("of the user\n", ReadFile(_project, "my.secret"));
        Assert.NotEqual(before, Main);
        File.Move(Path.Combine(_project, "my.secret"), Path.Combine(_project, "moved.secret"));
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.Equal("of the user\n", ReadFile(_project, "moved.secret"));
    }

    [Fact]
    public async Task AFileThatCannotBeWrittenPutsTheProjectBack()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var tasks = Merging();
        tasks.Start();
        var (id, run) = await BesideAsync(tasks);
        Write(run.Folder, "a.txt", "a\n");
        Change(run.Folder, "two", "two by the task");
        Commit(run.Folder, "One", "a.txt", "shared.txt");
        var before = Main;
        using (File.Open(Path.Combine(_project, "shared.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            End(run);
            await MergeAsync(tasks, id, MergeState.Waiting, MergeNeed.Folder);
            Assert.Equal(before, Main);
            Assert.Equal("", Git(_project, "status", "--porcelain"));
            Assert.False(File.Exists(Path.Combine(_project, "a.txt")));
        }
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.Equal("", Git(_project, "status", "--porcelain"));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("half")]
    [InlineData("after")]
    [InlineData("foreign")]
    public async Task ACrashWhileTheProjectMovesIsFinishedOrTakenBack(string crash)
    {
        string id, commit;
        BranchMerge merge;
        await using (var tasks = Merging(step: step => step == "move" ? throw new InvalidOperationException("Crash") : Task.CompletedTask, retry: TimeSpan.FromHours(1)))
        {
            (id, var run) = await BesideAsync(tasks);
            Write(run.Folder, "a.txt", "a\n");
            Change(run.Folder, "two", "two by the task");
            commit = Commit(run.Folder, "One", "a.txt", "shared.txt");
            End(run);
            await ReportAsync(tasks, id);
            merge = await MergeAsync(tasks, id, MergeState.Landing);
        }
        if (crash is "half" or "foreign") Write(_project, "a.txt", "a\n");
        if (crash == "foreign") Change(_project, "two", "two by the user");
        if (crash == "after") Git(_project, "merge", "-q", "--ff-only", merge.Candidate);

        await using var next = Merging();
        next.Start();
        if (crash is "foreign" or "half")
        {
            await MergeAsync(next, id, MergeState.Waiting, MergeNeed.Folder);
            if (crash == "foreign") Assert.Contains("two by the user", ReadFile(_project, "shared.txt"));
            Assert.False(InMain(commit));
            return;
        }
        await MergeAsync(next, id, MergeState.Merged);
        Assert.Equal(merge.Candidate, Main);
        Assert.True(InMain(commit));
        Assert.Equal("", Git(_project, "status", "--porcelain"));
    }

    [Fact]
    public async Task WorkThatEndedOrWaitedBeforeARestartIsNotForgotten()
    {
        string id, commit;
        await using (var tasks = Merging())
        {
            (id, var run) = await BesideAsync(tasks);
            Write(run.Folder, "a.cs", "a\n");
            commit = Commit(run.Folder, "One", "a.cs");
            Assert.Null(tasks.SetAutoMerge(false));
            End(run);
            await ReportAsync(tasks, id);
            await MergeAsync(tasks, id, MergeState.Queued);
            // As if Skyreach had been killed while it checked, or before it looked at the ended task.
            Assert.NotNull(tasks.Merges.Update(id, m => m.At(MergeState.Working)));
        }
        await using (var tasks = Merging())
        {
            tasks.Start();
            Assert.Null(tasks.SetAutoMerge(true));
            await MergeAsync(tasks, id, MergeState.Merged);
        }
        Assert.True(InMain(commit));
    }
}

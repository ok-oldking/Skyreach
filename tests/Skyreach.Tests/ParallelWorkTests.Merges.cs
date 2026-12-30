using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Automatic mode: commits of finished tasks go into the local main branch, checked and without touching anything else.</summary>
public sealed partial class ParallelWorkTests
{
    private const string DoneLine = "Did it.\nSKYREACH: done | It is done.";
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(150);

    private AgentTasks Merging(bool confirmed = true, Func<string, Task>? step = null, TimeSpan? retry = null, string check = "git --version")
    {
        var tasks = new AgentTasks((account, _) => Task.FromResult<ICodexAppServer>(account.IsDefault ? _codex : _second), _state, TimeProvider.System, _claude, _antigravity) { MergeStep = step, MergeRetry = retry ?? Soon };
        tasks.Merges.AutoByDefault = _ => true;
        if (confirmed) Assert.Null(tasks.ConfirmMergeCommand(_project, check));
        return tasks;
    }

    private string Main => Git(_project, "rev-parse", "refs/heads/main");
    private bool InMain(string commit) => Git(_project, "branch", "--contains", commit, "--list", "main").Length > 0;

    private static string Commit(string folder, string message, params string[] files)
    {
        Git(folder, ["add", "-f", "--", .. files]);
        Git(folder, "commit", "-q", "-m", message);
        return Git(folder, "rev-parse", "HEAD");
    }

    private static async Task<BranchMerge> MergeAsync(AgentTasks tasks, string id, MergeState state, MergeNeed need = MergeNeed.None)
    {
        BranchMerge? merge = null;
        try { await UntilAsync(() => (merge = tasks.Merges.Find(id)) is { } m && m.State == state && m.Need == need, $"merge is {state} {need}"); }
        catch (Exception error) { throw new InvalidOperationException($"{merge?.State} {merge?.Need}: {merge?.Text}\n{merge?.Output}", error); }
        return merge!;
    }

    /// <summary>A task beside another one that only keeps the project's folder busy and then ends.</summary>
    private async Task<(string Id, Run Run)> BesideAsync(AgentTasks tasks, string message = "Change", string app = "claude", object? extra = null)
    {
        var first = await NewAsync(tasks, "antigravity", "Busy " + message);
        var busy = await StartedAsync("Busy " + message);
        var id = extra == null ? await NewAsync(tasks, app, message) : await SendAsync(tasks, extra);
        var run = await StartedAsync(message);
        busy.Finish();
        await ReportAsync(tasks, first);
        Assert.NotEqual(_project, run.Folder);
        return (id, run);
    }

    private static void End(Run run, string answer = DoneLine)
    {
        run.Answer = answer;
        run.Finish();
    }

    [Fact]
    public async Task FinishedCommitsReachMainOnceTheUserConfirmedTheCheckAndNothingElseIsTouched()
    {
        Write(_project, "staged.txt", "staged\n");
        Git(_project, "add", "staged.txt");
        Write(_project, "old.txt", "edited by the user\n");
        Write(_project, "untracked.txt", "untracked\n");
        Write(_project, "my.secret", "ignored\n");
        var status = Git(_project, "status", "--porcelain", "--ignored");
        await using var tasks = Merging(confirmed: false);
        tasks.Start();
        var (id, run) = await BesideAsync(tasks);

        // Only what is committed is there.
        Assert.Equal("old\n", ReadFile(run.Folder, "old.txt"));
        Assert.Equal("", Git(run.Folder, "status", "--porcelain", "--ignored"));
        Assert.Contains("staged.txt", run.Whole);
        Assert.Contains("SKYREACH-HOLD", run.Whole);
        Write(run.Folder, "a.txt", "a\n");
        var one = Commit(run.Folder, "One", "a.txt");
        Change(run.Folder, "two", "two by the task");
        var two = Commit(run.Folder, "Two", "shared.txt");
        var before = Main;
        End(run);
        Assert.Contains("by itself", await ReportAsync(tasks, id));

        await MergeAsync(tasks, id, MergeState.Waiting, MergeNeed.Command);
        Assert.Contains(tasks.Snapshot(), t => t is { Id: var row, Stage: AgentTaskStage.Unresolved, Work.Owner: "user" } && row == AgentTasks.MergePrefix + id);
        Assert.Contains("Confirm the command", (await Call(tasks, AgentTools.Status, new { })).Text);
        Assert.NotNull(await tasks.ReleaseMergeAsync(id));
        Assert.Equal(before, Main);

        Assert.Null(tasks.ConfirmMergeCommand(_project, "git ls-files --error-unmatch \"a*.txt\""));
        var merge = await MergeAsync(tasks, id, MergeState.Merged);
        Assert.Equal(merge.Candidate, Main);
        Assert.Equal($"{before} {two}", Git(_project, "show", "-s", "--format=%P", "main"));
        Assert.True(InMain(one) && InMain(two));
        Assert.Equal("a\n", ReadFile(_project, "a.txt"));
        Assert.Equal(status, Git(_project, "status", "--porcelain", "--ignored"));
        Assert.Equal(("edited by the user\n", "ignored\n"), (ReadFile(_project, "old.txt"), ReadFile(_project, "my.secret")));
        Assert.Contains("skyreach/" + id, Git(_project, "branch", "--list"));
        Assert.True(Directory.Exists(run.Folder));
        Assert.Contains(tasks.Snapshot(), t => t.Id == AgentTasks.MergePrefix + id && t.Stage == AgentTaskStage.Completed);
    }

    [Fact]
    public async Task ManyTasksThatEndAtOnceAreMergedOneByOneAndEachIsChecked()
    {
        var count = Path.Combine(_root.FullName, "checks.txt");
        await using var tasks = Merging(check: $"echo x>>\"{count}\"");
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
        for (var i = 0; i < 4; i++) End(await StartedAsync("Task " + i));
        await Task.Delay(300);
        Assert.False(File.Exists(Path.Combine(_project, "file0.txt")));
        busy.Finish();
        foreach (var id in ids) await MergeAsync(tasks, id, MergeState.Merged);
        Assert.All(commits, c => Assert.True(InMain(c)));
        Assert.Equal("4", Git(_project, "rev-list", "--count", "--merges", "main"));
        Assert.Equal("", Git(_project, "status", "--porcelain"));
        Assert.True(File.ReadAllLines(count).Length >= 4);
    }

    [Fact]
    public async Task WhenMainMovesDuringTheCheckTheNewCombinationIsCheckedToo()
    {
        var count = Path.Combine(_root.FullName, "checks.txt");
        string? late = null;
        await using var tasks = Merging(check: $"echo x>>\"{count}\"", step: step =>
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
        Assert.Equal(2, File.ReadAllLines(count).Length);
        Assert.Equal($"{late} {commit}", Git(_project, "show", "-s", "--format=%P", "main"));
    }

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
        Assert.Contains("shared.txt", (await MergeAsync(tasks, id, MergeState.Blocked, MergeNeed.Conflict)).Text);
        Assert.Equal((mine, ""), (Main, Git(_project, "status", "--porcelain")));

        var more = await SendAsync(tasks, new { chat = run.Chat, message = "Solve it", when = "now", summary = "Solve it" });
        var again = await StartedAsync("Solve it");
        Assert.Equal(MergeState.Working, tasks.Merges.Find(id)!.State);
        Assert.Throws<Xunit.Sdk.TrueException>(() => Git(run.Folder, "merge", "-q", "main"));
        Write(run.Folder, "shared.txt", ReadFile(_project, "shared.txt").Replace("two by the user", "two by both"));
        var solved = Commit(run.Folder, "Merge main", "shared.txt");
        End(again);
        await ReportAsync(tasks, more);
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
        tasks.SetAutoMerge(_project, true);
        await MergeAsync(tasks, id, MergeState.Merged);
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

        await using var next = Merging(confirmed: false);
        next.Start();
        if (crash == "foreign")
        {
            await MergeAsync(next, id, MergeState.Waiting, MergeNeed.Folder);
            Assert.Contains("two by the user", ReadFile(_project, "shared.txt"));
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
        await using (var tasks = Merging(confirmed: false))
        {
            (id, var run) = await BesideAsync(tasks);
            Write(run.Folder, "a.txt", "a\n");
            commit = Commit(run.Folder, "One", "a.txt");
            End(run);
            await ReportAsync(tasks, id);
            await MergeAsync(tasks, id, MergeState.Waiting, MergeNeed.Command);
            // As if Skyreach had been killed while it checked, or before it looked at the ended task.
            Assert.NotNull(tasks.Merges.Update(id, m => m.At(MergeState.Working)));
        }
        await using (var tasks = Merging())
        {
            tasks.Start();
            await MergeAsync(tasks, id, MergeState.Merged);
        }
        Assert.True(InMain(commit));
    }

    [Fact]
    public async Task OlderWorktreesAreNeverTakenInAndManualProjectsWorkAsBefore()
    {
        await using var tasks = Merging();
        Assert.Null(tasks.SetAutoMerge(_project, false));
        Write(_project, "mine.txt", "mine\n");
        var (id, run) = await BesideAsync(tasks);
        Assert.Equal("mine\n", ReadFile(run.Folder, "mine.txt"));
        Assert.Null(tasks.SetAutoMerge(_project, true));
        Write(run.Folder, "a.txt", "a\n");
        var commit = Commit(run.Folder, "One", "a.txt");
        End(run);
        await ReportAsync(tasks, id);
        await Task.Delay(200);
        Assert.Empty(tasks.Merges.All);
        Assert.False(InMain(commit));
        Assert.True((await IntegrateAsync(tasks, id)).Done);
        Assert.Equal("a\n", ReadFile(_project, "a.txt"));

        // Switched off after it was queued, it stays on its branch.
        Git(_project, "checkout", "-q", "main");
        var (other, second) = await BesideAsync(tasks, "Second");
        Write(second.Folder, "b.txt", "b\n");
        commit = Commit(second.Folder, "Two", "b.txt");
        Assert.Null(tasks.SetAutoMerge(_project, false));
        End(second);
        await ReportAsync(tasks, other);
        await Task.Delay(200);
        Assert.False(InMain(commit));
        Assert.Null(tasks.SetAutoMerge(_project, true));
        await MergeAsync(tasks, other, MergeState.Merged);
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
        Assert.Null(tasks.ConfirmMergeCommand(_project, Assert.Single(tasks.MergeProjects()).Command));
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

    [Fact]
    public void TheConfirmationIsForOneCommandAndADamagedQueueIsNeverReplaced()
    {
        var repo = BranchMerges.RepoOf(_project)!;
        var merges = new BranchMerges(_state) { AutoByDefault = _ => false };
        Assert.False(merges.IsAuto(repo, _project));
        Assert.True(merges.SetAuto(repo, _project, true));
        Assert.Null(merges.ProjectOf(repo, _project).Key);
        Assert.True(merges.Confirm(repo, _project, "dotnet test"));
        var file = Path.Combine(_state, "branch-merges.json");
        Assert.NotNull(new BranchMerges(_state).ProjectOf(repo, _project).Key);
        File.WriteAllText(file, File.ReadAllText(file).Replace("dotnet test", "dotnet evil"));
        Assert.Null(new BranchMerges(_state).ProjectOf(repo, _project).Key);
        // The file before this one is used when the last one is damaged, and with neither nothing goes on.
        File.WriteAllText(file, "{");
        Assert.False(new BranchMerges(_state).Failed);
        File.WriteAllText(file + ".bak", "{");
        var broken = new BranchMerges(_state) { AutoByDefault = _ => true };
        Assert.True(broken.Failed);
        Assert.False(broken.IsAuto(repo, _project));
        Assert.False(broken.SetAuto(repo, _project, true));
        Assert.Equal("{", File.ReadAllText(file));
    }
}

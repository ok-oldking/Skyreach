using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Work that the user takes out of the serial queue, and how its commits get in while that queue goes on.</summary>
[Collection("Merges 2")]
public sealed class ParallelQueueTests : ParallelWork
{
    private Task<string> Edit(AgentTasks tasks, string message, string files = "", string after = "", string branch = "", string dispatch = "") =>
        SendAsync(tasks, new { project = _project, app = "claude", message, summary = message, files, after, branch, dispatch });

    private static AgentTaskView View(AgentTasks tasks, string id) => tasks.Snapshot().Single(t => t.Id == id);

    private async Task<Run> ApartAsync(AgentTasks tasks, string id, string message)
    {
        Assert.Null(await tasks.StartParallelAsync(id));
        var run = await StartedAsync(message);
        Assert.NotEqual(_project, run.Folder);
        Assert.Contains("worktree of its own", run.Whole);
        return run;
    }

    private static string CommitFile(Run run, string file, string text)
    {
        Write(run.Folder, file, text);
        return Commit(run.Folder, "Change " + file, file);
    }

    [Fact]
    public async Task EachQueuedTaskHasAdviceThatFollowsWhatRuns()
    {
        await using var tasks = Merging();
        await Edit(tasks, "Fix shared.txt");
        var run = await StartedAsync("Fix shared.txt");
        var same = await Edit(tasks, "Also change shared.txt");
        var other = await Edit(tasks, "Change old.txt");
        var unknown = await Edit(tasks, "Make it nicer");
        var told = await Edit(tasks, "New page", files: "src/new/, ./src/page.cs");
        var follows = await Edit(tasks, "Then", after: other);
        var named = await Edit(tasks, "Named", branch: "main");
        async Task Advice(string id, bool possible, bool recommended, string reason)
        {
            try { await UntilAsync(() => View(tasks, id).Parallel is { } a && (a.Possible, a.Recommended) == (possible, recommended) && a.Reason.Contains(reason), "advice"); }
            catch (Exception error) { throw new InvalidOperationException($"{View(tasks, id).Summary}: {View(tasks, id).Parallel}", error); }
        }
        await Advice(same, true, false, "same files: shared.txt");
        await Advice(other, false, false, "builds on it");
        await Advice(unknown, true, false, "not known which files it changes");
        await Advice(told, true, true, "new, page.cs");
        await Advice(follows, false, false, "result of another task");
        await Advice(named, false, false, "branch");
        Assert.Null(View(tasks, tasks.Snapshot().Single(t => t.Stage == AgentTaskStage.Working).Id).Parallel);
        Assert.Contains("\"parallel\":{", (await Call(tasks, AgentTools.Status, new { id = told })).Text.Replace(" ", ""));
        Assert.True(await tasks.StopTaskAsync(follows));
        await Advice(other, true, true, "old.txt");
        // The next one starts, and what it is about counts from now on.
        run.Finish();
        await StartedAsync("Also change shared.txt");
        Assert.True(tasks.MoveTask(unknown, other, after: false));
        await Advice(other, true, true, "old.txt");
        // The running task changes a file that nobody had named.
        Write(_project, "old.txt", "changed\n");
        (await StartedAsync("Also change shared.txt")).Finish();
        await StartedAsync("Make it nicer");
        await Advice(other, true, false, "same files: old.txt");
    }

    [Fact]
    public async Task TheButtonStartsAnyNumberAtOnceAndTheQueueStaysSerial()
    {
        await using var tasks = Merging();
        await Edit(tasks, "Serial");
        var serial = await StartedAsync("Serial");
        List<string> ids = [];
        for (var i = 0; i < 5; i++) ids.Add(await Edit(tasks, "Apart " + i, dispatch: i == 4 ? "confirm" : ""));
        var last = await Edit(tasks, "Last");
        // Two clicks are one start.
        var twice = await Task.WhenAll(tasks.StartParallelAsync(ids[0]), tasks.StartParallelAsync(ids[0]));
        Assert.Single(twice, r => r == null);
        foreach (var id in ids.Skip(1)) Assert.Null(await tasks.StartParallelAsync(id));
        var runs = new List<Run>();
        for (var i = 0; i < 5; i++) runs.Add(await StartedAsync("Apart " + i));
        Assert.Equal(6, runs.Append(serial).Select(r => r.Folder).Distinct().Count());
        Assert.Equal(_project, serial.Folder);
        Assert.Equal((2, AgentTaskStage.Queued), (View(tasks, last).Position, View(tasks, last).Stage));
        Assert.All(ids, id => Assert.Equal((0, "skyreach/" + id, false), (View(tasks, id).Position, View(tasks, id).Branch, View(tasks, id).IsUsualBranch)));
        // A failure there is no reason to stop the queue.
        runs[0].Finish("It broke");
        await ReportAsync(tasks, ids[0]);
        Assert.False(View(tasks, ids[0]).PausedProject);
        serial.Finish();
        await StartedAsync("Last");
        Assert.Equal(7, _runs.Count);
    }

    [Fact]
    public async Task WhatCannotRunApartStaysInTheQueue()
    {
        await using var tasks = Merging();
        await Edit(tasks, "Serial");
        var serial = await StartedAsync("Serial");
        var (a, b) = (await Edit(tasks, "A"), await Edit(tasks, "B", after: ""));
        var then = await Edit(tasks, "Then", after: b);
        Assert.Contains("result", await tasks.StartParallelAsync(then));
        Assert.Contains("builds", await tasks.StartParallelAsync(b));
        Assert.True((await Call(tasks, AgentTools.Order, new { id = b, action = "parallel" })).Error);
        Assert.True((await Call(tasks, AgentTools.Order, new { id = a, action = "parallel" }, maySend: false)).Error);
        using (new FileStream(Path.Combine(_state, "agent-tasks.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Contains("stays in the queue", await tasks.StartParallelAsync(a));
        Assert.Equal([a, b, then], tasks.Snapshot().Where(t => t.Movable).Select(t => t.Id));
        Assert.Single(_runs);
        Assert.False((await Call(tasks, AgentTools.Order, new { id = a, action = "parallel" })).Error);
        Assert.NotEqual(_project, (await StartedAsync("A")).Folder);
        serial.Finish();
        await StartedAsync("B");
    }

    [Fact]
    public async Task WithoutAWorktreeItNeverFallsBackToTheProjectsFolder()
    {
        await using var tasks = Merging();
        await Edit(tasks, "Serial");
        await StartedAsync("Serial");
        var id = await Edit(tasks, "Apart");
        // Git cannot make skyreach/<id> then, wherever the worktree would be.
        Git(_project, "branch", "skyreach");
        Assert.Null(await tasks.StartParallelAsync(id));
        await ReportAsync(tasks, id);
        Assert.Equal(AgentTaskStage.Failed, View(tasks, id).Stage);
        Assert.Single(_runs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckedWorkWaitsForTheWriterEvenWhenNothingOverlaps(bool dirty)
    {
        await using var tasks = Merging(retry: TimeSpan.FromHours(1));
        tasks.Start();
        await Edit(tasks, "Serial");
        var serial = await StartedAsync("Serial");
        var id = await Edit(tasks, "Apart");
        var run = await ApartAsync(tasks, id, "Apart");
        await Edit(tasks, "Next");
        if (dirty)
        {
            Change(_project, "two", "two in work");
            Write(_project, "staged.txt", "staged\n");
            Git(_project, "add", "staged.txt");
        }
        var status = Git(_project, "status", "--porcelain");
        var before = Main;
        var commit = CommitFile(run, "apart.txt", "apart\n");
        End(run);
        var ready = await MergeAsync(tasks, id, MergeState.Waiting);
        Assert.NotEmpty(ready.Passed);
        Assert.Equal(before, Main);
        Assert.False(File.Exists(Path.Combine(_project, "apart.txt")));
        serial.Finish();
        await StartedAsync("Next");
        Assert.True(InMain(commit));
        Assert.Equal(ready.Candidate, Main);
        Assert.Equal((status, "apart\n"), (Git(_project, "status", "--porcelain"), ReadFile(_project, "apart.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadsRunThroughoutTheMergeAndTheNextWriterResumesEvenAfterFailure(bool fails)
    {
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var moving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var tasks = Merging(retry: TimeSpan.FromHours(1),
            check: fails ? "if exist *.bad (exit 1) else (exit 0)" : "git --version",
            step: step => step switch { "check" => checking.Task, "move" => moving.Task, _ => Task.CompletedTask });
        var (id, run) = await BesideAsync(tasks);
        var commit = CommitFile(run, fails ? "wrong.bad" : "good.txt", "change\n");
        End(run);
        try
        {
            await MergeAsync(tasks, id, MergeState.Checking);
            var next = await Edit(tasks, "Next");
            await UntilAsync(() => View(tasks, next).Blocked.Length > 0, "writer waits for the check");
            Assert.True(View(tasks, next).Movable);
            var independent = await Edit(tasks, "Independent");
            await ApartAsync(tasks, independent, "Independent");
            await SendAsync(tasks, new { project = _project, app = "claude", message = "Read", work = "read" });
            Assert.Equal(_project, (await StartedAsync("Read")).Folder);
            await SendAsync(tasks, new { project = _project, app = "claude", message = "Review", work = "read", same_work_as = id });
            Assert.Equal(run.Folder, (await StartedAsync("Review")).Folder);
            Assert.DoesNotContain(_runs, r => r.Message == "Next");
            checking.TrySetResult();
            if (!fails)
            {
                await MergeAsync(tasks, id, MergeState.Landing);
                await SendAsync(tasks, new { project = _project, app = "claude", message = "Read main", work = "read" });
                Assert.Equal(_project, (await StartedAsync("Read main")).Folder);
                await SendAsync(tasks, new { project = _project, app = "claude", message = "Inspect", work = "read", same_work_as = id });
                Assert.Equal(run.Folder, (await StartedAsync("Inspect")).Folder);
                Assert.DoesNotContain(_runs, r => r.Message == "Next");
                moving.TrySetResult();
            }
            await StartedAsync("Next");
            Assert.Equal(fails ? MergeState.Blocked : MergeState.Merged, tasks.Merges.Find(id)!.State);
            Assert.Equal(!fails, InMain(commit));
        }
        finally
        {
            checking.TrySetResult();
            moving.TrySetResult();
        }
    }

    [Fact]
    public async Task ABusyQueueCannotKeepAnOverlappingMergeOutForEver()
    {
        await using var tasks = Merging();
        tasks.Start();
        await Edit(tasks, "Serial 0");
        var serial = await StartedAsync("Serial 0");
        var id = await Edit(tasks, "Apart");
        await Edit(tasks, "Serial 1");
        var run = await ApartAsync(tasks, id, "Apart");
        Change(_project, "two", "two in work");
        Change(run.Folder, "eight", "eight apart");
        var commit = Commit(run.Folder, "Apart", "shared.txt");
        End(run);
        var waits = await MergeAsync(tasks, id, MergeState.Waiting);
        Assert.NotEmpty(waits.Passed);
        // Nothing for the user to do.
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Id == AgentTasks.MergePrefix + id && t.Stage == AgentTaskStage.Unresolved);
        Assert.False(InMain(commit));
        Assert.Contains("two in work", ReadFile(_project, "shared.txt"));
        Commit(_project, "Serial", "shared.txt");
        serial.Finish();
        // It goes in before the next task starts.
        await StartedAsync("Serial 1");
        Assert.True(InMain(commit));
        Assert.NotEqual(waits.Candidate, Main);
        Assert.Equal(waits.Passed, tasks.Merges.Find(id)!.Passed);
        Assert.Contains("two in work", ReadFile(_project, "shared.txt"));
        Assert.Contains("eight apart", ReadFile(_project, "shared.txt"));
    }

    [Fact]
    public async Task AMergeThatIsHeldWhileItWaitsDoesNotBlockTheQueue()
    {
        await using var tasks = Merging();
        tasks.Start();
        await Edit(tasks, "Serial 0");
        var serial = await StartedAsync("Serial 0");
        var id = await Edit(tasks, "Apart");
        await Edit(tasks, "Serial 1");
        var run = await ApartAsync(tasks, id, "Apart");
        Change(_project, "two", "two in work");
        Change(run.Folder, "eight", "eight apart");
        Commit(run.Folder, "Apart", "shared.txt");
        End(run);
        await MergeAsync(tasks, id, MergeState.Waiting);
        Assert.Null(tasks.HoldMerge(id));
        serial.Finish();
        await StartedAsync("Serial 1");
        Assert.Equal(MergeNeed.Hold, tasks.Merges.Find(id)!.Need);
    }

    [Fact]
    public async Task ACommitByTheWriterRequiresANewCheckBeforeTheNextWriter()
    {
        var checks = 0;
        await using var tasks = Merging(step: step =>
        {
            if (step == "check") Interlocked.Increment(ref checks);
            return Task.CompletedTask;
        }, retry: TimeSpan.FromHours(1));
        tasks.Start();
        await Edit(tasks, "Serial 0");
        var serial = await StartedAsync("Serial 0");
        var id = await Edit(tasks, "Apart");
        await Edit(tasks, "Serial 1");
        var run = await ApartAsync(tasks, id, "Apart");
        var commit = CommitFile(run, "apart.txt", "apart\n");
        End(run);
        await MergeAsync(tasks, id, MergeState.Waiting);
        Assert.Equal(1, checks);
        Write(_project, "late.txt", "late\n");
        var late = Commit(_project, "Serial", "late.txt");
        serial.Finish();
        await StartedAsync("Serial 1");
        Assert.Equal(2, checks);
        Assert.Equal($"{late} {commit}", Git(_project, "show", "-s", "--format=%P", "main"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinishedTasksAreCheckedTogetherAndABadOneStaysBehindAlone(bool broken)
    {
        var count = Path.Combine(_root.FullName, "checks.txt");
        var hold = new TaskCompletionSource();
        // It fails as long as the bad file is there.
        await using var tasks = Merging(check: $"echo x>>\"{count}\" & if exist *.bad (exit 1) else (exit 0)", step: step => step == "check" ? hold.Task : Task.CompletedTask, retry: TimeSpan.FromHours(1));
        tasks.Start();
        await Edit(tasks, "Serial");
        await StartedAsync("Serial");
        List<(string Id, string Commit)> done = [];
        foreach (var name in new[] { "first", "one", "two", "bad", "three" })
        {
            var id = await Edit(tasks, name);
            var run = await ApartAsync(tasks, id, name);
            done.Add((id, CommitFile(run, name == "bad" && broken ? "wrong.bad" : name + ".txt", name + "\n")));
            End(run);
            // The first one is in its check while the others end.
            await MergeAsync(tasks, id, name == "first" ? MergeState.Checking : MergeState.Queued);
        }
        await Edit(tasks, "Next");
        (await StartedAsync("Serial")).Finish();
        hold.SetResult();
        await StartedAsync("Next");
        foreach (var (id, commit) in done)
        {
            var bad = broken && id == done[3].Id;
            await MergeAsync(tasks, id, bad ? MergeState.Blocked : MergeState.Merged, bad ? MergeNeed.Check : MergeNeed.None);
            Assert.Equal(!bad, InMain(commit));
        }
        // One for the first and one for the other four. With a bad one: two together, one each, one more try and one for the main branch.
        Assert.Equal(broken ? 1 + 2 + 3 + 3 : 2, File.ReadAllLines(count).Length);
        Assert.Equal("", Git(_project, "status", "--porcelain"));
    }

    [Fact]
    public async Task ACheckThatFailsOnceIsTriedAgain()
    {
        var once = Path.Combine(_root.FullName, "once.txt");
        await using var tasks = Merging(check: $"if exist \"{once}\" (exit 0) else (echo x>\"{once}\" & exit 1)");
        var (id, run) = await BesideAsync(tasks);
        var commit = CommitFile(run, "a.txt", "a\n");
        End(run);
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.True(InMain(commit));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConflictGoesBackToItsChatAFewTimesAndThenToTheUser(bool solved)
    {
        await using var tasks = Merging();
        tasks.Start();
        await Edit(tasks, "Serial");
        var serial = await StartedAsync("Serial");
        var id = await Edit(tasks, "Apart");
        var run = await ApartAsync(tasks, id, "Apart");
        Change(run.Folder, "two", "two apart");
        Commit(run.Folder, "Apart", "shared.txt");
        Change(_project, "two", "two serial");
        Commit(_project, "Serial", "shared.txt");
        End(run);
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await UntilAsync(() => _runs.Count(r => r.Chat == run.Chat) == attempt + 1, "attempt " + attempt);
            var back = _runs.Last(r => r.Chat == run.Chat);
            Assert.Equal(run.Folder, back.Folder);
            Assert.Contains("shared.txt", back.Whole);
            Assert.DoesNotContain(tasks.Snapshot(), t => t.Id == AgentTasks.MergePrefix + id);
            Assert.Contains(tasks.Snapshot(), t => t.Summary == "Resolve merge conflict: Apart" && t.Ended == null);
            if (solved)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", "merge -q main") { WorkingDirectory = run.Folder, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!.WaitForExit();
                Write(run.Folder, "shared.txt", ReadFile(_project, "shared.txt").Replace("two serial", "two serial and apart"));
                Commit(run.Folder, "Resolve", "shared.txt");
                End(back);
                serial.Finish();
                await MergeAsync(tasks, id, MergeState.Merged);
                Assert.Contains("two serial and apart", ReadFile(_project, "shared.txt"));
                Assert.Equal(0, tasks.Merges.Find(id)!.Returns);
                return;
            }
            // It said that it is done, but nothing changed.
            End(back);
        }
        await UntilAsync(() => tasks.Merges.Find(id) is { State: MergeState.Blocked } m && m.Text.Contains("2 times"), "given up");
        // The last attempt has the only card for it.
        Assert.Contains("2 times", Assert.Single(tasks.Snapshot(), t => t is { Stage: AgentTaskStage.Unresolved, Work.Owner: "user", Summary: "Resolve merge conflict: Apart" }).Attention);
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Id == AgentTasks.MergePrefix + id);
        // Another commit on main does not start it all over again.
        Write(_project, "more.txt", "more\n");
        Commit(_project, "More", "more.txt");
        await Task.Delay(1000);
        Assert.Equal(3, _runs.Count(r => r.Chat == run.Chat));
        serial.Finish();
    }

    [Fact]
    public async Task AWriterThatWaitsForItsUsageLimitKeepsTheFolder()
    {
        await using var tasks = Merging(retry: TimeSpan.FromHours(1));
        tasks.Start();
        var paused = await Edit(tasks, "Serial");
        var serial = await StartedAsync("Serial");
        var id = await Edit(tasks, "Apart");
        var run = await ApartAsync(tasks, id, "Apart");
        await Edit(tasks, "Next");
        serial.Finish("Claude Code usage limit. Resets in 1h.");
        await UntilAsync(() => View(tasks, paused).Stage == AgentTaskStage.WaitsForReset, "the writer waits for its limit");
        var before = Main;
        var commit = CommitFile(run, "apart.txt", "apart\n");
        End(run);
        Assert.NotEmpty((await MergeAsync(tasks, id, MergeState.Waiting)).Passed);
        Assert.Equal(before, Main);
        Assert.DoesNotContain(_runs, r => r.Message == "Next");
        Assert.False((await Call(tasks, AgentTools.Stop, new { id = paused })).Error);
        await StartedAsync("Next");
        Assert.True(InMain(commit));
    }

    [Fact]
    public void ReadersPassAWriterThatWaitsForAMerge()
    {
        var queue = new WorkQueue<string>((_, _) => false);
        WorkQueue<string>.Claim read = new("main", Shared: true), write = new("main");
        var first = queue.Enter("first", write);
        var next = queue.Enter("next", write);
        var merge = queue.EnterMerge("merge", read);
        var early = queue.Enter("early", read);
        Assert.Equal((false, false, false), (merge.Granted, next.Granted, early.Granted));
        first.Dispose();
        var late = queue.Enter("late", read);
        Assert.Equal((true, false, true, true), (merge.Granted, next.Granted, early.Granted, late.Granted));
        merge.Dispose();
        early.Dispose();
        Assert.False(next.Granted);
        // Without a merge, the order counts again.
        var last = queue.Enter("last", read);
        Assert.False(last.Granted);
        late.Dispose();
        Assert.Equal((true, false), (next.Granted, last.Granted));
        next.Dispose();
        Assert.True(last.Granted);
    }

    [Fact]
    public async Task RecoveryWaitsForAnAlreadyRunningWriterBeforeTheNextQueuedEdit()
    {
        Run serial;
        await using (var tasks = Merging())
        {
            tasks.Start();
            await Edit(tasks, "Serial");
            serial = await StartedAsync("Serial");
            await Edit(tasks, "Next");
        }
        // An older build could begin landing while this chat was still writing.
        var old = OldMerge("01dea111", "land.txt", MergeState.Queued, MergeNeed.None);
        var ready = await BranchMerges.CombineAsync(old, default);
        SaveOld(true, ready.At(MergeState.Landing));
        await using var later = Merging(confirmed: false, retry: TimeSpan.FromHours(1));
        later.Start();
        await SendAsync(later, new { project = _project, app = "claude", message = "Read", work = "read" });
        await StartedAsync("Read");
        Assert.Equal(ready.On, Main);
        serial.Finish();
        await StartedAsync("Next");
        Assert.Equal(ready.Candidate, Main);
        Assert.Equal(MergeState.Merged, later.Merges.Find(old.Id)!.State);
    }

    [Fact]
    public async Task ARestartKeepsWhatRunsApartWhatWaitsAndWhatIsReady()
    {
        string apart, ready, last, commit;
        Run run;
        await using (var tasks = Merging(check: "git --version", step: step => step == "check" ? throw new InvalidOperationException("Closed") : Task.CompletedTask, retry: TimeSpan.FromHours(1)))
        {
            tasks.Start();
            await Edit(tasks, "Serial");
            await StartedAsync("Serial");
            (apart, ready, last) = (await Edit(tasks, "Apart"), await Edit(tasks, "Ready"), await Edit(tasks, "Last"));
            run = await ApartAsync(tasks, apart, "Apart");
            var done = await ApartAsync(tasks, ready, "Ready");
            commit = CommitFile(done, "ready.txt", "ready\n");
            End(done);
            await ReportAsync(tasks, ready);
            await UntilAsync(() => tasks.Merges.Find(ready)!.State == MergeState.Blocked, "stopped in the check");
            Assert.NotNull(tasks.Merges.Update(ready, m => m.At(MergeState.Checking)));
        }
        await using var later = Merging();
        later.Start();
        Assert.Equal((0, 2), (View(later, apart).Position, View(later, last).Position));
        Assert.Equal("skyreach/" + apart, View(later, apart).Branch);
        await MergeAsync(later, ready, MergeState.Waiting);
        Assert.False(InMain(commit));
        (await StartedAsync("Serial")).Finish();
        await StartedAsync("Last");
        await MergeAsync(later, ready, MergeState.Merged);
        Assert.True(InMain(commit));
        var own = CommitFile(run, "apart.txt", "apart\n");
        run.Finish();
        await UntilAsync(() => View(later, apart).Ended != null, "apart ends");
        // Its answer after a restart has no clear end here, so its commits wait for the user.
        await MergeAsync(later, apart, MergeState.Blocked, MergeNeed.Task);
        Assert.Null(await later.ReleaseMergeAsync(apart, looked: true));
        (await StartedAsync("Last")).Finish();
        await MergeAsync(later, apart, MergeState.Merged);
        Assert.True(InMain(own));
        Assert.Equal(_project, (await StartedAsync("Last")).Folder);
        Assert.Equal(4, _runs.Count);
    }
}

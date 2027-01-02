using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.Tests;

/// <summary>Skyreach brings the main branch up to its upstream before development starts from it, with a real remote beside the project.</summary>
[Collection("Merges 2")]
public sealed class UpstreamSyncTests : ParallelWork
{
    private readonly string _remote, _colleague;

    public UpstreamSyncTests()
    {
        _remote = Path.Combine(_root.FullName, "remote.git");
        _colleague = Path.Combine(_root.FullName, "colleague");
        Git(_root.FullName, "clone", "-q", "--bare", _project, _remote);
        Git(_root.FullName, "clone", "-q", _remote, _colleague);
        Git(_colleague, "config", "user.name", "Colleague");
        Git(_colleague, "config", "user.email", "colleague@localhost");
    }

    private void Follow()
    {
        Git(_project, "remote", "add", "origin", _remote);
        Git(_project, "fetch", "-q", "origin");
        Git(_project, "branch", "-q", "--set-upstream-to=origin/main", "main");
    }

    /// <summary>Somebody else pushes, and the project does not know it yet.</summary>
    private string Push(string file = "upstream.txt", string text = "upstream\n")
    {
        Write(_colleague, file, text);
        var commit = Commit(_colleague, "Upstream " + file, file);
        Git(_colleague, "push", "-q", "origin", "main");
        return commit;
    }

    private string CommitHere(string file = "local.txt")
    {
        Write(_project, file, "local\n");
        return Commit(_project, "Local " + file, file);
    }

    private string Remote => Git(_remote, "rev-parse", "refs/heads/main");
    private void Disconnect() => Git(_project, "remote", "set-url", "origin", Path.Combine(_root.FullName, "gone.git"));
    private static bool Has(string folder, string commit) => Git(folder, "rev-list", "HEAD").Split('\n').Contains(commit);
    private static AgentTaskView View(AgentTasks tasks, string id) => tasks.Snapshot().Single(t => t.Id == id);

    private readonly Dictionary<string, string> _answers = [];

    private async Task<string> Edit(AgentTasks tasks, string message, string dispatch = "", string branch = "", string continues = "", string repairs = "")
    {
        var sent = await Call(tasks, AgentTools.Send, new { project = _project, app = "claude", message, summary = message, dispatch, branch, continues, repairs });
        var id = Details(sent).Str("id");
        if (sent.Error) _answers[id] = sent.Text;
        return id;
    }

    /// <summary>It never reached an agent, and the chat gets the reason once: in the answer to its call, or in a report when that was over.</summary>
    private async Task<string> HeldAsync(AgentTasks tasks, string id, string message)
    {
        var report = _answers.TryGetValue(id, out var answer) ? answer : await ReportAsync(tasks, id);
        var view = View(tasks, id);
        Assert.Equal(AgentTaskStage.Failed, view.Stage);
        Assert.Contains(AgentTasks.SyncHold, view.Problem);
        Assert.Contains("main branch could not be brought up to date", report);
        Assert.DoesNotContain(_runs, r => r.Message == message);
        return view.Problem;
    }

    [Fact]
    public async Task ACleanBranchThatIsOnlyBehindIsUpdatedBeforeTheStartAndNoAgentHearsOfIt()
    {
        await using var tasks = Tasks();
        // Without a remote there is nothing to compare with.
        var id = await Edit(tasks, "Same");
        var alone = await StartedAsync("Same");
        alone.Finish();
        await ReportAsync(tasks, id);
        tasks.Dismiss(id);
        Follow();
        Write(_project, "notes.txt", "mine\n"); // Git does not know it, and the update does not touch it.
        var upstream = Push();
        id = await Edit(tasks, "Same");
        await UntilAsync(() => _runs.Count == 2, "second start");
        var run = _runs.Last();
        Assert.Equal((_project, upstream, "upstream\n"), (run.Folder, Main, ReadFile(_project, "upstream.txt")));
        Assert.Equal("mine\n", ReadFile(_project, "notes.txt"));
        Assert.Equal(upstream, Git(_project, "rev-parse", "origin/main"));
        // The agent gets exactly the same text as without a remote.
        Assert.Equal(alone.Whole, run.Whole);
        run.Finish();
        await ReportAsync(tasks, id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EqualAndLocalCommitsStayAsTheyAreAndNothingIsPushed(bool ahead)
    {
        Follow();
        var remote = Remote;
        var here = ahead ? CommitHere() : Main;
        Change(_project, "two", "two in work"); // No update is needed, so this is in nobody's way.
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        var run = await StartedAsync("Work");
        Assert.Equal((here, remote), (Main, Remote));
        Assert.Contains("two in work", ReadFile(_project, "shared.txt"));
        run.Finish();
        await ReportAsync(tasks, id);
        Assert.Equal(remote, Remote);
    }

    /// <summary>As in a project that was 1 behind with 12 changed files. The update itself changes one of them.</summary>
    [Fact]
    public async Task FastForwardBeforeDispatchKeepsBothLayersOfTheSharedFile()
    {
        Follow();
        var original = ReadFile(_project, "shared.txt");
        var upstream = Push("shared.txt", original.Replace("nine", "upstream"));
        Change(_project, "two", "staged");
        Git(_project, "add", "shared.txt");
        Change(_project, "five", "working");
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        var run = await StartedAsync("Work");
        Assert.Equal(upstream, Main);
        var expected = original.Replace("nine", "upstream").Replace("two", "staged");
        Assert.Equal(expected.Trim(), Git(_project, "show", ":shared.txt"));
        Assert.Equal(expected.Replace("five", "working"), ReadFile(_project, "shared.txt"));
        Assert.DoesNotContain("Before the task itself", run.Whole);
        End(run);
        await ReportAsync(tasks, id);
    }

    [Fact]
    public async Task AConflictingFastForwardLeavesTheLocalLayersAndDoesNotDispatch()
    {
        Follow();
        var before = Main;
        var original = ReadFile(_project, "shared.txt");
        Push("shared.txt", original.Replace("nine", "upstream"));
        Change(_project, "two", "staged");
        Git(_project, "add", "shared.txt");
        Change(_project, "nine", "working");
        var work = ReadFile(_project, "shared.txt");
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        Assert.Contains("shared.txt", await HeldAsync(tasks, id, "Work"));
        Assert.Equal(before, Main);
        Assert.Equal(original.Replace("two", "staged").Trim(), Git(_project, "show", ":shared.txt"));
        Assert.Equal(work, ReadFile(_project, "shared.txt"));
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task UncommittedWorkInTheWayIsSolvedByTheTasksOwnAgentWhichGoesOnInTheSameTurn()
    {
        Follow();
        var before = Main;
        Write(_colleague, "shared.txt", ReadFile(_colleague, "shared.txt").Replace("nine", "nine upstream"));
        // A removal is outside the automatic text-only path.
        Git(_colleague, "rm", "old.txt");
        var upstream = Commit(_colleague, "Upstream", "shared.txt");
        Git(_colleague, "push", "-q", "origin", "main");
        Change(_project, "two", "two in work");
        for (var i = 0; i < 11; i++) Write(_project, $"draft{i:00}.txt", "draft\n");
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        var next = await Edit(tasks, "Next");
        var run = await StartedAsync("Work");
        Assert.Equal(("claude", _project), (run.App, run.Folder));
        // Skyreach itself has changed nothing, and its agent knows exactly what is there.
        Assert.Equal(before, Main);
        foreach (var fact in new[] { before, upstream, _project, "only local: 0, only upstream: 1", "draft00.txt", "Upstream changes these too: shared.txt", "git merge --ff-only " + upstream, "Never reset" }) Assert.Contains(fact, run.Whole);
        // The copy has the uncommitted and the new files.
        var copy = Git(_project, "rev-parse", "refs/skyreach/sync/" + id);
        Assert.Contains(copy, run.Whole);
        Assert.Contains("two in work", Git(_project, "show", copy + ":shared.txt"));
        Assert.Equal("draft", Git(_project, "show", copy + ":draft10.txt"));
        Assert.Equal(AgentTaskStage.Queued, View(tasks, next).Stage);

        Git(_project, "stash", "push", "-q", "--", "shared.txt");
        Git(_project, "merge", "-q", "--ff-only", upstream);
        Git(_project, "stash", "pop", "-q", "--index");
        Write(_project, "work.txt", "done\n");
        Commit(_project, "Work", "work.txt");
        Assert.Contains("two in work", ReadFile(_project, "shared.txt"));
        Assert.Contains("nine upstream", ReadFile(_project, "shared.txt"));
        End(run);
        await ReportAsync(tasks, id);
        Assert.Equal(AgentTaskStage.Completed, View(tasks, id).Stage);
        // What waited behind it starts from there, without any of this.
        var after = await StartedAsync("Next");
        Assert.DoesNotContain("Before the task itself", after.Whole);
        End(after);
        await ReportAsync(tasks, next);
        Assert.Equal(["Work", "Next"], _runs.Select(r => r.Message));
        Assert.Equal(upstream, Remote);
    }

    [Fact]
    public async Task AnswersAreNotBelievedWhenTheBranchIsStillBehindAndNobodyElseTriesTheSame()
    {
        Follow();
        Push();
        Change(_project, "two", "two in work");
        string id, next;
        await using (var tasks = Tasks())
        {
            id = await Edit(tasks, "Work");
            next = await Edit(tasks, "Next");
            End(await StartedAsync("Work"));
            await ReportAsync(tasks, id);
            var view = View(tasks, id);
            Assert.Equal(AgentTaskStage.Unverified, view.Stage);
            Assert.StartsWith(AgentTasks.SyncOpen, view.Problem);
            Assert.True(view.PausedProject);
            await Task.Delay(300);
            Assert.Equal(AgentTaskStage.Queued, View(tasks, next).Stage);
        }
        // Also after a restart.
        await using var later = Tasks();
        later.Start();
        await Task.Delay(300);
        Assert.Equal(AgentTaskStage.Queued, View(later, next).Stage);
        Assert.Single(_runs);
        Assert.Contains("two in work", ReadFile(_project, "shared.txt"));
        // The user goes on with it, which solves it, and the queue follows.
        await Edit(later, "Go on", continues: id);
        var on = await StartedAsync("Go on");
        Assert.Contains("Before the task itself", on.Whole);
        Git(_project, "merge", "-q", "--ff-only", "origin/main");
        End(on);
        End(await StartedAsync("Next"));
        await ReportAsync(later, next);
        Assert.Equal(3, _runs.Count);
    }

    [Fact]
    public async Task UncommittedChangesThatGotLostAreNoticedAndCanBeFoundInTheCopy()
    {
        Follow();
        var upstream = Push("same.txt", "same\n");
        Change(_project, "two", "two in work");
        Write(_project, "draft.txt", "draft\n");
        Write(_project, "same.txt", "same\n"); // The upstream has exactly this, so it is not lost.
        File.Delete(Path.Combine(_project, "old.txt"));
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        var next = await Edit(tasks, "Next");
        var run = await StartedAsync("Work");
        File.Delete(Path.Combine(_project, "same.txt"));
        Git(_project, "merge", "-q", "--ff-only", upstream);
        Git(_project, "checkout", "-q", "--", "shared.txt");
        Commit(_project, "Draft", "draft.txt");
        End(run);
        await ReportAsync(tasks, id);
        var view = View(tasks, id);
        Assert.Equal(AgentTaskStage.Unverified, view.Stage);
        Assert.Contains($"nor a new commit: shared.txt. The checkout as it was before is in commit {Git(_project, "rev-parse", "refs/skyreach/sync/" + id)}", view.Problem);
        Assert.True(view.PausedProject);
        Assert.Equal(AgentTaskStage.Queued, View(tasks, next).Stage);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task AnIgnoredFileThatTheUpdateWouldReplaceIsKept()
    {
        Follow();
        Write(_project, "key.secret", "mine\n");
        Push("key.secret");
        var before = Main;
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        Assert.Contains("key.secret", await HeldAsync(tasks, id, "Work"));
        Assert.Equal((before, "mine\n"), (Main, ReadFile(_project, "key.secret")));
    }

    /// <summary>As in a project with 2 commits of its own and 1 of its upstream.</summary>
    [Theory]
    [InlineData("claude")]
    [InlineData(Second)]
    public async Task ADivergedBranchIsBroughtTogetherByTheTasksOwnAgentWhichGoesOnInTheSameTurn(string app)
    {
        Follow();
        CommitHere("first.txt");
        var here = CommitHere("second.txt");
        var upstream = Push();
        await using var tasks = Tasks();
        var id = await SendAsync(tasks, new { project = _project, app, message = "Work", summary = "Work" });
        var next = await Edit(tasks, "Next");
        var run = await StartedAsync("Work");
        Assert.Equal((app, _project, here), (run.App, run.Folder, Main));
        foreach (var fact in new[] { here, upstream, "only local: 2, only upstream: 1", "Local first.txt", "Local second.txt", "git merge --no-edit " + upstream, "git merge --abort" }) Assert.Contains(fact, run.Whole);
        Git(_project, "merge", "-q", "--no-edit", upstream);
        Write(_project, "work.txt", "done\n");
        Commit(_project, "Work", "work.txt");
        End(run);
        await ReportAsync(tasks, id);
        Assert.Equal(AgentTaskStage.Completed, View(tasks, id).Stage);
        var after = await StartedAsync("Next");
        Assert.DoesNotContain("Before the task itself", after.Whole);
        Assert.True(Has(_project, here) && Has(_project, upstream));
        End(after);
        await ReportAsync(tasks, next);
        Assert.Equal(["Work", "Next"], _runs.Select(r => r.Message));
        Assert.Equal(upstream, Remote);
    }

    [Fact]
    public async Task AConflictThatTheAgentCannotDecideHoldsTheQueueUntilItsRepairStarts()
    {
        Follow();
        Change(_project, "two", "two here");
        var here = Commit(_project, "Here", "shared.txt");
        var upstream = Push("shared.txt", "one\ntwo upstream\n");
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        var next = await Edit(tasks, "Next");
        End(await StartedAsync("Work"), "Both sides changed line two.\nSKYREACH: attention | Which version of line two is right?");
        await ReportAsync(tasks, id);
        var view = View(tasks, id);
        Assert.Contains("line two", view.Attention);
        Assert.True(view.PausedProject);
        await Task.Delay(300);
        // It left the checkout as it was, and the next agent does not run into the same.
        Assert.Equal(AgentTaskStage.Queued, View(tasks, next).Stage);
        Assert.Single(_runs);
        Assert.Equal((here, upstream), (Main, Remote));

        await Edit(tasks, "Keep ours", repairs: id);
        var repair = await StartedAsync("Keep ours");
        Assert.Contains("only local: 1, only upstream: 1", repair.Whole);
        Git(_project, "merge", "-q", "--no-edit", "-s", "ours", upstream);
        End(repair);
        End(await StartedAsync("Next"));
        await ReportAsync(tasks, next);
        Assert.Equal(3, _runs.Count);
    }

    [Theory]
    [InlineData("merge")]
    [InlineData("ignored")]
    public async Task WhatAnAgentMustNotTouchStillHoldsTheTask(string what)
    {
        Follow();
        var here = CommitHere();
        Push("key.secret");
        if (what == "ignored") Write(_project, "key.secret", "mine\n");
        if (what == "merge") File.WriteAllText(Path.Combine(_project, ".git", "MERGE_HEAD"), here + "\n");
        await using var tasks = Merging();
        var id = await Edit(tasks, "Work");
        var problem = await HeldAsync(tasks, id, "Work");
        Assert.Contains(what == "merge" ? "MERGE_HEAD" : "key.secret", problem);
        Assert.Equal(here, Main);
        if (what == "ignored") Assert.Equal("mine\n", ReadFile(_project, "key.secret"));
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task NobodySolvesItInACheckoutThatAnotherChatUses()
    {
        Follow();
        var here = CommitHere();
        Push();
        _antigravity.Outside = true;
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.Failed, "it is held");
        Assert.Contains("Another chat uses this checkout", View(tasks, id).Problem);
        Assert.Equal(here, Main);
        Assert.Empty(_runs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATaskInItsOwnWorktreeSolvesItThereAndIsMergedWithIt(bool diverged)
    {
        Follow();
        var here = diverged ? CommitHere() : Main;
        var upstream = Push();
        if (!diverged) Change(_project, "two", "two in work");
        await using var tasks = Merging();
        tasks.Start();
        var id = await Edit(tasks, "Apart", dispatch: "confirm");
        Assert.Null(await tasks.StartParallelAsync(id));
        var run = await StartedAsync("Apart");
        Assert.NotEqual(_project, run.Folder);
        Assert.Equal((here, here), (Main, Git(run.Folder, "rev-parse", "HEAD")));
        Assert.Contains("This one merge is allowed", run.Whole);
        Assert.DoesNotContain("git stash push", run.Whole);
        Git(run.Folder, "merge", "-q", "--no-edit", upstream);
        Write(run.Folder, "apart.txt", "x\n");
        Commit(run.Folder, "Apart", "apart.txt");
        End(run);
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.True(Has(_project, here) && Has(_project, upstream));
        Assert.Equal(!diverged, ReadFile(_project, "shared.txt").Contains("two in work"));
        Assert.Equal(upstream, Remote);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task AWorktreeThatSkyreachDoesNotMergeIsNoPlaceToSolveIt()
    {
        Follow();
        var here = CommitHere();
        Push();
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Apart", dispatch: "confirm");
        Assert.Null(await tasks.StartParallelAsync(id));
        Assert.Contains("A separate worktree cannot solve this", await HeldAsync(tasks, id, "Apart"));
        Assert.Equal(here, Main);
        Assert.Empty(Git(_project, "branch", "--list", "skyreach/*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutAConnectionNothingStartsFromWhatMayBeOld(bool apart)
    {
        Follow();
        Disconnect();
        var before = Main;
        await using var tasks = Merging();
        var id = await Edit(tasks, "Work", dispatch: apart ? "confirm" : "");
        if (apart) Assert.Null(await tasks.StartParallelAsync(id));
        var problem = await HeldAsync(tasks, id, "Work");
        Assert.Contains("origin/main could not be fetched", problem);
        Assert.Contains("gone.git", problem);
        Assert.Equal(before, Main);
        Assert.Empty(Git(_project, "branch", "--list", "skyreach/*"));
        Assert.Null(tasks.Merges.Find(id));
        Git(_project, "remote", "set-url", "origin", _remote);
        var upstream = Push();
        await Edit(tasks, "Online", continues: id);
        var run = await StartedAsync("Online");
        Assert.True(Has(run.Folder, upstream));
        run.Finish();
    }

    [Fact]
    public async Task SeveralAtOnceGetWorktreesFromTheUpdatedBranchAndAreMerged()
    {
        Follow();
        var upstream = Push();
        await using var tasks = Merging();
        tasks.Start();
        List<string> ids = [];
        for (var i = 0; i < 4; i++) ids.Add(await Edit(tasks, "Apart " + i, dispatch: "confirm"));
        Assert.All(await Task.WhenAll(ids.Select(id => tasks.StartParallelAsync(id))), Assert.Null);
        List<Run> runs = [];
        for (var i = 0; i < 4; i++) runs.Add(await StartedAsync("Apart " + i));
        for (var i = 0; i < 4; i++)
        {
            var run = runs[i];
            Assert.NotEqual(_project, run.Folder);
            Assert.Equal(upstream, Git(run.Folder, "rev-parse", "HEAD"));
            Assert.Equal(upstream, tasks.Merges.Find(ids[i])!.Start);
            Assert.DoesNotContain("upstream", run.Whole);
        }
        foreach (var (run, i) in runs.Select((r, i) => (r, i)))
        {
            Write(run.Folder, $"apart{i}.txt", "x\n");
            Commit(run.Folder, "Apart " + i, $"apart{i}.txt");
            End(run);
        }
        foreach (var id in ids) await MergeAsync(tasks, id, MergeState.Merged);
        Assert.True(Has(_project, upstream));
        Assert.Equal(upstream, Remote);
    }

    [Fact]
    public async Task AWorktreeWaitsForTheCheckoutWhenItsBranchHasToMoveFirst()
    {
        Follow();
        await using var tasks = Merging();
        await Edit(tasks, "Serial");
        var serial = await StartedAsync("Serial");
        var id = await Edit(tasks, "Apart");
        var upstream = Push();
        var before = Main;
        Assert.Null(await tasks.StartParallelAsync(id));
        await UntilAsync(() => View(tasks, id) is { Stage: AgentTaskStage.Queued } waiting && waiting.Blocked.Contains("Serial"), "it waits for the checkout");
        // The files of the running task never move under it.
        Assert.Equal(before, Main);
        Assert.Single(_runs);
        serial.Finish();
        var run = await StartedAsync("Apart");
        Assert.NotEqual(_project, run.Folder);
        Assert.Equal((upstream, upstream), (Main, Git(run.Folder, "rev-parse", "HEAD")));
        run.Finish();
    }

    [Fact]
    public async Task ASnapshotFromBeforeTheRunningTaskUpdatedTheBranchIsNoBase()
    {
        Follow();
        // Without automatic merging, a worktree usually begins with what was there when the running task started.
        await using var tasks = Tasks();
        await NewAsync(tasks, "claude", "Pulls");
        var pulls = await StartedAsync("Pulls");
        var upstream = Push();
        Git(_project, "pull", "-q", "--ff-only");
        Write(_project, "half.txt", "half done\n");
        await NewAsync(tasks, "antigravity", "Beside");
        var beside = await StartedAsync("Beside");
        Assert.NotEqual(_project, beside.Folder);
        Assert.Equal(upstream, Git(beside.Folder, "rev-parse", "HEAD"));
        Assert.False(File.Exists(Path.Combine(beside.Folder, "half.txt")));
        pulls.Finish();
        beside.Finish();
    }

    [Fact]
    public async Task OtherBranchesReadsAndWorkThatHasBegunNeedNoUpstream()
    {
        Follow();
        Git(_project, "branch", "topic");
        await using var tasks = Tasks();
        var id = await Edit(tasks, "First", dispatch: "confirm");
        Assert.Null(await tasks.StartParallelAsync(id));
        var first = await StartedAsync("First");
        Push();
        Disconnect();
        var before = Main;
        var topic = await Edit(tasks, "Topic", branch: "topic");
        var named = await StartedAsync("Topic");
        Assert.Equal("topic", Git(named.Folder, "branch", "--show-current"));
        await SendAsync(tasks, new { project = _project, app = "antigravity", message = "Read", summary = "Read", work = "read" });
        (await StartedAsync("Read")).Finish();
        named.Finish();
        await ReportAsync(tasks, topic);
        // The same chat goes on in the worktree that it has.
        first.Finish("It broke");
        await ReportAsync(tasks, id);
        await SendAsync(tasks, new { chat = first.Chat, message = "Go on", summary = "Go on", continues = id });
        var on = await StartedAsync("Go on");
        Assert.Equal(first.Folder, on.Folder);
        on.Finish();
        Assert.Equal(before, Main);
    }

    [Fact]
    public async Task WhatASchedulePlansStartsAsBefore()
    {
        Follow();
        Push();
        Disconnect();
        var before = Main;
        await using var tasks = Tasks();
        var run = new ScheduleRun("run", DateTimeOffset.Now, ScheduleRunState.Running);
        await tasks.StartAsync(new(new() { Id = "daily", Name = "Daily review", App = "claude", Project = _project }, run, "Review"), default);
        (await StartedAsync("Review")).Finish();
        Assert.Equal(before, Main);
    }

    [Fact]
    public async Task ARemoteThatWantsASignInEndsTheFetchWithoutAQuestion()
    {
        Follow();
        using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        server.Start();
        _ = AnswerAsync();
        Git(_project, "remote", "set-url", "origin", $"http://someone:hidden-word@127.0.0.1:{((System.Net.IPEndPoint)server.LocalEndpoint).Port}/app.git");
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        var problem = await HeldAsync(tasks, id, "Work");
        Assert.Contains("origin/main could not be fetched", problem);
        Assert.DoesNotContain("hidden-word", problem);

        async Task AnswerAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await server.AcceptTcpClientAsync();
                    var stream = client.GetStream();
                    _ = await stream.ReadAsync(new byte[8192]);
                    await stream.WriteAsync("HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"test\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                }
            }
            catch (Exception error) when (error is System.Net.Sockets.SocketException or ObjectDisposedException or IOException) { }
        }
    }

    [Fact]
    public async Task ATaskThatWaitedForTheUpdateStartsOnceAfterARestart()
    {
        Follow();
        string id, upstream;
        await using (var tasks = Merging())
        {
            await Edit(tasks, "Serial");
            await StartedAsync("Serial");
            id = await Edit(tasks, "Apart");
            upstream = Push();
            Assert.Null(await tasks.StartParallelAsync(id));
            await UntilAsync(() => View(tasks, id).Blocked.Contains("Serial"), "it waits for the checkout");
        }
        _runs.Single().Finish();
        await using var later = Merging();
        later.Start();
        var run = await StartedAsync("Apart");
        Assert.NotEqual(_project, run.Folder);
        Assert.Equal(upstream, Git(run.Folder, "rev-parse", "HEAD"));
        run.Finish();
        await ReportAsync(later, id);
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task ABranchWithoutAConfiguredUpstreamFollowsTheOnlyRemoteThatHasIt()
    {
        Follow();
        Git(_project, "branch", "--unset-upstream", "main");
        var upstream = Push();
        await using var tasks = Tasks();
        await Edit(tasks, "Work");
        (await StartedAsync("Work")).Finish();
        Assert.Equal(upstream, Main);
    }

    [Fact]
    public void TheUserReadsWhatGitSaidAndNotAnErrorOfTheAgent()
    {
        var problem = "The message was not delivered. " + AgentTasks.SyncHold + " Git said: HTTP 429 rate limit, connection refused";
        Assert.EndsWith("Git said: HTTP 429 rate limit, connection refused", UserErrors.Explain(problem, "Codex"));
    }
}

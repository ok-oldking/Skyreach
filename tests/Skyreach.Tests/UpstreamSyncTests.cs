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
        Write(_project, "notes.secret", "mine\n"); // Git does not know it, and the update does not touch it.
        var upstream = Push();
        id = await Edit(tasks, "Same");
        await UntilAsync(() => _runs.Count == 2, "second start");
        var run = _runs.Last();
        Assert.Equal((_project, upstream, "upstream\n"), (run.Folder, Main, ReadFile(_project, "upstream.txt")));
        Assert.Equal("mine\n", ReadFile(_project, "notes.secret"));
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
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        var run = await StartedAsync("Work");
        Assert.Equal((here, remote), (Main, Remote));
        run.Finish();
        await ReportAsync(tasks, id);
        Assert.Equal(remote, Remote);
    }

    private static Task Waiting(AgentTasks tasks, string id, string reason) =>
        UntilAsync(() => View(tasks, id) is { Stage: AgentTaskStage.Queued } card && card.Blocked.Contains(reason), reason);

    [Theory]
    [InlineData("staged", "equal")]
    [InlineData("unstaged", "ahead")]
    [InlineData("untracked", "behind")]
    [InlineData("both", "conflict")]
    [InlineData("index-only", "none")]
    public async Task NoOrdinaryDispatchOrUpdateWithAnyLocalChanges(string kind, string remote)
    {
        if (remote != "none") Follow();
        if (remote == "ahead") CommitHere();
        if (remote == "behind") Push();
        if (remote == "conflict") Push("shared.txt", "upstream\n");
        var original = ReadFile(_project, "shared.txt");
        var file = kind == "untracked" ? "unrelated.cs" : "shared.txt";
        Write(_project, file, "edit\n");
        if (kind is "staged" or "both" or "index-only") Git(_project, "add", file);
        if (kind is "both" or "index-only") Write(_project, file, kind == "both" ? "working\n" : original);
        var before = (Main, Git(_project, "show", ":shared.txt"), ReadFile(_project, file));
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        await Waiting(tasks, id, file);
        await UntilAsync(() => tasks.NextReport() != null, "main conversation notified");
        Assert.Contains("repairs=" + id, tasks.NextReport()!.Text);
        Assert.Empty(_runs);
        Assert.Equal(before, (Main, Git(_project, "show", ":shared.txt"), ReadFile(_project, file)));
        Assert.Empty(Git(_project, "stash", "list"));
    }

    [Fact]
    public async Task DirtyMasterSurvivesRestartAndOnlyVerifiedCleanupReleasesTheOriginalQueueOnce()
    {
        Git(_project, "branch", "-m", "master");
        Write(_project, "draft.cs", "draft\n");
        string id, next;
        await using (var tasks = Tasks())
        {
            id = await Edit(tasks, "First");
            next = await Edit(tasks, "Next");
            await Waiting(tasks, id, "draft.cs");
            Assert.Empty(_runs);
        }
        await using var later = Tasks();
        later.Start();
        await Waiting(later, id, "draft.cs");
        var read = await SendAsync(later, new { project = _project, app = "claude", work = "read", repairs = id, message = "Diagnose", summary = "Diagnose" });
        End(await StartedAsync("Diagnose"));
        await ReportAsync(later, read);
        var missed = await Edit(later, "Claims success", repairs: id);
        var repair = await StartedAsync("Claims success");
        Assert.Contains("Only diagnose", repair.Whole);
        End(repair);
        await ReportAsync(later, missed);
        await Waiting(later, id, "draft.cs");
        var actual = await Edit(later, "Finish draft", repairs: id);
        var finish = await StartedAsync("Finish draft");
        Assert.Equal(["Diagnose", "Claims success", "Finish draft"], _runs.Select(r => r.Message));
        Commit(_project, "Resolved", "draft.cs");
        End(finish);
        await ReportAsync(later, actual);
        var first = await StartedAsync("First");
        Assert.Equal("master", Git(first.Folder, "branch", "--show-current"));
        Assert.Empty(Git(first.Folder, "status", "--porcelain"));
        Assert.Equal(AgentTaskStage.Queued, View(later, next).Stage);
        End(first);
        await ReportAsync(later, id);
        End(await StartedAsync("Next"));
        await ReportAsync(later, next);
        Assert.Equal(["Diagnose", "Claims success", "Finish draft", "First", "Next"], _runs.Select(r => r.Message));
    }

    [Fact]
    public async Task NamedBranchChecksBothTheProjectAndTheIntendedIndex()
    {
        var master = Path.Combine(_root.FullName, "master");
        Git(_project, "worktree", "add", "-q", "-b", "master", master);
        Change(master, "two", "staged");
        Git(master, "add", "shared.txt");
        Write(_project, "draft.cs", "unrelated");
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        await Waiting(tasks, id, "draft.cs");
        var fix = await Edit(tasks, "Fix project", repairs: id);
        var runFix = await StartedAsync("Fix project");
        Assert.Equal(_project, runFix.Folder);
        Commit(_project, "Draft", "draft.cs");
        End(runFix);
        await ReportAsync(tasks, fix);
        await Waiting(tasks, id, "shared.txt");
        Assert.Same(runFix, Assert.Single(_runs));
        Commit(master, "Local", "shared.txt");
        var run = await StartedAsync("Work");
        Assert.Equal(master, run.Folder);
        End(run);
        await ReportAsync(tasks, id);
        Assert.Equal(["Fix project", "Work"], _runs.Select(r => r.Message));
    }

    [Fact]
    public async Task ANewWorktreeIsCheckedAfterCreationAndReusedAfterCleanup()
    {
        Write(_project, ".git/hooks/post-checkout", "#!/bin/sh\necho new > hook.cs\ngit add hook.cs\n");
        await using var tasks = Merging();
        tasks.Start();
        var id = await Edit(tasks, "Apart", dispatch: "confirm");
        Assert.Null(await tasks.StartParallelAsync(id));
        await Waiting(tasks, id, "hook.cs");
        Assert.Empty(_runs);
        var folder = tasks.Merges.Find(id)!.Top;
        Assert.NotEqual(_project, folder);
        Assert.Equal("new", Git(folder, "show", ":hook.cs"));
        Commit(folder, "Hook", "hook.cs");
        var run = await StartedAsync("Apart");
        Assert.Equal(folder, run.Folder);
        End(run);
        await ReportAsync(tasks, id);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task AReadInAnOlderChatOfTheProjectWaitsAndARepairCannotReleaseADependency()
    {
        await using var tasks = Tasks();
        var first = await Edit(tasks, "First");
        var chat = await StartedAsync("First");
        End(chat);
        await ReportAsync(tasks, first);
        Write(_project, "pending.cs", "pending");
        // Its agent works in the project's own folder and cannot leave it.
        var id = await SendAsync(tasks, new { chat = chat.Chat, work = "read", message = "Read", summary = "Read" });
        await Waiting(tasks, id, "pending.cs");
        var next = await SendAsync(tasks, new { project = _project, app = "claude", message = "After", summary = "After", after = id });
        var repair = await Edit(tasks, "Resolve", repairs: id);
        var run = await StartedAsync("Resolve");
        Assert.Equal(2, _runs.Count);
        Assert.True(tasks.SetQueuePaused(View(tasks, id).ProjectKey, true));
        Commit(_project, "Done", "pending.cs");
        End(run);
        await ReportAsync(tasks, repair);
        Assert.Equal(2, _runs.Count);
        Assert.True(tasks.SetQueuePaused(View(tasks, id).ProjectKey, false));
        var read = await StartedAsync("Read");
        Assert.Equal(_project, read.Folder);
        Assert.Equal(AgentTaskStage.WaitsForTask, View(tasks, next).Stage);
        End(read);
        End(await StartedAsync("After"));
        await ReportAsync(tasks, next);
        Assert.Equal(["First", "Resolve", "Read", "After"], _runs.Select(r => r.Message));
    }

    [Fact]
    public async Task AnUnreadableIndexAllowsOnlyDiagnosisAndNeverRetriesItsOwnRepair()
    {
        var index = Path.Combine(_project, ".git", "index");
        var saved = File.ReadAllBytes(index);
        File.WriteAllText(index, "invalid");
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        await UntilAsync(() => View(tasks, id).Blocked.Length > 0, "status failed");
        var read = await SendAsync(tasks, new { project = _project, app = "claude", work = "read", repairs = id, message = "Diagnose", summary = "Diagnose" });
        End(await StartedAsync("Diagnose"));
        await ReportAsync(tasks, read);
        var repair = await Edit(tasks, "Repair", repairs: id);
        await UntilAsync(() => View(tasks, repair).Stage == AgentTaskStage.Failed, "cannot verify the repair safely");
        Assert.Contains("Cannot verify", View(tasks, repair).Problem);
        Assert.Single(_runs);
        File.WriteAllBytes(index, saved);
        End(await StartedAsync("Work"));
        await ReportAsync(tasks, id);
        Assert.Equal(["Diagnose", "Work"], _runs.Select(r => r.Message));
    }

    [Fact]
    public async Task PostMergeHookCanBlockAnOtherwiseCleanFastForward()
    {
        Follow();
        var upstream = Push();
        Write(_project, ".git/hooks/post-merge", "#!/bin/sh\necho late > late.cs\n");
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        await Waiting(tasks, id, "late.cs");
        Assert.Equal(upstream, Main);
        Assert.Empty(_runs);
        Commit(_project, "Hook output", "late.cs");
        End(await StartedAsync("Work"));
        await ReportAsync(tasks, id);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DivergenceRequiresASeparateRepairAndVerifiedCleanHistory(bool apart)
    {
        Follow();
        var here = CommitHere();
        var upstream = Push();
        await using var tasks = Merging();
        tasks.Start();
        var id = await Edit(tasks, "Work", dispatch: apart ? "confirm" : "");
        if (apart) Assert.Null(await tasks.StartParallelAsync(id));
        await Waiting(tasks, id, "diverged");
        Assert.Empty(_runs);
        var repair = await Edit(tasks, "Resolve", repairs: id);
        var fix = await StartedAsync("Resolve");
        Assert.Equal(_project, fix.Folder);
        Git(_project, "merge", "-q", "--no-edit", upstream);
        Write(_project, "late.txt", "late");
        End(fix);
        await ReportAsync(tasks, repair);
        await Waiting(tasks, id, "late.txt");
        Assert.Single(_runs);
        Commit(_project, "Late", "late.txt");
        var run = await StartedAsync("Work");
        Assert.True(Has(run.Folder, here) && Has(run.Folder, upstream));
        Assert.Equal(apart, run.Folder != _project);
        End(run);
        await ReportAsync(tasks, id);
        // The report can be read while Git still checks the unchanged worktree. Finish that check before teardown.
        if (apart) await MergeAsync(tasks, id, MergeState.Nothing);
        Assert.Equal(2, _runs.Count);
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
        await Waiting(tasks, id, what == "merge" ? "MERGE_HEAD" : "diverged");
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

    [Fact]
    public async Task AWorktreeStartsBesideAnUnfinishedCheckoutAndMergesOnlyWhenThatIsClean()
    {
        Write(_project, "draft.cs", "unrelated");
        await using var tasks = Merging();
        tasks.Start();
        var id = await Edit(tasks, "Apart", dispatch: "confirm");
        var start = Main;
        Assert.Null(await tasks.StartParallelAsync(id));
        var run = await StartedAsync("Apart");
        Assert.NotEqual(_project, run.Folder);
        Assert.Equal(start, Git(run.Folder, "rev-parse", "HEAD"));
        Assert.False(File.Exists(Path.Combine(run.Folder, "draft.cs")));
        Write(run.Folder, "draft.cs", "apart");
        var commit = Commit(run.Folder, "Apart", "draft.cs");
        End(run);
        await ReportAsync(tasks, id);
        // The merge would write over the file that nobody has committed.
        await UntilAsync(() => tasks.Merges.Find(id) is { State: MergeState.Waiting or MergeState.Blocked }, "the merge is held");
        Assert.Equal((start, "unrelated"), (Main, ReadFile(_project, "draft.cs")));
        File.Delete(Path.Combine(_project, "draft.cs"));
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.True(InMain(commit));
        Assert.Single(_runs);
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
        var queued = await Edit(tasks, "Beside", dispatch: "confirm");
        Assert.Null(await tasks.StartParallelAsync(queued));
        var beside = await StartedAsync("Beside");
        Assert.False(pulls.Done.Task.IsCompleted);
        Assert.Equal("half done\n", ReadFile(_project, "half.txt"));
        Assert.NotEqual(_project, beside.Folder);
        Assert.Equal(upstream, Git(beside.Folder, "rev-parse", "HEAD"));
        Assert.False(File.Exists(Path.Combine(beside.Folder, "half.txt")));
        beside.Finish();
        pulls.Finish();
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

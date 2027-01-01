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

    [Fact]
    public async Task UncommittedWorkInTheWayHoldsTheTaskAndTheQueueBehindIt()
    {
        Follow();
        Push();
        var before = Main;
        Change(_project, "two", "two in work");
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        var problem = await HeldAsync(tasks, id, "Work");
        Assert.Contains("lacks these from upstream: 1.", problem);
        Assert.Contains("shared.txt", problem);
        Assert.Equal(before, Main);
        Assert.Contains("two in work", ReadFile(_project, "shared.txt"));
        Assert.Empty(Git(_project, "stash", "list"));
        // What waits behind it does not start from the old state, and does not try the same again and again.
        var next = await Edit(tasks, "Next");
        await Task.Delay(300);
        Assert.Equal(AgentTaskStage.Queued, View(tasks, next).Stage);
        Assert.Empty(_runs);
        // Once it is solved, the same work goes on.
        Git(_project, "checkout", "-q", "--", "shared.txt");
        await Edit(tasks, "Work again", continues: id);
        var run = await StartedAsync("Work again");
        Assert.Equal(Remote, Git(run.Folder, "rev-parse", "HEAD"));
        Assert.DoesNotContain("could not bring", run.Whole);
        run.Finish();
        (await StartedAsync("Next")).Finish();
        await ReportAsync(tasks, next);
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

    [Fact]
    public async Task ADivergedBranchIsNeverMergedAndOnlyItsRepairMayStart()
    {
        Follow();
        var here = CommitHere();
        var upstream = Push();
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Work");
        var problem = await HeldAsync(tasks, id, "Work");
        Assert.Contains("only local: 1, only upstream: 1", problem);
        Assert.Contains(here[..10], problem);
        Assert.Contains(upstream[..10], problem);
        Assert.Equal((here, upstream), (Main, Remote));
        // Trying again is no repair.
        var again = await Edit(tasks, "Again", continues: id);
        await HeldAsync(tasks, again, "Again");
        await Edit(tasks, "Bring both together", repairs: again);
        var repair = await StartedAsync("Bring both together");
        Assert.Contains("only local: 1, only upstream: 1", repair.Whole);
        Git(_project, "merge", "-q", "--no-edit", "origin/main");
        End(repair);
        var next = await Edit(tasks, "Next");
        var run = await StartedAsync("Next");
        Assert.True(Has(run.Folder, here) && Has(run.Folder, upstream));
        Assert.DoesNotContain("only upstream", run.Whole);
        run.Finish();
        await ReportAsync(tasks, next);
        Assert.Equal(upstream, Remote);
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

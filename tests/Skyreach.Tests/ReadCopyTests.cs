using Skyreach.Core.Chat;
using Skyreach.Core.Platform;

namespace Skyreach.Tests;

/// <summary>Tasks that only read work in copies of the last commit, beside an edit that has not committed anything yet.</summary>
public sealed class ReadCopyTests : ParallelWork
{
    private Task<string> Read(AgentTasks tasks, string message, string app = "claude", string after = "", string chat = "", string files = "") => SendAsync(tasks, new
        { project = chat.Length > 0 ? "" : _project, app = chat.Length > 0 ? "" : app, chat, message, summary = message, work = "read", when = "now", dispatch = "immediate", after, same_work_as = files });
    private Task<string> Edit(AgentTasks tasks, string message, string dispatch = "immediate", string chat = "") => SendAsync(tasks, new
        { project = chat.Length > 0 ? "" : _project, app = chat.Length > 0 ? "" : "claude", chat, message, summary = message, when = "now", dispatch });
    private static AgentTaskView View(AgentTasks tasks, string id) => tasks.Snapshot().Single(t => t.Id == id);
    private string[] Worktrees => Git(_project, "worktree", "list", "--porcelain").Split('\n').Where(l => l.StartsWith("worktree ", StringComparison.Ordinal)).ToArray();
    /// <summary>The folder goes first, and then Git forgets it.</summary>
    private Task GoneAsync(string folder) => UntilAsync(() => !Directory.Exists(folder) && !Worktrees.Any(w => Path.GetFileName(w) == Path.GetFileName(folder)), folder + " is removed");

    /// <summary>A change of each kind, and a log that Git ignores.</summary>
    private void Dirty()
    {
        Change(_project, "one", "unstaged");
        Write(_project, "staged.cs", "staged\n");
        Git(_project, "add", "staged.cs");
        Write(_project, "new.cs", "untracked\n");
        Write(_project, "log.secret", "what happened\n");
    }

    /// <summary>The checkout of somebody else is exactly as it was, with its index.</summary>
    private Action Untouched()
    {
        var index = Path.Combine(_project, ".git", "index");
        var (before, status, branches) = (File.ReadAllBytes(index), Git(_project, "--no-optional-locks", "status", "--porcelain"), Git(_project, "branch", "--list"));
        return () =>
        {
            Assert.Equal(before, File.ReadAllBytes(index));
            Assert.Equal(status, Git(_project, "--no-optional-locks", "status", "--porcelain"));
            Assert.Equal(branches, Git(_project, "branch", "--list"));
        };
    }

    private void IsCopy(Run run, string commit)
    {
        Assert.NotEqual(_project, run.Folder);
        Assert.Equal(commit, Git(run.Folder, "rev-parse", "HEAD"));
        Assert.Empty(Git(run.Folder, "status", "--porcelain", "--ignored"));
        Assert.StartsWith("one\n", ReadFile(run.Folder, "shared.txt"));
        Assert.All(["staged.cs", "new.cs", "log.secret"], f => Assert.False(File.Exists(Path.Combine(run.Folder, f))));
        Assert.Contains(commit, run.Whole);
        Assert.Contains("staged, unstaged and untracked", run.Whole);
        Assert.Contains(run.Folder, run.Whole);
        Assert.Contains(_project, run.Whole);
    }

    [Fact]
    public async Task TwoReadersRunBesideADirtyWriterInCopiesOfTheLastCommit()
    {
        await using var tasks = Tasks();
        var write = await Edit(tasks, "Write");
        var writer = await StartedAsync("Write");
        Assert.Equal(_project, writer.Folder);
        Dirty();
        var untouched = Untouched();
        var (one, two) = (await Read(tasks, "Read one"), await Read(tasks, "Read two", "codex"));
        var (first, second) = (await StartedAsync("Read one"), await StartedAsync("Read two"));
        Assert.False(writer.Done.Task.IsCompleted);
        Assert.NotEqual(first.Folder, second.Folder);
        foreach (var run in new[] { first, second }) IsCopy(run, Main);
        // What Git does not have is still read where it is.
        Assert.Equal("what happened\n", ReadFile(_project, "log.secret"));
        untouched();
        foreach (var id in new[] { one, two })
        {
            await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.Working, "it works");
            Assert.Equal((0, "", Main), (View(tasks, id).Position, View(tasks, id).Blocked, View(tasks, id).CopyOf));
        }
        Assert.Contains($"\"commit\":\"{Main}\"", (await Call(tasks, AgentTools.Status, new { id = one })).Text.Replace(" ", ""));
        // They take no place in the queue of edits, and the next edit still waits for the writer alone.
        var next = await Edit(tasks, "Next");
        Assert.NotEqual(AgentTaskStage.Working, View(tasks, next).Stage);

        first.Finish();
        second.Finish();
        Assert.Contains(Main[..10], await ReportAsync(tasks, one));
        await ReportAsync(tasks, two);
        await GoneAsync(first.Folder);
        await GoneAsync(second.Folder);
        Assert.Single(Worktrees);
        Assert.Empty(tasks.Merges.All);
        untouched();
        Assert.DoesNotContain(_runs, r => r.Message == "Next");
        Commit(_project, "Written", "shared.txt", "staged.cs", "new.cs");
        writer.Finish();
        await ReportAsync(tasks, write);
        var last = await StartedAsync("Next");
        Assert.Equal(_project, last.Folder);
        last.Finish();
    }

    [Fact]
    public async Task ReadersThatAnOlderVersionParkedStartByThemselvesAfterARestart()
    {
        Dirty();
        var untouched = Untouched();
        var key = RepoWorktrees.RealPath((await RepoWorktrees.FindAsync(_project, default))!.Common);
        SavedFile.Write(Path.Combine(_state, "agent-tasks.json"), new[] { "5aa2fffa", "76ab227f" }.Select(id => new AgentTasks.Saved(id, "", "", DateTime.UtcNow, false, "claude", Folder: _project,
            Message: "Look " + id, Summary: "Look " + id, Read: true, Waits: true, QueueKey: key, Checkout: new(_project, "Uncommitted changes"))).ToArray());
        await using var tasks = Tasks();
        tasks.Start();
        var runs = new[] { await StartedAsync("Look 5aa2fffa"), await StartedAsync("Look 76ab227f") };
        foreach (var run in runs) IsCopy(run, Main);
        Assert.All(tasks.Snapshot(), t => Assert.Equal("", t.Blocked));
        Assert.Equal(2, _runs.Count);
        untouched();
        foreach (var run in runs) run.Finish();
        foreach (var run in runs) await GoneAsync(run.Folder);
    }

    [Fact]
    public async Task WhatIsAboutUncommittedWorkNeverReadsACopyWithoutIt()
    {
        await using var tasks = Tasks();
        var write = await Edit(tasks, "Write");
        var writer = await StartedAsync("Write");
        var review = await Read(tasks, "Review", after: write);
        Change(_project, "one", "changed");
        writer.Finish();
        await ReportAsync(tasks, write);
        await UntilAsync(() => View(tasks, review).Blocked.Contains("shared.txt"), "the review waits for the commit");
        Assert.Single(_runs);
        // One that has nothing to do with it does not wait.
        var other = await Read(tasks, "Other");
        var look = await StartedAsync("Other");
        Assert.StartsWith("one\n", ReadFile(look.Folder, "shared.txt"));
        look.Finish();
        await ReportAsync(tasks, other);
        var commit = Commit(_project, "Written", "shared.txt");
        var run = await StartedAsync("Review");
        Assert.NotEqual(_project, run.Folder);
        Assert.Equal(commit, Git(run.Folder, "rev-parse", "HEAD"));
        Assert.StartsWith("changed\n", ReadFile(run.Folder, "shared.txt"));
        run.Finish();
        await ReportAsync(tasks, review);
        // Somebody asked for the files of that task, so it reads them where they are.
        await Read(tasks, "Its files", files: write);
        run = await StartedAsync("Its files");
        Assert.Equal(_project, run.Folder);
        Assert.DoesNotContain("staged, unstaged and untracked", run.Whole);
        run.Finish();
    }

    [Fact]
    public async Task AChatInACopyGetsANewOneAndChangesFilesOnlyInTheProject()
    {
        await using var tasks = Tasks();
        var id = await Read(tasks, "Look");
        var first = await StartedAsync("Look");
        first.Answer = "The cause is in old.txt.";
        first.Finish();
        await ReportAsync(tasks, id);
        await GoneAsync(first.Folder);
        Write(_project, "later.cs", "later\n");
        var commit = Commit(_project, "Later", "later.cs");
        Dirty();
        var again = await Read(tasks, "And now", chat: first.Chat);
        var second = await StartedAsync("And now");
        Assert.Equal((first.Chat, first.Folder), (second.Chat, second.Folder));
        Assert.True(File.Exists(Path.Combine(second.Folder, "later.cs")));
        IsCopy(second, commit);
        second.Finish();
        await ReportAsync(tasks, again);
        await GoneAsync(second.Folder);

        Commit(_project, "Clean", "shared.txt", "staged.cs", "new.cs");
        await Edit(tasks, "Fix it", chat: first.Chat);
        var fix = await StartedAsync("Fix it");
        Assert.Equal(_project, fix.Folder);
        Assert.NotEqual(first.Chat, fix.Chat);
        Assert.Contains("follow-up in a new session", fix.Whole);
        fix.Finish();
    }

    [Fact]
    public async Task OnlyAnUntouchedCopyIsRemovedAndNothingBehindALink()
    {
        var outside = _root.CreateSubdirectory("outside").FullName;
        Write(outside, "kept.txt", "kept\n");
        await using var tasks = Tasks();
        var (one, two) = (await Read(tasks, "Clean"), await Read(tasks, "Writes"));
        var (clean, writes) = (await StartedAsync("Clean"), await StartedAsync("Writes"));
        // Output that Git ignores belongs to the copy.
        Write(clean.Folder, "build.secret", "output\n");
        File.SetAttributes(Path.Combine(clean.Folder, "build.secret"), FileAttributes.ReadOnly);
        if (OperatingSystem.IsWindows())
        {
            using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", Path.Combine(clean.Folder, "link.secret"), outside]) { CreateNoWindow = true, RedirectStandardOutput = true })!;
            link.WaitForExit();
            Assert.Equal(0, link.ExitCode);
        }
        Write(writes.Folder, "note.md", "mine\n");
        clean.Finish();
        writes.Finish();
        await ReportAsync(tasks, one);
        await ReportAsync(tasks, two);
        await GoneAsync(clean.Folder);
        Assert.Equal("kept\n", ReadFile(outside, "kept.txt"));
        await tasks.Lookups;
        Assert.Equal("mine\n", ReadFile(writes.Folder, "note.md"));
        await tasks.CleanWorktreesAsync(default);
        Assert.Equal("mine\n", ReadFile(writes.Folder, "note.md"));
        Assert.Equal(2, Worktrees.Length);
        await Call(tasks, AgentTools.Send, new { chat = writes.Chat, message = "Go on", summary = "Go on", work = "read", when = "now" });
        // The answer does not always wait for the refusal.
        var refused = tasks.Snapshot().Single(t => t.Summary == "Go on").Id;
        await UntilAsync(() => View(tasks, refused).Stage == AgentTaskStage.Failed, "nothing is sent there");
        Assert.Contains("note.md", View(tasks, refused).Problem);
        Assert.DoesNotContain(_runs, r => r.Message == "Go on");
        Assert.Equal("mine\n", ReadFile(writes.Folder, "note.md"));
    }

    [Fact]
    public async Task ARunningReadKeepsItsCopyAcrossARestartAndALostOneIsRemovedLater()
    {
        string id;
        Run run;
        await using (var tasks = Tasks())
        {
            id = await Read(tasks, "Look");
            run = await StartedAsync("Look");
            await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.Working, "it works");
        }
        Assert.True(Directory.Exists(run.Folder));
        await using (var tasks = Tasks())
        {
            tasks.Start();
            await tasks.CleanWorktreesAsync(default);
            Assert.True(Directory.Exists(run.Folder));
            Assert.Equal(Main, View(tasks, id).CopyOf);
            run.Finish();
            await ReportAsync(tasks, id);
            await GoneAsync(run.Folder);
            Assert.Single(_runs);
        }
        // A crash leaves one that no task knows.
        var worktrees = new RepoWorktrees(_state);
        var repo = (await RepoWorktrees.FindAsync(_project, default))!;
        var lost = await worktrees.CreateCopyAsync(repo, "lost", _project, "", "", default);
        Assert.Equal((false, ""), (lost.Place.IsOwn, lost.Branch));
        await using var later = Tasks();
        await later.CleanWorktreesAsync(default);
        Assert.False(Directory.Exists(lost.Top));
        Assert.Single(Worktrees);
    }

    [Fact]
    public async Task WithoutACopyNothingFallsBackToTheProjectsFolder()
    {
        var worktrees = new RepoWorktrees(_state);
        var repo = (await RepoWorktrees.FindAsync(_project, default))!;
        var taken = _root.CreateSubdirectory("taken").FullName;
        Write(taken, "mine.txt", "mine\n");
        var error = await Assert.ThrowsAsync<AgentError>(() => worktrees.CreateCopyAsync(repo, "new", _project, taken, "", default));
        Assert.Contains("was not used instead", error.Message);
        Assert.Equal("mine\n", ReadFile(taken, "mine.txt"));
        Assert.Empty(worktrees.Copies());
        Assert.Single(Worktrees);
    }

    [Fact]
    public async Task AnEditThatTheUserTakesOutOfTheQueueStartsBesideADirtyWriterAndMergesOnlyIntoACleanCheckout()
    {
        await using var tasks = Merging();
        tasks.Start();
        var write = await Edit(tasks, "Write");
        var writer = await StartedAsync("Write");
        Dirty();
        var untouched = Untouched();
        var start = Main;
        var direct = await Edit(tasks, "Direct");
        var apart = await Edit(tasks, "Apart");
        // Nothing but the user's choice takes an edit out of the queue.
        Assert.Equal((AgentTaskStage.Queued, AgentTaskStage.Queued), (View(tasks, direct).Stage, View(tasks, apart).Stage));
        Assert.Null(await tasks.StartParallelAsync(apart));
        var run = await StartedAsync("Apart");
        Assert.NotEqual(_project, run.Folder);
        Assert.Equal(start, Git(run.Folder, "rev-parse", "HEAD"));
        Assert.Empty(Git(run.Folder, "status", "--porcelain"));
        Assert.Equal("skyreach/" + apart, Git(run.Folder, "branch", "--show-current"));
        Write(run.Folder, "apart.cs", "apart\n");
        var commit = Commit(run.Folder, "Apart", "apart.cs");
        End(run);
        await ReportAsync(tasks, apart);
        await MergeAsync(tasks, apart, MergeState.Waiting);
        Assert.Equal(start, Main);
        Assert.DoesNotContain(_runs, r => r.Message == "Direct");
        Assert.Equal("unstaged", ReadFile(_project, "shared.txt").Split('\n')[0]);
        Assert.Equal("staged\n", ReadFile(_project, "staged.cs"));
        Assert.Contains("A  staged.cs", Git(_project, "status", "--porcelain"));

        Commit(_project, "Written", "shared.txt", "staged.cs", "new.cs");
        End(writer);
        await ReportAsync(tasks, write);
        await MergeAsync(tasks, apart, MergeState.Merged);
        Assert.True(InMain(commit));
        var last = await StartedAsync("Direct");
        Assert.Equal(_project, last.Folder);
        Assert.Empty(Git(_project, "status", "--porcelain"));
        End(last);
    }

    [Fact]
    public async Task AParkedEditIsReleasedByTheUsersChoiceWhileADirectOneStaysHeld()
    {
        Dirty();
        await using var tasks = Merging();
        tasks.Start();
        var id = await Edit(tasks, "Held");
        await UntilAsync(() => View(tasks, id).Blocked.Contains("new.cs"), "it waits for a clean checkout");
        Assert.Empty(_runs);
        Assert.Null(await tasks.StartParallelAsync(id));
        var run = await StartedAsync("Held");
        Assert.NotEqual(_project, run.Folder);
        Assert.Empty(Git(run.Folder, "status", "--porcelain"));
        var direct = await Edit(tasks, "Direct");
        await UntilAsync(() => View(tasks, direct).Blocked.Contains("new.cs"), "the direct edit waits");
        Assert.Single(_runs);
        End(run);
    }
}

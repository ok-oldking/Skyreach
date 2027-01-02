using System.Diagnostics;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>What ended tasks hold after restarts, while others go on changing the same checkout.</summary>
public sealed class StaleRecoveryTests : ParallelWork
{
    private Task<string> Edit(AgentTasks tasks, string message, string after = "", string project = "") =>
        SendAsync(tasks, new { project = project.Length > 0 ? project : _project, message, summary = message, app = "claude", after });

    private static AgentTaskView View(AgentTasks tasks, string id) => tasks.Snapshot().Single(t => t.Id == id);
    private static string[] Paused(AgentTasks tasks) => [.. tasks.Snapshot().Where(t => t.PausedProject).Select(t => t.Id).Order()];
    private AgentTasks.StatusMemory Memory => SavedFile.Read<AgentTasks.StatusMemory>(Path.Combine(_state, "task-status.json"))!;

    /// <summary>Every task that ended has been looked at, and that is saved.</summary>
    private static async Task LookedAsync(AgentTasks tasks, Func<bool>? done = null)
    {
        await tasks.Lookups.WaitAsync(Timeout);
        if (done != null) await UntilAsync(done, "what ended tasks left is saved");
    }

    /// <summary>The checkout as it is now, as Skyreach would have kept it at another time.</summary>
    private async Task<string> SnapshotAsync(DateTime at)
    {
        var tree = (await RepoWorktrees.SnapshotAsync(_project, "test", default)).Tree;
        var info = new ProcessStartInfo("git") { WorkingDirectory = _project, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var argument in new[] { "commit-tree", tree, "-p", "HEAD", "-m", "Skyreach snapshot" }) info.ArgumentList.Add(argument);
        info.Environment["GIT_COMMITTER_DATE"] = info.Environment["GIT_AUTHOR_DATE"] = new DateTimeOffset(at).ToUnixTimeSeconds() + " +0000";
        using var process = Process.Start(info)!;
        var commit = (await process.StandardOutput.ReadToEndAsync()).Trim();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        return commit;
    }

    private async Task<AgentTasks.Interrupted> StoppedAsync(string id, DateTime ended, string start, string? continues = null)
    {
        var repo = RepoWorktrees.RealPath((await RepoWorktrees.FindAsync(_project, default))!.Common);
        return new(id, "claude", "chat-" + id, ended.AddMinutes(-5), ended, "stopped", "Stopped", "Task " + id, "", _project, "Request " + id, "", continues,
            Delivery: Delivery.Active, Place: new(repo, _project, _project, Base: start), Done: false, Development: new(repo, 1, "", true, Claimed: true, Sending: true));
    }

    private void Save(AgentTasks.StatusMemory? memory, params AgentTasks.Interrupted[] history)
    {
        SavedFile.Write(Path.Combine(_state, "interrupted-tasks.json"), history);
        if (memory != null) SavedFile.Write(Path.Combine(_state, "task-status.json"), memory);
    }

    /// <summary>As an older version left it: each restart blamed what was uncommitted then on tasks that had long ended.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LaterChangesNeverBelongToTasksThatEndedBefore(bool recorded)
    {
        var now = DateTime.UtcNow;
        var first = await SnapshotAsync(now.AddHours(-5));
        Write(_project, "voice.txt", "voice\n");
        var second = await SnapshotAsync(now.AddHours(-4));
        Commit(_project, "Voice", "voice.txt");
        var third = await SnapshotAsync(now.AddHours(-3));
        Write(_project, "sync.txt", "sync\n");
        Change(_project, "two", "list");
        string[] wrong = ["shared.txt", "sync.txt"];
        // The second goes on with the first, and the third is the one that really left these files.
        Save(recorded ? new() { Left = { ["one"] = wrong, ["two"] = wrong, ["three"] = wrong } } : null,
            await StoppedAsync("one", now.AddHours(-4.5), first), await StoppedAsync("two", now.AddHours(-3.5), second, "one"), await StoppedAsync("three", now.AddHours(-2), third));

        for (var restart = 0; restart < 3; restart++)
        {
            await using var tasks = Tasks();
            tasks.Start();
            await LookedAsync(tasks, () => Memory.Left.GetValueOrDefault("one") is { Length: 0 } && Memory.Left.GetValueOrDefault("two") is { Length: 0 } && Memory.Ends.ContainsKey("three"));
            Assert.Equal(["three"], Paused(tasks));
            Assert.Equal(wrong, Memory.Left["three"]);
            // Nothing of the third one is in a file that somebody adds later.
            Write(_project, $"later{restart}.txt", "later\n");
            Write(_project, "voice.txt", $"voice {restart}\n");
        }

        await using var last = Tasks();
        last.Start();
        await LookedAsync(last);
        var next = await Edit(last, "Next");
        Assert.Contains("three", View(last, next).Blocked);
        Assert.Empty(_runs);
        Assert.True(last.ResumeProject("three"));
        await UntilAsync(() => View(last, next).Blocked.Contains("sync.txt"), "new changes still block");
        Commit(_project, "Resolved", "sync.txt", "shared.txt", "voice.txt", "later0.txt", "later1.txt", "later2.txt");
        End(await StartedAsync("Next"));
        await ReportAsync(last, next);
        Assert.Empty(Paused(last));
        Assert.Single(_runs);
    }

    [Fact]
    public async Task ATaskThatLeftNothingStaysSettledWhateverChangesLater()
    {
        string old;
        await using (var tasks = Tasks())
        {
            tasks.Start();
            old = await Edit(tasks, "Old");
            var run = await StartedAsync("Old");
            Write(_project, "old.txt", "new\n");
            Commit(_project, "Old", "old.txt");
            run.Finish("Stopped");
            await ReportAsync(tasks, old);
            await LookedAsync(tasks, () => Memory.Left.GetValueOrDefault(old) is { Length: 0 });
        }
        for (var restart = 0; restart < 3; restart++)
        {
            // Even in the very file that it committed.
            Write(_project, "old.txt", $"mine {restart}\n");
            Write(_project, $"mine{restart}.txt", "mine\n");
            await using var tasks = Tasks();
            tasks.Start();
            await LookedAsync(tasks);
            Assert.Empty(Paused(tasks));
            Commit(_project, "Later", "old.txt", $"mine{restart}.txt");
            await Edit(tasks, "Next " + restart);
            End(await StartedAsync("Next " + restart));
            await UntilAsync(() => tasks.Snapshot().All(t => t.Summary != "Next " + restart || t.Ended != null), "the next one ends");
            Assert.Empty(Paused(tasks));
            Assert.Empty(Memory.Left[old]);
        }
    }

    [Fact]
    public async Task UnfinishedWorkHoldsTheQueueUntilItIsCommittedAndNeverGrows()
    {
        string old;
        await using (var tasks = Tasks())
        {
            tasks.Start();
            Change(_project, "nine", "mine");
            Commit(_project, "Mine", "shared.txt");
            old = await Edit(tasks, "Old");
            var run = await StartedAsync("Old");
            Change(_project, "two", "unfinished");
            Write(_project, "draft.txt", "draft\n");
            File.WriteAllBytes(Path.Combine(_project, "picture.bin"), [0, 1, 2, 0]);
            run.Finish("Skyreach was closed");
            await ReportAsync(tasks, old);
            await LookedAsync(tasks, () => Memory.Left.ContainsKey(old));
            Assert.Equal([old], Paused(tasks));
        }
        async Task CheckAsync(string[] left)
        {
            for (var restart = 0; restart < 2; restart++)
            {
                await using var tasks = Tasks();
                tasks.Start();
                await LookedAsync(tasks, () => Memory.Left[old].SequenceEqual(left));
                Assert.Equal(left.Length > 0 ? [old] : [], Paused(tasks));
            }
        }
        await CheckAsync(["draft.txt", "picture.bin", "shared.txt"]);
        // Others change more, also in its files.
        Write(_project, "other.txt", "other\n");
        Change(_project, "five", "other");
        Write(_project, "draft.txt", "draft\nmore\n");
        await CheckAsync(["draft.txt", "picture.bin", "shared.txt"]);
        Commit(_project, "Picture", "picture.bin");
        File.WriteAllBytes(Path.Combine(_project, "picture.bin"), [0, 9, 9, 0]);
        await CheckAsync(["draft.txt", "shared.txt"]);
        // While Git cannot tell, what is known still holds.
        var index = Path.Combine(_project, ".git", "index");
        File.Move(index, index + ".away");
        Directory.CreateDirectory(index);
        await CheckAsync(["draft.txt", "shared.txt"]);
        Directory.Delete(index);
        File.Move(index + ".away", index);

        Commit(_project, "All", "shared.txt", "draft.txt");
        Change(_project, "six", "again");
        Write(_project, "draft.txt", "draft\nmore\nagain\n");
        await CheckAsync([]);
        await using var last = Tasks();
        last.Start();
        Commit(_project, "Others", "other.txt", "shared.txt", "draft.txt", "picture.bin");
        await Edit(last, "Next");
        End(await StartedAsync("Next"));
    }

    [Fact]
    public async Task AnInterruptedTaskIsRecoveredWhileDependentsInAnotherProjectKeepWaiting()
    {
        var client = _root.CreateSubdirectory("client").FullName;
        Git(client, "init", "-q", "-b", "main");
        foreach (var (name, value) in new[] { ("user.name", "Test"), ("user.email", "test@localhost"), ("commit.gpgsign", "false") }) Git(client, "config", name, value);
        Write(client, "app.txt", "app\n");
        Commit(client, "Start", "app.txt");
        _codex.Projects.Add(client);

        string cards, phone, notices;
        await using (var tasks = Tasks())
        {
            tasks.Start();
            cards = await Edit(tasks, "Cards");
            phone = await Edit(tasks, "Phone", cards, client);
            notices = await Edit(tasks, "Notices", phone, client);
            var run = await StartedAsync("Cards");
            Change(_project, "two", "cards");
            // Only the next start learns how this ended.
            await tasks.DisposeAsync();
            run.Finish(AgentTasks.ClosedEarly);
        }
        for (var restart = 0; restart < 3; restart++)
        {
            await using var tasks = Tasks();
            tasks.Start();
            if (restart == 0) await ReportAsync(tasks, cards);
            await LookedAsync(tasks, () => Memory.Left.GetValueOrDefault(cards) is ["shared.txt"]);
            Assert.Equal([cards], Paused(tasks));
            Assert.Contains("Cards", View(tasks, phone).Blocked);
            Assert.Contains("Phone", View(tasks, notices).Blocked);
            Write(_project, $"later{restart}.txt", "later\n");
            Write(client, $"later{restart}.txt", "later\n");
        }
        Assert.Single(_runs);

        await using var last = Tasks();
        last.Start();
        await LookedAsync(last);
        // Letting the project go on does not do what the others wait for.
        Assert.True(last.ResumeProject(cards));
        var independent = await Edit(last, "Independent");
        await UntilAsync(() => View(last, independent).Blocked.Contains("later0.txt"), "independent work blocked");
        Commit(_project, "Resolved", "shared.txt", "later0.txt", "later1.txt", "later2.txt");
        Commit(client, "Resolved", "later0.txt", "later1.txt", "later2.txt");
        End(await StartedAsync("Independent"));
        Assert.DoesNotContain(_runs, r => r.Message is "Phone" or "Notices");
        await SendAsync(last, new { project = _project, app = "claude", message = "Go on", continues = cards });
        End(await StartedAsync("Go on"));
        End(await StartedAsync("Phone"));
        End(await StartedAsync("Notices"));
        Assert.Equal(["Cards", "Independent", "Go on", "Phone", "Notices"], _runs.Select(r => r.Message));
    }
}

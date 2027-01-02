using System.Text.Json.Nodes;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Which ended task keeps queued work from starting, whom that affects, and when it is over.</summary>
public sealed class BlockingTaskTests : ParallelWork
{
    private Task<string> Edit(AgentTasks tasks, string message, string after = "", string chat = "", string continues = "") => SendAsync(tasks, new
    {
        project = chat.Length > 0 ? "" : _project, chat, app = chat.Length > 0 ? "" : "claude", after, continues, message, summary = message, dispatch = "immediate",
        acceptance = continues.Length > 0 ? "" : "Verify " + message, when = "now"
    });

    private static string Passed(string id) => $"OK\nSKYREACH-CHECK {id} | pass | abc | Debug | tests\nSKYREACH: done | Verified.";
    private static AgentTaskView View(AgentTasks tasks, string id) => tasks.Snapshot().Single(t => t.Id == id);
    private static string Shown(AgentTasks tasks) => string.Join("; ", tasks.Snapshot().Where(t => t.Blocker != null).Select(t =>
        $"{t.Id} {(t.Blocker!.Handled ? "handled" : "open")} {string.Join(",", t.Blocker.Affected.Select(a => a.Id + (a.Direct ? "" : "*")))}"));

    private async Task<Run> NextRunAsync(int count)
    {
        await UntilAsync(() => _runs.Count >= count, $"run {count}");
        return _runs.ElementAt(count - 1);
    }

    private static async Task ShowsAsync(AgentTasks tasks, string expected)
    {
        for (var until = DateTime.UtcNow + Timeout; Shown(tasks) != expected && DateTime.UtcNow < until; await Task.Delay(20)) { }
        Assert.Equal(expected, Shown(tasks));
    }

    /// <summary>A lacks its acceptance. B waits for it and goes on with the open requirement Q, for which C waits.</summary>
    private async Task<(string Q, string A, string B, string C)> ExampleAsync(AgentTasks tasks)
    {
        var q = await Edit(tasks, "Q");
        var first = await StartedAsync("Q");
        var c = await Edit(tasks, "C", after: q);
        Assert.Equal("", Shown(tasks));
        first.Answer = "Not finished";
        first.Finish();
        await ReportAsync(tasks, q);
        await ShowsAsync(tasks, $"{q} open {c}");
        var a = await Edit(tasks, "A");
        var second = await StartedAsync("A");
        var b = await Edit(tasks, "B", after: a, chat: first.Chat, continues: q);
        // Somebody is queued to finish it, and A only runs.
        await ShowsAsync(tasks, $"{q} handled {c}");
        second.Answer = "All of it is in.";
        second.Finish();
        await ReportAsync(tasks, a);
        return (q, a, b, c);
    }

    [Fact]
    public async Task MissingAcceptanceIsOneBlockerWithItsIndirectWorkUntilTheCheckSettlesIt()
    {
        await using var tasks = Tasks();
        var (q, a, b, c) = await ExampleAsync(tasks);
        await ShowsAsync(tasks, $"{a} open {b},{c}*");
        Assert.Equal(["B", "C"], View(tasks, a).Blocker!.Affected.Select(t => t.Summary));
        Assert.True(View(tasks, a).Blocker!.CanVerify);
        Assert.False(await tasks.VerifyBlockerAsync(q));
        Assert.Equal(2, _runs.Count);

        Assert.True(await tasks.VerifyBlockerAsync(a));
        var check = await NextRunAsync(3);
        Assert.Equal(_runs.ElementAt(1).Chat, check.Chat);
        Assert.Contains("Verify A", check.Message);
        Assert.Contains("Do not change files", check.Message);
        await UntilAsync(() => tasks.Snapshot().All(t => t.Id != a), "one card for both");
        var recovery = tasks.Snapshot().Single(t => t.Blocker != null);
        Assert.Equal($"{recovery.Id} handled {b},{c}*", Shown(tasks));
        Assert.False(recovery.Blocker!.CanVerify);
        Assert.False(await tasks.VerifyBlockerAsync(recovery.Id));

        check.Answer = "Still not there.\nSKYREACH: unverified | The list is not checked.";
        check.Finish();
        await ShowsAsync(tasks, $"{recovery.Id} open {b},{c}*");
        Assert.True(View(tasks, recovery.Id).Blocker!.CanVerify);
        Assert.Equal(3, _runs.Count);

        // Another check stands for the one before it as well.
        Assert.True(await tasks.VerifyBlockerAsync(recovery.Id));
        check = await NextRunAsync(4);
        await UntilAsync(() => tasks.Snapshot().All(t => t.Id != a && t.Id != recovery.Id), "one card for all attempts");
        recovery = tasks.Snapshot().Single(t => t.Blocker != null);
        Assert.Equal($"{recovery.Id} handled {b},{c}*", Shown(tasks));
        check.Answer = "Checked.\nSKYREACH: done | Verified.";
        check.Finish();

        var last = await StartedAsync("B");
        await ShowsAsync(tasks, $"{b} handled {c}");
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Id == a || t.Id == q);
        last.Answer = Passed(q);
        last.Finish();
        (await StartedAsync("C")).Finish();
        await ShowsAsync(tasks, "");
        Assert.Equal(6, _runs.Count);
    }

    [Fact]
    public async Task ARestartKeepsTheBlockerAndACycleCountsEachTaskOnce()
    {
        string a, b, c;
        await using (var tasks = Tasks())
        {
            (_, a, b, c) = await ExampleAsync(tasks);
            await ShowsAsync(tasks, $"{a} open {b},{c}*");
        }
        // No tool makes such a loop, but a damaged file could hold one.
        var path = Path.Combine(_state, "task-status.json");
        var memory = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path))!.AsObject() : [];
        memory["Needs"] = new JsonObject { [b] = c };
        File.WriteAllText(path, memory.ToJsonString());
        await using var later = Tasks();
        later.Start();
        await ShowsAsync(later, $"{a} open {b},{c}*");
        Assert.True(View(later, a).Blocker!.CanVerify);
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task OrdinaryQueuesAndUnrelatedFailuresAreNoBlockers()
    {
        await using var tasks = Tasks();
        await Edit(tasks, "Runs");
        var run = await StartedAsync("Runs");
        var next = await Edit(tasks, "Next");
        await Edit(tasks, "Then", after: next);
        var apart = await NewAsync(tasks, "antigravity", "Apart");
        (await StartedAsync("Apart")).Finish("It broke");
        await ReportAsync(tasks, apart);
        Assert.Equal(AgentTaskStage.Failed, View(tasks, apart).Stage);
        Assert.Equal("", Shown(tasks));
        Assert.False(await tasks.VerifyBlockerAsync(apart));
        Assert.True(tasks.SetQueuePaused(View(tasks, next).ProjectKey, true));
        run.Finish();
        await UntilAsync(() => tasks.Snapshot().Count(t => t.Ended == null) == 2, "the end of the first task");
        Assert.Equal("", Shown(tasks));
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task ATaskThatPausesItsProjectAffectsTheWholeLineUntilItIsReleased()
    {
        await using var tasks = Tasks();
        var failed = await Edit(tasks, "Fails");
        var run = await StartedAsync("Fails");
        var one = await Edit(tasks, "One");
        var two = await Edit(tasks, "Two", after: one);
        Change(run.Folder, "one", "half done");
        run.Finish("It broke");
        // The pause holds both of them, whatever else the second one waits for.
        await ShowsAsync(tasks, $"{failed} open {one},{two}");
        // It failed, so there is nothing to check yet.
        Assert.False(View(tasks, failed).Blocker!.CanVerify);
        // Keep the queue paused independently so releasing the blocker cannot race
        // a new Git checkout against disposal of the test project.
        Assert.True(tasks.SetQueuePaused(View(tasks, one).ProjectKey, true));
        await ShowsAsync(tasks, $"{failed} open {one},{two}");
        Assert.True(tasks.ResumeProject(failed));
        await ShowsAsync(tasks, "");
        Assert.False(View(tasks, failed).PausedProject);
        Assert.Single(_runs);
    }
}

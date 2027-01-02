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

    /// <summary>A failed. B waits for it and goes on with Q, which failed before and for which C waits.</summary>
    private async Task<(string Q, string A, string B, string C)> ExampleAsync(AgentTasks tasks)
    {
        var q = await Edit(tasks, "Q");
        var first = await StartedAsync("Q");
        var c = await Edit(tasks, "C", after: q);
        Assert.Equal("", Shown(tasks));
        first.Finish("It broke");
        await ReportAsync(tasks, q);
        await ShowsAsync(tasks, $"{q} open {c}");
        var a = await Edit(tasks, "A");
        var second = await StartedAsync("A");
        var b = await Edit(tasks, "B", after: a, chat: first.Chat, continues: q);
        // Somebody is queued to finish it, and A only runs.
        await ShowsAsync(tasks, $"{q} handled {c}");
        second.Finish("The compiler crashed");
        await ReportAsync(tasks, a);
        return (q, a, b, c);
    }

    [Fact]
    public async Task AFailureIsOneBlockerWithItsIndirectWorkUntilSomebodyFinishesIt()
    {
        await using var tasks = Tasks();
        var (q, a, b, c) = await ExampleAsync(tasks);
        await ShowsAsync(tasks, $"{a} open {b},{c}*");
        Assert.Equal(["Q", "C"], View(tasks, a).Blocker!.Affected.Select(t => t.Summary));
        Assert.Equal("The compiler crashed", View(tasks, a).Blocker!.Reason);
        Assert.Contains("The compiler crashed", View(tasks, b).Blocked);
        Assert.Equal(2, _runs.Count);

        var next = await Edit(tasks, "Recover", chat: _runs.ElementAt(1).Chat, continues: a);
        var run = await NextRunAsync(3);
        await ShowsAsync(tasks, $"{next} handled {b},{c}*");
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Id == a);
        run.Finish("Still broken");
        await ShowsAsync(tasks, $"{next} open {b},{c}*");
        Assert.Equal("Still broken", View(tasks, next).Blocker!.Reason);
        Assert.Equal(3, _runs.Count);

        // It ends with something open, which holds nothing. Whoever waited for the first attempt goes on.
        await Edit(tasks, "Recover again", chat: run.Chat, continues: next);
        run = await NextRunAsync(4);
        run.Answer = "All of it is in.\nSKYREACH: unverified | The list is not checked.";
        run.Finish();
        var last = await StartedAsync("B");
        last.Answer = Passed(q);
        last.Finish();
        (await StartedAsync("C")).Finish();
        await ShowsAsync(tasks, "");
        Assert.Equal(6, _runs.Count);
    }

    [Theory]
    [InlineData("SKYREACH: unverified | Nobody tried it with a real microphone.", "Nobody tried it with a real microphone.")]
    [InlineData("SKYREACH: attention | Try it with your microphone.", "Try it with your microphone.")]
    [InlineData("SKYREACH: waiting | The store has to approve it.", "The store has to approve it.")]
    [InlineData("", "")]
    public async Task OpenPointsGoAlongWithTheNextTaskAndHoldNothing(string footer, string open)
    {
        await using var tasks = Tasks();
        var mic = await Edit(tasks, "Microphone");
        var run = await StartedAsync("Microphone");
        var phone = await Edit(tasks, "Phone notices", after: mic);
        run.Answer = $"All of it is in.\nSKYREACH-CHECK {mic} | open | abc | Debug | no device\n{footer}";
        run.Finish();
        var next = await StartedAsync("Phone notices");
        Assert.Equal("", Shown(tasks));
        Assert.Contains($"This task waited for task {mic} (Microphone)", next.Whole);
        Assert.Contains("Verify Microphone", next.Whole);
        Assert.Contains("not verified", next.Whole);
        Assert.Contains("All of it is in.", next.Whole);
        Assert.Contains("Never report an open point as passed", next.Whole);
        Assert.Contains(open, next.Whole);
        // Nothing was settled by that.
        Assert.NotEqual(AgentTaskStage.Completed, View(tasks, mic).Stage);
        Assert.Equal(AgentTaskStage.Working, View(tasks, phone).Stage);
        next.Finish();
    }

    [Fact]
    public async Task AQueueFromBeforeIsReleasedAfterARestartWithTheRecordOfTheWorkBefore()
    {
        string mic, phone, held, failed;
        await using (var tasks = Tasks())
        {
            mic = await Edit(tasks, "Microphone");
            phone = await Edit(tasks, "Phone notices", after: mic);
            (await StartedAsync("Microphone")).Finish("It broke");
            await ReportAsync(tasks, mic);
            tasks.Reported(mic);
            failed = await Edit(tasks, "Fails");
            held = await Edit(tasks, "Held", after: failed);
            (await StartedAsync("Fails")).Finish("It broke too");
            await ReportAsync(tasks, failed);
            tasks.Reported(failed);
        }
        // What an older version saved: it held the next task only because a check was missing.
        var path = Path.Combine(_state, "interrupted-tasks.json");
        var ended = JsonNode.Parse(File.ReadAllText(path))!.AsArray();
        var old = ended.Single(t => (string?)t!["Id"] == mic)!;
        (old["Ended"], old["Problem"], old["Written"], old["Delivery"]) = (AgentTasks.Unverified, "No acceptance.", "All of it is in.", ended.Single(t => (string?)t!["Id"] == failed)!["Delivery"]?.DeepClone());
        File.WriteAllText(path, ended.ToJsonString());

        await using var later = Tasks();
        later.Start();
        var next = await StartedAsync("Phone notices");
        Assert.Contains("which has ended as unverified", next.Whole);
        Assert.Contains("All of it is in.", next.Whole);
        Assert.Equal(AgentTaskStage.WaitsForTask, View(later, held).Stage);
        Assert.Contains("It broke too", View(later, held).Blocked);
        next.Finish();
        await ReportAsync(later, phone);
        Assert.Equal(3, _runs.Count);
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
        Assert.Equal("The compiler crashed", View(later, a).Blocker!.Reason);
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
        Assert.StartsWith("It broke", View(tasks, failed).Blocker!.Reason);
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

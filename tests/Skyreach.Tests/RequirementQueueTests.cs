using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class RequirementQueueTests : ParallelWork
{
    private Task<ToolResult> Request(AgentTasks tasks, string message, string group = "", string app = "claude",
        string branch = "", string after = "", bool manual = false, string dispatch = "immediate") => Call(tasks, AgentTools.Send,
        new { project = _project, app, branch, after, manual, message, summary = message, dispatch, group_into = group,
            acceptance = "Verify " + message, reason = "Shared settings and tests" });

    [Fact]
    public async Task QueueEditorPreservesThePausedGroupAndDispatchesEachEditOnceAfterRestart()
    {
        string id, dependent, key;
        QueuedRequest[] edited;
        await using (var tasks = Tasks())
        {
            var busyId = await SendAsync(tasks, new { project = _project, app = "claude", message = "Busy" });
            var busy = await StartedAsync("Busy");
            key = Assert.Single(tasks.Snapshot()).ProjectKey;
            Assert.True(tasks.SetQueuePaused(key, true));
            id = Details(await Request(tasks, "First")).Str("id");
            var stale = tasks.QueuedRequests(id)!;
            Assert.Equal(id, Details(await Request(tasks, "Second", id)).Str("id"));
            Assert.NotNull(tasks.SaveQueuedRequests(id, stale, stale));
            dependent = Details(await Request(tasks, "After", after: id)).Str("id");
            // A prerequisite or a task that waits for this one does not bind it to its agent.
            foreach (var waiting in tasks.Snapshot().Where(row => row.Id == id || row.Id == dependent))
                Assert.Contains(tasks.Targets(waiting.Id, queued: true)!.Choices, c => c is { App: "codex", Reason: "" });
            var before = tasks.QueuedRequests(id)!;
            Assert.Equal(2, before.Length);
            edited = [before[0] with { Message = "First edited" }, before[1] with { Message = "Second edited", Acceptance = "Check both" }];
            Assert.NotNull(tasks.SaveQueuedRequests(id, before, [edited[0], edited[1] with { Message = "  " }]));
            Assert.Equal(before, tasks.QueuedRequests(id));
            Assert.Null(tasks.SaveQueuedRequests(id, before, edited));
            var after = tasks.QueuedRequests(dependent)!;
            Assert.Null(tasks.SaveQueuedRequests(dependent, after, [after[0] with { Message = "After edited" }]));
            Assert.False(tasks.MoveTask(dependent, id, false));
            Assert.All(tasks.Snapshot().Where(t => t.Movable), row =>
            {
                Assert.True(row.CanEditQueue && !row.CanSend && row.CountdownLeft == null && row.DispatchAt == null);
                Assert.Equal("claude", row.App);
            });
            busy.Finish();
            await ReportAsync(tasks, busyId);
            Assert.Single(_runs);
        }
        await using var later = Tasks();
        later.Start();
        Assert.Equal(edited, later.QueuedRequests(id));
        Assert.Equal([id, dependent], later.Snapshot().Where(t => t.Movable).Select(t => t.Id));
        Assert.Single(_runs);
        Assert.True(later.SetQueuePaused(key, false));
        var run = await StartedAsync("First edited");
        Assert.Contains("Additional request: Second edited", run.Whole);
        Assert.Contains("Check both", run.Whole);
        Assert.Null(later.QueuedRequests(id));
        Assert.NotNull(later.SaveQueuedRequests(id, edited, [edited[0] with { Message = "Late" }, edited[1]]));
        Assert.Empty(later.Snapshot().Single(t => t.Id == id).Changes);
        run.Answer = $"OK\nSKYREACH-CHECK {id} | pass | abc | Debug | tests\nSKYREACH-CHECK {edited[1].Id} | pass | abc | Debug | tests\nSKYREACH: done | Verified.";
        run.Finish();
        var last = await StartedAsync("After edited");
        last.Answer = $"OK\nSKYREACH-CHECK {dependent} | pass | abc | Debug | tests\nSKYREACH: done | Verified.";
        last.Finish();
        await ReportAsync(later, dependent);
        Assert.Equal(["Busy", "First edited", "After edited"], _runs.Select(r => r.Message));
    }

    [Fact]
    public async Task OneDispatchKeepsSeparateAcceptanceAndEvidenceAcrossRestarts()
    {
        string id, second;
        await using (var tasks = Tasks())
        {
            await SendAsync(tasks, new { project = _project, app = "claude", message = "Busy" });
            await StartedAsync("Busy");
            id = Details(await Request(tasks, "One")).Str("id");
            var added = await Request(tasks, "Two", id);
            Assert.Equal(id, Details(added).Str("id"));
            var row = tasks.Snapshot().Single(t => t.Id == id);
            Assert.Equal(2, row.Position);
            second = row.Requirements[1].Id;
            Assert.NotEqual(id, second);
            Assert.Contains("Shared settings", added.Text);
            Assert.Contains("already sent", (await Request(tasks, "Two", id)).Text);
            Assert.Equal(2, tasks.Snapshot().Count);
        }
        await using (var later = Tasks())
        {
            later.Start();
            Assert.Equal(["Verify One", "Verify Two"], later.Snapshot().Single(t => t.Id == id).Requirements.Select(r => r.Acceptance));
            (await StartedAsync("Busy")).Finish();
            var run = await StartedAsync("One");
            Assert.Contains("Additional request: Two", run.Whole);
            Assert.Contains(second, run.Whole);
            run.Answer = $"Everything passed.\nSKYREACH-CHECK {id} | pass | abc | Debug | test A\nSKYREACH-CHECK {second} | pass | abc | Debug | test B\nSKYREACH: done | All good.";
            run.Finish();
            await ReportAsync(later, id);
            Assert.Equal(["test A", "test B"], later.Snapshot().Single(t => t.Id == id).Requirements.Select(r => r.Evidence));
            Assert.Equal(2, _runs.Count);
        }
        await using var restored = Tasks();
        restored.Start();
        var status = await Call(restored, AgentTools.Status, new { id });
        Assert.Contains(second, status.Text);
        Assert.Contains("test B", status.Text);
        Assert.Contains("abc", status.Text);
        Assert.Contains("Debug", status.Text);
    }

    [Fact]
    public async Task ConflictsKeepTheirOwnCardsAndCannotAmendARunningTask()
    {
        await using var tasks = Tasks();
        var running = Details(await Request(tasks, "Work")).Str("id");
        var run = await StartedAsync("Work");
        var pending = Details(await Request(tasks, "Next", running)).Str("id");
        Assert.NotEqual(running, pending);
        foreach (var result in new[] {
            await Request(tasks, "Agent", pending, app: "antigravity"),
            await Request(tasks, "Branch", pending, branch: "main"),
            await Request(tasks, "Dependency", pending, after: running),
            await Request(tasks, "Confirmation", pending, dispatch: "confirm"),
            await Request(tasks, "Explicit", pending, manual: true),
            await Request(tasks, "Cannot jump", pending) })
            Assert.NotEqual(pending, Details(result).Str("id"));
        Assert.Equal(8, tasks.Snapshot().Count);
        Assert.All(tasks.Snapshot(), row => Assert.Single(row.Requirements));
        Assert.Single(_runs);
        // Keep the fixture idle while the independent pending work is torn down.
        Assert.True(tasks.SetQueuePaused(tasks.Snapshot().Single(t => t.Id == running).ProjectKey, true));
        run.Finish("Stopped by the fixture after checking the queue");
        await ReportAsync(tasks, running);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task GroupedDraftNeedsConfirmationButMissingEvidenceAloneDoesNotPauseTheProject()
    {
        await using var tasks = Tasks();
        var first = Details(await Request(tasks, "One", dispatch: "confirm")).Str("id");
        await Request(tasks, "Two", first, dispatch: "confirm");
        Assert.Empty(_runs);
        Assert.True(Assert.Single(tasks.Snapshot()).CanSend);
        Assert.True(await tasks.SendDraftAsync(first));
        var run = await StartedAsync("One");
        await Request(tasks, "Later");
        run.Answer = $"OK\nSKYREACH-CHECK {first} | pass | abc | Release | test A\nSKYREACH-ITEM optional | Check color\nSKYREACH: done | All good.";
        run.Finish();
        await ReportAsync(tasks, first);
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Id == first && (t.PausedProject || t.Work != null));
        var status = (await Call(tasks, AgentTools.Status, new { id = first })).Text;
        Assert.Contains("Verification outstanding", status);
        Assert.Contains("Two", status);
        Assert.Contains("Check color", status);
        (await StartedAsync("Later")).Finish();
        Assert.Equal(2, _runs.Count);
    }
}

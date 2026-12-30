using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class RequirementQueueTests : ParallelWork
{
    private Task<ToolResult> Request(AgentTasks tasks, string message, string group = "", string app = "claude",
        string branch = "", string after = "", bool manual = false, string dispatch = "immediate") => Call(tasks, AgentTools.Send,
        new { project = _project, app, branch, after, manual, message, summary = message, dispatch, group_into = group,
            acceptance = "Verify " + message, reason = "Shared settings and tests" });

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
        await StartedAsync("Work");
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
    }

    [Fact]
    public async Task GroupedDraftStillNeedsConfirmationAndMissingEvidencePausesTheProject()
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
        var failed = tasks.Snapshot().Single(t => t.Id == first);
        Assert.True(failed.CanResumeProject);
        Assert.Contains("Two", failed.Attention);
        Assert.Equal(["agent", "optional"], failed.Work!.Criteria.Select(c => c.Owner));
        Assert.Single(_runs);
        Assert.True((await Call(tasks, AgentTools.Order, new { id = first, action = "resume" }, false)).Error);
        Assert.False((await Call(tasks, AgentTools.Order, new { id = first, action = "resume" })).Error);
        (await StartedAsync("Later")).Finish();
        Assert.Equal(2, _runs.Count);
    }
}

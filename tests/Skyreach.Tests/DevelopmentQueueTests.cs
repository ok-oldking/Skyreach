using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class DevelopmentQueueTests : ParallelWork
{
    private Task<string> Edit(AgentTasks tasks, string message, string before = "", string branch = "", string after = "", string app = "claude") =>
        SendAsync(tasks, new { project = _project, message, summary = message, app, before, branch, after });

    [Fact]
    public async Task ManualPauseToolRequiresScopeAndEmptyProjectsCanResume()
    {
        await using var tasks = Tasks();
        var first = await Edit(tasks, "Active");
        var second = await EditAsync(tasks, Plain("other"), "claude", "Other");
        var a = await StartedAsync("Active");
        var b = await StartedAsync("Other");
        Task<ToolResult> Change(string action, string id) => Call(tasks, AgentTools.Order, new { action, id });
        Assert.True((await Change("pause_project", "")).Error);
        Assert.False((await Change("pause_project", "all")).Error);
        tasks.Snapshot(out var paused);
        Assert.Equal(2, paused.Count);
        Assert.False((await Change("resume_project", "other")).Error);
        tasks.Snapshot(out paused);
        Assert.Single(paused);
        End(a);
        await ReportAsync(tasks, first);
        End(b);
        await ReportAsync(tasks, second);
        Assert.False((await Change("resume_project", first)).Error);
        tasks.Snapshot(out paused);
        Assert.Empty(paused);
    }

    [Fact]
    public async Task ManualQueuePauseLetsActiveWorkFinishAndKeepsTheLineAcrossRestart()
    {
        string key, first, second, dependent;
        await using (var tasks = Tasks())
        {
            var active = await Edit(tasks, "Active");
            var run = await StartedAsync("Active");
            key = Assert.Single(tasks.Snapshot()).ProjectKey;
            first = await Edit(tasks, "First");
            Assert.True(tasks.SetQueuePaused(key, true));
            Assert.False(run.Done.Task.IsCompleted);
            second = await Edit(tasks, "Second");
            dependent = await Edit(tasks, "Dependent", after: first);
            Assert.False(tasks.MoveTask(dependent, first, false));
            Assert.Equal("Queue paused", await tasks.StartParallelAsync(second));
            var other = await EditAsync(tasks, Plain("other"), "claude", "Other");
            (await StartedAsync("Other")).Finish();
            await ReportAsync(tasks, other);
            run.Finish();
            await ReportAsync(tasks, active);
            Assert.Equal([first, second, dependent], tasks.Snapshot().Where(t => t.Movable).Select(t => t.Id));
            Assert.Equal(["Active", "Other"], _runs.Select(r => r.Message));
        }
        await using var restored = Tasks();
        restored.Start();
        var rows = restored.Snapshot(out var paused);
        Assert.Equal(key, Assert.Single(paused).Key);
        Assert.Equal([first, second, dependent], rows.Where(t => t.Movable).Select(t => t.Id));
        restored.Allow(false);
        Assert.False(restored.SetQueuePaused(key, false));
        restored.Allow(true);
        Assert.True(restored.SetQueuePaused(key, false));
        foreach (var name in new[] { "First", "Second", "Dependent" })
        {
            var run = await StartedAsync(name);
            Assert.Single(_runs, r => !r.Done.Task.IsCompleted);
            End(run);
        }
        await ReportAsync(restored, dependent);
        Assert.Equal(["Active", "Other", "First", "Second", "Dependent"], _runs.Select(r => r.Message));
    }

    [Fact]
    public async Task ManualQueuePauseCatchesAnExistingFolderWaitAndReleasesTheFolder()
    {
        await using var tasks = Tasks();
        var parent = Plain("parent");
        var child = Plain("parent", "child");
        var writer = await EditAsync(tasks, parent, "claude", "Parent");
        var run = await StartedAsync("Parent");
        var id = await EditAsync(tasks, child, "claude", "Child");
        var waiting = tasks.Snapshot().Single(t => t.Id == id);
        Assert.Equal(AgentTaskStage.Queued, waiting.Stage);
        Assert.Contains("Parent", waiting.Blocked);
        Assert.True(tasks.SetQueuePaused(waiting.ProjectKey, true));
        run.Finish();
        await ReportAsync(tasks, writer);
        var other = await EditAsync(tasks, parent, "claude", "Parent again");
        (await StartedAsync("Parent again")).Finish();
        await ReportAsync(tasks, other);
        Assert.Equal(["Parent", "Parent again"], _runs.Select(r => r.Message));
        Assert.True(tasks.SetQueuePaused(waiting.ProjectKey, false));
        (await StartedAsync("Child")).Finish();
        await ReportAsync(tasks, id);
    }

    [Fact]
    public async Task ARealDependencySurvivesRestartButDoesNotHoldOtherWorkAndGoesAwayOnCancel()
    {
        string first, dependent;
        await using (var tasks = Tasks())
        {
            first = await Edit(tasks, "Prepare");
            var run = await StartedAsync("Prepare");
            dependent = await Edit(tasks, "Deploy", after: first);
            var independent = await Edit(tasks, "Unrelated");
            run.Answer = "Prepared.\nSKYREACH-ITEM user | Check on device\nSKYREACH-ITEM optional | Review colors\nSKYREACH: attention | Confirm deployment.";
            run.Finish();
            await ReportAsync(tasks, first);
            var row = tasks.Snapshot().Single(t => t.Id == first);
            Assert.False(row.PausedProject);
            Assert.Contains(dependent, row.Blocked);
            Assert.Null(row.Work);
            Assert.Contains("Check on device", tasks.Read(first)!.Text);
            (await StartedAsync("Unrelated")).Finish();
            await ReportAsync(tasks, independent);
        }
        await using var again = Tasks();
        again.Start();
        Assert.Contains(dependent, again.Snapshot().Single(t => t.Id == first).Blocked);
        Assert.True(await again.StopTaskAsync(dependent));
        Assert.DoesNotContain(again.Snapshot(), t => t.Id == first && t.Work != null);
        Assert.Contains("Check on device", again.Read(first)!.Text);
        Assert.Equal(["Prepare", "Unrelated"], _runs.Select(r => r.Message));
    }

    [Fact]
    public async Task ManualQueueResumeNeverReleasesFailureHoldsOrUnsatisfiedDependencies()
    {
        await using var tasks = Tasks();
        var active = await Edit(tasks, "Active");
        var run = await StartedAsync("Active");
        var key = Assert.Single(tasks.Snapshot()).ProjectKey;
        Assert.True(tasks.SetQueuePaused(key, true));
        var depends = await Edit(tasks, "Depends", after: active);
        var later = await Edit(tasks, "Later");
        run.Finish("Test failed");
        await ReportAsync(tasks, active);
        Assert.True(tasks.SetQueuePaused(key, false));
        await StartedAsync("Later");
        Assert.False(tasks.Snapshot().Single(t => t.Id == active).PausedProject);
        Assert.True(tasks.SetQueuePaused(key, true));
        var last = await Edit(tasks, "Last");
        Assert.Equal(2, _runs.Count);
        Assert.True(tasks.SetQueuePaused(key, false));
        (await StartedAsync("Later")).Finish();
        (await StartedAsync("Last")).Finish();
        await ReportAsync(tasks, last);
        Assert.Equal(AgentTaskStage.WaitsForTask, tasks.Snapshot().Single(t => t.Id == depends).Stage);
        Assert.Equal(["Active", "Later", "Last"], _runs.Select(r => r.Message));
    }

    [Fact]
    public async Task ManualQueuePauseSurvivesEmptyRestartAndHoldsIndependentArrivals()
    {
        string key, parallel, read;
        await using (var tasks = Tasks())
        {
            var active = await Edit(tasks, "Active");
            var run = await StartedAsync("Active");
            key = Assert.Single(tasks.Snapshot()).ProjectKey;
            Assert.True(tasks.SetQueuePaused(key, true));
            run.Finish();
            await ReportAsync(tasks, active);
            tasks.Dismiss(active);
            Assert.Empty(tasks.Snapshot());
        }
        await using (var tasks = Tasks())
        {
            tasks.Start();
            tasks.Snapshot(out var paused);
            Assert.Equal(key, Assert.Single(paused).Key);
            parallel = await NewAsync(tasks, "claude", "Parallel");
            read = await SendAsync(tasks, new { project = _project, app = "claude", message = "Read", work = "read" });
            Assert.Equal(2, tasks.Snapshot().Count(t => t.ProjectKey == key && t.Stage == AgentTaskStage.Queued));
            Assert.Single(_runs);
        }
        await using var later = Tasks();
        later.Start();
        Assert.Equal(2, later.Snapshot().Count(t => t.ProjectKey == key && t.Stage == AgentTaskStage.Queued));
        Assert.True(later.SetQueuePaused(key, false));
        (await StartedAsync("Parallel")).Finish();
        (await StartedAsync("Read")).Finish();
        await ReportAsync(later, parallel);
        await ReportAsync(later, read);
        Assert.Equal(3, _runs.Count);
    }

    [Fact]
    public async Task ConcurrentEditsTakeTurnsAcrossAgentsAndProjectsAreIndependent()
    {
        await using var tasks = Tasks();
        var ids = await Task.WhenAll(Edit(tasks, "A"), Edit(tasks, "B", app: "antigravity"));
        await UntilAsync(() => !_runs.IsEmpty, "first checkout ready");
        var running = Assert.Single(_runs);
        Assert.Equal(_project, running.Folder);
        var queued = Assert.Single(tasks.Snapshot(), t => t.Movable);
        Assert.Contains(queued.Id, ids);
        Assert.Contains(running.Message, queued.Blocked);
        Assert.Equal(2, queued.Position);
        var other = Plain("other");
        await EditAsync(tasks, other, "claude", "Other");
        (await StartedAsync("Other")).Finish();
        Assert.Equal(2, _runs.Count);
        running.Finish();
        var next = await StartedAsync(queued.Summary);
        Assert.Equal(_project, next.Folder);
        Assert.Contains("full regression", next.Whole);
        next.Finish();
        await ReportAsync(tasks, queued.Id);
    }

    [Fact]
    public async Task ActualLocalMasterAndExplicitBranchAreUsedWithoutSwitchingOrMerging()
    {
        Git(_project, "branch", "master");
        Git(_project, "branch", "topic/a");
        Write(_project, "user.txt", "keep");
        Commit(_project, "User", "user.txt");
        await using var tasks = Tasks();
        var id = await Edit(tasks, "Default");
        var first = await StartedAsync("Default");
        Assert.Equal("master", Git(first.Folder, "branch", "--show-current"));
        Assert.Equal("master", tasks.Snapshot().Single(t => t.Id == id).Branch);
        await Edit(tasks, "Topic", branch: "topic/a");
        await Edit(tasks, "Again");
        Assert.Single(_runs);
        first.Finish();
        var next = await StartedAsync("Topic");
        Assert.Equal("topic/a", Git(next.Folder, "branch", "--show-current"));
        next.Finish();
        var again = await StartedAsync("Again");
        Assert.Equal(first.Folder, again.Folder);
        Assert.Equal("main", Git(_project, "branch", "--show-current"));
        Assert.Equal("keep", ReadFile(_project, "user.txt"));
        again.Finish();
    }

    [Fact]
    public async Task PriorityAndUserMovesAreDurableAndRespectDependencies()
    {
        string a, b, urgent, follow;
        await using (var tasks = Tasks())
        {
            await Edit(tasks, "Work");
            await StartedAsync("Work");
            a = await Edit(tasks, "A");
            b = await Edit(tasks, "B");
            urgent = await Edit(tasks, "Urgent", a);
            follow = await Edit(tasks, "Then", before: a, after: a);
            Assert.Equal([urgent, a, b, follow], tasks.Snapshot().Where(t => t.Movable).Select(t => t.Id));
            Assert.False(tasks.MoveTask(follow, a, false));
            Assert.False(tasks.MoveTask(a, follow, true));
            var move = new { id = b, action = "before", relative = urgent };
            Assert.True((await Call(tasks, AgentTools.Order, move, false)).Error);
            Assert.False((await Call(tasks, AgentTools.Order, move)).Error);
            Assert.True(tasks.MoveTask(urgent, a, true));
            await Edit(tasks, "Automatic", before: b);
            Assert.Single(_runs);
        }
        await using var later = Tasks();
        later.Start();
        later.Start();
        Assert.Equal(["B", "A", "Urgent", "Then", "Automatic"], later.Snapshot().Where(t => t.Movable).Select(t => t.Summary));
        foreach (var name in new[] { "Work", "B", "A", "Urgent", "Then", "Automatic" })
        {
            var run = await StartedAsync(name);
            Assert.Single(_runs, r => !r.Done.Task.IsCompleted);
            End(run);
        }
        Assert.Equal(6, _runs.Count);
    }

    [Fact]
    public async Task FailureSurvivesReportingAndRestartAndAContinuationRecoversItsDependencies()
    {
        string first;
        await using (var tasks = Tasks())
        {
            first = await Edit(tasks, "First");
            await Edit(tasks, "Depends", after: first);
            await Edit(tasks, "Later");
            (await StartedAsync("First")).Finish("Test failed");
            await ReportAsync(tasks, first);
            Assert.False(tasks.Snapshot().Single(t => t.Id == first).PausedProject);
            End(await StartedAsync("Later"));
            await UntilAsync(() => tasks.Snapshot().All(t => t.Summary != "Later" || t.Ended != null), "independent work finished");
        }
        await using var later = Tasks();
        later.Start();
        Assert.Contains("Test failed", later.Snapshot().Single(t => t.Id == first).Problem);
        await SendAsync(later, new { project = _project, app = "claude", message = "Repair", continues = first });
        End(await StartedAsync("Repair"));
        (await StartedAsync("Depends")).Finish();
        Assert.Equal(["First", "Later", "Repair", "Depends"], _runs.Select(r => r.Message));
    }

    [Fact]
    public async Task PausedCardsGoOneByOneAndTheProjectStaysPausedAndResumable()
    {
        var repo = await RepoWorktrees.FindAsync(_project, default);
        var slot = new AgentTasks.Development(RepoWorktrees.RealPath(repo!.Common), 1, "", true, Claimed: true, Sending: true);
        var now = DateTime.UtcNow;
        AgentTasks.Interrupted Ended(string id, string ended, WorkLog? work = null) => new(id, "claude", "chat-" + id, now.AddHours(-2), now.AddHours(-1), ended, ended == "failed" ? "It broke." : "", "Task " + id, "", _project, "Request " + id, "Result " + id, null,
            Attention: work == null ? null : "1. Page failed to load", Work: work, Done: work == null ? null : false, Development: slot);
        SavedFile.Write(Path.Combine(_state, "interrupted-tasks.json"), new[] { Ended("broken", "failed"), Ended("open", "completed", new(1, [new(1, "user", "Page failed to load")], [])) });

        string later;
        await using (var tasks = Tasks())
        {
            tasks.Start();
            Assert.Equal(["broken", "open"], tasks.Snapshot().Where(t => t.PausedProject).Select(t => t.Id).Order());
            later = await Edit(tasks, "Later");
            Assert.False(tasks.Snapshot().Single(t => t.Id == later).CanResumeProject);
            tasks.Dismiss("open");
            Assert.Equal(new[] { "broken", later }.Order(), tasks.Snapshot().Select(t => t.Id).Order());
            await CheckAsync(tasks);
        }
        await using (var tasks = Tasks())
        {
            tasks.Start();
            Assert.Equal(new[] { "broken", later }.Order(), tasks.Snapshot().Select(t => t.Id).Order());
            tasks.Dismiss("broken");
            await CheckAsync(tasks);
        }
        await using var last = Tasks();
        last.Start();
        // The one that waits can still tell why, and lets the project go on. Each pause is resumed on its own.
        for (var i = 0; i < 2; i++)
        {
            var waiting = Assert.Single(last.Snapshot());
            Assert.Equal((later, true, true, false), (waiting.Id, waiting.Movable, waiting.CanResumeProject, waiting.PausedProject));
            Assert.Contains("Queue paused by", waiting.Blocked);
            await CheckAsync(last);
            Assert.True(last.ResumeProject(later));
        }
        (await StartedAsync("Later")).Finish();
        await ReportAsync(last, later);
        Assert.DoesNotContain(last.Snapshot(), t => t.Id is "broken" or "open");
        Assert.Single(_runs);

        // Nothing has started, and nothing counts as settled, verified or gone.
        async Task CheckAsync(AgentTasks tasks)
        {
            Assert.Empty(_runs);
            var needs = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>((await Call(tasks, AgentTools.Status, new { })).Text).Items("need_decision").ToList();
            Assert.Equal(["broken", "open"], needs.Select(t => t.Str("id")).Order());
            Assert.Equal(("user", "1. Page failed to load"), needs.Where(t => t.Str("id") == "open").Select(t => (t.Str("owner"), t.Str("attention"))).Single());
            var open = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>((await Call(tasks, AgentTools.Status, new { id = "open" })).Text).Items("tasks").Single();
            Assert.False(open.TryGetProperty("settled", out _) || open.TryGetProperty("dismissed", out _));
            Assert.Empty(open.Items("audit"));
            Assert.Equal("Result broken", tasks.Read("broken")!.Text);
        }
    }

    [Fact]
    public async Task ResumingIndependentWorkKeepsAnUndeliveredPrerequisiteAvailableForRetryAfterRestart()
    {
        string first;
        await using (var tasks = Tasks())
        {
            await Edit(tasks, "Busy");
            var busy = await StartedAsync("Busy");
            first = await Edit(tasks, "First", branch: "topic");
            await Edit(tasks, "Depends", after: first);
            var later = await Edit(tasks, "Later");
            busy.Finish();
            await ReportAsync(tasks, first);
            Assert.False(tasks.Snapshot().Single(t => t.Id == first).PausedProject);
            (await StartedAsync("Later")).Finish();
            await ReportAsync(tasks, later);
            Assert.Equal(["Busy", "Later"], _runs.Select(r => r.Message));
        }
        Git(_project, "branch", "topic");
        await using var restarted = Tasks();
        restarted.Start();
        Assert.True(restarted.Snapshot().Single(t => t.Id == first).CanRetry);
        Assert.True(await restarted.RetryAsync(first));
        var retry = await StartedAsync("First");
        Assert.Equal("topic", Git(retry.Folder, "branch", "--show-current"));
        End(retry);
        var dependent = await StartedAsync("Depends");
        Assert.Equal(retry.Folder, dependent.Folder);
        dependent.Finish();
        Assert.Equal(["Busy", "Later", "First", "Depends"], _runs.Select(r => r.Message));
    }

    [Fact]
    public async Task LegacyDraftAndReminderStayIdleAndCannotHoldTheNewQueue()
    {
        var now = DateTime.UtcNow;
        SavedFile.Write(Path.Combine(_state, "agent-tasks.json"), new[] {
            new AgentTasks.Saved("draft", "", "", now, false, "claude", Folder: _project, Message: "Old", IsDraft: true) });
        SavedFile.Write(Path.Combine(_state, "interrupted-tasks.json"), new[] {
            new AgentTasks.Interrupted("reminder", "claude", "old", now, now, "completed", "", "Old", "", _project, "", "", null, Attention: "Open") });
        await using var tasks = Tasks();
        tasks.Start();
        await Edit(tasks, "New");
        (await StartedAsync("New")).Finish();
        Assert.Single(_runs);
        Assert.Equal(AgentTaskStage.Draft, tasks.Snapshot().Single(t => t.Id == "draft").Stage);
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Id == "reminder");
    }

    [Fact]
    public async Task PreviewWaitsForItsProjectAndKeepsItsChangesSeparate()
    {
        await using var tasks = Tasks();
        await Edit(tasks, "First");
        await SendAsync(tasks, new { project = _project, app = "claude", message = "Preview", merge = "hold" });
        await Edit(tasks, "Last");
        Assert.Equal(2, tasks.Snapshot().Count(t => t.Movable));
        (await StartedAsync("First")).Finish();
        var preview = await StartedAsync("Preview");
        Assert.NotEqual(_project, preview.Folder);
        Assert.Equal(2, _runs.Count);
        preview.Finish();
        var last = await StartedAsync("Last");
        Assert.Equal(_project, last.Folder);
        last.Finish();
    }

    [Fact]
    public async Task AContinuationWithoutEvidenceDoesNotReleaseTheDependency()
    {
        await using var tasks = Tasks();
        var first = await Edit(tasks, "First");
        await Edit(tasks, "Next", after: first);
        var run = await StartedAsync("First");
        run.Answer = "Check failed.\nSKYREACH: attention | Tests failed";
        run.Finish();
        await ReportAsync(tasks, first);
        var retry = await SendAsync(tasks, new { project = _project, app = "claude", message = "Repair", continues = first });
        (await StartedAsync("Repair")).Finish();
        await ReportAsync(tasks, retry);
        Assert.Equal(2, _runs.Count);
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Id == first);
        var held = tasks.Snapshot().Single(t => t.Summary == "Next");
        Assert.Equal(AgentTaskStage.WaitsForTask, held.Stage);
        Assert.True(tasks.ResumeProject(held.Id));
        (await StartedAsync("Next")).Finish();
    }

    [Fact]
    public async Task AnUncertainDispatchIsNeverRepeatedAndOnlyVerifiedIdleAllowsIndependentWork()
    {
        var repo = await RepoWorktrees.FindAsync(_project, default);
        var slot = new AgentTasks.Development(RepoWorktrees.RealPath(repo!.Common), 1, "", true, Claimed: true, Sending: true);
        SavedFile.Write(Path.Combine(_state, "agent-tasks.json"), new[] {
            new AgentTasks.Saved("uncertain", "", "", DateTime.UtcNow, false, "claude", Folder: _project, Message: "Maybe sent", Development: slot) });
        await using var tasks = Tasks();
        tasks.Start();
        await ReportAsync(tasks, "uncertain");
        await Edit(tasks, "Independent");
        Assert.Empty(_runs);
        Assert.False(tasks.ResumeProject("uncertain"));
        Assert.False((await Call(tasks, AgentTools.Order, new { id = "uncertain", action = "resume", verified_idle = true })).Error);
        (await StartedAsync("Independent")).Finish();
        Assert.Single(_runs);
    }
}

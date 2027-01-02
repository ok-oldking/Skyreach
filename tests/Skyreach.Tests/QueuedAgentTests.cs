using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Another agent or account for work that waits. The task stays the same one, and only the chosen agent gets it, once.</summary>
public sealed class QueuedAgentTests : ParallelWork
{
    private const string Verified = "Changed the parser.\nSKYREACH: done | Verified.";

    private Task<string> Edit(AgentTasks tasks, string message, string after = "", string chat = "") => SendAsync(tasks,
        new { project = chat.Length > 0 ? "" : _project, chat, app = chat.Length > 0 ? "" : "claude", message, summary = message, after, dispatch = "immediate", when = chat.Length > 0 && after.Length == 0 ? "queue" : "" });

    private static AgentTaskView View(AgentTasks tasks, string id) => tasks.Snapshot().Single(t => t.Id == id);

    private static void Finish(Run run)
    {
        run.Answer = Verified;
        run.Finish();
    }

    [Theory]
    [InlineData("card")]
    [InlineData("words")]
    public async Task ATaskThatWaitsForAnotherOneGoesToTheChosenAgentOnceAlsoAfterARestart(string way)
    {
        string first, id, next;
        AgentTaskView before;
        await using (var tasks = Tasks())
        {
            first = await Edit(tasks, "First");
            await StartedAsync("First");
            id = await Edit(tasks, "Second", after: first);
            next = await Edit(tasks, "Third", after: id);
            Assert.Null(tasks.SaveAssignment(View(tasks, id), "claude", new("model-a", "high")));
            before = View(tasks, id);
            Assert.Equal((AgentTaskStage.WaitsForTask, true), (before.Stage, before.CanEditQueue));
            Assert.Contains(tasks.Targets(id, queued: true)!.Choices, c => c is { App: Second, Reason: "" });
            if (way == "card")
            {
                Assert.Null(tasks.SaveAssignment(before, Second, new("", "low"), picked: true));
                // An editor that was opened before that cannot write over it.
                Assert.NotNull(tasks.SaveAssignment(before, "antigravity", new()));
                // The agent cannot change what the user has just clicked, until they say so.
                var unasked = await tasks.CallAsync(AgentTools.Steer, JsonSerializer.SerializeToElement(new { id, app = "antigravity" }), true, default);
                Assert.True(unasked.Error, unasked.Text);
                Assert.Equal(Second, View(tasks, id).App);
                Assert.False((await Call(tasks, AgentTools.Steer, new { id, app = "antigravity" })).Error);
            }
            var changed = await Call(tasks, AgentTools.Steer, new { id, app = Second });
            Assert.False(changed.Error, changed.Text);
            Assert.Equal((id, "Codex (second)"), (Details(changed).Str("id"), Details(changed).Str("app")));
            var after = View(tasks, id);
            // The model belonged to the other account.
            Assert.Equal((Second, new ModelChoice()), (after.App, after.Overrides));
            Assert.Equal((before.Position, before.WaitsFor, before.Summary, before.Stage), (after.Position, after.WaitsFor, after.Summary, after.Stage));
            Assert.Equal([id, next], tasks.Snapshot().Where(t => t.Movable).OrderBy(t => t.Position).Select(t => t.Id));
            Assert.Single(_runs);
        }
        await using var later = Tasks();
        later.Start();
        Assert.Equal((Second, new ModelChoice(), before.Position, AgentTaskStage.WaitsForTask),
            (View(later, id).App, View(later, id).Overrides, View(later, id).Position, View(later, id).Stage));
        Finish(await StartedAsync("First"));
        var run = await StartedAsync("Second");
        Assert.Equal(Second, run.App);
        // It has started, so neither way changes it any more.
        Assert.Null(later.Targets(id, queued: true)!.Choices.FirstOrDefault());
        Assert.NotNull(later.SaveAssignment(View(later, id), "claude", new()));
        Assert.True((await Call(later, AgentTools.Steer, new { id, app = "claude" })).Error);
        Assert.True((await Call(later, AgentTools.Steer, new { id, app = "claude", message = "Also this" })).Error);
        Assert.Equal(Second, View(later, id).App);
        Finish(run);
        Assert.Equal("claude", (await StartedAsync("Third")).App);
        Assert.Equal(["First", "Second", "Third"], _runs.Select(r => r.Message));
    }

    [Fact]
    public async Task AStartAndAChangeAtTheSameMomentAgreeOnOneAgent()
    {
        for (var round = 0; round < 6; round++)
        {
            await using var tasks = Tasks();
            var (one, two) = ("First" + round, "Second" + round);
            var first = await Edit(tasks, one);
            var run = await StartedAsync(one);
            var id = await Edit(tasks, two, after: first);
            var view = View(tasks, id);
            using var both = new Barrier(2);
            var change = Task.Run(() => { both.SignalAndWait(); Thread.Sleep(round * 8); return tasks.SaveAssignment(view, "antigravity", new(), picked: true); });
            both.SignalAndWait();
            Finish(run);
            var refused = await change;
            var started = await StartedAsync(two);
            Assert.Equal(refused == null ? "antigravity" : "claude", started.App);
            Assert.Equal(started.App, View(tasks, id).App);
            Assert.Single(_runs, r => r.Message == two);
            Finish(started);
            await ReportAsync(tasks, id);
        }
    }

    [Fact]
    public async Task WorkForAChatTakesItsContextAlongAndReturnsToTheChatWhenSwitchedBack()
    {
        string id;
        await using (var tasks = Tasks())
        {
            var busy = await Edit(tasks, "Base", chat: "claude-old");
            await StartedAsync("Base");
            id = await Edit(tasks, "Follow-up", after: busy, chat: "claude-old");
            var before = View(tasks, id);
            Assert.Equal("claude-old", before.ChatId);
            Assert.Contains("summary of the last Skyreach task", tasks.Targets(id, queued: true)!.Note);
            var changed = await Call(tasks, AgentTools.Steer, new { id, app = "antigravity" });
            Assert.False(changed.Error, changed.Text);
            Assert.Contains("New session", changed.Text);
            Assert.Equal(("antigravity", ""), (View(tasks, id).App, View(tasks, id).ChatId));
            // A mistake costs nothing.
            Assert.Null(tasks.SaveAssignment(View(tasks, id), "claude", new(), picked: true));
            Assert.Equal(("claude", "claude-old", before.Title, before.Position), (View(tasks, id).App, View(tasks, id).ChatId, View(tasks, id).Title, View(tasks, id).Position));
            Assert.Null(tasks.SaveAssignment(View(tasks, id), "antigravity", new(), picked: true));
            // The same request for the old chat is this task.
            Assert.Contains("already sent", (await Call(tasks, AgentTools.Send, new { chat = "claude-old", message = "Follow-up", after = busy, dispatch = "immediate" })).Text);
        }
        await using var later = Tasks();
        later.Start();
        Assert.Contains("Switching back to Claude Code", later.Targets(id, queued: true)!.Note);
        Finish(await StartedAsync("Base"));
        var run = await StartedAsync("Follow-up");
        Assert.Equal("antigravity", run.App);
        Assert.NotEqual("claude-old", run.Chat);
        Assert.Contains("new session for the same project", run.Whole);
        Assert.Contains("Base", run.Whole);
        Assert.Contains("Changed the parser.", run.Whole);
        Assert.Equal(["Base"], _runs.Where(r => r.Chat == "claude-old").Select(r => r.Message));
        Finish(run);
        await ReportAsync(later, id);
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task AChatThatLaterQueuedWorkNeedsIsNotLeftBeforeThatWork()
    {
        await using var tasks = Tasks();
        var first = await Edit(tasks, "First");
        var run = await StartedAsync("First");
        var middle = await Edit(tasks, "Middle", after: first, chat: "claude-old");
        var last = await Edit(tasks, "Last", after: middle, chat: "claude-old");
        Assert.Contains("Later queued work", tasks.Targets(middle, queued: true)!.Note);
        Assert.NotNull(tasks.SaveAssignment(View(tasks, middle), "antigravity", new(), picked: true));
        Assert.True((await Call(tasks, AgentTools.Steer, new { id = middle, app = "antigravity" })).Error);
        Assert.Equal(("claude", "claude-old"), (View(tasks, middle).App, View(tasks, middle).ChatId));
        // From the end it works.
        Assert.Null(tasks.SaveAssignment(View(tasks, last), "antigravity", new(), picked: true));
        Assert.Null(tasks.SaveAssignment(View(tasks, middle), "antigravity", new(), picked: true));
        Assert.Single(_runs);
        run.Finish("Stopped");
    }
}

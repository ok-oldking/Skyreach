using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>A continuation of an open action that the user gives to another agent before it starts. Only its verified result settles that action, and no other.</summary>
public sealed class HandedActionTests : ParallelWork
{
    private const string Open = "The form works at abc123. The color is missing.\nSKYREACH: attention | Apply the color to the login form.";
    private const string Done = "Checked.\nSKYREACH: done | Verified.";

    private static AgentTaskView View(AgentTasks tasks, string id) => tasks.Snapshot().Single(t => t.Id == id);
    private static async Task<JsonElement> Row(AgentTasks tasks, string id) =>
        JsonSerializer.Deserialize<JsonElement>((await Call(tasks, AgentTools.Status, new { id })).Text).Items("tasks").Single();
    private static async Task<bool> IsOpen(AgentTasks tasks, string id) => (await Row(tasks, id)).Str("attention").Length > 0;

    private static void End(Run run, string answer)
    {
        run.Answer = answer;
        run.Finish();
    }

    private Task<string> Edit(AgentTasks tasks, string message, string after = "") =>
        SendAsync(tasks, new { project = _project, app = "claude", message, summary = message, after, dispatch = "immediate" });

    /// <summary>A task that ended with something open.</summary>
    private async Task<string> ActionAsync(AgentTasks tasks, string message)
    {
        var id = await Edit(tasks, message);
        End(await StartedAsync(message), Open);
        await ReportAsync(tasks, id);
        Assert.True(await IsOpen(tasks, id));
        return id;
    }

    private static object Continuing(string action, string chat, string message, string after = "") =>
        new { chat, continues = action, message, summary = message, after, acceptance = "The color is applied", when = after.Length > 0 ? "" : "queue", dispatch = "immediate" };

    private string Checked(string id, string outcome = "pass") =>
        $"Changed the form.\nSKYREACH-CHECK {id} | {outcome} | def456 | Debug | The color test ran\nSKYREACH: done | Verified.";

    [Theory]
    [InlineData("card")]
    [InlineData("words")]
    public async Task AWaitingContinuationGoesToAnotherAccountAndSettlesExactlyItsActionAlsoAcrossRestarts(string way)
    {
        string action, other, first, id;
        await using (var tasks = Tasks())
        {
            other = await ActionAsync(tasks, "Other");
            action = await ActionAsync(tasks, "Login");
            first = await Edit(tasks, "First");
            await StartedAsync("First");
            id = await SendAsync(tasks, Continuing(action, "claude-Login", "Finish", first));
            var before = View(tasks, id);
            var targets = tasks.Targets(id, queued: true)!;
            Assert.Contains(targets.Choices, c => c is { App: Second, Reason: "" });
            Assert.Contains("Only a verified result", targets.Note);
            if (way == "card") Assert.Null(tasks.SaveAssignment(before, Second, new(), picked: true));
            else
            {
                var changed = await Call(tasks, AgentTools.Steer, new { id, app = Second });
                Assert.False(changed.Error, changed.Text);
            }
            var after = View(tasks, id);
            Assert.Equal((Second, ""), (after.App, after.ChatId));
            Assert.Equal((before.Position, before.WaitsFor, before.Summary, before.Stage, before.ProjectKey), (after.Position, after.WaitsFor, after.Summary, after.Stage, after.ProjectKey));
            Assert.Equal(before.Requirements, after.Requirements);
            Assert.Equal(action, (await Row(tasks, id)).Str("continues"));
            // Neither the same request nor another one starts the work a second time in the old chat.
            Assert.Contains("already sent", (await Call(tasks, AgentTools.Send, Continuing(action, "claude-Login", "Finish", first))).Text);
            var twice = await Call(tasks, AgentTools.Send, Continuing(action, "claude-Login", "Finish differently"));
            Assert.True(twice.Error);
            Assert.Contains(id, twice.Text);
        }
        await using (var tasks = Tasks())
        {
            tasks.Start();
            Assert.Equal((Second, AgentTaskStage.WaitsForTask), (View(tasks, id).App, View(tasks, id).Stage));
            // What ended without verification lets nothing go on.
            End(await StartedAsync("First"), Done);
            var run = await StartedAsync("Finish");
            Assert.Equal((Second, _project), (run.App, run.Folder));
            foreach (var part in new[] { "task " + action, "The original request", "Login", "Apply the color to the login form.", "The form works at abc123", "No approval", "The project now, from Git" })
                Assert.Contains(part, run.Whole);
            Assert.DoesNotContain("task " + other, run.Whole);
            // That it arrived settles nothing.
            await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.Working, "working");
            Assert.True(await IsOpen(tasks, action));
        }
        await using (var tasks = Tasks())
        {
            tasks.Start();
            await UntilAsync(() => View(tasks, id).Stage == AgentTaskStage.Working, "working again");
            End(_runs.Single(r => r.Message == "Finish"), Checked(id));
            await ReportAsync(tasks, id);
            await Settled(tasks);
        }
        await using var last = Tasks();
        last.Start();
        await Settled(last);
        Assert.Single(_runs, r => r.Message == "Finish");

        async Task Settled(AgentTasks tasks)
        {
            Assert.False(await IsOpen(tasks, action));
            var settled = (await Row(tasks, action)).Prop("settled");
            Assert.Equal((id, "The color test ran"), (settled.Str("by"), settled.Str("evidence")));
            Assert.Equal("Apply the color to the login form.", settled.Str("reminder"));
            Assert.True(await IsOpen(tasks, other));
            Assert.Equal(AgentTaskStage.Completed, View(tasks, id).Stage);
            Assert.DoesNotContain(tasks.Snapshot(), t => t.Id == action);
        }
    }

    [Theory]
    [InlineData("The form still fails.\nSKYREACH: failed | It does not build.", null)]
    [InlineData("Changed it.\nSKYREACH: unverified | The test could not run.", null)]
    [InlineData("Changed it.\nSKYREACH: attention | Which color?", null)]
    [InlineData("Changed it. Everything works.", null)]
    [InlineData(Done, null)]
    [InlineData("open", null)]
    [InlineData("", "Connection lost")]
    public async Task WhatIsNotVerifiedSettlesNothing(string answer, string? problem)
    {
        string action, id;
        await using (var tasks = Tasks())
        {
            action = await ActionAsync(tasks, "Login");
            await Edit(tasks, "First");
            await StartedAsync("First");
            id = await SendAsync(tasks, Continuing(action, "claude-Login", "Finish"));
            Assert.Null(tasks.SaveAssignment(View(tasks, id), "antigravity", new(), picked: true));
            End(await StartedAsync("First"), Done);
            var run = await StartedAsync("Finish");
            // Done without the check that the request asks for is not enough either.
            run.Answer = answer == "open" ? Checked(id, "open") : answer;
            run.Finish(problem);
            await ReportAsync(tasks, id);
            Assert.True(await IsOpen(tasks, action));
        }
        await using var later = Tasks();
        later.Start();
        Assert.True(await IsOpen(later, action));
        Assert.Equal(2, _runs.Count(r => r.Message is "First" or "Finish"));
    }

    [Fact]
    public async Task AnotherAttemptInTheNewChatStillSettlesTheAction()
    {
        string action, id, again;
        await using (var tasks = Tasks())
        {
            action = await ActionAsync(tasks, "Login");
            await Edit(tasks, "First");
            id = await SendAsync(tasks, Continuing(action, "claude-Login", "Finish"));
            Assert.Null(tasks.SaveAssignment(View(tasks, id), "antigravity", new(), picked: true));
            End(await StartedAsync("First"), Done);
            (await StartedAsync("Finish")).Finish("Connection lost");
            await ReportAsync(tasks, id);
        }
        await using var later = Tasks();
        later.Start();
        again = await SendAsync(later, Continuing(id, "antigravity-Finish", "Go on"));
        End(await StartedAsync("Go on"), Checked(again).Replace(again, later.Snapshot().Single(t => t.Id == again).Requirements.Single().Id));
        await ReportAsync(later, again);
        Assert.False(await IsOpen(later, action));
        Assert.Equal(again, (await Row(later, action)).Prop("settled").Str("by"));
    }

    [Fact]
    public async Task SwitchedBackItGoesOnInItsOwnChatWithoutANote()
    {
        await using var tasks = Tasks();
        var action = await ActionAsync(tasks, "Login");
        await Edit(tasks, "First");
        var id = await SendAsync(tasks, Continuing(action, "claude-Login", "Finish"));
        var before = View(tasks, id);
        foreach (var app in new[] { "antigravity", Second, "claude" }) Assert.Null(tasks.SaveAssignment(View(tasks, id), app, new(), picked: true));
        var after = View(tasks, id);
        Assert.Equal((before.App, before.ChatId, before.Title, before.Position), (after.App, after.ChatId, after.Title, after.Position));
        End(await StartedAsync("First"), Done);
        var run = await StartedAsync("Finish");
        Assert.Equal(("claude", "claude-Login"), (run.App, run.Chat));
        Assert.DoesNotContain("left open in this project", run.Whole);
        End(run, Checked(id));
        await ReportAsync(tasks, id);
        Assert.False(await IsOpen(tasks, action));
        Assert.Single(_runs, r => r.Message == "Finish");
    }

    [Fact]
    public async Task AStartAndASwitchAtTheSameMomentAgreeOnOneAgent()
    {
        await using var tasks = Tasks();
        for (var round = 0; round < 5; round++)
        {
            var (login, one, two) = ("Login" + round, "First" + round, "Finish" + round);
            var action = await ActionAsync(tasks, login);
            var first = await Edit(tasks, one);
            var run = await StartedAsync(one);
            var id = await SendAsync(tasks, Continuing(action, "claude-" + login, two, first));
            var view = View(tasks, id);
            using var both = new Barrier(2);
            var change = Task.Run(() => { both.SignalAndWait(); Thread.Sleep(round * 8); return tasks.SaveAssignment(view, "antigravity", new(), picked: true); });
            both.SignalAndWait();
            End(run, Done);
            var refused = await change;
            var started = await StartedAsync(two);
            Assert.Equal(refused == null ? "antigravity" : "claude", started.App);
            Assert.NotNull(tasks.SaveAssignment(View(tasks, id), Second, new(), picked: true));
            End(started, Checked(id));
            await ReportAsync(tasks, id);
            Assert.Single(_runs, r => r.Message == two);
            Assert.False(await IsOpen(tasks, action));
        }
    }

    [Fact]
    public async Task AnUnverifiedPrerequisiteReleasesItWithItsNewAgentAndBothRecords()
    {
        await using var tasks = Tasks();
        var action = await ActionAsync(tasks, "Login");
        var first = await Edit(tasks, "First");
        var id = await SendAsync(tasks, Continuing(action, "claude-Login", "Finish", first));
        Assert.Null(tasks.SaveAssignment(View(tasks, id), "antigravity", new(), picked: true));
        End(await StartedAsync("First"), "Changed.\nSKYREACH: unverified | Not tested.");
        var run = await StartedAsync("Finish");
        Assert.Equal("antigravity", run.App);
        Assert.Contains($"finishes what task {action}", run.Whole);
        Assert.Contains($"This task waited for task {first} (First), which has ended as unverified", run.Whole);
        Assert.Contains("Not tested.", run.Whole);
        Assert.True(await IsOpen(tasks, action));
        run.Finish();
    }

    [Fact]
    public async Task ADraftOfAContinuationCanBeSwitchedAndSwitchedBack()
    {
        await using var tasks = Tasks();
        var action = await ActionAsync(tasks, "Login");
        var id = await SendAsync(tasks, new { chat = "claude-Login", continues = action, message = "Finish", summary = "Finish", dispatch = "confirm" });
        Assert.Null(tasks.SelectDraftAgent(id, "antigravity"));
        Assert.Null(tasks.SelectDraftAgent(id, "claude"));
        Assert.Equal("claude-Login", View(tasks, id).ChatId);
        Assert.Null(tasks.SelectDraftAgent(id, "antigravity"));
        Assert.False((await Call(tasks, AgentTools.Steer, new { id, dispatch = "immediate" })).Error);
        var run = await StartedAsync("Finish");
        Assert.Equal("antigravity", run.App);
        Assert.Contains("Apply the color to the login form.", run.Whole);
        End(run, Done);
        await ReportAsync(tasks, id);
        Assert.False(await IsOpen(tasks, action));
    }

    [Fact]
    public async Task HeldByAnUncleanCheckoutItCanStillBeSwitchedAndStartsOnceAfterARestart()
    {
        string action, id;
        await using (var tasks = Tasks())
        {
            action = await ActionAsync(tasks, "Login");
            Write(_project, "draft.cs", "draft\n");
            id = await SendAsync(tasks, Continuing(action, "claude-Login", "Finish"));
            await Held(tasks);
            Assert.Null(tasks.SaveAssignment(View(tasks, id), "antigravity", new(), picked: true));
            Assert.Equal("antigravity", View(tasks, id).App);
        }
        await using var later = Tasks();
        later.Start();
        await Held(later);
        Assert.Equal("antigravity", View(later, id).App);
        Assert.DoesNotContain(_runs, r => r.Message == "Finish");
        Assert.True(await IsOpen(later, action));
        File.Delete(Path.Combine(_project, "draft.cs"));
        var run = await StartedAsync("Finish");
        Assert.Equal("antigravity", run.App);
        Assert.Contains("Apply the color to the login form.", run.Whole);
        End(run, Checked(id));
        await ReportAsync(later, id);
        Assert.False(await IsOpen(later, action));
        Assert.Single(_runs, r => r.Message == "Finish");

        Task Held(AgentTasks tasks) => UntilAsync(() => View(tasks, id).Blocked.Contains("draft.cs"), "held by the checkout");
    }

    [Fact]
    public async Task AGrantKeepsTheContinuationWithItsAgent()
    {
        string action;
        await using (var tasks = Tasks()) action = await ActionAsync(tasks, "Login");
        // A continuation whose access to a window was granted to this account before the restart.
        var path = Path.Combine(_state, "agent-tasks.json");
        Directory.CreateDirectory(_state);
        File.WriteAllText(path, JsonSerializer.Serialize(new[] { new AgentTasks.Saved("granted1", "claude-Login", "", DateTime.UtcNow, false, "claude", Summary: "Finish", Folder: _project,
            Message: "Finish", Continues: action, IsDraft: true, Pc: true) }));
        await using var later = Tasks();
        later.Start();
        Assert.Contains("access grant", later.TargetsForDraft("granted1")!.Note);
        Assert.NotNull(later.SelectDraftAgent("granted1", "antigravity"));
        Assert.True((await Call(later, AgentTools.Steer, new { id = "granted1", app = "antigravity" })).Error);
        Assert.Equal(("claude", "claude-Login"), (View(later, "granted1").App, View(later, "granted1").ChatId));
    }
}

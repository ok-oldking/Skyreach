using System.Collections.Concurrent;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>What the user sees of the tasks, and tasks that the user asked for to follow another one.</summary>
public sealed partial class AgentTasksTests
{
    private const string Asked = "修复登录页报错";

    [Fact]
    public async Task ACompletedInvestigationSurvivesReminderPressureRestartAndExplicitClearing()
    {
        Directory.CreateDirectory(_state);
        var now = DateTime.UtcNow;
        const string title = "排查语音卡顿原因和可行的优化方案", id = "75052ba2";
        var investigation = new AgentTasks.Interrupted(id, "claude", "investigation", now.AddMinutes(-50), now.AddMinutes(-45),
            "completed", "", title, "", _wow, "Investigate only", "Investigation results", null, Done: true, Read: true);
        var reminders = Enumerable.Range(1, 85).Select(i => ActionRow($"{i:d8}", 1, "Check " + i) with
        {
            Created = now.AddMinutes(-30), EndedAt = now.AddMinutes(-20)
        });
        Save([investigation, .. reminders]);
        await using (var tasks = Tasks(new Codex(_wow)))
        {
            tasks.Start();
            var draft = await Call(tasks, "send_task", new { chat = ChatId, message = "Another task", when = "now", summary = Asked, dispatch = "confirm" });
            Assert.False(draft.Error, draft.Text);
            Assert.Equal(title, Assert.Single(tasks.Snapshot(), t => t.Stage == AgentTaskStage.Completed).Summary);
            Assert.Contains("Investigation results", (await Call(tasks, "task_status", new { id })).Text);
        }
        await using (var tasks = Tasks(new Codex(_wow)))
        {
            tasks.Start();
            Assert.Equal("Investigation results", tasks.Read(id)!.Text);
            Assert.Equal(id, Assert.Single(Parse(await Call(tasks, "task_status", new { search = title })).Items("tasks")).Str("id"));
            Assert.Equal(id, Assert.Single(tasks.Snapshot(), t => t.Stage == AgentTaskStage.Completed).Id);
            tasks.Dismiss(id);
        }
        await using var again = Tasks(new Codex(_wow));
        again.Start();
        Assert.DoesNotContain(again.Snapshot(), t => t.Id == id);
        Assert.Equal(85, again.Snapshot().Count(t => t.Stage == AgentTaskStage.Unresolved));
    }

    [Fact]
    public async Task BoardHistoryLimitDoesNotHideDraftsDecisionsOrOpenChecks()
    {
        var now = DateTime.UtcNow;
        AgentTasks.Saved Record(string id, int minutes, string ended = "completed", Delivery delivery = Delivery.Active, string? open = null) =>
            new(id, "chat-" + id, "", now.AddHours(-1), false, Summary: id, Folder: _wow, Message: "Request " + id,
                Outcome: new(ended, now.AddMinutes(-minutes), delivery, null, "Result " + id, open, false, open == null, null, null));
        var records = Enumerable.Range(1, 12).Select(i => Record("done" + i, i)).ToList();
        records.Add(Record("failed", 24, "failed"));
        records.Add(Record("unsure", 23, "failed", Delivery.Unconfirmed));
        records.Add(Record("open", 0, open: "Platform failed"));
        records.Add(new("draft", "", "", now, false, Summary: "Draft", Folder: _wow, Message: "Read this", IsDraft: true));
        SavedFile.Write(Path.Combine(_state, "agent-tasks.json"), records);
        await using var tasks = Tasks(new Codex(_wow));
        tasks.Start();
        var board = tasks.Snapshot();
        Assert.Equal(14, board.Count);
        Assert.Equal(10, board.Count(row => row.Stage == AgentTaskStage.Completed));
        Assert.Contains(board, row => row.Id == "done10");
        Assert.Equal(AgentTaskStage.Failed, board.Single(row => row.Id == "failed").Stage);
        Assert.Equal(AgentTaskStage.Unconfirmed, board.Single(row => row.Id == "unsure").Stage);
        Assert.Equal(AgentTaskStage.Unresolved, board.Single(row => row.Id == "open").Stage);
        Assert.True(board.Single(row => row.Id == "draft") is { Stage: AgentTaskStage.Draft, CanSend: true, CanStop: true });
        Assert.Equal("Read this", tasks.Read("draft")!.Request);
        Assert.Equal("Request done12", tasks.Read("done12")!.Request);
    }

    [Fact]
    public async Task TheUserSeesTheRequestAndNotTheTitleOfTheChat()
    {
        var codex = new Codex(_wow);
        await using var tasks = Tasks(codex);
        var changes = 0;
        tasks.Changed += () => Interlocked.Increment(ref changes);
        await Call(tasks, "send_task", new { chat = ChatId, message = "Fix the login page", when = "now", summary = Asked });
        await UntilAsync(() => tasks.Snapshot().Single().Stage == AgentTaskStage.Working);
        var shown = tasks.Snapshot().Single();
        Assert.Equal((Asked, "修复钓鱼脚本", "ok-wow", "Codex"), (shown.Summary, shown.Title, shown.Project, shown.AppName));
        // Codex Desktop runs it, so Skyreach can offer neither to stop it nor to send it twice.
        Assert.Equal((false, false), (shown.CanStop, shown.CanRetry));
        Assert.True(changes > 0);
        codex.Status = "completed";
        var report = await ReportAsync(tasks);
        Assert.StartsWith(Asked, AgentReport.Visible(report.Text)[AgentReport.Visible(report.Text).IndexOf(Asked)..]);
        Assert.DoesNotContain("修复钓鱼脚本", AgentReport.Visible(report.Text));
        Assert.Equal(AgentTaskStage.Completed, tasks.Snapshot().Single().Stage);
        tasks.Dismiss(shown.Id);
        Assert.Empty(tasks.Snapshot());
        Assert.NotNull(tasks.NextReport());
    }

    [Theory]
    [InlineData(Asked)]
    [InlineData("")]
    public async Task ATaskWhoseChatIsGoneStillHasAName(string summary)
    {
        Directory.CreateDirectory(_state);
        File.WriteAllText(Path.Combine(_state, "agent-tasks.json"), System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new AgentTasks.Saved("abc12345", Guid.NewGuid().ToString(), "x", DateTime.UtcNow, false, Summary: summary)
        }));
        await using var tasks = Tasks(new Codex(_wow));
        tasks.Start();
        Assert.Equal(summary.Length > 0 ? summary : "abc12345", tasks.Snapshot().Single().Summary);
        var visible = AgentReport.Visible((await ReportAsync(tasks)).Text);
        Assert.EndsWith(summary.Length > 0 ? summary : "abc12345", visible);
        Assert.DoesNotContain("()", visible);
    }

    [Fact]
    public async Task TheListSurvivesARestartWithoutTheMessage()
    {
        var codex = new Codex(_wow);
        await using (var before = Tasks(codex))
        {
            var id = Id(await Call(before, "send_task", new { chat = ChatId, message = "Fix it secretly", when = "now", summary = Asked }));
            await Call(before, "steer_task", new { id, message = "Keep the button secretly", summary = "保留按钮" });
        }
        Assert.DoesNotContain("secretly", File.ReadAllText(Path.Combine(_state, "agent-tasks.json")));
        await using var after = Tasks(codex);
        after.Start();
        var shown = after.Snapshot().Single();
        Assert.Equal((Asked, "ok-wow", null), (shown.Summary, shown.Project, shown.Ended));
        Assert.Equal([new AgentTaskChange("保留按钮", Delivery.NotSent)], shown.Changes);
        await UntilAsync(() => after.Snapshot().Single().Stage == AgentTaskStage.Working);
        codex.Status = "completed";
        await ReportAsync(after);
    }

    [Fact]
    public async Task ACorrectionThatIsNotInEffectIsShownUntilItIsQueued()
    {
        var codex = new Codex(_wow);
        await using var tasks = Tasks(codex);
        var id = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "Release 3.8", when = "now", summary = "发布 3.8" }));
        codex.Queues = true;
        for (var i = 0; i < 2; i++) await Call(tasks, "steer_task", new { id, message = "It is 4.0", summary = "版本改为 4.0" });
        Assert.Equal([new AgentTaskChange("版本改为 4.0", Delivery.NotSent)], tasks.Snapshot().Single().Changes);
        // A busy chat took nothing, so there is no line for that try.
        await Call(tasks, "send_task", new { chat = ChatId, message = "It is 4.0", when = "now", summary = "版本改为 4.0" });
        Assert.Single(tasks.Snapshot());
        await Call(tasks, "send_task", new { chat = ChatId, message = "It is 4.0", when = "queue", summary = "版本改为 4.0" });
        var shown = tasks.Snapshot();
        Assert.Equal([("版本改为 4.0", AgentTaskStage.Queued), ("发布 3.8", AgentTaskStage.Working)], shown.Select(t => (t.Summary, t.Stage)));
        Assert.Empty(shown[1].Changes);
        // This one still waits in Skyreach's hands, so it can be taken back.
        Assert.True(shown[0].CanStop || codex.Called("thread/queue/add") != null);
    }

    [Fact]
    public async Task OnlyATaskThatNeverArrivedCanBeSentAgain()
    {
        var codex = new Codex(_wow) { Refuses = "thread/start" };
        await using var tasks = Tasks(codex);
        Assert.True((await Call(tasks, "send_task", new { project = _wow, message = "Fix it", when = "now", summary = Asked })).Error);
        var failed = tasks.Snapshot().Single();
        Assert.Equal((AgentTaskStage.Failed, true), (failed.Stage, failed.CanRetry));
        Assert.False(await tasks.RetryAsync(failed.Id));
        // Each try has one line.
        failed = tasks.Snapshot().Single();
        tasks.Allow(false);
        Assert.False(tasks.Snapshot().Single().CanRetry);
        tasks.Allow(true);
        codex.Refuses = null;
        Assert.True(await tasks.RetryAsync(failed.Id));
        Assert.False(await tasks.RetryAsync(failed.Id));
        var sent = tasks.Snapshot().Single();
        Assert.Equal((Asked, false), (sent.Summary, sent.CanRetry));
        Assert.Single(codex.Calls, c => c.Method == "thread/queue/add");

        var unsure = new Codex(_wow) { Breaks = "thread/queue/add" };
        await using var other = Tasks(unsure);
        await Call(other, "send_task", new { chat = ChatId, message = "Fix it", when = "now", summary = Asked });
        await UntilAsync(() => other.Snapshot().Single().Ended != null);
        Assert.Equal((AgentTaskStage.Unconfirmed, false), (other.Snapshot().Single().Stage, other.Snapshot().Single().CanRetry));
    }

    // What the details of a task show

    [Fact]
    public async Task DetailsShowTheProgressAndThenTheWholeResult()
    {
        var codex = new Codex(_wow) { Picked = false, RunsHere = true };
        await using var tasks = Tasks(codex);
        var id = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "Fix the login page", when = "now", summary = Asked }));
        Assert.Equal(new AgentTaskContent("Fix the login page", "", false, false) { Folder = _wow }, tasks.Read(id));
        void Note(string item, string text) => codex.Notify("item/completed", new { threadId = ChatId, turnId = "own", item = new { type = "agentMessage", id = item, text, phase = "commentary" } });
        Note("a", "Looking at it.");
        codex.Notify("item/agentMessage/delta", new { threadId = ChatId, turnId = "own", itemId = "b", delta = "Found **it" });
        await UntilAsync(() => tasks.Read(id)!.Text == "Looking at it.\n\nFound **it");
        // Longer than what Skyreach's chat gets in the report.
        var result = "## Done\n\n" + string.Join("\n", Enumerable.Range(0, 4000).Select(i => $"- line {i}"));
        Assert.True(result.Length > AgentReport.ResultLimit);
        codex.Say("c", result);
        codex.Notify("turn/completed", new { threadId = ChatId, turn = new { id = "own", status = "completed" } });
        await UntilAsync(() => tasks.Read(id)!.Ended);
        Assert.Equal(new AgentTaskContent("Fix the login page", result, true, true) { Folder = _wow }, tasks.Read(id));
        Assert.Contains("<h2>", tasks.Read(id)!.Formatted().Html);
        tasks.Reported(tasks.NextReport()!.Id);
        Assert.True(tasks.Read(id)!.IsResult);
        Assert.Null(tasks.Read("nope"));
    }

    [Fact]
    public async Task ATaskWithoutAResultKeepsTheEndOfItsProgress()
    {
        var codex = new Codex(_wow) { Picked = false, RunsHere = true };
        await using var tasks = Tasks(codex);
        var id = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it", when = "now", summary = Asked }));
        codex.Notify("item/completed", new { threadId = ChatId, turnId = "own", item = new { type = "agentMessage", id = "a", text = "First.\n\n" + new string('x', AgentTasks.ProgressLimit), phase = "commentary" } });
        codex.Notify("item/completed", new { threadId = ChatId, turnId = "own", item = new { type = "agentMessage", id = "b", text = "Half done.", phase = "commentary" } });
        codex.Notify("turn/completed", new { threadId = ChatId, turn = new { id = "own", status = "failed", error = new { message = "It broke." } } });
        await UntilAsync(() => tasks.Read(id)!.Ended);
        var shown = tasks.Read(id)!;
        Assert.False(shown.IsResult);
        Assert.StartsWith("…", shown.Text);
        Assert.EndsWith("Half done.", shown.Text);
        Assert.DoesNotContain("First.", shown.Text);
        Assert.InRange(shown.Text.Length, 1, AgentTasks.ProgressLimit + 10);
        Assert.Equal("It broke.", tasks.Snapshot().Single().Problem);
    }

    // Going on after an interruption

    private static async Task<(string Id, string Problem)> FailAsync(AgentTasks tasks, Codex codex, string message = "Fix it")
    {
        var id = Id(await Call(tasks, "send_task", new { chat = ChatId, message, when = "now", summary = Asked }));
        codex.Status = "failed";
        tasks.Reported((await ReportAsync(tasks)).Id);
        // The chat is free again.
        (codex.ClientId, codex.Status) = (null, "inProgress");
        return (id, tasks.Snapshot().First(t => t.Id == id).Problem);
    }

    [Fact]
    public async Task OnlyAContinuationInheritsTheInterruptedChoiceAfterRestart()
    {
        var codex = new Codex(_wow);
        string id;
        await using (var tasks = Tasks(codex))
        {
            tasks.Start();
            id = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "First", model = "gpt-6-luna", effort = "high" }));
            codex.Status = "failed";
            tasks.Reported((await ReportAsync(tasks)).Id);
        }
        var next = new Codex(_wow);
        await using var restarted = Tasks(next);
        restarted.Start();
        var result = await Call(restarted, "send_task", new { chat = ChatId, message = "Continue", continues = id, effort = "low" });
        Assert.False(result.Error, result.Text);
        Assert.Equal(new ModelChoice("gpt-6-luna", "low"), Assert.Single(restarted.Snapshot()).Overrides);
        Assert.True(restarted.Choice("codex").IsDefault);
    }

    [Fact]
    public async Task AnotherRequestToTheSameChatIsItsOwnEntry()
    {
        var codex = new Codex(_wow);
        await using var tasks = Tasks(codex);
        var (failed, _) = await FailAsync(tasks, codex);
        var other = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "Write the notes", when = "now", summary = "写说明" }));
        Assert.Equal([(other, "写说明"), (failed, Asked)], tasks.Snapshot().Select(t => (t.Id, t.Summary)));
        Assert.All(tasks.Snapshot(), t => Assert.Empty(t.Continues));
        Assert.Empty(tasks.Read(other)!.Earlier);
    }

    [Fact]
    public async Task OnlyInterruptedWorkOfTheSameChatCanBeContinued()
    {
        var codex = new Codex(_wow);
        await using var tasks = Tasks(codex);
        async Task Refused(string id, object to, string why)
        {
            var sent = codex.Calls.Count(c => c.Method == "thread/queue/add");
            var args = System.Text.Json.JsonSerializer.SerializeToNode(to)!.AsObject();
            (args["message"], args["when"], args["summary"], args["continues"]) = ("Go on", "queue", "继续", id);
            if (args.ContainsKey("project")) args["when"] = "now";
            var answer = await Call(tasks, "send_task", args);
            Assert.True(answer.Error);
            Assert.Contains(why, answer.Text);
            Assert.Equal(sent, codex.Calls.Count(c => c.Method == "thread/queue/add"));
        }
        await Refused("nope", new { chat = ChatId }, "Unknown task");
        var (failed, _) = await FailAsync(tasks, codex);
        await Refused(failed, new { project = _state }, "another project");
        var going = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "Go on now", when = "now", summary = "继续", continues = failed }));
        await Refused(failed, new { chat = ChatId }, "has not ended");
        codex.Status = "completed";
        tasks.Reported((await ReportAsync(tasks)).Id);
        await Refused(failed, new { chat = ChatId }, "not interrupted");
        Assert.Equal((going, AgentTaskStage.Completed), (tasks.Snapshot().Single().Id, tasks.Snapshot().Single().Stage));
        // Taking the entry away does not bring the old one back.
        tasks.Dismiss(going);
        Assert.Empty(tasks.Snapshot());
    }

    [Fact]
    public async Task AContinuationThatDoesNotArriveLosesNothing()
    {
        var codex = new Codex(_wow);
        await using var tasks = Tasks(codex);
        var (failed, _) = await FailAsync(tasks, codex);
        // A busy chat takes nothing, so the interrupted work is still what there is.
        var other = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "Something else", when = "now", summary = "别的" }));
        Assert.True((await Call(tasks, "send_task", new { chat = ChatId, message = "Go on", when = "now", summary = "继续", continues = failed })).Error);
        Assert.Equal([other, failed], tasks.Snapshot().Select(t => t.Id));
        codex.Status = "completed";
        tasks.Reported((await ReportAsync(tasks)).Id);
        (codex.ClientId, codex.Status) = (null, "inProgress");

        codex.Refuses = "thread/queue/add";
        await Call(tasks, "send_task", new { chat = ChatId, message = "Go on", when = "now", summary = "继续", continues = failed });
        await UntilAsync(() => tasks.Snapshot().Any(t => t.CanRetry));
        var missed = tasks.Snapshot().Single(t => t.CanRetry);
        Assert.Equal([failed], missed.Continues);
        codex.Refuses = null;
        Assert.True(await tasks.RetryAsync(missed.Id));
        var again = tasks.Snapshot().Single(t => t.Id != other);
        Assert.Equal((Asked, AgentTaskStage.Working), (again.Summary, again.Stage));
        // What never arrived is no part of what happened.
        Assert.Equal("Fix it", Assert.Single(tasks.Read(again.Id)!.Earlier).Request);
    }

    // What is still open after a task

    private const string Open = "Tests pass, but the push was denied.", Runs = "The release build failed. Check the page in an hour.";

    [Theory]
    [InlineData("Tests pass.\nSKYREACH: attention | " + Open, Open, false)]
    [InlineData("Tests pass.\nSKYREACH: attention | Build failed", "Build failed", false)]
    [InlineData("Tests pass.\nSKYREACH: waiting | " + Runs, Runs, true)]
    public async Task WhatIsStillOpenStaysAlsoAfterARestartUntilTheUserTakesItAway(string answer, string open, bool waiting)
    {
        var codex = new Codex(_wow) { Answer = answer };
        string id;
        await using (var tasks = Tasks(codex))
        {
            id = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "Publish it", when = "now", summary = Asked }));
            codex.Status = "completed";
            var report = await ReportAsync(tasks);
            // The agent of the chat tells it, never Skyreach alone.
            Assert.Null(report.Say);
            var card = AgentReport.Task(report.Text)!;
            Assert.Equal((open, true, false, false), (card.Attention, card.IsUnresolved, card.IsDone, card.HasFailed));
            Assert.Equal((waiting, "completed"), (card.IsWaiting, card.State));
            var ended = tasks.Snapshot().Single();
            Assert.Equal((AgentTaskStage.Unresolved, open, waiting), (ended.Stage, ended.Attention, ended.Waiting));
        }
        // Once from before the report and once from after it.
        await using (var tasks = Tasks(codex))
        {
            tasks.Start();
            await UntilAsync(() => tasks.Snapshot() is [{ Stage: AgentTaskStage.Unresolved }]);
            tasks.Reported((await ReportAsync(tasks)).Id);
        }
        await using (var tasks = Tasks(codex))
        {
            tasks.Start();
            var shown = tasks.Snapshot().Single();
            Assert.Equal((id, AgentTaskStage.Unresolved, open, waiting, Asked), (shown.Id, shown.Stage, shown.Attention, shown.Waiting, shown.Summary));
            Assert.Equal(("Tests pass.", true), (tasks.Read(id)!.Text, tasks.Read(id)!.IsResult));
            Assert.Null(tasks.NextReport());
            tasks.Dismiss(id);
            Assert.Empty(tasks.Snapshot());
        }
        Assert.DoesNotContain("Tests pass", File.ReadAllText(Path.Combine(_state, "interrupted-tasks.json")));
        await using var last = Tasks(codex);
        last.Start();
        Assert.Empty(last.Snapshot());
    }

    [Theory]
    [InlineData("SKYREACH: waiting | Platform review pending.", true, false)]
    [InlineData("SKYREACH: done | Published.", true, false)]
    [InlineData("SKYREACH: attention | Login still required.", true, false)]
    [InlineData("No confirmation.", true, false)]
    [InlineData("SKYREACH: done | Other work finished.", false, false)]
    public async Task AContinuationAloneCannotResolveTheUserAction(string answer, bool link, bool resolved)
    {
        var codex = new Codex(_wow) { Answer = answer };
        Directory.CreateDirectory(_state);
        var now = DateTime.UtcNow;
        var prior = new AgentTasks.Interrupted("abc12345", AgentTasks.Codex, ChatId, now.AddMinutes(-2), now.AddMinutes(-1),
            "completed", "", Asked, "", _wow, "Submit", "Blocked", null, Attention: "Login failed.");
        File.WriteAllText(Path.Combine(_state, "interrupted-tasks.json"), System.Text.Json.JsonSerializer.Serialize(new[] { prior }));
        await using (var tasks = Tasks(codex))
        {
            tasks.Start();
            var steer = await Call(tasks, "steer_task", new { id = prior.Id, message = "Resume" });
            Assert.Contains("continues " + prior.Id, steer.Text);
            var sent = await Call(tasks, "send_task", new { chat = ChatId, message = "Resume", when = "now", summary = Asked, continues = link ? prior.Id : "" });
            Assert.False(sent.Error, sent.Text);
            // The continuation has the card from its start on, and still tells what is open.
            if (link) Assert.Contains(prior.Attention!, Assert.Single(tasks.Snapshot(), t => t.Id == Id(sent)).StillOpen);
            Assert.Equal(!link, tasks.Snapshot().Any(t => t.Id == prior.Id && t.Attention == prior.Attention));
            codex.Status = "completed";
            tasks.Reported((await ReportAsync(tasks)).Id);
            Assert.Equal(!resolved, tasks.Snapshot().Any(t => t.Stage == AgentTaskStage.Unresolved && !t.Waiting));
            if (resolved) Assert.Equal([prior.Id], tasks.Snapshot().Single().Continues);
        }
        await using var again = Tasks(codex);
        again.Start();
        Assert.Equal(!resolved, again.Snapshot().Any(t => t.Stage == AgentTaskStage.Unresolved && !t.Waiting));
        if (answer.Contains("waiting")) Assert.DoesNotContain(again.Snapshot(), t => t.Waiting || t.Work!.Criteria.Any(c => c.Owner == "external"));
    }

    private AgentTasks.Interrupted ActionRow(string id, int minute, string? action)
    {
        var time = DateTime.UtcNow.AddMinutes(minute - 20);
        return new(id, AgentTasks.Codex, ChatId, time, time.AddMinutes(1),
            "completed", "", Asked, "", _wow, "", "", null, Attention: action == null ? null : "Failed: " + action);
    }

    [Fact]
    public async Task SuccessiveActionsReplaceTheReminderAndTheOriginalIdStillWorksAfterRestart()
    {
        Directory.CreateDirectory(_state);
        var prior = ActionRow("31fb655f", 0, "Fix tests.");
        File.WriteAllText(Path.Combine(_state, "interrupted-tasks.json"), System.Text.Json.JsonSerializer.Serialize(new[] { prior }));
        var history = new List<string> { prior.Id };
        foreach (var footer in new[] { "attention | One failure.", "attention | Failed again.", "done | All pass." })
        {
            var outcome = footer.StartsWith("attention") ? "REPLACED" : "ALL";
            var codex = new Codex(_wow) { Replies = whole =>
                $"Tests.\nSKYREACH-RESOLVED {whole.Split('\n').Single(l => l.StartsWith(history[0] + "/")).Split(' ')[0]} | {outcome} | Ran the failing tests.\nSKYREACH: {footer}" };
            await using var tasks = Tasks(codex);
            tasks.Start();
            Assert.Equal(history[0], tasks.Snapshot().Single().Id);
            var sent = await Call(tasks, "send_task", new { chat = ChatId, message = footer, when = "now", summary = Asked, continues = prior.Id });
            Assert.False(sent.Error, sent.Text);
            codex.Status = "completed";
            tasks.Reported((await ReportAsync(tasks)).Id);
            var current = tasks.Snapshot().Single();
            Assert.Equal(history, current.Continues);
            Assert.Equal(footer.StartsWith("attention"), current.Stage == AgentTaskStage.Unresolved);
            history.Insert(0, current.Id);
        }
        await using var again = Tasks(new Codex(_wow));
        again.Start();
        Assert.Equal(history[0], Assert.Single(again.Snapshot()).Id);
        Assert.Equal(3, again.Read(history[0])!.Earlier.Count);
    }

    [Fact]
    public async Task ExplicitRepairsNeedEvidenceForDoneAndNeverConsumeOtherActions()
    {
        Directory.CreateDirectory(_state);
        var rows = new[] {
            ActionRow("31fb655f", 0, "Fix tests"), ActionRow("1ba0003d", 2, "Still failing"),
            ActionRow("3330167e", 4, "Retry"), ActionRow("55a8de66", 6, "One left"), ActionRow("eca46f9f", 8, null),
            ActionRow("31872edd", 0, "Preview"), ActionRow("1bb01de0", 2, "Check preview"), ActionRow("b2bb8e60", 4, null),
            ActionRow("license1", 0, "License required"), ActionRow("outside1", 0, "Review") with { Waiting = true }
        };
        File.WriteAllText(Path.Combine(_state, "interrupted-tasks.json"), System.Text.Json.JsonSerializer.Serialize(rows));
        object Link(int from, int to, bool verified = false) =>
            new { Chat = ChatId, Task = rows[to].Id, Continues = rows[from].Id, VerifiedDone = verified };
        var path = Path.Combine(_state, "task-links.local.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new[] {
            Link(3, 4, true), Link(2, 3), Link(1, 2), Link(0, 1), Link(6, 7), Link(5, 6), Link(9, 4, true)
        }));
        for (var start = 0; start < 2; start++)
        {
            await using var tasks = Tasks(new Codex(_wow));
            tasks.Start();
            var shown = tasks.Snapshot();
            Assert.Equal(3, shown.Count(t => t.Stage == AgentTaskStage.Unresolved));
            Assert.Equal("eca46f9f", Assert.Single(shown, t => t.Stage == AgentTaskStage.Completed).Id);
            Assert.Contains(shown, t => t.Id == "license1");
            Assert.Contains(shown, t => t.Id == "outside1" && t.Waiting);
            Assert.Contains(shown, t => t is { Id: "b2bb8e60", Stage: AgentTaskStage.Unresolved } && t.Attention.Contains("Check preview"));
            Assert.Equal(4, tasks.Read("eca46f9f")!.Earlier.Count);
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AReportedTurnRetainsTheLinkAndCompletionEvidenceIndependently(bool linked, bool done)
    {
        Directory.CreateDirectory(_state);
        var prior = ActionRow("1bb01de0", 0, "Review preview");
        var path = Path.Combine(_state, "interrupted-tasks.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new[] { prior }));
        var codex = new Codex(_wow) { Answer = done ? "SKYREACH: done | " + new string('a', 310) : "All good." };
        string id;
        await using (var tasks = Tasks(codex))
        {
            tasks.Start();
            id = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "Preview", when = "now", summary = Asked, continues = linked ? prior.Id : "" }));
            codex.Status = "completed";
            tasks.Reported((await ReportAsync(tasks)).Id);
            Assert.Contains(tasks.Snapshot(), t => t.Id == (linked ? id : prior.Id) && t.Attention.Contains("Review preview"));
        }
        var row = System.Text.Json.JsonSerializer.Deserialize<AgentTasks.Interrupted[]>(File.ReadAllText(path))!.Single(i => i.Id == id);
        Assert.Equal(done, row.Done);
        Assert.Equal(linked ? prior.Id : null, row.ResumesAction);
        if (!linked)
            File.WriteAllText(Path.Combine(_state, "task-links.json"), System.Text.Json.JsonSerializer.Serialize(new[] {
                new { Chat = ChatId, Task = id, Continues = prior.Id, VerifiedDone = true }
            }));
        var retry = new Codex(_wow) { Replies = whole =>
            $"SKYREACH-RESOLVED {whole.Split('\n').Single(l => l.StartsWith(prior.Id + "/")).Split(' ')[0]} | ALL | Preview verified.\nSKYREACH: done | Preview verified." };
        await using var again = Tasks(retry);
        again.Start();
        if (done)
        {
            Assert.Equal(id, Assert.Single(again.Snapshot()).Id);
            Assert.Single(again.Read(id)!.Earlier);
            return;
        }
        Assert.Equal((id, AgentTaskStage.Unresolved), (again.Snapshot().Single().Id, again.Snapshot().Single().Stage));
        var sent = await Call(again, "send_task", new { chat = ChatId, message = "Verify", when = "now", summary = Asked, continues = id });
        Assert.False(sent.Error, sent.Text);
        retry.Status = "completed";
        again.Reported((await ReportAsync(again)).Id);
        Assert.Equal([id, prior.Id], again.Snapshot().Single().Continues);
    }

    [Fact]
    public async Task ConflictingLinksAndKnownMissingFootersCannotClearAnAction()
    {
        Directory.CreateDirectory(_state);
        var rows = new[] {
            ActionRow("first", 0, "Sign in"), ActionRow("second", 0, "License"),
            ActionRow("ambiguous", 2, null) with { Done = true },
            ActionRow("missing", 4, null) with { Done = false },
            ActionRow("failed", 6, null) with { Ended = "failed" },
            ActionRow("uncertain", 8, null) with { Delivery = Delivery.Unconfirmed, Done = true }
        };
        File.WriteAllText(Path.Combine(_state, "interrupted-tasks.json"), System.Text.Json.JsonSerializer.Serialize(rows));
        object Link(int from, int to) => new { Chat = ChatId, Task = rows[to].Id, Continues = rows[from].Id, VerifiedDone = true };
        File.WriteAllText(Path.Combine(_state, "task-links.json"), System.Text.Json.JsonSerializer.Serialize(new[] {
            Link(0, 2), Link(1, 2), Link(0, 3), Link(0, 4), Link(1, 5)
        }));
        await using var tasks = Tasks(new Codex(_wow));
        tasks.Start();
        // One clear link moves the card, but what is open stays open there.
        Assert.Equal([("missing", "1. Failed: Sign in"), ("second", "Failed: License")], tasks.Snapshot().Where(t => t.Stage == AgentTaskStage.Unresolved).Select(t => (t.Id, t.Attention)).Order());
    }

    [Fact]
    public async Task RestoringAnExplicitLinkPreservesReviewAndOtherOpenActions()
    {
        Directory.CreateDirectory(_state);
        var now = DateTime.UtcNow;
        var prior = new AgentTasks.Interrupted("abc12345", AgentTasks.Codex, ChatId, now.AddMinutes(-4), now.AddMinutes(-3),
            "completed", "", Asked, "", _wow, "Submit", "Blocked", null, Attention: "Login failed.");
        var review = prior with { Id = "abc12346", Created = now.AddMinutes(-2), EndedAt = now.AddMinutes(-1),
            Message = "Resume", Written = "Submission confirmed", Attention = "Review failed", Waiting = true };
        var other = prior with { Id = "abc12347" };
        File.WriteAllText(Path.Combine(_state, "interrupted-tasks.json"), System.Text.Json.JsonSerializer.Serialize(new[] { prior, review, other }));
        File.WriteAllText(Path.Combine(_state, "task-links.json"), System.Text.Json.JsonSerializer.Serialize(new[] {
            new { Chat = NewId, Task = review.Id, Continues = other.Id },
            new { Chat = ChatId, Task = review.Id, Continues = prior.Id }
        }));
        for (var start = 0; start < 2; start++)
        {
            await using var tasks = Tasks(new Codex(_wow));
            tasks.Start();
            var shown = tasks.Snapshot();
            Assert.Equal(2, shown.Count);
            Assert.Contains(shown, t => t.Id == other.Id && !t.Waiting);
            Assert.Contains(shown, t => t.Id == review.Id && t.Waiting && t.Continues.SequenceEqual([prior.Id]));
            Assert.Equal("Blocked", tasks.Read(review.Id)!.Earlier.Single().Text);
            Assert.Null(tasks.NextReport());
            tasks.Reported(review.Id);
            // The one that was replaced is over, and its ID leads to the one that waits now.
            Assert.DoesNotContain("attention", Row(await Call(tasks, "task_status", new { id = prior.Id }), prior.Id).EnumerateObject().Select(p => p.Name));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReleaseWaitOnlyMattersWhenAQueuedTaskActuallyNeedsIt(bool dependent)
    {
        var connections = new ConcurrentQueue<Codex>();
        await using var tasks = Many(connections);
        var first = Id(await Call(tasks, "send_task", new { project = _wow, message = "Fix it", when = "now", summary = Asked }));
        await UntilAsync(() => connections.Any(c => c.Sent == "Fix it"));
        var next = dependent ? Id(await Call(tasks, "send_task", NextIn(_wow, first))) : null;
        var codex = connections.Single(c => c.Sent == "Fix it");
        codex.Answer = "Built.\nSKYREACH-ITEM external | Wait for release\nSKYREACH: waiting | Pending release.";
        codex.Status = "completed";
        tasks.Reported((await ReportAsync(tasks)).Id);
        var row = Row(await Call(tasks, AgentTools.Status, new { id = first }), first);
        Assert.Equal(dependent, row.TryGetProperty("work", out _));
        Assert.Equal(dependent, tasks.Snapshot().Any(t => t.Id == first && t.Stage == AgentTaskStage.Unresolved));
        if (!dependent)
        {
            Assert.False(row.TryGetProperty("settled", out _));
            Assert.Contains("Wait for release", tasks.Read(first)!.Text);
            return;
        }
        Assert.Contains(next!, tasks.Snapshot().Single(t => t.Id == first).Blocked);
        Assert.Equal(AgentTaskStage.WaitsForTask, tasks.Snapshot().Single(t => t.Id == next).Stage);
        Assert.DoesNotContain(connections, c => c.Sent == "Review the fix in git");
        var result = await Call(tasks, AgentTools.Settle, new { id = first, reminder = row.Str("attention"), criteria = "1", revision = "1", evidence = "Release is public" });
        Assert.False(result.Error, result.Text);
        await UntilAsync(() => connections.Any(c => c.Sent == "Review the fix in git"));
        Assert.Single(connections, c => c.Sent == "Review the fix in git");
    }

    // Tasks that wait for another one

    private static object NextIn(string project, string after) => new { project, message = "Review the fix in git", when = "now", summary = "审查修复", after };

    [Fact]
    public async Task WhatTheUserAskedToFollowIsSentOnceWithoutTheReport()
    {
        var connections = new ConcurrentQueue<Codex>();
        await using var tasks = Many(connections);
        var first = Id(await Call(tasks, "send_task", new { project = _wow, message = "Fix it", when = "now", summary = Asked }));
        await UntilAsync(() => connections.Any(c => c.Sent == "Fix it"));
        // A report can still start nothing, also not for later.
        Assert.True((await Call(tasks, "send_task", NextIn(_wow, first), maySend: false)).Error);
        Assert.True((await Call(tasks, "send_task", NextIn(_wow, "nope"))).Error);
        var second = Id(await Call(tasks, "send_task", NextIn(_wow, first)));
        Assert.Contains("already sent", (await Call(tasks, "send_task", NextIn(_wow, first))).Text);
        var waiting = tasks.Snapshot()[0];
        Assert.Equal((AgentTaskStage.WaitsForTask, Asked, true), (waiting.Stage, waiting.WaitsFor, waiting.CanStop));
        await Task.Delay(100);
        Assert.DoesNotContain(connections, c => c.Sent == "Review the fix in git");

        connections.Single(c => c.Sent == "Fix it").Status = "completed";
        await UntilAsync(() => connections.Any(c => c.Sent == "Review the fix in git"));
        var report = await ReportAsync(tasks);
        Assert.Contains("Do not send it again: 审查修复", report.Text);
        tasks.Reported(report.Id);
        connections.Single(c => c.Sent == "Review the fix in git").Status = "completed";
        Assert.Equal(second, (await ReportAsync(tasks)).Id);
        Assert.Single(connections.SelectMany(c => c.Calls), c => c.Method == "thread/queue/add" && HandoverNote.Remove(c.Params.Items("input").First().Str("text")) == "Review the fix in git");
        Assert.True((await Call(tasks, "send_task", NextIn(_wow, first))).Error);
    }

    [Theory]
    [InlineData("failed", true)]
    [InlineData("completed", false)] // Turned off in Settings meanwhile.
    public async Task WhatWasToFollowIsNotSentWithoutSuccessOrPermission(string status, bool allowed)
    {
        var connections = new ConcurrentQueue<Codex>();
        await using var tasks = Many(connections);
        var first = Id(await Call(tasks, "send_task", new { project = _wow, message = "Fix it", when = "now", summary = Asked }));
        await UntilAsync(() => connections.Any(c => c.Sent == "Fix it"));
        var second = Id(await Call(tasks, "send_task", NextIn(_wow, first)));
        await Call(tasks, "send_task", new { project = _wow, message = "Publish", when = "now", summary = "发布", after = second });
        tasks.Allow(allowed);
        connections.Single(c => c.Sent == "Fix it").Status = status;
        var report = await ReportAsync(tasks);
        Assert.Contains("was not sent", report.Text);
        tasks.Reported(report.Id);
        // One report tells about all of them.
        Assert.Null(tasks.NextReport());
        Assert.Equal(2, tasks.Snapshot().Count(t => t.Stage == AgentTaskStage.Failed && t.Problem.StartsWith("It was not sent")));
        Assert.DoesNotContain(connections, c => c.Sent is "Review the fix in git" or "Publish");
        Assert.False(tasks.HasOpenTasks);
    }

    [Fact]
    public async Task AWaitingTaskCanBeCancelled()
    {
        var codex = new Codex(_wow);
        await using var tasks = Tasks(codex);
        var first = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it", when = "now", summary = Asked }));
        var second = Id(await Call(tasks, "send_task", NextIn(_wow, first)));
        Assert.True(await tasks.StopTaskAsync(second));
        Assert.Equal(AgentTaskStage.Stopped, tasks.Snapshot().Single(t => t.Id == second).Stage);
        codex.Status = "completed";
        Assert.DoesNotContain("follow_up", (await ReportAsync(tasks)).Text);
        Assert.Null(codex.Called("thread/start"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWaitingTaskSurvivesARestart(bool firstIsKnown)
    {
        var codex = new Codex(_wow);
        string first;
        await using (var before = Tasks(codex))
        {
            first = Id(await Call(before, "send_task", new { chat = ChatId, message = "Fix it", when = "now", summary = Asked }));
            await Call(before, "send_task", NextIn(_wow, first));
        }
        var file = Path.Combine(_state, "agent-tasks.json");
        if (!firstIsKnown) File.WriteAllText(file, File.ReadAllText(file).Replace($"\"Id\":\"{first}\"", "\"Id\":\"other\""));
        await using var after = Tasks(codex);
        after.Start();
        Assert.Null(codex.Called("thread/start"));
        if (!firstIsKnown)
        {
            Assert.Contains("审查修复", AgentReport.Visible((await ReportAsync(after)).Text));
            Assert.Equal(AgentTasks.FirstUnknown, after.Snapshot().Single(t => t.Ended != null).Problem);
            return;
        }
        Assert.Equal([AgentTaskStage.WaitsForTask], after.Snapshot().Where(t => t.Summary == "审查修复").Select(t => t.Stage));
        codex.Status = "completed";
        await UntilAsync(() => codex.Sent == "Review the fix in git");
        Assert.Single(codex.Calls, c => c.Method == "thread/start");
    }
}

using System.Diagnostics;
using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>What the main chat learns about its tasks, when that wakes it, and what it may do then without the user.</summary>
public sealed class TaskStatusTests : QueuedAgents
{
    private const string Limit = "You've hit your session limit. Resets in 2h.";
    private const string Done = "All 12 tests pass.\nSKYREACH: done | The work is done.";
    private const string Open = "Half of it works.\nSKYREACH-ITEM agent | Fix the last test\nSKYREACH: attention | One test still fails.";
    private const string Decision = "It works.\nSKYREACH-ITEM user | Palette failed. Choose a color\nSKYREACH: attention | A color is needed.";
    private static readonly TurnFailure Broken = new(false, "server_error", Settled: true, Untouched: false);

    public TaskStatusTests()
    {
        Git("init", "-q", "-b", "master");
        File.AppendAllText(Path.Combine(_project, ".git", "config"), "[user]\n\tname = Test\n\temail = test@localhost\n[core]\n\tautocrlf = false\n[commit]\n\tgpgsign = false\n");
        Write("shared.txt", "one\ntwo\nthree\nfour\nfive\nsix\nseven\n");
        Commit("Start");
        foreach (var file in Directory.EnumerateFiles(Path.Combine(_project, ".git"), "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
    }

    public override void Dispose()
    {
        // A Git process that Skyreach cancelled can still hold the folder for a moment.
        for (var tries = 0; ; tries++)
            try
            {
                // An earlier try can have removed a part of it already.
                if (Path.Combine(_project, ".git") is var git && Directory.Exists(git))
                    foreach (var file in Directory.EnumerateFiles(git, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                base.Dispose();
                return;
            }
            catch (Exception error) when (tries < 50 && error is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
    }

    private void Git(params string[] arguments)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = _project, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    private void Write(string file, string text) => File.WriteAllText(Path.Combine(_project, file), text);
    private void Commit(string message) { Git("add", "-A"); Git("commit", "-q", "-m", message); }

    private Task<string> Edit(AgentTasks tasks, string message, string app = "claude", string after = "", string acceptance = "") =>
        SendAsync(tasks, new { project = _project, app, message, summary = message, dispatch = "immediate", after, acceptance });

    private static Task<ToolResult> InReport(AgentTasks tasks, string tool, object args) => tasks.CallAsync(tool, Json(args), false, default);

    private static async Task<(string Id, string Text, JsonElement Details)> Report(AgentTasks tasks)
    {
        await UntilAsync(() => tasks.NextReport() != null);
        var report = tasks.NextReport()!;
        Assert.Null(report.Say);
        var from = report.Text.IndexOf("\n{", StringComparison.Ordinal);
        return (report.Id, report.Text, JsonSerializer.Deserialize<JsonElement>(report.Text[from..report.Text.LastIndexOf('}')] + "}"));
    }

    private static void Read(AgentTasks tasks, string report, bool away = false)
    {
        tasks.BeginReport(report, away);
        tasks.Reported(report);
    }

    // What wakes the chat

    [Fact]
    public async Task AHeldTaskWakesTheChatOnceWithItsAccountReasonAndReset()
    {
        Agent[] accounts = [Account("claude"), Account(Work)];
        await using (var tasks = Tasks(accounts))
        {
            var notices = new List<TaskNotice>();
            tasks.TaskNotice += notices.Add;
            var id = await Edit(tasks, "Long work");
            (await RunAsync(1)).Fail(Limit);
            var (report, text, details) = await Report(tasks);
            var held = Assert.Single(details.Items("updates"));
            Assert.Equal((id, "Claude Code", "claude", "Long work", _project), (held.Str("task_id"), held.Str("app"), held.Str("account"), held.Str("request"), held.Str("project")));
            Assert.Contains("session limit", held.Str("reason"));
            Assert.StartsWith("Thu 2026-12-31 15:", held.Str("resets"));
            Assert.Equal(Work, Assert.Single(held.Items("may_move")).GetString());
            Assert.Contains("Long work", AgentReport.Visible(text));
            Assert.Null(AgentReport.Task(text));
            // The user's own notice is as it was.
            Assert.Equal(TaskNoticeKind.WaitingForReset, Assert.Single(notices).Kind);
            Read(tasks, report);
            Assert.Null(tasks.NextReport());
        }
        await using var again = Tasks(accounts);
        again.Start();
        Assert.Null(again.NextReport());
        // That it goes on is status for the next message, and wakes nobody.
        _clock.Advance(TimeSpan.FromHours(3));
        again.CheckResumes();
        _clock.Advance(TimeSpan.FromMinutes(1));
        again.CheckResumes();
        await RunAsync(2);
        await UntilAsync(() => again.News(true) != null);
        Assert.Contains("goes on after its usage limit was reset", again.News(true));
        Assert.Contains("authorizes no work", again.News(true));
        Assert.Null(again.NextReport());
    }

    [Fact]
    public async Task AHoldThatSkyreachSolvesItselfIsOnlyStatus()
    {
        Left("claude", 80); Left(Work, 80);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        await Edit(tasks, "First");
        var second = await Edit(tasks, "Second");
        var first = await RunAsync(1);
        _clock.Advance(TimeSpan.FromMinutes(6));
        Left("claude", 0, 60); Left(Work, 0, 90);
        first.Finish(Done);
        await UntilAsync(() => View(tasks, second).Stage == AgentTaskStage.WaitsForReset);
        Assert.NotNull(tasks.NextReport()!.Say); // Only the result of the first one.
        tasks.Reported(tasks.NextReport()!.Id);
        Assert.Null(tasks.NextReport());
        Assert.Contains("goes on by itself", tasks.News(true));
    }

    [Fact]
    public async Task StartedAndFinishedTasksWaitForTheNextMessageAlsoAfterARestart()
    {
        await using (var tasks = Tasks(Account("claude")))
        {
            await Edit(tasks, "First");
            var second = await Edit(tasks, "Second");
            (await RunAsync(1)).Finish(Done);
            await RunAsync(2);
            await UntilAsync(() => tasks.NextReport() != null);
            var report = tasks.NextReport()!;
            Assert.Equal("The work is done.", report.Say);
            tasks.Keep(report);
            tasks.Reported(report.Id);
            Assert.Null(tasks.NextReport());
            await UntilAsync(() => tasks.News(false)?.Contains($"Task {second}, \"Second\", has started in Claude Code") == true);
        }
        await using var again = Tasks(Account("claude"));
        again.Start();
        var news = again.News(true)!;
        Assert.Contains("The user heard: The work is done.", news);
        Assert.Contains("\"Second\", has started", news);
        again.NewsTold();
        Assert.Null(again.News(true));
    }

    [Fact]
    public async Task PassiveChecksStayInDetailsAndDoNotCreateNews()
    {
        await using var tasks = Tasks(Account("claude"));
        var id = await Edit(tasks, "First");
        (await RunAsync(1)).Finish("It works.\nSKYREACH-ITEM optional | Try it on a real phone\nSKYREACH: done | The work is done.");
        await UntilAsync(() => tasks.NextReport() != null);
        var report = tasks.NextReport()!;
        Assert.Equal("The work is done.", report.Say);
        tasks.Keep(report);
        tasks.Reported(report.Id);
        Assert.DoesNotContain("Try it on a real phone", tasks.News(true) ?? "");
        Assert.Contains("Try it on a real phone", tasks.Read(id)!.Text);
        tasks.NewsTold();
        Assert.Null(tasks.News(true));

        // A report that the agent gets has the points and asks to mention what matters, so they do not come again.
        await Edit(tasks, "Second");
        (await RunAsync(2)).Finish("Half.\nSKYREACH-ITEM user | Palette failed. Choose a color\nSKYREACH-ITEM optional | Look at the icon\nSKYREACH: attention | A color is needed.");
        var (next, text, _) = await Report(tasks);
        Assert.DoesNotContain("Look at the icon", text);
        Assert.Contains("Palette failed", text);
        Read(tasks, next);
        Assert.DoesNotContain("Look at the icon", tasks.News(true) ?? "");
        Assert.Equal(AgentTaskStage.Completed, View(tasks, id).Stage);
    }

    [Fact]
    public async Task ChangesCloseTogetherAreOneMessage()
    {
        var other = Folder("other");
        await using var tasks = Tasks(Account("claude"), Account(Work), Account("antigravity"));
        var failed = await Edit(tasks, "Fails");
        var held = await SendAsync(tasks, new { chat = "claude-0", message = "Is held", summary = "Is held", when = "now", work = "read" });
        // They start at the same time, in any order.
        await RunAsync(2);
        _runs.Single(r => r.Message == "Fails").Fail("The build server is gone.", Broken);
        _runs.Single(r => r.Message == "Is held").Fail(Limit);
        await UntilAsync(() => tasks.NextReport()?.Id.Contains("held:") == true && tasks.NextReport()!.Id.Contains(failed));
        var (report, text, details) = await Report(tasks);
        Assert.Equal([failed, held], details.Items("updates").Select(u => u.Str("task_id")));
        Assert.StartsWith("2 task updates: Fails, Is held", AgentReport.Visible(text));
        Read(tasks, report);
        Assert.Null(tasks.NextReport());
    }

    // Problems

    [Fact]
    public async Task AFailedTaskGoesOnWithoutTheUserButOnlyTwiceAlsoAfterARestart()
    {
        string first, third;
        await using (var tasks = Tasks(Account("claude"), Account(Work), Account("antigravity")))
        {
            first = await Edit(tasks, "Build it");
            var waiting = await Edit(tasks, "Next");
            // Without a report there is nothing to answer for.
            Assert.True((await InReport(tasks, AgentTools.Send, new { continues = first, message = "Try again", when = "now", summary = "x" })).Error);
            (await RunAsync(1)).Fail("The compiler crashed.", Broken);
            var (report, text, details) = await Report(tasks);
            var care = details.Prop("care");
            Assert.Equal((true, 2, true), (care.Bool("may_continue"), (int)care.Num("automatic_attempts_left")!, care.Bool("queue_paused")));
            Assert.Equal("Wrote 1", care.Str("progress"));
            Assert.Equal(waiting, Assert.Single(care.Items("waiting_tasks")).Str("id"));
            Assert.Contains("without waiting for the user", text);
            Read(tasks, report, away: true);

            Assert.Contains("does not take model", (await InReport(tasks, AgentTools.Send, new { continues = first, message = "Try", model = "opus" })).Text);
            Assert.Contains("same message", (await InReport(tasks, AgentTools.Send, new { continues = first, message = "Build it" })).Text);
            Assert.Contains("another provider", (await InReport(tasks, AgentTools.Send, new { continues = first, project = _project, app = "antigravity", message = "Try" })).Text);
            Assert.Contains("only go on", (await InReport(tasks, AgentTools.Send, new { project = _project, message = "Something new" })).Text);
            Assert.Contains("not about that task", (await InReport(tasks, AgentTools.Send, new { continues = waiting, message = "Try" })).Text);
            foreach (var tool in new[] { AgentTools.Stop, AgentTools.Create, AgentTools.Integrate, AgentTools.Remember })
                Assert.Equal((true, AgentTasks.OnlyReport), (await InReport(tasks, tool, new { id = first }) is var no ? no.Error : false, no.Text));
            Assert.Single(_runs);

            var sent = await InReport(tasks, AgentTools.Send, new { continues = first, message = "Use the other compiler" });
            Assert.False(sent.Error, sent.Text);
            var second = await RunAsync(2);
            Assert.Equal(("claude", false, "Use the other compiler"), (second.App, second.New, second.Message));
            // It works already, so nothing else starts on the same files.
            Assert.True((await InReport(tasks, AgentTools.Send, new { continues = first, message = "Once more" })).Error);
            second.Fail("It crashed again.", Broken);
            (report, _, details) = await Report(tasks);
            Assert.Equal(1, (int)details.Prop("care").Num("automatic_attempts_left")!);
            Read(tasks, report, away: true);
            // In a new chat on another account.
            sent = await InReport(tasks, AgentTools.Send, new { continues = first, project = _project, app = Work, message = "Start from the log" });
            Assert.False(sent.Error, sent.Text);
            var last = await RunAsync(3);
            Assert.Equal((Work, true), (last.App, last.New));
            last.Fail("No way.", Broken);
            (report, _, details) = await Report(tasks);
            third = report;
            Assert.Equal((false, 0), (details.Prop("care").Bool("may_continue"), (int)details.Prop("care").Num("automatic_attempts_left")!));
        }
        await using var again = Tasks(Account("claude"), Account(Work));
        again.Start();
        var (same, _, _) = await Report(again);
        Assert.Equal(third, same);
        Read(again, same, away: true);
        Assert.Contains("needs the user", (await InReport(again, AgentTools.Send, new { continues = first, message = "A fourth way" })).Text);
        Assert.Equal(3, _runs.Count);

        // One summary, once the user writes.
        Assert.DoesNotContain("The user is back", again.News(fromUser: false) ?? "");
        var summary = again.News(fromUser: true)!;
        Assert.Contains("The user is back", summary);
        Assert.Contains("The compiler crashed.", summary);
        Assert.Contains("attempt 2 of 2", summary);
        Assert.Contains("pauses the queue", summary);
        Assert.Single(summary.Split('\n'), l => l.Contains("\"Build it\""));
        again.NewsTold();
        Assert.Null(again.News(fromUser: true));
        // The user can always go on.
        Assert.False((await Call(again, AgentTools.Send, new { continues = first, project = _project, message = "My way", summary = "My way", when = "now" })).Error);
    }

    [Fact]
    public async Task AHeldTaskMovesToAnotherAccountAndKeepsWhatWaitsForIt()
    {
        var work = Account(Work);
        await using var tasks = Tasks(Account("claude"), work);
        var id = await Edit(tasks, "Long work");
        var next = await Edit(tasks, "Review it", after: id);
        (await RunAsync(1)).Fail(Limit);
        var (report, _, _) = await Report(tasks);
        Read(tasks, report);
        Assert.Contains("by itself after the reset", (await InReport(tasks, AgentTools.Send, new { continues = id, message = "Go on" })).Text);
        // What cannot be sent leaves the hold as it was.
        work.Problem = "Signed out";
        Assert.True((await InReport(tasks, AgentTools.Send, new { continues = id, project = _project, app = Work, message = "Go on from the last step" })).Error);
        Assert.Equal((AgentTaskStage.WaitsForReset, true), (View(tasks, id).Stage, View(tasks, id).ResumeAt != null));
        work.Problem = null;
        var sent = await InReport(tasks, AgentTools.Send, new { continues = id, project = _project, app = Work, message = "Go on from the last step" });
        Assert.False(sent.Error, sent.Text);
        var moved = await RunAsync(2);
        Assert.Equal((Work, true), (moved.App, moved.New));
        Assert.Equal(AgentTaskStage.WaitsForTask, View(tasks, next).Stage);
        _clock.Advance(TimeSpan.FromHours(4));
        tasks.CheckResumes();
        moved.Finish(Done);
        Assert.Equal("Review it", (await RunAsync(3)).Message);
        Assert.Equal(3, _runs.Count);
    }

    [Fact]
    public async Task AFailedTaskIsSetAsideOnlyWhenItsChangesAreSafe()
    {
        string failed, needs, linked;
        await using (var tasks = Tasks(Account("claude")))
        {
            // Another change is there already, also in a file that the task commits a part of.
            Write("mine.txt", "mine\n");
            Write("shared.txt", "ONE\ntwo\nthree\nfour\nfive\nsix\nseven\n");
            failed = await Edit(tasks, "Fails");
            linked = await Edit(tasks, "Linked", after: failed);
            needs = await Edit(tasks, "Needs it");
            await Edit(tasks, "Independent");
            var run = await RunAsync(1);
            Write("half.txt", "half\n");
            run.Fail("The compiler crashed.", Broken);
            var (report, _, details) = await Report(tasks);
            Assert.Equal("half.txt", Assert.Single(details.Prop("care").Items("unfinished_files")).GetString());
            Read(tasks, report, away: true);
            var aside = new { id = failed, action = "resume", dependents = needs };
            var refused = await InReport(tasks, AgentTools.Order, aside);
            Assert.True(refused.Error);
            Assert.Contains("half.txt", refused.Text);
            Assert.Contains("Unfinished changes: half.txt", View(tasks, needs).Blocked);
            Assert.Single(_runs);

            // Committed work is safe. The rest is as it was before the task.
            Git("add", "half.txt");
            Git("commit", "-q", "-m", "Half");
            Write("shared.txt", "ONE\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n");
            Assert.Contains("shared.txt", (await InReport(tasks, AgentTools.Order, aside)).Text);
            File.WriteAllText(Path.Combine(_project, "part.patch"), "--- a/shared.txt\n+++ b/shared.txt\n@@ -7 +7 @@\n-seven\n+SEVEN\n");
            Git("apply", "--cached", "--unidiff-zero", "part.patch");
            File.Delete(Path.Combine(_project, "part.patch"));
            Git("commit", "-q", "-m", "Seven");
            Assert.Contains("does not wait", (await InReport(tasks, AgentTools.Order, new { id = failed, action = "resume", dependents = "nope" })).Text);
            var done = await InReport(tasks, AgentTools.Order, aside);
            Assert.False(done.Error, done.Text);
            Assert.Equal("Independent", (await RunAsync(2)).Message);
            Assert.Contains("Waiting for Fails", View(tasks, needs).Blocked);
            Assert.Equal(AgentTaskStage.WaitsForTask, View(tasks, linked).Stage);
            Assert.True(File.Exists(Path.Combine(_project, "mine.txt")));
            Assert.Contains("set it aside", tasks.News(true));
        }
        // The one that needs it still waits after a restart, and goes on once the work is done.
        await using var again = Tasks(Account("claude"));
        again.Start();
        await UntilAsync(() => again.NextReport() != null); // The independent one ended with Skyreach.
        Assert.True(again.ResumeProject(again.NextReport()!.Id));
        Assert.Equal(2, _runs.Count);
        Assert.Contains("Waiting for", View(again, needs).Blocked);
        Assert.False((await Call(again, AgentTools.Send, new { continues = failed, project = _project, message = "Finish it", summary = "Finish it", when = "now" })).Error);
        var finish = await RunAsync(3);
        Assert.Equal("Finish it", finish.Message);
        finish.Finish(Done);
        await UntilAsync(() => _runs.Count == 4);
    }

    [Fact]
    public async Task TheLookAtUnfinishedChangesEndsWithSkyreach()
    {
        var tasks = Tasks(Account("claude"));
        await Edit(tasks, "Fails");
        var run = await RunAsync(1);
        // A slow filter keeps Git busy in the project.
        File.WriteAllText(Path.Combine(_project, ".git", "info", "attributes"), "* filter=slow\n");
        Git("config", "filter.slow.clean", "touch .git/looking; sleep 2; cat");
        Write("shared.txt", "half\n");
        run.Fail("The compiler crashed.", Broken);
        await UntilAsync(() => File.Exists(Path.Combine(_project, ".git", "looking")));
        Assert.Null(tasks.NextReport());
        await tasks.DisposeAsync();
        // The report waits for the look, so that has ended too.
        Assert.NotNull(tasks.NextReport());
    }

    [Fact]
    public async Task WhatOnlyTheUserCanSettleIsSetAsideAndNeverRetried()
    {
        await using var tasks = Tasks(Account("claude"));
        var id = await Edit(tasks, "Design");
        await Edit(tasks, "Next");
        (await RunAsync(1)).Finish(Decision);
        var (report, _, details) = await Report(tasks);
        Assert.Contains("Only the user", details.Prop("care").Str("why_not"));
        Read(tasks, report, away: true);
        Assert.True((await InReport(tasks, AgentTools.Send, new { continues = id, message = "Take blue" })).Error);
        Assert.False((await InReport(tasks, AgentTools.Order, new { id, action = "resume" })).Error);
        Assert.Equal("Next", (await RunAsync(2)).Message);
        var card = View(tasks, id);
        Assert.Equal((AgentTaskStage.Unresolved, "1. Palette failed. Choose a color"), (card.Stage, card.Attention));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatTheUserStoppedOrNobodyConfirmedIsNotSentAgain(bool stopped)
    {
        await using var tasks = Tasks(Account("claude"));
        var id = await Edit(tasks, "Work");
        var next = await Edit(tasks, "Next");
        await Edit(tasks, "Last");
        var run = await RunAsync(1);
        if (stopped) Assert.True(await tasks.StopTaskAsync(id));
        else run.Result.SetResult(new(false, "The connection broke.", "", Unsure: true));
        var (report, text, details) = await Report(tasks);
        Assert.Equal(id, report);
        if (stopped) Assert.Contains("It stays stopped", text);
        else Assert.Contains("not sent again", details.Prop("care").Str("why_not"));
        Read(tasks, report);
        Assert.Contains("Nothing was sent", (await InReport(tasks, AgentTools.Send, new { continues = id, message = "Another way" })).Text);
        if (stopped) Assert.Equal("Next", (await RunAsync(2)).Message);
        else
        {
            Assert.Contains("stays paused", (await InReport(tasks, AgentTools.Order, new { id, action = "resume" })).Text);
            Assert.Contains("does not take verified_idle", (await InReport(tasks, AgentTools.Order, new { id, action = "resume", verified_idle = true })).Text);
            Assert.Equal(AgentTaskStage.Queued, View(tasks, next).Stage);
            Assert.Single(_runs);
        }
    }

    [Fact]
    public async Task TheUserCanLetATaskGoThatWaitsForOneSetAside()
    {
        await using var tasks = Tasks(Account("claude"));
        var failed = await Edit(tasks, "Fails");
        var needs = await Edit(tasks, "Needs it");
        (await RunAsync(1)).Fail("The compiler crashed.", Broken);
        var (report, _, _) = await Report(tasks);
        Read(tasks, report);
        Assert.False((await InReport(tasks, AgentTools.Order, new { id = failed, action = "resume", dependents = needs })).Error);
        Assert.Contains("Waiting for Fails", View(tasks, needs).Blocked);
        Assert.Single(_runs);
        Assert.False((await Call(tasks, AgentTools.Order, new { id = needs, action = "resume" })).Error);
        Assert.Equal("Needs it", (await RunAsync(2)).Message);
    }

    // The queue

    [Fact]
    public async Task AFinishedTaskAsksForOneReviewOfTheQueueWhichDoesNotWait()
    {
        await using var tasks = Tasks(Account("claude"));
        await Edit(tasks, "First");
        var second = await Edit(tasks, "Second");
        var third = await Edit(tasks, "Third", acceptance: "Third works.");
        var fourth = await Edit(tasks, "Fourth", acceptance: "Fourth works.");
        var placed = await Edit(tasks, "Placed");
        Assert.True(tasks.MoveTask(placed, fourth, after: true));
        var first = await RunAsync(1);
        Write("done.txt", "done\n");
        Commit("Done");
        first.Finish(Done);
        // The next one has started before anybody looks at the rest.
        Assert.Equal("Second", (await RunAsync(2)).Message);
        var (report, text, details) = await Report(tasks);
        Assert.Equal("All 12 tests pass.", details.Str("result"));
        var review = details.Prop("queue_review");
        Assert.Equal([third, fourth, placed], review.Items("unstarted").Select(t => t.Str("id")));
        Assert.Equal("done.txt", Assert.Single(review.Items("changed_files")).GetString());
        Assert.True(review.Items("unstarted").Last().Bool("user_position"));
        Assert.Contains(fourth, review.Items("unstarted").First().Items("can_join").Select(j => j.GetString()));
        Assert.Contains("Keep every requirement", text);
        Read(tasks, report);
        Assert.Null(tasks.NextReport());

        // It adds to a request, and never replaces what the user asked for.
        var updated = await InReport(tasks, AgentTools.Steer, new { id = third, message = "The parser exists now.", acceptance = "It uses the parser." });
        Assert.False(updated.Error, updated.Text);
        Assert.False((await InReport(tasks, AgentTools.Order, new { id = fourth, action = "before", relative = third })).Error);
        Assert.Equal((2, 3), (View(tasks, fourth).Position, View(tasks, third).Position));
        Assert.True((await InReport(tasks, AgentTools.Order, new { id = placed, action = "before", relative = third })).Error);
        Assert.Contains("user's agreement", (await InReport(tasks, AgentTools.Order, new { id = third, action = "parallel" })).Text);
        Assert.Contains("left alone", (await InReport(tasks, AgentTools.Steer, new { id = second, message = "More" })).Text);
        Assert.Contains("does not take dispatch", (await InReport(tasks, AgentTools.Steer, new { id = third, dispatch = "immediate" })).Text);
        var joined = await InReport(tasks, AgentTools.Steer, new { id = third, group_into = fourth, reason = "One build" });
        Assert.False(joined.Error, joined.Text);
        var requirements = View(tasks, fourth).Requirements;
        Assert.Equal(2, requirements.Count);
        Assert.Equal("Third\n\nThe parser exists now.", requirements[1].Message);
        Assert.Contains("Third works. It uses the parser.", requirements[1].Acceptance);
        // Nothing of that is a reason for another review.
        Assert.Null(tasks.NextReport());
        Assert.Equal(2, _runs.Count);
        _runs.Last().Finish(Done);
        Assert.Equal("Fourth", (await RunAsync(3)).Message);
        // Only one was left to look at.
        await UntilAsync(() => tasks.NextReport() != null);
        Assert.Contains(tasks.NextReport()!.Id, new[] { second });
    }

    [Fact]
    public async Task WithOneWaitingTaskACleanFinishWakesNobody()
    {
        await using var tasks = Tasks(Account("claude"));
        await Edit(tasks, "First");
        await Edit(tasks, "Second");
        (await RunAsync(1)).Finish(Done);
        AgentReport? report = null;
        await UntilAsync(() => (report = tasks.NextReport()) != null);
        Assert.True(report!.Say == "The work is done.", report.Text);
        Assert.Equal("Second", (await RunAsync(2)).Message);
    }

    [Fact]
    public async Task AReviewStillComesAfterARestartAndOnlyOnce()
    {
        await using (var tasks = Tasks(Account("claude")))
        {
            await Edit(tasks, "First");
            await Edit(tasks, "Second");
            await Edit(tasks, "Third");
            await Edit(tasks, "Fourth");
            (await RunAsync(1)).Finish(Open);
            var (_, _, details) = await Report(tasks);
            // The problem, the result and the review are one message.
            Assert.True(details.Prop("care").Bool("may_continue"));
            Assert.Contains("One test still fails", details.GetRawText());
            Assert.Equal(3, details.Prop("queue_review").Items("unstarted").Count());
        }
        await using var again = Tasks(Account("claude"));
        again.Start();
        var (report, _, same) = await Report(again);
        Assert.Equal(3, same.Prop("queue_review").Items("unstarted").Count());
        Read(again, report);
        Assert.Null(again.NextReport());
        Assert.Single(_runs);
    }
}

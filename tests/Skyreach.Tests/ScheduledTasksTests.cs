using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Scheduled runs as tasks like any other, and the tools for them.</summary>
public sealed partial class AgentTasksTests
{
    private readonly TestClock _clock = new(DateTimeOffset.UtcNow);

    private AgentTasks Scheduled(Codex codex)
    {
        var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state, _clock);
        tasks.Start();
        return tasks;
    }

    private object Sample(string late = "ask", string project = "", int grace = 30) => new
    {
        name = "Hourly review", instructions = "Review it", type = "interval", every_minutes = 60, project = project.Length > 0 ? project : _wow, app = project.Length > 0 ? null : "codex", grace_minutes = grace, late_policy = late
    };

    [Fact]
    public async Task ScheduledSideChatUsesTheAccountActiveAtRunTime()
    {
        File.WriteAllText(Path.Combine(_root.CreateSubdirectory(".codex-extra").FullName, "config.toml"), "");
        using var accounts = CodexAccounts.UseForTest(_root.FullName, Path.Combine(_root.FullName, ".codex"));
        var extra = new Codex(_wow) { Status = "completed", Answer = "Found it" };
        await using var tasks = new AgentTasks((account, _) => account.IsDefault ? throw new InvalidOperationException("Wrong account")
            : Task.FromResult<ICodexAppServer>(extra), _state, _clock);
        tasks.Start();
        await SaveAsync(tasks, Sample(project: "side"));
        tasks.ChatApp = "codex@extra";
        tasks.ChooseSide(tasks.ChatApp, new("tier:balanced", "low"));
        Tick(tasks, TimeSpan.FromMinutes(60));
        await UntilAsync(() => extra.Sent == "Review it");
        Assert.Equal("gpt-6.10-sol", extra.Called("thread/start")!.Value.Str("model"));
        Assert.Equal("codex@extra", Assert.Single(tasks.Snapshot()).App);
    }

    /// <summary>The next run goes to the new chat too, or every one of them would start another.</summary>
    [Fact]
    public async Task AScheduleFollowsItsTaskToTheNewChat()
    {
        var file = Path.Combine(_state, "rollout.jsonl");
        File.WriteAllText(file, JsonSerializer.Serialize(new { type = "event_msg", payload = new { type = "token_count", info = new { last_token_usage = new { total_tokens = 150_000 } } } }) + "\n");
        var codex = new Codex(_wow) { File = file, UsedDaysAgo = 1, ClientId = "earlier", Sent = "Before", Status = "completed" };
        await using var tasks = Scheduled(codex);
        var saved = await Call(tasks, ScheduleTools.Save, new { name = "Hourly review", instructions = "Review it", type = "interval", every_minutes = 60, chat = ChatId, grace_minutes = 30, late_policy = "ask" });
        Assert.False(saved.Error, saved.Text);
        var id = JsonSerializer.Deserialize<JsonElement>(saved.Text).Prop("schedule").Str("id");
        Assert.Equal(ChatId, tasks.Schedules.Find(id)!.Chat);
        Tick(tasks, TimeSpan.FromMinutes(60));
        await UntilAsync(() => codex.Sent == "Review it");
        Assert.Equal(NewId, codex.Called("thread/queue/add")!.Value.Str("threadId"));
        Assert.Contains("User: Before", codex.Whole);
        await ReportAsync(tasks);
        Assert.Equal(NewId, tasks.Schedules.Find(id)!.Chat);
    }

    private static async Task<string> SaveAsync(AgentTasks tasks, object args)
    {
        var saved = await Call(tasks, ScheduleTools.Save, args);
        Assert.False(saved.Error, saved.Text);
        return JsonSerializer.Deserialize<JsonElement>(saved.Text).Prop("schedule").Str("id");
    }

    private DueRun? Tick(AgentTasks tasks, TimeSpan time, bool free = true)
    {
        _clock.Now += time;
        DueRun? due = null;
        for (var i = 0; i < 4 && due == null; i++, _clock.Now += TimeSpan.FromSeconds(6)) due = tasks.CheckSchedules(true, free);
        return due;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var until = DateTime.UtcNow + Timeout; !done(); await Task.Delay(20))
            if (DateTime.UtcNow > until) throw new TimeoutException();
    }

    [Fact]
    public async Task AutomaticScheduleChecksFiveHourAllowanceOnEachRun()
    {
        var codex = new Codex(_wow);
        await using var tasks = Scheduled(codex);
        double left = 6;
        tasks.UsageLimits = new UsageLimits(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
        {
            ["codex"] = _ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, left, null), new("", 10080, 99, null)])
        }) { Now = () => _clock.Now.UtcDateTime };
        var id = await SaveAsync(tasks, Sample(project: _wow));
        Assert.True(tasks.Schedules.Find(id)!.IsAutomatic);
        Tick(tasks, TimeSpan.FromMinutes(60));
        await Until(() => tasks.Schedules.Find(id)!.Runs.Any(r => r.State == ScheduleRunState.Failed));
        Assert.Contains("6%", tasks.Schedules.Find(id)!.Runs.Last().Problem);
        left = 65;
        Tick(tasks, TimeSpan.FromMinutes(60));
        await ReportOrDeliveredAsync(codex);
        Assert.Contains("Review it", codex.Sent);
        Assert.True(tasks.Schedules.Find(id)!.IsAutomatic);
        Assert.Contains(tasks.Snapshot(), t => t.App == "codex" && t.Selection.Contains("65%"));
    }

    [Fact]
    public async Task AScheduledRunIsATaskLikeAnyOther()
    {
        var codex = new Codex(_wow);
        await using var tasks = Scheduled(codex);
        var id = await SaveAsync(tasks, Sample());
        Assert.Empty(tasks.Snapshot());
        Assert.Null(Tick(tasks, TimeSpan.FromMinutes(60)));
        await ReportOrDeliveredAsync(codex);
        Assert.Contains("Review it", codex.Sent);
        await Until(() => tasks.Snapshot() is [{ Stage: AgentTaskStage.Working }]);
        var view = Assert.Single(tasks.Snapshot());
        Assert.Equal((id, "Hourly review", "codex"), (view.Schedule, view.Summary, view.App));
        Assert.Equal("Review it", tasks.Read(view.Id)!.Request);
        Assert.Equal(ScheduleRunState.Running, tasks.Schedules.Find(id)!.Active!.State);

        codex.Status = "completed";
        var report = await ReportAsync(tasks);
        Assert.Contains("Scheduled task finished", report.Text);
        Assert.Contains(id, report.Text);
        Assert.True(AgentReport.Task(report.Text)!.IsScheduled);
        tasks.Reported(report.Id);
        Assert.Null(tasks.NextReport());
        view = Assert.Single(tasks.Snapshot());
        Assert.Equal((AgentTaskStage.Completed, id), (view.Stage, view.Schedule));
        Assert.Equal((ScheduleRunState.Completed, "All tests pass."), (tasks.Schedules.Find(id)!.Runs[^1].State, tasks.Schedules.Find(id)!.Runs[^1].Result));
        Assert.Single(codex.Calls, c => c.Method == "thread/queue/add");
    }

    [Fact]
    public async Task TheSameScheduleForAnotherAgentIsAnotherScheduleAndARepeatedOneIsNot()
    {
        var home = _root.CreateSubdirectory("accounts");
        foreach (var name in new[] { ".codex", ".codex-second" }) File.WriteAllText(Path.Combine(home.CreateSubdirectory(name).FullName, "config.toml"), "");
        using var accounts = CodexAccounts.UseForTest(home.FullName, Path.Combine(home.FullName, ".codex"));
        await using var tasks = Scheduled(new Codex(_wow));
        object For(string? app) => new { name = "Review", instructions = "Review it", type = "interval", every_minutes = 60, project = _wow, app, grace_minutes = 30, late_policy = "ask" };
        var first = await SaveAsync(tasks, For("codex"));
        var second = await SaveAsync(tasks, For("codex@second"));
        Assert.NotEqual(first, second);
        Assert.Equal((first, second), (await SaveAsync(tasks, For("codex")), await SaveAsync(tasks, For("codex@second"))));
        Assert.Contains(await SaveAsync(tasks, For(null)), new[] { first, second });
        Assert.Equal(["codex", "codex@second"], tasks.Schedules.All.Select(s => s.App).Order());
    }

    [Theory]
    [InlineData("attention", false)]
    [InlineData("waiting", true)]
    public async Task WhatAScheduledRunLeftOpenIsKnownAfterARestartBeforeItsReport(string word, bool waiting)
    {
        var codex = new Codex(_wow) { Answer = $"Checked.\nSKYREACH: {word} | One review failed." };
        string id;
        await using (var tasks = Scheduled(codex))
        {
            id = await SaveAsync(tasks, Sample());
            Tick(tasks, TimeSpan.FromMinutes(60));
            await ReportOrDeliveredAsync(codex);
            codex.Status = "completed";
            await ReportAsync(tasks);
            Assert.Equal("One review failed.", tasks.Schedules.Find(id)!.Runs[^1].Attention);
        }
        await using var later = Scheduled(codex);
        var shown = later.Snapshot().Single(t => t.Ended != null);
        Assert.Equal((AgentTaskStage.Unresolved, "One review failed.", waiting), (shown.Stage, shown.Attention, shown.Waiting));
        Assert.StartsWith("Scheduled task ended with something open", (await ReportAsync(later)).Text);
    }

    [Fact]
    public async Task ARunThatCannotStartHasACardAReportAndARetry()
    {
        var codex = new Codex(_wow) { Refuses = "thread/start" };
        await using var tasks = Scheduled(codex);
        var id = await SaveAsync(tasks, Sample());
        for (var i = 1; i <= TaskSchedules.FailuresToPause; i++)
        {
            Tick(tasks, TimeSpan.FromMinutes(60));
            var report = await ReportAsync(tasks);
            Assert.Contains("failed", report.Text);
            Assert.Equal(i == TaskSchedules.FailuresToPause, report.Text.Contains("\"paused_now\": \""));
            tasks.Reported(report.Id);
            Assert.Equal(i, tasks.Schedules.Find(id)!.Failures);
        }
        var failed = tasks.Snapshot()[0];
        Assert.Equal((AgentTaskStage.Failed, true, id), (failed.Stage, failed.CanRetry, failed.Schedule));
        codex.Refuses = null;
        Assert.True(await tasks.RetryAsync(failed.Id));
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Id == failed.Id);
        Tick(tasks, TimeSpan.Zero);
        await ReportOrDeliveredAsync(codex);
    }

    [Fact]
    public async Task ALateRunIsAskedAboutOnceAndAnswered()
    {
        var codex = new Codex(_wow);
        await using var tasks = Scheduled(codex);
        var id = await SaveAsync(tasks, Sample(grace: 5));
        Tick(tasks, TimeSpan.FromMinutes(100));
        var missed = Assert.Single(tasks.Snapshot());
        Assert.Equal((AgentTaskStage.Missed, id), (missed.Stage, missed.Schedule));
        Assert.Equal("Review it", tasks.Read(missed.Id)!.Request);
        var question = tasks.NextReport()!;
        Assert.Contains("run_schedule", question.Text);
        tasks.Reported(question.Id);
        Assert.Null(tasks.NextReport());
        // The turn that asks cannot answer for the user.
        Assert.True((await Call(tasks, ScheduleTools.Run, new { id, action = "run" }, maySend: false)).Error);
        Assert.False((await Call(tasks, ScheduleTools.Run, new { id, action = "run", model = "gpt-6-luna", effort = "high" })).Error);
        Assert.Equal(new ModelChoice("gpt-6-luna", "high"), tasks.Schedules.Find(id)!.Active!.Overrides);
        Assert.Equal(AgentTaskStage.Queued, Assert.Single(tasks.Snapshot()).Stage);
        Tick(tasks, TimeSpan.Zero);
        await ReportOrDeliveredAsync(codex);

        // The buttons in the list.
        codex.Status = "completed";
        tasks.Reported((await ReportAsync(tasks)).Id);
        Tick(tasks, TimeSpan.FromMinutes(60));
        missed = tasks.Snapshot().Single(t => t.Stage == AgentTaskStage.Missed);
        Assert.Null(tasks.AnswerLate(missed.Id, start: false));
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Stage == AgentTaskStage.Missed);
        Assert.Null(tasks.NextReport());
        Assert.Single(codex.Calls, c => c.Method == "thread/queue/add");
    }

    [Fact]
    public async Task ARunInTheMainChatIsATaskThatTheChatEnds()
    {
        await using var tasks = Scheduled(new Codex(_wow));
        var id = await SaveAsync(tasks, Sample(project: "main"));
        Assert.Null(Tick(tasks, TimeSpan.FromMinutes(60), free: false));
        var due = Tick(tasks, TimeSpan.Zero)!;
        var stopped = false;
        var task = tasks.BeginHere(due, "s", "Chat", () => stopped = true, () => "So far");
        var message = tasks.MessageHere(due, task);
        Assert.Contains("Review it", message);
        Assert.True(AgentReport.Task(message)!.IsHere);
        var view = Assert.Single(tasks.Snapshot());
        Assert.Equal((AgentTaskStage.Working, true, true, id), (view.Stage, view.CanStop, view.Here, view.Schedule));
        Assert.True(await tasks.StopTaskAsync(task));
        Assert.True(stopped);
        tasks.EndHere(task, "Stopped", "So far");
        // The first end counts, and the conversation has it already.
        tasks.EndHere(task, null, "Late");
        Assert.Null(tasks.NextReport());
        Assert.Equal((ScheduleRunState.Stopped, 0), (tasks.Schedules.Find(id)!.Runs[^1].State, tasks.Schedules.Find(id)!.Failures));
    }

    [Fact]
    public async Task ResultsFromBeforeARestartComeInOneSummary()
    {
        var before = AgentTasks.SummaryWait;
        AgentTasks.SummaryWait = TimeSpan.FromSeconds(5);
        try
        {
            var runs = new[] { "r1", "r2" };
            // Both had ended, and Skyreach was closed before its chat had them.
            var ended = runs.Select((r, i) => new TaskSchedule
            {
                Id = "s" + i, Name = "Job " + i, File = $"job-{i}.md", Instructions = "Do it", Kind = ScheduleKind.Interval, EveryMinutes = 600, GraceMinutes = 5, Project = _wow, App = "codex", Since = _clock.Now,
                Runs = [new(r, _clock.Now.AddHours(-1), ScheduleRunState.Completed) { Task = "t" + i, Ended = _clock.Now, Result = "Result " + i }]
            }).ToList();
            var options = new JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
            File.WriteAllText(Path.Combine(_state, "schedules.json"), JsonSerializer.Serialize(new { Version = 1, Schedules = ended }, options));
            File.WriteAllText(Path.Combine(_state, "agent-tasks.json"), JsonSerializer.Serialize(runs.Select((r, i) =>
                new AgentTasks.Saved("t" + i, ChatId, "client" + i, DateTime.UtcNow, false, Summary: "Job " + i, Folder: _wow, Message: "Do it", Scheduled: new("s" + i, r)))));
            await using var tasks = Scheduled(new Codex(_wow));
            var report = await ReportAsync(tasks);
            Assert.StartsWith("2 scheduled tasks ended", report.Text);
            Assert.Contains("Result 0", report.Text);
            Assert.Contains("Result 1", report.Text);
            tasks.Reported(report.Id);
            Assert.Null(tasks.NextReport());
        }
        finally { AgentTasks.SummaryWait = before; }
    }

    [Fact]
    public async Task ACloseDuringARunFollowsItInsteadOfSendingItAgain()
    {
        var codex = new Codex(_wow);
        string id;
        await using (var tasks = Scheduled(codex))
        {
            id = await SaveAsync(tasks, Sample());
            Tick(tasks, TimeSpan.FromMinutes(60));
            await Until(() => tasks.Snapshot() is [{ Stage: AgentTaskStage.Working }]);
        }
        codex.Status = "completed";
        await using var again = Scheduled(codex);
        var report = await ReportAsync(again);
        Assert.Contains("Scheduled task finished", report.Text);
        Assert.Equal(ScheduleRunState.Completed, again.Schedules.Find(id)!.Runs[^1].State);
        Assert.Single(codex.Calls, c => c.Method == "thread/queue/add");
    }

    [Fact]
    public async Task TheToolSavesAtOnceAndSaysEverythingItSaved()
    {
        await using var tasks = Scheduled(new Codex(_wow));
        var saved = await Call(tasks, ScheduleTools.Save, new
        {
            name = "PR review", instructions = "Review all open PRs", type = "weekly", time = "9:00", days = new[] { "mon", "fri" }, project = _wow, app = "codex", grace_minutes = 480, late_policy = "run", catch_up_hours = 48
        });
        var row = JsonSerializer.Deserialize<JsonElement>(saved.Text).Prop("schedule");
        Assert.Equal(("weekly", "09:00", "run", "Codex", _wow), (row.Str("type"), row.Str("time"), row.Str("late_policy"), row.Str("app"), row.Str("project")));
        Assert.Equal((480, 48), ((int)row.Num("grace_minutes")!, (int)row.Num("catch_up_hours")!));
        Assert.NotEqual("", row.Str("next_run"));
        Assert.EndsWith("pr-review.md", row.Str("instructions_file"));
        Assert.Contains("ask whether to change anything", saved.Text);

        // Only what is given changes.
        var id = row.Str("id");
        Assert.False((await Call(tasks, ScheduleTools.Save, new { id, time = "18:30", enabled = false })).Error);
        var changed = tasks.Schedules.Find(id)!;
        Assert.Equal((new TimeOnly(18, 30), true, 480, LatePolicy.Run, "Review all open PRs"), (changed.Time, changed.Paused, changed.GraceMinutes, changed.Late, changed.Instructions));
        Assert.Contains("pr-review.md", (await Call(tasks, ScheduleTools.List, new { }, maySend: false)).Text);
        Assert.False((await Call(tasks, ScheduleTools.Delete, new { id })).Error);
        Assert.Empty(tasks.Schedules.All);
    }

    [Theory]
    [InlineData("""{"name":"A","instructions":"B","type":"daily","project":"main"}""", "Missing: grace_minutes, late_policy, time")]
    [InlineData("""{"type":"after_start"}""", "Missing: name, instructions, project or chat")]
    [InlineData("""{"name":"A","instructions":"B","type":"interval","every_minutes":14,"project":"main","grace_minutes":5,"late_policy":"skip"}""", "from 15")]
    [InlineData("""{"name":"A","instructions":"B","type":"weekly","time":"09:00","days":["monday"],"project":"main","grace_minutes":5,"late_policy":"skip"}""", "days has to")]
    [InlineData("""{"name":"A","instructions":"B","type":"daily","time":"9 am","project":"main","grace_minutes":5,"late_policy":"skip"}""", "HH:mm")]
    [InlineData("""{"name":"A","instructions":"B","type":"daily","time":"09:00","project":"main","grace_minutes":120,"late_policy":"run","catch_up_hours":1}""", "shorter than grace_minutes")]
    [InlineData("""{"name":"A","instructions":"B","type":"after_start","project":"C:\\nowhere"}""", "")]
    [InlineData("""{"name":"A","instructions":"B","type":"after_start","project":"main","app":"codex"}""", "own agent")]
    [InlineData("""{"id":"nope","time":"09:00"}""", "Unknown id")]
    public async Task AWrongCallSavesNothingAndSaysWhy(string args, string why)
    {
        await using var tasks = Scheduled(new Codex(_wow));
        var answer = await tasks.CallAsync(ScheduleTools.Save, JsonSerializer.Deserialize<JsonElement>(args), true, default);
        Assert.True(answer.Error);
        Assert.Contains(why, answer.Text);
        Assert.Contains("Nothing was saved.", answer.Text);
        Assert.Empty(tasks.Schedules.All);
    }

    [Fact]
    public async Task AReportCannotTouchSchedulesAndTheSameCallMakesNoSecondOne()
    {
        await using var tasks = Scheduled(new Codex(_wow));
        Assert.True((await Call(tasks, ScheduleTools.Save, Sample(), maySend: false)).Error);
        Assert.Empty(tasks.Schedules.All);
        var id = await SaveAsync(tasks, Sample());
        Assert.Equal(id, await SaveAsync(tasks, Sample()));
        foreach (var (tool, args) in new (string, object)[] { (ScheduleTools.Save, new { id, instructions = "Other" }), (ScheduleTools.Delete, new { id }), (ScheduleTools.Run, new { id, action = "run" }) })
            Assert.True((await Call(tasks, tool, args, maySend: false)).Error);
        var only = Assert.Single(tasks.Schedules.All);
        Assert.Equal(("Review it", 0), (only.Instructions, only.Runs.Count));
    }
}

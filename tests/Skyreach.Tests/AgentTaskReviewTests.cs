using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed partial class AgentTasksTests
{
    private AgentTasks.Interrupted Reminder(string id, string? attention)
    {
        var start = DateTime.UtcNow.AddMinutes(-10);
        return new(id, AgentTasks.Codex, ChatId, start, start.AddMinutes(1), "completed", "", "Side chats", "", _wow,
            "", "Evaluation only. PetHeight failed.", null, Attention: attention);
    }

    [Fact]
    public async Task LegacyBuildAndPrsRequireEvidenceBeforeOnlyTheReleaseDecisionRemains()
    {
        Directory.CreateDirectory(_state);
        var build = Reminder("7432275c", "Waiting for the GitHub build.") with { Waiting = true, Written = BuildUrl };
        var prs = Reminder("ceeee8b2", "Wait for CI, resolve conflicts and merge PRs #21 and #22.");
        var release = Reminder("7ad30ae4", "Failed check. Decide whether to release.") with
        {
            Created = DateTime.UtcNow.AddMinutes(-3), EndedAt = DateTime.UtcNow.AddMinutes(-2),
            Summary = "Release", Written = "PRs #21 and #22 are mergeable."
        };
        File.WriteAllText(Path.Combine(_state, "interrupted-tasks.json"), JsonSerializer.Serialize(new[] { build, prs, release }));
        await using (var tasks = Tasks(new Codex(_wow)))
        {
            tasks.Start();
            Assert.Equal(3, tasks.Snapshot().Count);
        }
        var path = Path.Combine(_state, "task-reviews.local.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new object[] {
            new { build.App, build.Chat, Prior = build.Id, build.Attention, Settled = true },
            new { prs.App, prs.Chat, Prior = prs.Id, prs.Attention, Task = release.Id, release.Summary, Replaced = true }
        }));
        for (var i = 0; i < 2; i++)
        {
            await using var tasks = Tasks(new Codex(_wow));
            tasks.Start();
            var only = Assert.Single(tasks.Snapshot());
            Assert.Equal((release.Id, false, release.Attention), (only.Id, only.Waiting, only.Attention));
            Assert.Equal(prs.Id, Assert.Single(only.Continues));
            var open = Assert.Single(Parse(await Call(tasks, "task_status", new { list = "follow_ups" })).Items("tasks"));
            Assert.Equal((release.Id, true), (open.Str("id"), open.Str("owner") != "external"));
            Assert.Equal(new[] { build.Id, prs.Id }.Order(), Parse(await Call(tasks, "task_status", new { list = "ended" })).Items("tasks").Select(t => t.Str("id")).Order());
            File.Delete(path);
        }
    }
    [Theory]
    [InlineData("REPLACED", "attention", true)]
    [InlineData("", "attention", false)]
    [InlineData("REPLACED", "waiting", false)]
    public async Task OnlyAnExplicitTakeoverMovesTheTwoPrsToTheReleaseDecision(string review, string footer, bool replaced)
    {
        Directory.CreateDirectory(_state);
        var prior = Reminder("ceeee8b2", "PRs #21 and #22 need CI, conflict resolution and merge.");
        var login = Reminder("11112222", "Sign in to publish.") with { Created = DateTime.UtcNow.AddDays(-9), EndedAt = DateTime.UtcNow.AddDays(-8) };
        File.WriteAllText(Path.Combine(_state, "interrupted-tasks.json"), JsonSerializer.Serialize(new[] { prior, login }));
        var codex = new Codex(_wow);
        const string decision = "A failed check blocks release. Decide whether to proceed.";
        async Task Check(AgentTasks tasks)
        {
            var rows = Parse(await Call(tasks, "task_status", new { list = "follow_ups" })).Items("tasks").Concat(Parse(await Call(tasks, "task_status", new { list = "ended" })).Items("tasks")).ToList();
            Assert.Equal(replaced ? "" : prior.Attention, rows.Single(t => t.Str("id") == prior.Id).Str("attention"));
            Assert.Contains(rows, t => t.Str("attention") == decision);
            Assert.Contains(rows, t => t.Str("attention") == login.Attention);
            var shown = tasks.Snapshot();
            Assert.Equal(!replaced, shown.Any(t => t.Id == prior.Id));
            Assert.Contains(shown, t => t.Attention == decision && t.Waiting == (footer == "waiting"));
            Assert.Contains(shown, t => t.Attention == login.Attention && !t.Waiting);
            if (replaced) Assert.Contains(prior.Id, shown.Single(t => t.Attention == decision).Continues);
        }
        await using (var tasks = Tasks(codex))
        {
            tasks.Start();
            Assert.False((await Call(tasks, "send_task", new { chat = ChatId, message = "Prepare release", when = "now", summary = Asked })).Error);
            await UntilAsync(() => codex.Whole != null);
            var key = codex.Whole!.Split('\n').Single(l => l.StartsWith(prior.Id + "/")).Split(' ')[0];
            var marker = review.Length == 0 ? "" : $"SKYREACH-RESOLVED {key} | {review}\n";
            codex.Answer = $"PRs #21 and #22 merged.\n{marker}SKYREACH: {footer} | {decision}";
            codex.Status = "completed";
            tasks.Reported((await ReportAsync(tasks)).Id);
            await Check(tasks);
        }
        await using var again = Tasks(codex);
        again.Start();
        await Check(again);
    }

    private const string BuildUrl = "https://github.com/example/app/actions/runs/42";

    private sealed class BuildResponse(string status, string conclusion, long id) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("https://api.github.com/repos/example/app/actions/runs/42", request.RequestUri!.AbsoluteUri);
            Calls++;
            var json = JsonSerializer.Serialize(new { id, status, conclusion, html_url = BuildUrl });
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(json) });
        }
    }

    [Theory]
    [InlineData("completed", "success", 42, true)]
    [InlineData("completed", "failure", 42, false)]
    [InlineData("in_progress", "", 42, false)]
    [InlineData("completed", "success", 43, false)]
    public async Task OnlyTheExactSuccessfulPublicBuildClearsAWait(string status, string conclusion, long id, bool settled)
    {
        var response = new BuildResponse(status, conclusion, id);
        using var client = new HttpClient(response);
        var codex = new Codex(_wow) { Answer = $"Build started.\nSKYREACH-WAIT {BuildUrl}\nSKYREACH: waiting | Waiting for GitHub build." };
        string taskId;
        async Task Check(AgentTasks tasks)
        {
            var row = Parse(await Call(tasks, "task_status", new { id = taskId })).Items("tasks").Single();
            Assert.Equal(settled ? null : 1, Parse(await Call(tasks, "task_status", new { })).Prop("rest").Prop("follow_ups").Num("external"));
            Assert.Equal(!settled, row.TryGetProperty("attention", out _));
            Assert.Equal(!settled, row.TryGetProperty("waits_for_outside", out _));
            Assert.Equal(!settled, tasks.Snapshot().Any(t => t.Waiting));
            var old = new TaskReport(taskId, "completed", "", "", "", "", "", "", false) { Attention = "Waiting for GitHub build.", Waiting = true };
            Assert.Equal(settled, tasks.ReviewedReport(old).IsDone);
        }
        await using (var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state) { RunClient = client })
        {
            tasks.Start();
            Assert.False((await Call(tasks, "send_task", new { chat = ChatId, message = "Build", when = "now", summary = Asked })).Error);
            codex.Status = "completed";
            tasks.Reported(taskId = (await ReportAsync(tasks)).Id);
            Assert.Equal("Build started.", tasks.Read(taskId)!.Text);
            await tasks.CheckOutsideWaitsAsync();
            await tasks.CheckOutsideWaitsAsync();
            Assert.Equal(1, response.Calls);
            Assert.Equal(settled ? AgentTaskStage.Completed : AgentTaskStage.Unresolved, Assert.Single(tasks.Snapshot()).Stage);
            await Check(tasks);
        }
        await using var again = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state) { RunClient = client };
        again.Start();
        await Check(again);
    }
    [Theory]
    [InlineData("ALL", "done", null)]
    [InlineData("REMAINS PetHeight failed.", "done", "PetHeight failed.")]
    [InlineData("ALL", "waiting", "Evaluation only. PetHeight failed.")]
    [InlineData("ALL", "attention", "Evaluation only. PetHeight failed.")]
    [InlineData("ALL", "missing", "Evaluation only. PetHeight failed.")]
    [InlineData("ALL", "stale", "Evaluation only. PetHeight failed.")]
    [InlineData("ALL", "duplicate", "Evaluation only. PetHeight failed.")]
    [InlineData("REMAINS ", "done", "Evaluation only. PetHeight failed.")]
    public async Task UnlinkedCompletionRequiresAnExplicitCurrentReview(string resolution, string footer, string? expected)
    {
        Directory.CreateDirectory(_state);
        var prior = Reminder("d86dc812", "Evaluation only. PetHeight failed.");
        var rows = new[] { prior, Reminder("11112222", "License required"), Reminder("22223333", "CI") with { Waiting = true },
            Reminder("33334444", "Other chat") with { Chat = NewId }, Reminder("44445555", "Other account") with { App = "another" } };
        File.WriteAllText(Path.Combine(_state, "interrupted-tasks.json"), JsonSerializer.Serialize(rows));
        var codex = new Codex(_wow);
        await using (var tasks = Tasks(codex))
        {
            tasks.Start();
            var sent = await Call(tasks, "send_task", new { chat = ChatId, message = "Implement delegation", when = "now", summary = Asked });
            Assert.False(sent.Error, sent.Text);
            await UntilAsync(() => codex.Whole != null);
            var note = codex.Whole!;
            Assert.Contains(note.Split('\n'), l => l.StartsWith("22223333/") && l.EndsWith(" | waiting | CI"));
            // They are of the same project, and it says that they come from somewhere else.
            Assert.Contains(note.Split('\n'), l => l.StartsWith("33334444/") && l.EndsWith(" | attention | another chat, \"Side chats\": Other chat"));
            Assert.Contains(note.Split('\n'), l => l.StartsWith("44445555/") && l.Contains(" | another chat, "));
            var key = note.Split('\n').Single(l => l.StartsWith(prior.Id + "/")).Split(' ')[0];
            Assert.Contains(tasks.Snapshot(), t => t.Id == prior.Id && t.Attention == prior.Attention);
            var marker = $"SKYREACH-RESOLVED {key} | {resolution}\n";
            if (footer == "stale") marker = marker.Replace(key, key + "0");
            if (footer == "duplicate") marker += marker;
            codex.Answer = "Implemented.\n" + marker + (footer == "missing" ? "" :
                $"SKYREACH: {(footer is "duplicate" or "stale" ? "done" : footer)} | Implemented.");
            codex.Status = "completed";
            var report = await ReportAsync(tasks);
            tasks.Reported(report.Id);
            if (expected != prior.Attention) Assert.DoesNotContain("SKYREACH-RESOLVED", tasks.Read(report.Id)!.Text);
            Assert.Equal(expected, tasks.Snapshot().SingleOrDefault(t => t.Id == prior.Id)?.Attention);
        }
        await using var again = Tasks(codex);
        again.Start();
        Assert.Equal(expected, again.Snapshot().SingleOrDefault(t => t.Id == prior.Id)?.Attention);
        foreach (var other in rows.Skip(1))
            Assert.Contains(again.Snapshot(), t => t.Id == other.Id && t.Attention == other.Attention && t.Waiting == other.Waiting);
    }

    [Fact]
    public async Task FinishedWorkWithARestartNoteIsToldOnceAndLeavesNothingOpen()
    {
        const string say = "Fixed and committed. Restart the app to use it.";
        var codex = new Codex(_wow) { Answer = "Fixed in abc1234. Restart the app to load it.\nSKYREACH: done | " + say };
        await using var tasks = Tasks(codex);
        tasks.Start();
        Assert.False((await Call(tasks, "send_task", new { chat = ChatId, message = "Fix", when = "now", summary = Asked })).Error);
        codex.Status = "completed";
        var report = await ReportAsync(tasks);
        Assert.Equal(say, report.Say);
        tasks.Reported(report.Id);
        Assert.Null(tasks.NextReport());
        var shown = Assert.Single(tasks.Snapshot());
        Assert.Equal((AgentTaskStage.Completed, ""), (shown.Stage, shown.Attention));
        Assert.Contains("Restart the app", tasks.Read(report.Id)!.Text);
    }

    [Theory]
    [InlineData("Two tests fail.")]
    [InlineData("Should I delete the old records?")]
    public async Task AFailureOrADecisionStaysOpenAlsoAfterARestart(string open)
    {
        var codex = new Codex(_wow) { Answer = "Changed.\nSKYREACH: attention | " + open };
        await using (var tasks = Tasks(codex))
        {
            tasks.Start();
            Assert.False((await Call(tasks, "send_task", new { chat = ChatId, message = "Fix", when = "now", summary = Asked })).Error);
            codex.Status = "completed";
            tasks.Reported((await ReportAsync(tasks)).Id);
        }
        await using var again = Tasks(codex);
        again.Start();
        var shown = Assert.Single(again.Snapshot());
        Assert.Equal((AgentTaskStage.Unresolved, open, false), (shown.Stage, shown.Attention, shown.Waiting));
    }

    [Theory]
    [InlineData("REPLACED", "waiting | Resubmitted, in review.", true)]
    [InlineData("REPLACED", "attention | The review refused it.", true)]
    [InlineData("ALL", "done | The review passed.", true)]
    [InlineData("", "waiting | Another video is in review.", false)]
    [InlineData("", "done | Changed something else.", false)]
    [InlineData("ALL", "waiting | In review.", false)]
    [InlineData("REPLACED", "done | Sent.", false)]
    [InlineData("REPLACED", "attention |", false)]
    [InlineData("REMAINS Merge it.", "done | Built.", false)]
    public async Task AWaitingReminderEndsOnlyWhenALaterResultNamesIt(string resolution, string footer, bool closed)
    {
        Directory.CreateDirectory(_state);
        // Two things wait in the same chat, and only one of them is named.
        var video = Reminder("9df1822a", "Video in review") with { Waiting = true };
        var build = Reminder("58698227", "Build runs") with { Waiting = true };
        File.WriteAllText(Path.Combine(_state, "interrupted-tasks.json"), JsonSerializer.Serialize(new[] { video, build }));
        var codex = new Codex(_wow);
        string id;
        void Check(AgentTasks tasks)
        {
            var shown = tasks.Snapshot();
            Assert.Contains(shown, t => t.Id == build.Id && t is { Waiting: true, Attention: "Build runs" });
            Assert.Equal(!closed, shown.Any(t => t.Id == video.Id && t is { Waiting: true, Attention: "Video in review" }));
            if (!footer.StartsWith("done")) Assert.Contains(shown, t => t.Id == id && t.Stage == AgentTaskStage.Unresolved);
            // What the earlier one answered can still be read.
            if (closed) Assert.Contains(video.Written, Assert.Single(tasks.Read(id)!.Earlier).Text);
        }
        await using (var tasks = Tasks(codex))
        {
            tasks.Start();
            Assert.False((await Call(tasks, "send_task", new { chat = ChatId, message = "Go on", when = "now", summary = Asked })).Error);
            await UntilAsync(() => codex.Whole != null);
            var key = codex.Whole!.Split('\n').Single(l => l.StartsWith(video.Id + "/")).Split(' ')[0];
            codex.Answer = "Sent.\n" + (resolution.Length > 0 ? $"SKYREACH-RESOLVED {key} | {resolution}\n" : "") + "SKYREACH: " + footer;
            codex.Status = "completed";
            var report = await ReportAsync(tasks);
            tasks.Reported(id = report.Id);
            if (closed) Assert.Equal("Sent.", tasks.Read(id)!.Text);
            Check(tasks);
        }
        await using var again = Tasks(codex);
        again.Start();
        Check(again);
    }

    [Fact]
    public async Task ReviewedRecordsCloseAtTheNextStartAndAllOthersStay()
    {
        Directory.CreateDirectory(_state);
        var finished = Reminder("08ca5e1b", "Committed. Restart to use it.");
        var merged = Reminder("58698227", "CI runs, then merge.") with { Waiting = true };
        var first = Reminder("9df1822a", "Video in review") with { Waiting = true };
        var second = Reminder("78326c85", "Resubmitted, in review") with { Waiting = true, Created = DateTime.UtcNow.AddMinutes(-3), EndedAt = DateTime.UtcNow.AddMinutes(-2) };
        var failed = Reminder("d86dc812", "PetHeight failed.");
        var changed = Reminder("11112222", "License required");
        File.WriteAllText(Path.Combine(_state, "interrupted-tasks.json"), JsonSerializer.Serialize(new[] { finished, merged, first, second, failed, changed }));
        object Settled(AgentTasks.Interrupted row, string? attention = null) => new { row.Chat, row.App, Prior = row.Id, Attention = attention ?? row.Attention, Settled = true };
        var path = Path.Combine(_state, "task-reviews.local.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new[] {
            Settled(finished), Settled(merged), Settled(changed, "Something else"),
            new { second.Chat, second.App, Task = second.Id, Prior = first.Id, second.Summary, first.Attention, Replaced = true }
        }));
        for (var i = 0; i < 2; i++)
        {
            await using var tasks = Tasks(new Codex(_wow));
            tasks.Start();
            Assert.Equal([changed.Id, second.Id, failed.Id], tasks.Snapshot().Select(t => t.Id).Order());
            Assert.Equal([first.Id], tasks.Snapshot().Single(t => t.Id == second.Id).Continues);
            Assert.Contains(finished.Written, tasks.Read(finished.Id)!.Text);
            // The repair is kept in the history itself.
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("verified")]
    [InlineData("no review")]
    [InlineData("changed")]
    [InlineData("conflict")]
    [InlineData("unconfirmed")]
    [InlineData("no done")]
    [InlineData("wrong order")]
    public async Task HistoricalPartialReviewNeedsTheExactPairAndSurvivesWithoutTheReviewFile(string evidence)
    {
        Directory.CreateDirectory(_state);
        var prior = Reminder("d86dc812", "Evaluation only. PetHeight failed.");
        var next = Reminder("132a1d66", null) with { Done = evidence != "no done", Summary = "Implement delegation",
            Created = evidence == "wrong order" ? prior.Created : DateTime.UtcNow.AddMinutes(-2), EndedAt = DateTime.UtcNow.AddMinutes(-1),
            Written = "", Delivery = evidence == "unconfirmed" ? Delivery.Unconfirmed : Delivery.Active };
        File.WriteAllText(Path.Combine(_state, "interrupted-tasks.json"), JsonSerializer.Serialize(new[] { next, prior }));
        var review = new { next.Chat, next.App, Task = next.Id, Prior = prior.Id, next.Summary,
            Attention = evidence == "changed" ? "Evaluation only" : prior.Attention, Remaining = "PetHeight failed." };
        var path = Path.Combine(_state, "task-reviews.local.json");
        if (evidence != "no review")
            File.WriteAllText(path, JsonSerializer.Serialize(evidence == "conflict" ? new[] { review, review with { Remaining = "Other" } } : new[] { review }));
        for (var i = 0; i < 2; i++)
        {
            await using var tasks = Tasks(new Codex(_wow));
            tasks.Start();
            var open = Assert.Single(tasks.Snapshot());
            Assert.Equal(prior.Id, open.Id);
            Assert.Equal(evidence == "verified" ? review.Remaining : prior.Attention, open.Attention);
            Assert.Contains("Evaluation only", tasks.Read(prior.Id)!.Text);
            File.Delete(path);
        }
    }
}

using System.Net;
using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Reminders that are settled somewhere else than in the chat they came from. None of these ever closed by itself up to v0.6.1.</summary>
public sealed partial class AgentTasksTests
{
    private const string Silence = "Playback failed. Long texts end in silence. Decide whether to change the service.";

    private void Save(params AgentTasks.Interrupted[] rows)
    {
        Directory.CreateDirectory(_state);
        File.WriteAllText(Path.Combine(_state, "interrupted-tasks.json"), JsonSerializer.Serialize(rows));
    }

    /// <summary>A chat that is long and has rested, so the next message goes to a new one.</summary>
    private Codex Rested()
    {
        Directory.CreateDirectory(_state);
        var file = Path.Combine(_state, "rollout.jsonl");
        File.WriteAllText(file, JsonSerializer.Serialize(new { type = "event_msg", payload = new { type = "token_count", info = new { last_token_usage = new { total_tokens = 150_000 } } } }) + "\n");
        return new Codex(_wow) { File = file, UsedDaysAgo = 1, ClientId = "earlier", Sent = "Before", Status = "completed" };
    }

    private static string KeyOf(Codex codex, string id) => codex.Whole!.Split('\n').Single(l => l.StartsWith(id + "/")).Split(' ')[0];
    private static JsonElement Row(ToolResult status, string id) => Parse(status).Items("tasks").Single(t => t.Str("id") == id);

    /// <summary>The list, the attention in task_status and what the conversation shows of the old report have to agree.</summary>
    private static async Task CheckAsync(AgentTasks tasks, AgentTasks.Interrupted prior, bool open)
    {
        var row = Row((await Call(tasks, "task_status", new { id = prior.Id })), prior.Id);
        // A task that goes on with it has the card, and tells there what is still open.
        if (row.Str("taken_over_by") is { Length: > 0 } card)
        {
            Assert.DoesNotContain(tasks.Snapshot(), t => t.Id == prior.Id);
            Assert.Equal(open, tasks.Snapshot().Any(t => t.Id == card && t.Stage == AgentTaskStage.Unresolved && t.Attention.Contains(prior.Attention!)));
        }
        else Assert.Equal(open, tasks.Snapshot().Any(t => t.Id == prior.Id && t.Stage == AgentTaskStage.Unresolved && t.Attention == prior.Attention && t.Waiting == prior.Waiting));
        Assert.Equal(open ? prior.Attention : "", row.Str("attention"));
        Assert.Equal(open ? "" : prior.Attention, row.Prop("settled").Str("reminder"));
        var told = new TaskReport(prior.Id, "completed", "", "", "", "", "", "", false) { Attention = prior.Attention, Waiting = prior.Waiting };
        Assert.Equal(open, tasks.ReviewedReport(told).IsUnresolved);
        // What it answered stays readable either way.
        Assert.Contains(prior.Written, tasks.Read(prior.Id)!.Text);
    }

    /// <summary>0cd3aaea, 2bc4b792 and 9131989f: the link was explicit, but the work had moved to a new chat.</summary>
    [Theory]
    [InlineData("done", true)]
    [InlineData("not done", true)]
    [InlineData("unrelated chat", true)]
    public async Task AContinuationThatMovedToANewChatNeedsAcceptanceEvidenceAfterRestart(string evidence, bool open)
    {
        var prior = Reminder("0cd3aaea", Silence);
        var time = DateTime.UtcNow;
        var test = Reminder("2bc4b792", null) with { Chat = NewId, OldChat = evidence == "unrelated chat" ? null : ChatId, Created = time.AddMinutes(-8), EndedAt = time.AddMinutes(-7), Done = false, ResumesAction = prior.Id, ResolvedBy = "9131989f" };
        var applied = Reminder("9131989f", null) with { Chat = NewId, Created = time.AddMinutes(-6), EndedAt = time.AddMinutes(-5), Done = evidence != "not done", Continues = test.Id };
        var other = Reminder("6f18b668", "Release failed.") with { Waiting = true };
        Save(prior, test, applied, other);
        for (var start = 0; start < 2; start++)
        {
            await using var tasks = Tasks(new Codex(_wow));
            tasks.Start();
            await CheckAsync(tasks, prior, open);
            await CheckAsync(tasks, other, true);
            if (!open) Assert.Equal(applied.Id, Row((await Call(tasks, "task_status", new { id = prior.Id })), prior.Id).Prop("settled").Str("by"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHandoverKeepsTheLinkAndTheKeysOfTheOldChat(bool continues)
    {
        var codex = Rested();
        var prior = Reminder("0cd3aaea", Silence);
        Save(prior);
        codex.Replies = whole => $"Applied.\nSKYREACH-RESOLVED {whole.Split('\n').Single(l => l.StartsWith(prior.Id + "/")).Split(' ')[0]} | ALL | Confirmed audio tail.\nSKYREACH: done | Long texts are complete.";
        await using (var tasks = Tasks(codex))
        {
            tasks.Start();
            Assert.False((await Call(tasks, "send_task", new { chat = ChatId, message = "Apply it", when = "now", summary = Asked, continues = continues ? prior.Id : "" })).Error);
            await UntilAsync(() => codex.Sent == "Apply it");
            Assert.Equal(NewId, codex.Called("thread/queue/add")!.Value.Str("threadId"));
            Assert.Contains(prior.Id + "/", codex.Whole!);
            tasks.Reported((await ReportAsync(tasks)).Id);
            await CheckAsync(tasks, prior, false);
        }
        await using var again = Tasks(new Codex(_wow));
        again.Start();
        await CheckAsync(again, prior, false);
    }

    /// <summary>Each of these names the reminder of another chat with its key. Only a clear result with its own evidence closes it.</summary>
    [Theory]
    [InlineData("ALL | xcodebuild -license check returned 0.", "done", false)]
    [InlineData("REPLACED | The new build waits for the same review.", "attention", true)]
    [InlineData("ALL", "done", true)]
    [InlineData("ALL | ", "done", true)]
    [InlineData("ALL | <evidence>", "done", true)]
    [InlineData("ALL | xcodebuild -license check returned 0.", "attention", true)]
    [InlineData("ALL | xcodebuild -license check returned 0.", "waiting", true)]
    [InlineData("ALL | xcodebuild -license check returned 0.", "missing", true)]
    [InlineData("", "done", true)]
    public async Task AnotherChatSettlesAReminderOnlyWithItsKeyAndEvidence(string review, string footer, bool open)
    {
        var prior = Reminder("02abc010", "Build failed. Accept the Xcode license.");
        var alike = prior with { Id = "11112222" };
        var elsewhere = prior with { Id = "33334444", Folder = _state };
        var scheduled = prior with { Id = "55556666", Scheduled = new("s", "r") };
        Save(prior, alike, elsewhere, scheduled);
        var codex = new Codex(_wow);
        await using (var tasks = Tasks(codex))
        {
            tasks.Start();
            Assert.False((await Call(tasks, "send_task", new { project = _wow, app = "codex", message = "Build it", when = "now", summary = Asked, dispatch = "immediate" })).Error);
            await UntilAsync(() => codex.Sent == "Build it");
            Assert.Contains("| attention | another chat, \"Side chats\": Build failed. Accept the Xcode license.", codex.Whole);
            Assert.DoesNotContain("33334444/", codex.Whole);
            Assert.DoesNotContain("55556666/", codex.Whole);
            codex.Answer = "Built. The Xcode license is accepted." + (review.Length == 0 ? "" : $"\nSKYREACH-RESOLVED {KeyOf(codex, prior.Id)} | {review}") + (footer == "missing" ? "" : $"\nSKYREACH: {footer} | Built.");
            codex.Status = "completed";
            var report = await ReportAsync(tasks);
            tasks.Reported(report.Id);
            await CheckAsync(tasks, prior, open);
            // It is no part of the other work, so neither its name nor its tokens go there.
            Assert.Empty(Row(await Call(tasks, AgentTools.Status, new { id = report.Id }), report.Id).Str("continues"));
        }
        await using var again = Tasks(codex);
        again.Start();
        await CheckAsync(again, prior, open);
        await CheckAsync(again, alike, true);
        await CheckAsync(again, elsewhere, true);
        if (!open) Assert.Equal(review.Split(" | ")[1], Row((await Call(again, "task_status", new { id = prior.Id })), prior.Id).Prop("settled").Str("evidence"));
    }

    /// <summary>02abc010 and 62829507: the reminder came up while the task that settled it already ran.</summary>
    [Fact]
    public async Task AReminderThatCameUpMeanwhileIsShownToTheChatWhichClosesItWithTheFinishedTask()
    {
        var connections = new System.Collections.Concurrent.ConcurrentQueue<Codex>();
        const string license = "Build failed. Accept the Xcode license.", evidence = "Task built the iOS app, which needs the license.";
        string open, build;
        await using (var tasks = Many(connections))
        {
            build = Id(await Call(tasks, "send_task", new { project = _wow, app = "codex", message = "Build it", when = "now", summary = Asked, work = "read", dispatch = "immediate" }));
            await UntilAsync(() => connections.Any(c => c.Sent == "Build it"));
            open = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "Set it up", when = "now", summary = Asked }));
            await UntilAsync(() => connections.Any(c => c.Sent == "Set it up"));
            var (first, second) = (connections.Single(c => c.Sent == "Set it up"), connections.Single(c => c.Sent == "Build it"));
            Assert.DoesNotContain(open + "/", second.Whole);
            (first.Answer, first.Status) = ("Set up.\nSKYREACH: attention | " + license, "completed");
            tasks.Reported((await ReportAsync(tasks)).Id);

            object Settle(string by = "", string reminder = license, string proof = evidence) => new { id = open, reminder, evidence = proof, verified_by = by };
            // It has not ended, so it proves nothing.
            Assert.True((await Call(tasks, AgentTools.Settle, Settle(build), maySend: false)).Error);
            (second.Answer, second.Status) = ("Built the iOS app.\nSKYREACH: done | Built.", "completed");
            var report = await ReportAsync(tasks);
            Assert.Equal(build, report.Id);
            // Skyreach would have told a simple result itself, and nobody had looked at the reminder.
            Assert.Null(report.Say);
            Assert.Contains("open_reminders", report.Text);
            Assert.Contains(license, report.Text);
            Assert.Contains(tasks.Snapshot(), t => t.Id == open && t.Attention == license);

            // In a report turn only the finished task counts, not a claim. The reminder has to be the present one.
            Assert.Contains("verified_by", (await Call(tasks, AgentTools.Settle, Settle(), maySend: false)).Text);
            Assert.True((await Call(tasks, AgentTools.Settle, Settle(open), maySend: false)).Error);
            Assert.True((await Call(tasks, AgentTools.Settle, Settle("00000000"), maySend: false)).Error);
            Assert.Contains(license, (await Call(tasks, AgentTools.Settle, Settle(build, "Accept it."), maySend: false)).Text);
            Assert.True((await Call(tasks, AgentTools.Settle, Settle(build, proof: ""), maySend: false)).Error);
            Assert.Contains(tasks.Snapshot(), t => t.Id == open && t.Stage == AgentTaskStage.Unresolved);

            var closed = await Call(tasks, AgentTools.Settle, Settle(build), maySend: false);
            Assert.False(closed.Error, closed.Text);
            Assert.True((await Call(tasks, AgentTools.Settle, Settle(build))).Error);
            tasks.Reported(report.Id);
            Assert.DoesNotContain(tasks.Snapshot(), t => t.Stage == AgentTaskStage.Unresolved);
        }
        await using var again = Tasks(new Codex(_wow));
        again.Start();
        Assert.Equal(build, Assert.Single(again.Snapshot()).Id);
        var settled = Row((await Call(again, "task_status", new { id = open })), open).Prop("settled");
        Assert.Equal((license, build, evidence), (settled.Str("reminder"), settled.Str("by"), settled.Str("evidence")));
        Assert.Contains("Set up.", again.Read(open)!.Text);
    }

    [Fact]
    public async Task OnTheUsersRequestTheChatClosesAReminderThatItCheckedItself()
    {
        var prior = Reminder("58698227", "Merge failed.") with { Waiting = true };
        Save(prior, Reminder("8982e760", "Both uploads failed."));
        await using (var tasks = Tasks(new Codex(_wow)))
        {
            tasks.Start();
            var closed = await Call(tasks, AgentTools.Settle, new { id = prior.Id, reminder = prior.Attention, evidence = "PRs 142 to 145 and 147 are merged." });
            Assert.False(closed.Error, closed.Text);
            await CheckAsync(tasks, prior, false);
        }
        await using var again = Tasks(new Codex(_wow));
        again.Start();
        await CheckAsync(again, prior, false);
        Assert.Equal("8982e760", Assert.Single(again.Snapshot()).Id);
    }

    /// <summary>"Let me go on when the build has passed" was refused as new work, so nothing linked the two.</summary>
    [Theory]
    [InlineData("done | Released.", false)]
    [InlineData("waiting | The release build failed.", false)]
    [InlineData("attention | The release build was rejected.", false)]
    [InlineData("", true)]
    public async Task WorkCanGoOnAfterAnOutsideWait(string footer, bool open)
    {
        var prior = Reminder("6f18b668", "Release failed.") with { Waiting = true };
        Save(prior);
        var codex = new Codex(_wow);
        await using (var tasks = Tasks(codex))
        {
            tasks.Start();
            var sent = await Call(tasks, "send_task", new { chat = ChatId, message = "Release it", when = "now", summary = Asked, continues = prior.Id });
            Assert.False(sent.Error, sent.Text);
            await UntilAsync(() => codex.Sent == "Release it");
            // Another chat cannot settle it at the same time.
            Assert.True((await Call(tasks, AgentTools.Settle, new { id = prior.Id, reminder = prior.Attention, evidence = "Released." })).Error);
            var outcome = footer.StartsWith("done") ? "ALL" : "REPLACED";
            codex.Answer = "Tagged." + (footer.Length > 0 ? $"\nSKYREACH-RESOLVED {KeyOf(codex, prior.Id)} | {outcome} | Release run checked.\nSKYREACH: " + footer : "");
            codex.Status = "completed";
            tasks.Reported((await ReportAsync(tasks)).Id);
            await CheckAsync(tasks, prior, open);
        }
        await using var again = Tasks(codex);
        again.Start();
        await CheckAsync(again, prior, open);
        Assert.Equal(footer.StartsWith("done") ? 0 : 1, again.Snapshot().Count(t => t.Stage == AgentTaskStage.Unresolved));
    }

    private sealed class PublicGitHub(Dictionary<string, object> pages) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(pages.TryGetValue(request.RequestUri!.AbsoluteUri, out var page)
                ? new HttpResponseMessage { Content = new StringContent(JsonSerializer.Serialize(page)) } : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    /// <summary>f1698d14, 85d69f38 and 58ec89b2 waited for a release with its files and for more than one run, which one run could not settle.</summary>
    [Theory]
    [InlineData("all", true)]
    [InlineData("no release", false)]
    [InlineData("draft", false)]
    [InlineData("file missing", false, 4, 3)]
    [InlineData("file uploading", false, 4, 3, 1)]
    [InlineData("extra unfinished file", true, 4, 4, 1)]
    [InlineData("extra uploaded files", true, 1, 2, 1)]
    [InlineData("none uploaded", false, 1, 0, 1)]
    [InlineData("largest minimum", true, 99, 99, 1)]
    [InlineData("no minimum, still uploading", false, null, 4, 1)]
    [InlineData("no minimum, all uploaded", true, null, 4)]
    [InlineData("no minimum, no assets", true, null, 0)]
    [InlineData("not merged", false)]
    [InlineData("run cancelled", false)]
    [InlineData("other target", false)]
    [InlineData("in the text", false)]
    public async Task AWaitEndsWhenEveryNamedPublicResultIsThere(string state, bool settled, int? minimum = 4, int uploaded = 4, int unfinished = 0)
    {
        const string repo = "https://github.com/example/app", api = "https://api.github.com/repos/example/app";
        var files = Enumerable.Range(0, uploaded + unfinished).Select(i => new { name = "f" + i, state = i < unfinished ? "starter" : "uploaded" });
        var release = "/releases/tag/v0.6.1" + (minimum == null ? "" : $" | {minimum}");
        var pages = new Dictionary<string, object>
        {
            [api + "/actions/runs/42"] = new { id = 42, status = "completed", conclusion = "success", html_url = repo + "/actions/runs/42" },
            [api + "/actions/runs/43"] = new { id = 43, status = "completed", conclusion = state == "run cancelled" ? "cancelled" : "success", html_url = repo + "/actions/runs/43" },
            [api + "/pulls/7"] = new { number = 7, state = "closed", merged = state != "not merged", html_url = repo + "/pull/7" },
            [api + "/releases/tags/v0.6.1"] = new { tag_name = "v0.6.1", draft = state == "draft", published_at = "2026-12-28T03:55:47Z", html_url = repo + "/releases/tag/v0.6.1", assets = files }
        };
        if (state == "no release") pages.Remove(api + "/releases/tags/v0.6.1");
        using var client = new HttpClient(new PublicGitHub(pages));
        var targets = $"SKYREACH-WAIT {repo}/actions/runs/42\nSKYREACH-WAIT {repo}/actions/runs/43\nSKYREACH-WAIT {repo}/pull/7\nSKYREACH-WAIT {repo}{release}\n";
        // One that cannot be checked leaves the whole wait open, and so does a line that is no part of the footer.
        if (state == "other target") targets += "SKYREACH-WAIT https://example.com/mirror\n";
        if (state == "in the text") targets = $"SKYREACH-WAIT {repo}/actions/runs/42\nThen check the files.\n" + targets;
        var codex = new Codex(_wow) { Answer = "Tagged.\n" + targets + "SKYREACH: waiting | The release is being built." };
        string id;
        await using (var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state) { RunClient = client })
        {
            tasks.Start();
            Assert.False((await Call(tasks, "send_task", new { chat = ChatId, message = "Release", when = "now", summary = Asked })).Error);
            codex.Status = "completed";
            tasks.Reported(id = (await ReportAsync(tasks)).Id);
        }
        // The targets survive a restart, and the check at the start uses them.
        await using (var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state) { RunClient = client })
        {
            tasks.Start();
            await tasks.CheckOutsideWaitsAsync();
            if (settled) await UntilAsync(() => tasks.Read(id)!.Text.Contains("GitHub:"));
            Assert.Empty(tasks.Snapshot());
        }
        await using var again = Tasks(codex);
        again.Start();
        Assert.Empty(again.Snapshot());
        var row = Row(await Call(again, "task_status", new { id }), id);
        Assert.False(row.TryGetProperty("settled", out _));
        Assert.Equal(settled, row.Items("audit").Any(h => h.Str("Kind") == "observed" && h.Str("Evidence").Contains(release)));
    }

    /// <summary>It is older than all that is kept of finished work. Forgotten, its report in the conversation would look unresolved again.</summary>
    [Fact]
    public async Task ASettledReminderIsRememberedLongerThanOtherFinishedWork()
    {
        var old = DateTime.UtcNow.AddDays(-9);
        var prior = Reminder("9df1822a", "Review failed.") with { Waiting = true, Created = old, EndedAt = old.AddMinutes(1) };
        var later = Enumerable.Range(0, 25).Select(i => Reminder($"{i:d8}", null) with { Done = true, Created = DateTime.UtcNow.AddMinutes(i - 60), EndedAt = DateTime.UtcNow.AddMinutes(i - 59) });
        Save([prior, .. later]);
        await using (var tasks = Tasks(new Codex(_wow)))
        {
            tasks.Start();
            Assert.False((await Call(tasks, AgentTools.Settle, new { id = prior.Id, reminder = prior.Attention, evidence = "Public." })).Error);
        }
        for (var start = 0; start < 2; start++)
        {
            await using var tasks = Tasks(new Codex(_wow));
            tasks.Start();
            await CheckAsync(tasks, prior, false);
            Assert.Equal(10, tasks.Snapshot().Count);
            Assert.All(tasks.Snapshot(), t => Assert.Equal(AgentTaskStage.Completed, t.Stage));
        }
    }

    /// <summary>The ten reminders of 2026-12-28 as they were saved, with the reviewed file that closes eight of them.</summary>
    [Fact]
    public async Task TheReviewedReminderFileClosesEightAndLeavesTheTwoThatAreNotDone()
    {
        int minute = -60;
        AgentTasks.Interrupted Next(string id, string? attention, string chat, bool waiting = true) =>
            Reminder(id, attention) with { Chat = chat, Waiting = waiting && attention != null, Summary = "Task " + id, Created = DateTime.UtcNow.AddMinutes(minute += 2), EndedAt = DateTime.UtcNow.AddMinutes(minute + 1) };
        var first = Next("9df1822a", "Review failed.", "video");
        var again = Next("78326c85", "Submitted again, in review.", "video");
        var merges = Next("58698227", "CI runs, then merge.", "manager");
        var manager = Next("f1698d14", "0.1.65 is being built.", "release");
        var six = Next("85d69f38", "v0.6.0 is being built.", "skyreach");
        var negative = Next("6f18b668", "v0.1.66 release failed.", "catch-up");
        var sixOne = Next("58ec89b2", "v0.6.1 is being published.", "skyreach-2");
        var upload = Next("8982e760", "Both uploads failed.", "upload", waiting: false);
        var license = Next("02abc010", "Build failed. Accept the Xcode license.", "mac", waiting: false);
        var silence = Next("0cd3aaea", Silence, "mac", waiting: false);
        var built = Next("62829507", null, "ios") with { App = "antigravity", Done = true };
        var applied = Next("9131989f", null, "mac-2") with { Done = true };
        var rows = new[] { first, again, merges, manager, six, negative, sixOne, upload, license, silence, built, applied };
        Save(rows);
        object Settled(AgentTasks.Interrupted row, string evidence, string? by = null) => new { row.Chat, row.App, Prior = row.Id, row.Attention, Settled = true, By = by, Evidence = evidence };
        var path = Path.Combine(_state, "task-reviews.local.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new[] {
            new { again.Chat, again.App, Task = again.Id, Prior = first.Id, again.Summary, first.Attention, Replaced = true },
            Settled(again, "Public with the new title."), Settled(merges, "Merged."), Settled(manager, "Six files."), Settled(six, "Four files."), Settled(sixOne, "Four files and both mirror runs."),
            Settled(license, "License check returned 0.", built.Id), Settled(silence, "Commit cb53617.", applied.Id),
            // A task that is still open, or that nobody knows, settles nothing.
            Settled(upload, "Uploaded.", negative.Id), Settled(negative, "Released.", "00000000")
        }));
        for (var start = 0; start < 2; start++)
        {
            await using var tasks = Tasks(new Codex(_wow));
            tasks.Start();
            Assert.Equal([negative.Id, upload.Id], tasks.Snapshot().Where(t => t.Stage == AgentTaskStage.Unresolved).Select(t => t.Id).Order());
            Assert.Equal([negative.Id, upload.Id], Parse(await Call(tasks, "task_status", new { list = "follow_ups" })).Items("tasks").Select(t => t.Str("id")).Order());
            foreach (var row in rows.Where(r => r.Attention != null)) await CheckAsync(tasks, row, row == negative || row == upload);
            Assert.Equal(built.Id, Row((await Call(tasks, "task_status", new { id = license.Id })), license.Id).Prop("settled").Str("by"));
            // The result is kept in the history itself.
            File.Delete(path);
        }
    }
}

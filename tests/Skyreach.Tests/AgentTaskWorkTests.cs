using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed partial class AgentTasksTests
{
    [Theory]
    [InlineData("Investigation needs implementation.\nSKYREACH: incomplete | Not finished.")]
    [InlineData("Investigation needs implementation.\nSKYREACH-ITEM agent | Implement it\nSKYREACH: attention | Not finished.")]
    public async Task NoNewEngineeringBacklogOrFalseSuccess(string answer)
    {
        var codex = new Codex(_wow) { Answer = answer };
        await using var tasks = Tasks(codex);
        tasks.Start();
        var id = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "Build", when = "now", summary = Asked }));
        codex.Status = "completed";
        var report = await ReportAsync(tasks);
        Assert.True(AgentReport.Task(report.Text) is { IsIncomplete: true, IsDone: false, Work: null });
        tasks.Reported(report.Id);
        Assert.Empty(tasks.Snapshot());
        Assert.Empty(Parse(await Call(tasks, "task_status", new { list = "follow_ups" })).Items("tasks"));
        Assert.StartsWith("Investigation needs implementation.", tasks.Read(id)!.Text);
    }

    [Fact]
    public async Task LegacySnapshotSurvivesUpgradeAndCombinesOnlyReviewedOutcomes()
    {
        // Synthetic examples, not an import or a list of IDs known to the application.
        const string ids = "6f18b668 8982e760 5aa0310c a8cca6f0 1624d497 64df8e7a 65a8febb 5d812d4a cdb21e91 50c2a1a4 f9ad2b9c c9a3237d b4c5d857 d26274d8 8b570bdc 035ba066 3dc1800e";
        Save(ids.Split(' ').Select(id => id switch
        {
            "6f18b668" => Reminder(id, "Publish and verify files failed") with { Waiting = true },
            "5aa0310c" => Reminder(id, "Check mirror failed") with { Waiting = true, Chat = NewId, App = "claude" },
            "d26274d8" => Reminder(id, "Authenticate failed"),
            _ => Reminder(id, "Same title, unverified work failed")
        }).ToArray());
        await using (var tasks = Tasks(new Codex(_wow)))
        {
            tasks.Start();
            Assert.Equal(17, tasks.Snapshot().Count);
            Assert.Equal(15, tasks.Snapshot().Count(t => t.Work!.Owner == "review"));
            var merge = new { id = "6f18b668", reminder = "Publish and verify files failed", revision = "0", combine_into = "5aa0310c", target_revision = "0", evidence = "Same repository, release tag and commit." };
            Assert.True((await Call(tasks, AgentTools.Settle, merge with { target_revision = "1" })).Error);
            Assert.False((await Call(tasks, AgentTools.Settle, merge)).Error);
            Assert.False((await Call(tasks, AgentTools.Settle, new { id = "d26274d8", reminder = "Authenticate failed", owner = "user", criteria = "1", revision = "0", evidence = "Account sign-in required." })).Error);
        }
        await using var again = Tasks(new Codex(_wow));
        again.Start();
        Assert.Equal(16, again.Snapshot().Count);
        Assert.Equal("d26274d8", Assert.Single(again.Snapshot(), t => t.Work!.Owner == "user").Id);
        var work = again.Snapshot().Single(t => t.Id == "5aa0310c").Work!;
        Assert.Equal(["Check mirror failed", "Publish and verify files failed"], work.Criteria.Select(c => c.Text));
        var status = await Call(again, "task_status", new { id = "6f18b668" });
        Assert.Equal("5aa0310c", Row(status, "6f18b668").Prop("settled").Str("by"));
        Assert.Contains("transferred", status.Text);
    }

    [Fact]
    public async Task InstallingDoesNotProveRecordingAndAStaleAcceptanceCannotClearIt()
    {
        string id;
        var codex = new Codex(_wow) { Answer = "Built.\nSKYREACH-ITEM user | Install failed\nSKYREACH-ITEM user | Test recording failed\nSKYREACH: attention | Install and record." };
        await using (var tasks = Tasks(codex))
        {
            tasks.Start();
            id = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "Build", when = "now", summary = Asked }));
            codex.Status = "completed";
            tasks.Reported((await ReportAsync(tasks)).Id);
            Assert.Equal("user", Assert.Single(tasks.Snapshot()).Work!.Owner);
            Assert.Equal("Built.", tasks.Read(id)!.Text);
        }

        codex = new Codex(_wow);
        await using (var tasks = Tasks(codex))
        {
            tasks.Start();
            var sent = await Call(tasks, "send_task", new { chat = ChatId, message = "Install", when = "now", summary = Asked, continues = id });
            await UntilAsync(() => codex.Whole != null);
            await UntilAsync(() => tasks.Snapshot().Count == 1);
            Assert.Equal((Id(sent), "• Install failed\n• Test recording failed"), (tasks.Snapshot().Single().Id, tasks.Snapshot().Single().StillOpen));
            codex.Answer = $"Installed.\nSKYREACH-RESOLVED {KeyOf(codex, id)} | MET 1 | Verified installation receipt.\nSKYREACH: done | Installed.";
            codex.Status = "completed";
            tasks.Reported((await ReportAsync(tasks)).Id);
        }
        await using var after = Tasks(new Codex(_wow));
        after.Start();
        var item = Assert.Single(after.Snapshot());
        Assert.Equal("2. Test recording failed", item.Attention);
        Assert.Equal("user", item.Work!.Owner);
        var status = await Call(after, "task_status", new { id });
        Assert.Contains("Verified installation receipt", status.Text);
        Assert.Equal("2", Row(status, id).Prop("work").Str("revision"));
        var verified = new { id, criteria = "2", revision = "2", reminder = item.Attention, evidence = "Verified captured audio." };
        Assert.True((await Call(after, AgentTools.Settle, verified with { revision = "1" })).Error);
        Assert.True((await Call(after, AgentTools.Settle, verified with { criteria = "1,2" })).Error);
        Assert.False((await Call(after, AgentTools.Settle, verified)).Error);
        Assert.Equal(AgentTaskStage.Completed, Assert.Single(after.Snapshot()).Stage);
    }

    [Fact]
    public async Task MultipleReviewsCanLeaveIndependentWorkAndNewAttention()
    {
        var upload = Reminder("8982e760", "Fix browser and upload failed");
        var investigation = Reminder("8b570bdc", "Investigate repetition failed") with { Chat = NewId, App = "claude" };
        Save(upload, investigation);
        var codex = new Codex(_wow);
        await using var tasks = Tasks(codex);
        tasks.Start();
        await Call(tasks, "send_task", new { chat = ChatId, message = "Check", when = "now", summary = Asked });
        await UntilAsync(() => codex.Whole != null);
        codex.Answer = $"""
            Reviewed.
            SKYREACH-ITEM user | Provide missing diagnostics failed
            SKYREACH-RESOLVED {KeyOf(codex, upload.Id)} | REMAINS Upload failed | Verified browser launch.
            SKYREACH-RESOLVED {KeyOf(codex, investigation.Id)} | REPLACED | Checked one request against playback logs.
            SKYREACH: attention | Diagnostics left.
            """;
        codex.Status = "completed";
        tasks.Reported((await ReportAsync(tasks)).Id);
        Assert.Equal(2, tasks.Snapshot().Count(t => t.Work != null));
        Assert.Contains(tasks.Snapshot(), t => t.Id == upload.Id && t.Attention == "Upload failed");
        Assert.Contains(tasks.Snapshot(), t => t.Work?.Owner == "user");
        await CheckAsync(tasks, investigation, false);
    }

    [Fact]
    public async Task ARealFailureSurvivesAlongsidePassiveChecksWithoutAnyQueue()
    {
        var codex = new Codex(_wow) { Answer = """
            Ran tests.
            SKYREACH-ITEM user | Try the phone
            SKYREACH-ITEM agent | Packaging failed
            SKYREACH-ITEM external | Wait for release
            SKYREACH-ITEM optional | Check pictures
            SKYREACH: attention | Packaging failed.
            """ };
        await using var tasks = Tasks(codex);
        tasks.Start();
        var id = Id(await Call(tasks, "send_task", new { chat = ChatId, message = "Package", when = "now", summary = Asked }));
        codex.Status = "completed";
        var report = await ReportAsync(tasks);
        tasks.Reported(report.Id);
        Assert.DoesNotContain("Try the phone", report.Text);
        var row = Assert.Single(tasks.Snapshot());
        Assert.True(row.RequiresAttention);
        Assert.Equal(new WorkCriterion(2, "agent", "Packaging failed"), Assert.Single(row.Work!.Criteria));
        Assert.Contains("Try the phone", tasks.Read(id)!.Text);
        Assert.DoesNotContain("Wait for release", tasks.News(true) ?? "");
        Assert.False((await Call(tasks, AgentTools.Settle, new { id, reminder = row.Attention, criteria = "2",
            revision = row.Work.Revision.ToString(), evidence = "Successful package build" })).Error);
        Assert.Empty(Parse(await Call(tasks, AgentTools.Status, new { list = "follow_ups" })).Items("tasks"));
    }

    [Fact]
    public async Task PublicCheckAcceptsOnlyItsOwnCriterion()
    {
        using var client = new HttpClient(new PublicGitHub(new()
        {
            ["https://api.github.com/repos/example/app/actions/runs/42"] =
                new { id = 42, status = "completed", conclusion = "success", html_url = BuildUrl }
        }));
        var codex = new Codex(_wow) { Answer = $"Published.\nSKYREACH-ITEM external | Build failed | {BuildUrl}\nSKYREACH-ITEM external | Mirror failed\nSKYREACH: waiting | Build and mirror." };
        await using var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state) { RunClient = client };
        tasks.Start();
        await Call(tasks, "send_task", new { chat = ChatId, message = "Release", when = "now", summary = Asked });
        codex.Status = "completed";
        tasks.Reported((await ReportAsync(tasks)).Id);
        await tasks.CheckOutsideWaitsAsync();
        var result = Assert.Single(tasks.Snapshot());
        Assert.Equal("2. Mirror failed", result.Attention);
        Assert.True(result.Waiting);
    }

    [Fact]
    public async Task ANewAgentMustVerifyTheActualCriterionAfterHandoff()
    {
        var prior = Reminder("3dc1800e", "1. Fix label test failed") with
        {
            App = "claude", Chat = NewId, Work = new(1, [new(1, "user", "Fix label test failed")], [])
        };
        Save(prior);
        var codex = new Codex(_wow);
        await using var tasks = Tasks(codex);
        tasks.Start();
        var sent = await Call(tasks, "send_task", new { app = "codex", project = _wow, message = "Verify", when = "now", summary = Asked, continues = prior.Id });
        Assert.False(sent.Error, sent.Text);
        await UntilAsync(() => codex.Whole != null);
        await UntilAsync(() => tasks.Snapshot().All(t => t.Id != prior.Id));
        Assert.Equal(Id(sent), Row(await Call(tasks, "task_status", new { id = prior.Id }), prior.Id).Str("taken_over_by"));
        Assert.Contains("Fix label test failed", tasks.Snapshot().Single(t => t.Id == Id(sent)).StillOpen);
        codex.Answer = $"Verified.\nSKYREACH-RESOLVED {KeyOf(codex, prior.Id)} | MET 1 | 52634c3 label test passed.\nSKYREACH: done | Verified.";
        codex.Status = "completed";
        tasks.Reported((await ReportAsync(tasks)).Id);
        await CheckAsync(tasks, prior, false);
        Assert.Contains("52634c3", (await Call(tasks, "task_status", new { id = prior.Id })).Text);
    }

    [Theory]
    [InlineData("Blocked.\nSKYREACH-ITEM user | Login failed\nSKYREACH: done | Built.", "user")]
    [InlineData("Investigation complete.\nSKYREACH: done | Findings reported.", null)]
    [InlineData("Built.\nSKYREACH-ITEM optional | Try on device\nSKYREACH: done | Built.", null)]
    [InlineData("Blocked.\nSKYREACH-ITEM unknown | Check\nSKYREACH: attention | Check failed.", "review")]
    public async Task InvestigationAndOptionalChecksAreNotRequestsForAction(string answer, string? owner)
    {
        var codex = new Codex(_wow) { Answer = answer };
        await using var tasks = Tasks(codex);
        tasks.Start();
        await Call(tasks, "send_task", new { chat = ChatId, message = "Investigate", when = "now", summary = Asked });
        codex.Status = "completed";
        tasks.Reported((await ReportAsync(tasks)).Id);
        Assert.Equal(owner, Assert.Single(tasks.Snapshot()).Work?.Owner);
    }
}

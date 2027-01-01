using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Passive checks stay readable without being offered as open work.</summary>
public sealed class TaskArchiveTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-archive-");
    private readonly HandClock _clock = new(DateTimeOffset.UtcNow);
    public void Dispose() => _root.Delete(recursive: true);

    private string Project => _root.CreateSubdirectory("project").FullName;
    private string History => Path.Combine(_root.CreateSubdirectory("state").FullName, "interrupted-tasks.json");

    /// <summary>A completed task whose agent named these checks, each as "owner: text".</summary>
    private AgentTasks.Interrupted Ended(string id, double days, params string[] checks)
    {
        WorkCriterion[] open = [.. checks.Select((c, i) => new WorkCriterion(i + 1, c.Split(": ")[0], c.Split(": ")[1]))];
        var at = _clock.Utc.AddDays(-days);
        return new(id, "claude", "chat-" + id, at.AddHours(-1), at, "completed", "", "Task " + id, "Chat " + id, Project, "Request of " + id, "Result of " + id, null, Done: open.All(c => c.Owner == "optional"),
            Attention: open.Length == 0 ? null : string.Join("\n", open.Select(c => $"{c.Number}. {c.Text}")), Waiting: open.Length > 0 && open.All(c => c.Owner == "external"), Work: open.Length == 0 ? null : new(1, open, []));
    }

    private AgentTasks Start(params AgentTasks.Interrupted[] history)
    {
        if (history.Length > 0) File.WriteAllText(History, JsonSerializer.Serialize(history));
        var tasks = new AgentTasks((_, _) => throw new InvalidOperationException("No Codex here."), Path.GetDirectoryName(History)!, _clock);
        tasks.Start();
        return tasks;
    }

    private static async Task<JsonElement> StatusAsync(AgentTasks tasks, object args)
    {
        var result = await tasks.CallAsync(AgentTools.Status, JsonSerializer.SerializeToElement(args), true, default);
        Assert.False(result.Error, result.Text);
        return JsonSerializer.Deserialize<JsonElement>(result.Text);
    }

    private static async Task<string[]> IdsAsync(AgentTasks tasks, object args) => [.. (await StatusAsync(tasks, args)).Items("tasks").Select(t => t.Str("id"))];

    [Theory]
    [InlineData("Verify on the phone after release", false)]
    [InlineData("Wait for the release so future work can proceed", false)]
    [InlineData("Verify failure diagnosis after release", false)]
    [InlineData("Check whether it crashes", false)]
    [InlineData("No errors, 0 failures", false)]
    [InlineData("验证设备上是否崩溃", false)]
    [InlineData("以下需求仍待验证：错误处理", false)]
    [InlineData("Build failed", true)]
    [InlineData("Push denied", true)]
    [InlineData("No errors in tests, deployment failed", true)]
    [InlineData("测试未通过", true)]
    public async Task LegacyReportsNeedAnOutstandingFailureWithoutAQueuedDependency(string note, bool active)
    {
        await using var tasks = Start(Ended("legacy", 3) with { Done = false, Attention = note });
        Assert.Equal(active, tasks.Snapshot().Any(t => t.Id == "legacy" && t.RequiresAttention));
        var row = Assert.Single((await StatusAsync(tasks, new { id = "legacy" })).Items("tasks"));
        Assert.False(row.TryGetProperty("settled", out _));
        Assert.Equal(active, row.TryGetProperty("attention", out _));
        if (!active) Assert.Null(tasks.News(true));
    }

    [Fact]
    public async Task OldConversationOnlyReportsPreserveNotesWithoutRestoringPassiveWork()
    {
        await using var tasks = Start();
        var report = new TaskReport("gone", "completed", "", "", "", "", "Built", "", false)
            { Attention = "Waiting for release", Waiting = true };
        var reviewed = tasks.ReviewedReport(report);
        Assert.Contains("Waiting for release", reviewed.Result);
        Assert.True(reviewed.IsIncomplete && !reviewed.IsDone && !reviewed.IsUnresolved);
        Assert.True(tasks.ReviewedReport(report with { Attention = "Build failed" }).IsUnresolved);
    }

    [Fact]
    public async Task OnlyActiveOwnersRemainAndDisplayOrderCannotSettleAnotherCriterion()
    {
        var mixed = Ended("mixed", 1, "agent: Finish implementation", "user: Login failed", "external: Upload failed", "user: Audio failed");
        await using var tasks = Start(mixed, Ended("passive", 1, "agent: Write code"));
        var row = Assert.Single(tasks.Snapshot());
        Assert.Equal([2, 3, 4], row.Work!.Criteria.Select(c => c.Number));
        Assert.Equal(["mixed"], await IdsAsync(tasks, new { list = "follow_ups" }));
        var status = Assert.Single((await StatusAsync(tasks, new { id = "passive" })).Items("tasks"));
        Assert.Equal(("incomplete", "Result of passive"), (status.Str("state"), status.Str("result")));
        Assert.False(status.TryGetProperty("settled", out _));
        Assert.DoesNotContain("Write code", tasks.News(true) ?? "");
        var report = tasks.ReviewedReport(new("passive", "completed", "", "", "", "", "Result", "", false) { Attention = "Write code" });
        Assert.True(report.IsIncomplete && !report.IsDone && !report.IsUnresolved);
        var args = new { id = mixed.Id, reminder = row.Attention, criteria = "1", revision = row.Work.Revision.ToString(), evidence = "Signed in" };
        Assert.True((await tasks.CallAsync(AgentTools.Settle, JsonSerializer.SerializeToElement(args), true, default)).Error);
        Assert.False((await tasks.CallAsync(AgentTools.Settle, JsonSerializer.SerializeToElement(args with { criteria = "2" }), true, default)).Error);
        Assert.Equal([3, 4], Assert.Single(tasks.Snapshot()).Work!.Criteria.Select(c => c.Number));
    }

    [Fact]
    public async Task ReviewedPhoneChecksStayInHistoryWithoutReopeningAcrossContinuations()
    {
        var consent = Ended("first", 3, "user: 决定是否允许安装 1234abc 并在安装后测试");
        var first = Ended("second", 2, "user: Foreground", "user: Lock screen", "user: Home screen") with
        {
            Chat = consent.Chat, ResumesAction = consent.Id, Message = "明确同意安装 1234abc", Written = "已覆盖安装 1234abc"
        };
        var last = Ended("third", 1, "user: Foreground again", "user: Lock screen", "user: Home screen") with
        {
            Chat = consent.Chat, ResumesAction = first.Id
        };
        AgentTasks.Interrupted Reviewed(AgentTasks.Interrupted row) => row with
        {
            Attention = "2. Lock screen\n3. Home screen",
            Work = new(2, row.Work!.Open[1..], [new(_clock.Utc, "review", "partial", row.Work.Open, "Foreground verified")])
        };
        var tasks = Start(consent, Reviewed(first), Reviewed(last));
        for (int round = 0; round < 2; round++)
        {
            Assert.Empty(tasks.Snapshot());
            Assert.Empty(await IdsAsync(tasks, new { list = "follow_ups" }));
            Assert.Null(tasks.News(true));
            foreach (var id in new[] { consent.Id, first.Id, last.Id })
            {
                var status = Assert.Single((await StatusAsync(tasks, new { id })).Items("tasks"));
                Assert.False(status.TryGetProperty("settled", out _));
                Assert.Equal("incomplete", status.Str("state"));
                if (id == consent.Id) continue;
                Assert.Contains("Foreground verified", status.GetRawText());
                Assert.Contains("Lock screen", tasks.Read(id)!.Text);
                Assert.Contains("Home screen", tasks.Read(id)!.Text);
            }
            await tasks.DisposeAsync();
            tasks = Start();
        }
        await tasks.DisposeAsync();
    }

    [Fact]
    public async Task VerifiedChecksAreNotReopenedByAContinuationAndUnrelatedDecisionsSurvive()
    {
        var first = Ended("first", 2, "user: Choose account failed", "user: Lock screen failed", "user: Home screen failed");
        var last = Ended("last", 1, "user: Lock screen failed", "user: Home screen failed", "user: Choose color failed") with
        {
            Chat = first.Chat, ResumesAction = first.Id
        };
        first = first with { Work = new(2, [first.Work!.Open[0], first.Work.Open[2]], [new(_clock.Utc, "review", "partial", first.Work.Open, "Recorded")]) };
        await using var tasks = Start(first, last, Ended("different", 1, "user: Lock screen failed"));
        var rows = tasks.Snapshot();
        Assert.DoesNotContain(rows, r => r.Id == first.Id);
        Assert.Equal(["Home screen failed", "Choose color failed", "Choose account failed"], rows.Single(r => r.Id == last.Id).Work!.Criteria.Select(c => c.Text));
        Assert.Equal("Lock screen failed", Assert.Single(rows.Single(r => r.Id == "different").Work!.Criteria).Text);
    }

    [Fact]
    public async Task PassiveWorkRetiresImmediatelyAndActualErrorsStayAcrossRestartsRegardlessOfOwner()
    {
        var tasks = Start(Ended("old", 40, "optional: Try the blue button", "optional: Compare the pictures"),
            Ended("user", 60, "user: Verify on device"), Ended("outside", 60, "external: Wait for release"),
            Ended("legacy", 60) with { Attention = "Something is open" },
            Ended("mixed", 60, "agent: Import failed", "optional: Look at the icon", "external: Wait for release", "user: Login failed"),
            Ended("optional", 10, "optional: App crashed"), Ended("agent", 2, "agent: Finish the parser"));
        for (int round = 0; round < 3; round++)
        {
            Assert.Equal(["mixed", "optional"], (await IdsAsync(tasks, new { list = "follow_ups" })).Order());
            Assert.Equal(["mixed", "optional"], (await StatusAsync(tasks, new { })).Items("need_decision").Select(t => t.Str("id")).Order());
            Assert.Equal([1, 4], tasks.Snapshot().Single(t => t.Id == "mixed").Work!.Criteria.Select(c => c.Number));
            Assert.Equal(["old"], await IdsAsync(tasks, new { search = "blue BUTTON" }));
            var old = Assert.Single((await StatusAsync(tasks, new { id = "old" })).Items("tasks"));
            Assert.Equal(("Result of old", "Request of old"), (old.Str("result"), old.Str("task")));
            Assert.False(old.TryGetProperty("settled", out _));
            Assert.False(old.TryGetProperty("attention", out _));
            Assert.Equal("retired", Assert.Single(old.Items("audit")).Str("Kind"));
            Assert.Contains("Try the blue button", tasks.Read("old")!.Text);
            Assert.DoesNotContain("Wait for release", tasks.News(true) ?? "");
            Assert.True((await tasks.CallAsync(AgentTools.Settle, JsonSerializer.SerializeToElement(new
                { id = "agent", reminder = "1. Finish the parser", evidence = "Commit abc", criteria = "1", revision = "1" }), true, default)).Error);
            await tasks.DisposeAsync();
            _clock.Advance(TimeSpan.FromDays(90));
            tasks = Start();
        }
        await tasks.DisposeAsync();
    }

    [Fact]
    public async Task ManyOpenPointsComeInPartsAndNoneIsLost()
    {
        await using var tasks = Start([.. Enumerable.Range(1, 12).Select(i => Ended($"task{i:00}", i / 10.0, $"agent: Check number {i:00} failed", "optional: Test on device"))]);
        List<int> sizes = [];
        HashSet<string> seen = [];
        while (tasks.News(true) is { } news)
        {
            var found = System.Text.RegularExpressions.Regex.Matches(news, @"Check number \d+").Select(m => m.Value).ToList();
            Assert.DoesNotContain("Test on device", news);
            sizes.Add(found.Count);
            Assert.All(found, text => Assert.True(seen.Add(text), text));
            tasks.NewsTold();
        }
        Assert.Equal([5, 5, 2], sizes);
    }

    [Fact]
    public async Task WhatEndedCanBeReadInFullAndNothingArchivedOrOpenIsLostAfterRestarts()
    {
        // What went on with the archived check failed, and more has failed since than the history keeps otherwise. The old check makes Skyreach write the history again.
        WorkCriterion check = new(1, "optional", "Compare the colors");
        var archived = Ended("archived", 5) with { Work = new(2, [], [new(_clock.Utc.AddDays(-4), "archived", "archived", [check], null)]) };
        var tasks = Start([Ended("open", 2, "user: Parser failed"), archived, Ended("again", 1.9) with { Ended = "failed", Problem = "It broke", Continues = "archived" }, Ended("done", 1), Ended("old", 8, "optional: Try the blue button"),
            .. Enumerable.Range(0, 25).Select(i => Ended("failed" + i, 1 - i * 0.01) with { Ended = "failed", Problem = "It broke" })]);
        for (var round = 0; round < 3; round++)
        {
            Assert.Equal(["open"], await IdsAsync(tasks, new { list = "follow_ups" }));
            Assert.Equal("1. Parser failed", Assert.Single((await StatusAsync(tasks, new { id = "open" })).Items("tasks")).Str("attention"));
            Assert.Equal(["archived"], (await IdsAsync(tasks, new { list = "archived" })).Order());
            var open = Assert.Single((await StatusAsync(tasks, new { id = "open" })).Items("tasks"));
            Assert.Equal(("Request of open", "Result of open"), (open.Str("task"), open.Str("result")));
            // Recent results remain readable across restarts.
            Assert.Equal(["done"], await IdsAsync(tasks, new { search = "task DONE", list = "ended" }));
            var done = Assert.Single((await StatusAsync(tasks, new { id = "done" })).Items("tasks"));
            Assert.Equal(("chat-done", "Result of done", false), (done.Str("chat_id"), done.Str("result"), done.Str("texts").Contains(AgentTools.ReadChat)));
            await tasks.DisposeAsync();
            tasks = Start();
        }
        await tasks.DisposeAsync();
    }

    [Fact]
    public async Task ADraftIsNotABlockedQueuedTaskAndAnIndependentErrorCanStillBeSettled()
    {
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(History)!, "agent-tasks.json"), JsonSerializer.Serialize(new[]
        {
            new AgentTasks.Saved("later", "", "", _clock.Utc, false, "claude", Summary: "Later", Folder: Project, Message: "Later", IsDraft: true,
                Development: new(Project, 1, "main", false))
        }));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(History)!, "task-status.json"), """{ "Needs": { "later": "needed" } }""");
        await using var tasks = Start(Ended("needed", 30, "user: Try it first"), Ended("mixed", 30, "user: Import failed", "optional: Look at the icon"), Ended("fix", 1));
        Assert.Equal(["mixed"], (await IdsAsync(tasks, new { list = "follow_ups" })).Order());
        Assert.Empty(await IdsAsync(tasks, new { list = "archived" }));

        // What a list tells is enough to find it, and the id brings what settle_task asks for.
        var mixed = Assert.Single((await StatusAsync(tasks, new { id = "mixed" })).Items("tasks"));
        var settled = await tasks.CallAsync(AgentTools.Settle, JsonSerializer.SerializeToElement(new
        {
            id = "mixed", reminder = mixed.Str("attention"), evidence = "Commit abc and its tests", verified_by = "fix", criteria = "1", revision = mixed.Prop("work").Str("revision")
        }), true, default);
        Assert.False(settled.Error, settled.Text);
        mixed = Assert.Single((await StatusAsync(tasks, new { id = "mixed" })).Items("tasks"));
        Assert.Equal("fix", mixed.Prop("settled").Str("by"));
        // The optional one was not a part of that.
        Assert.Contains("Look at the icon", tasks.Read("mixed")!.Text);
    }
}

using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Optional checks leave the open work a week after their task ended. Nothing else does, and nothing counts as verified because of its age.</summary>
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

    [Fact]
    public async Task TheAgentJudgesEachOpenPointOnceAndNothingIsSettledByThat()
    {
        var tasks = Start(Ended("optional", 1, "optional: Try it on a real phone", "optional: Look at the icon"), Ended("agent", 2, "agent: Finish the parser"), Ended("legacy", 3) with { Attention = "Something is open" },
            Ended("outside", 4, "external: Wait for the store"), Ended("mixed", 5, "user: Choose a color", "optional: Compare the pictures"), Ended("user", 6, "user: Pick a name"), Ended("old", 8, "optional: Try the blue button"), Ended("done", 1));
        static string[] Offered(string? news) => news?.Contains("left these points open") != true ? [] : [.. JsonSerializer.Deserialize<JsonElement>(news[news.IndexOf("\n[", StringComparison.Ordinal)..])
            .EnumerateArray().SelectMany(t => t.Items("open").Select(p => $"{t.Str("task_id")} {p.Num("number")} {p.Str("owner")}"))];
        // Only with a message of the user, who can be reminded then and whose message allows the work.
        Assert.Empty(Offered(tasks.News(fromUser: false)));
        var news = tasks.News(fromUser: true)!;
        // Work first. The user's own decisions are in the list, and what is archived is over.
        Assert.Equal(["agent 1 agent", "legacy 1 review", "outside 1 external", "optional 1 optional", "optional 2 optional", "mixed 2 optional"], Offered(news));
        Assert.Contains("Try it on a real phone", news);
        Assert.Contains("only what evidence shows", news);
        // Not told until the message has arrived.
        Assert.Equal(6, Offered(tasks.News(true)).Length);
        tasks.NewsTold();
        Assert.Empty(Offered(tasks.News(true)));

        await tasks.DisposeAsync();
        await using var again = Start();
        Assert.Empty(Offered(again.News(true)));
        // Judging settles nothing.
        Assert.Equal(["agent", "legacy", "mixed", "optional", "outside", "user"], (await IdsAsync(again, new { list = "follow_ups" })).Order());
        var optional = Assert.Single((await StatusAsync(again, new { id = "optional" })).Items("tasks"));
        Assert.Equal(("1", 2, 0), (optional.Prop("work").Str("revision"), optional.Prop("work").Items("criteria").Count(), optional.Items("audit").Count()));
        // The agent closes a point only with its number, its revision and evidence.
        Assert.True((await again.CallAsync(AgentTools.Settle, JsonSerializer.SerializeToElement(new { id = "agent", reminder = "1. Finish the parser", evidence = "", criteria = "1", revision = "1" }), true, default)).Error);
        var settled = await again.CallAsync(AgentTools.Settle, JsonSerializer.SerializeToElement(new { id = "agent", reminder = "1. Finish the parser", evidence = "Commit abc, ParserTests pass", criteria = "1", revision = "1" }), true, default);
        Assert.False(settled.Error, settled.Text);
        Assert.DoesNotContain("agent", await IdsAsync(again, new { list = "follow_ups" }));
    }

    [Fact]
    public async Task ManyOpenPointsComeInPartsAndNoneIsLost()
    {
        await using var tasks = Start([.. Enumerable.Range(1, 12).Select(i => Ended($"task{i:00}", i / 10.0, $"optional: Check number {i:00}"))]);
        List<int> sizes = [];
        HashSet<string> seen = [];
        while (tasks.News(true) is { } news)
        {
            var found = System.Text.RegularExpressions.Regex.Matches(news, @"Check number \d+").Select(m => m.Value).ToList();
            sizes.Add(found.Count);
            Assert.All(found, text => Assert.True(seen.Add(text), text));
            tasks.NewsTold();
        }
        Assert.Equal([5, 5, 2], sizes);
    }

    [Fact]
    public async Task OnlyOptionalChecksAreArchivedAndTheyStayInTheHistoryAlsoAfterRestarts()
    {
        var tasks = Start(Ended("old", 8, "optional: Try the blue button", "optional: Compare the pictures"), Ended("fresh", 6.9, "optional: Try the green button"),
            Ended("agent", 60, "agent: Finish the parser"), Ended("user", 60, "user: Choose a color"), Ended("outside", 60, "external: Wait for the store"), Ended("legacy", 60) with { Attention = "Something is open" },
            Ended("mixed", 60, "agent: Repair the import", "optional: Look at the icon"));
        for (var round = 0; round < 3; round++)
        {
            var status = await StatusAsync(tasks, new { });
            Assert.Equal(["user"], status.Items("need_decision").Select(t => t.Str("id")));
            var open = status.Prop("rest").Prop("follow_ups");
            Assert.Equal((2, 1, 1, 1), ((int)open.Num("agent")!, (int)open.Num("review")!, (int)open.Num("external")!, (int)open.Num("optional")!));
            Assert.Equal(2, status.Prop("rest").Num("archived"));
            Assert.Equal(["agent", "fresh", "legacy", "mixed", "outside", "user"], (await IdsAsync(tasks, new { list = "follow_ups" })).Order());
            Assert.Equal(["user", "fresh"], (await IdsAsync(tasks, new { list = "follow_ups" })) is [var first, .., var last] ? [first, last] : []);
            Assert.Equal(["mixed", "old"], (await IdsAsync(tasks, new { list = "archived" })).Order());
            Assert.Equal(["old"], await IdsAsync(tasks, new { search = "blue BUTTON" }));

            // Never verified, settled or lost: it says what it is, and its texts are there.
            var old = Assert.Single((await StatusAsync(tasks, new { id = "old" })).Items("tasks"));
            Assert.Equal(["Try the blue button", "Compare the pictures"], old.Items("archived").Select(c => c.GetString()));
            Assert.Equal(("Result of old", "Request of old"), (old.Str("result"), old.Str("task")));
            Assert.False(old.TryGetProperty("settled", out _));
            Assert.False(old.TryGetProperty("attention", out _));
            var change = Assert.Single(old.Items("audit"));
            Assert.Equal(("archived", false), (change.Str("Kind"), change.Prop("Evidence").ValueKind == JsonValueKind.String));
            var report = tasks.ReviewedReport(new("old", "completed", "", "", "", "", "", "", false) { Attention = "1. Try the blue button" });
            Assert.Equal(("archived", null, false), (report.Disposition, report.ReviewedBy, report.IsUnresolved));
            // The same number stays, so nothing else is taken for it.
            var mixed = Assert.Single((await StatusAsync(tasks, new { id = "mixed" })).Items("tasks"));
            Assert.Equal(("1. Repair the import", "2", 1), (mixed.Str("attention"), mixed.Prop("work").Str("revision"), mixed.Prop("work").Items("criteria").Count()));
            Assert.DoesNotContain(tasks.Snapshot(), t => t.Id == "old");
            Assert.Contains(tasks.Snapshot(), t => t.Id == "fresh");

            await tasks.DisposeAsync();
            if (round == 1) _clock.Advance(TimeSpan.FromHours(1));
            tasks = Start();
        }

        // It is also archived while Skyreach goes on running, and all of them are still known months later.
        _clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(["fresh", "mixed", "old"], (await IdsAsync(tasks, new { list = "archived" })).Order());
        await tasks.DisposeAsync();
        _clock.Advance(TimeSpan.FromDays(90));
        tasks = Start();
        Assert.Equal(["fresh", "mixed", "old"], (await IdsAsync(tasks, new { list = "archived" })).Order());
        Assert.Equal(["agent", "legacy", "mixed", "outside", "user"], (await IdsAsync(tasks, new { list = "follow_ups" })).Order());
        await tasks.DisposeAsync();
    }

    [Fact]
    public async Task WhatEndedCanBeReadInFullAndNothingArchivedOrOpenIsLostAfterRestarts()
    {
        // What went on with the archived check failed, and more has failed since than the history keeps otherwise. The old check makes Skyreach write the history again.
        WorkCriterion check = new(1, "optional", "Compare the colors");
        var archived = Ended("archived", 5) with { Work = new(2, [], [new(_clock.Utc.AddDays(-4), "archived", "archived", [check], null)]) };
        var tasks = Start([Ended("open", 2, "agent: Finish the parser"), archived, Ended("again", 1.9) with { Ended = "failed", Problem = "It broke", Continues = "archived" }, Ended("done", 1), Ended("old", 8, "optional: Try the blue button"),
            .. Enumerable.Range(0, 25).Select(i => Ended("failed" + i, 1 - i * 0.01) with { Ended = "failed", Problem = "It broke" })]);
        for (var round = 0; round < 3; round++)
        {
            Assert.Equal(["open"], await IdsAsync(tasks, new { list = "follow_ups" }));
            Assert.Equal("1. Finish the parser", Assert.Single((await StatusAsync(tasks, new { id = "open" })).Items("tasks")).Str("attention"));
            Assert.Equal(["archived", "old"], (await IdsAsync(tasks, new { list = "archived" })).Order());
            var open = Assert.Single((await StatusAsync(tasks, new { id = "open" })).Items("tasks"));
            Assert.Equal(("Request of open", "Result of open"), (open.Str("task"), open.Str("result")));
            // Skyreach does not keep the texts of finished work for long, so it tells where they are.
            Assert.Equal(["done"], await IdsAsync(tasks, new { search = "task DONE", list = "ended" }));
            var done = Assert.Single((await StatusAsync(tasks, new { id = "done" })).Items("tasks"));
            Assert.Equal(("chat-done", round == 0 ? "Result of done" : "", round > 0), (done.Str("chat_id"), done.Str("result"), done.Str("texts").Contains(AgentTools.ReadChat)));
            await tasks.DisposeAsync();
            tasks = Start();
        }
        await tasks.DisposeAsync();
    }

    [Fact]
    public async Task ACheckThatAWaitingTaskNeedsStaysOpenAndSettlingStillWorks()
    {
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(History)!, "agent-tasks.json"), JsonSerializer.Serialize(new[]
        {
            new AgentTasks.Saved("later", "", "", _clock.Utc, false, "claude", Summary: "Later", Folder: Project, Message: "Later", IsDraft: true,
                Development: new(Project, 1, "main", false))
        }));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(History)!, "task-status.json"), """{ "Needs": { "later": "needed" } }""");
        await using var tasks = Start(Ended("needed", 30, "optional: Try it first"), Ended("mixed", 30, "agent: Repair the import", "optional: Look at the icon"), Ended("fix", 1));
        Assert.Equal(["mixed", "needed"], (await IdsAsync(tasks, new { list = "follow_ups" })).Order());
        Assert.Equal(["mixed"], await IdsAsync(tasks, new { list = "archived" }));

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
        Assert.Equal(["Look at the icon"], mixed.Items("archived").Select(c => c.GetString()));
    }
}

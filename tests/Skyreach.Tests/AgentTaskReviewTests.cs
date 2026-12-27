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
            Assert.DoesNotContain("22223333/", note);
            Assert.DoesNotContain("33334444/", note);
            Assert.DoesNotContain("44445555/", note);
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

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

    [Fact]
    public async Task OldResultsAndEvidenceStayQueryableAfterRestart()
    {
        var rows = Enumerable.Range(0, 20).Select(i => Ended($"t{i}", 1, $"agent: evidence {i}")).ToArray();
        await using (var tasks = Start(rows)) Assert.Null(tasks.NextReport());
        await using var again = Start();
        Assert.Null(again.NextReport());
        foreach (var task in rows)
        {
            var row = Assert.Single((await StatusAsync(again, new { id = task.Id })).Items("tasks"));
            Assert.Equal(task.Written, row.Str("result"));
            Assert.Equal(task.Attention, row.Str("attention"));
            Assert.False(row.TryGetProperty("settled", out _));
        }
        Assert.Equal(10, (await IdsAsync(again, new { list = "ended" })).Length);
    }
}

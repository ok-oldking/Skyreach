using System.Net;
using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Reminders that are settled somewhere else than in the chat they came from. None of these ever closed by itself up to v0.6.1.</summary>
public sealed partial class AgentTasksTests
{
    private static JsonElement Row(ToolResult status, string id) => Parse(status).Items("tasks").Single(t => t.Str("id") == id);

    private void Save(params AgentTasks.Interrupted[] rows)
    {
        Directory.CreateDirectory(_state);
        File.WriteAllText(Path.Combine(_state, "interrupted-tasks.json"), JsonSerializer.Serialize(rows));
    }

    [Fact]
    public async Task HistoricalChecksAreEvidenceOnly()
    {
        var old = Reminder("legacy", "Old check") with { Done = false, Work = new(1, [new(1, "agent", "Old check")], []) };
        Save(old);
        File.WriteAllText(Path.Combine(_state, "task-reviews.local.json"),
            JsonSerializer.Serialize(new[] { new { old.App, old.Chat, Prior = old.Id, old.Attention, Settled = true } }));
        for (int pass = 0; pass < 2; pass++)
        {
            await using var tasks = Tasks(new Codex(_wow));
            tasks.Start();
            Assert.Null(tasks.NextReport());
            Assert.Contains("Old check", (await Call(tasks, AgentTools.Status, new { id = old.Id })).Text);
            Assert.False(AgentTools.All.ContainsKey("settle_task"));
            Assert.DoesNotContain("Old check", HandoverNote.Compose([], tasks.Snapshot()));
            Assert.DoesNotContain("SKYREACH-ITEM", TaskOutcome.Request("task"));
        }
    }
}

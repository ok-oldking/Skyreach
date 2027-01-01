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
    public void LocalResultsAreIdempotentAndBelongToOneConversation()
    {
        var path = Path.Combine(_state, "lines.json");
        var ledger = new ConversationLedger(path);
        var line = ledger.Open(null, "codex", "original", "start", true);
        var other = ledger.Open(null, "codex", "other", "start", true);
        var answer = AgentReport.Message(AgentReport.Create("one", "failed", "title", "", "request", "proof", "error").Text);
        Assert.True(ledger.Deliver(line, answer, out var added) && added);
        ledger = new(path);
        Assert.True(ledger.Deliver(line, answer, out added));
        Assert.False(added);
        Assert.Empty(ledger.Results(other));
        Assert.Equal(line, ledger.Open(line, "claude", "next", "switched", true));
        Assert.Equal("proof", Assert.Single(ledger.Results(line)).Task?.Result);
    }
}

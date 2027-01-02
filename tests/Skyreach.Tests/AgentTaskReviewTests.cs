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

    [Fact]
    public void AResultFindsItsPlaceInAConversationAgain()
    {
        ChatMessage User(string text) => new("user", text);
        ChatMessage Agent(string text) => new("assistant", text);
        ChatMessage[] then = [User("Go on"), Agent("One."), User("Go on"), Agent("Two.")];
        var place = ResultPlace.After(then, "a");
        ChatMessage[] now = [.. then, User("Go  on"), Agent("Three.")];
        // The second of three equal questions, although the spaces are different.
        Assert.Equal(4, ResultPlace.Find(now, place, "a"));
        Assert.Equal(2, ResultPlace.Find(now, ResultPlace.After(then[..2], "a"), "a"));
        // Another result is there already, and a line for a new session comes after both.
        Assert.Equal(5, ResultPlace.Find([.. then, new(ChatMessage.ReportRole, "Report"), new(ChatMessage.DividerRole, "-"), .. now[4..]], place, "a"));
        // Other words than then, such as of a recording.
        Assert.Equal(4, ResultPlace.Find([User("A"), Agent("1"), User("B"), Agent("2"), User("C"), Agent("3")], place, "a"));
        // The question was in an earlier session that is not shown.
        Assert.Equal(0, ResultPlace.Find([User("A"), Agent("1"), User("B"), Agent("2"), User("C")], place, "b"));
        Assert.Equal(6, ResultPlace.Find(now, null, "a"));
        Assert.Equal(0, ResultPlace.Find(now, ResultPlace.After([], "a"), "a"));
        Assert.DoesNotContain("Go on", place.ToString());
    }
}

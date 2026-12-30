using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public class MessageStampTests
{
    private static readonly DateTimeOffset Sent = new(2026, 12, 29, 14, 40, 0, TimeSpan.FromHours(8));

    [Fact]
    public void LocalTimeWithWholeMinutesSinceThePreviousInstant()
    {
        var first = new MessageStamp(Sent, MessageInput.Typed);
        Assert.Equal("[2026-12-29 14:40 +08:00]", first.Tag);
        Assert.Equal("[14:40]", (first with { Previous = Sent.AddSeconds(-299) }).Tag);
        Assert.Equal("[14:40 +5m]", (first with { Previous = Sent.AddMinutes(-5) }).Tag);
        var spoken = first with { Input = MessageInput.Voice, Previous = Sent.AddSeconds(-2159) };
        Assert.Equal($"[14:40 +35m voice #{spoken.VoiceId}]", spoken.Tag);
        Assert.Equal($"[2026-12-29 14:40 +08:00 +35m voice #{spoken.VoiceId}]", (spoken with { Fresh = true }).Tag);
        var midnight = first with { Sent = Sent.AddHours(10), Previous = Sent.AddHours(9), Input = MessageInput.Mic };
        Assert.Equal($"[2026-12-30 00:40 +08:00 +60m mic #{midnight.VoiceId}]", midnight.Tag);
        Assert.Equal("[2026-12-29 14:40 +08:00 +5m]", (first with { Previous = Sent.AddMinutes(-5).ToOffset(TimeSpan.FromHours(9)) }).Tag);
    }

    [Fact]
    public void OnlyTheGeneratedPrefixIsRemovedFromCodexHistoryTitlesAndMatching()
    {
        const string literal = "[14:40 voice] [2026-12-29 14:40 +08:00] literal";
        var request = new ChatRequest("s", literal, []) { Stamp = new(Sent, MessageInput.Voice) };
        Assert.Equal(literal, request.Title);
        Assert.Equal(literal, request.DisplayText);
        Assert.Equal(literal, MessageStamp.Remove(literal));
        Assert.Equal(literal, CodexThreads.Title(JsonSerializer.SerializeToElement(new { preview = request.AgentMessage })));
        var text = HandoverNote.Add(request.AgentMessage, "background");
        var item = new { type = "userMessage", content = new[] { new { type = "text", text } } };
        var turn = JsonSerializer.SerializeToElement(new { id = "turn", items = new[] { item } });
        Assert.Equal(literal, Assert.Single(CodexThreads.History([turn])).Text);
        Assert.NotNull(CodexThreads.FindTurn([turn], "missing", literal, "earlier"));
        Assert.Null(CodexThreads.FindTurn([turn], "missing", "literal", "earlier"));
    }

    [Fact]
    public void ClaudeTranscriptKeepsTheUsersOwnTag()
    {
        const string literal = "[14:40 mic] literal";
        var request = new ChatRequest("s", literal, []) { Stamp = new(Sent, MessageInput.Typed) };
        var input = JsonSerializer.Deserialize<JsonElement>(ClaudeCli.Input(request, "u"));
        Assert.StartsWith(request.Stamp.Tag, input.Prop("message").Items("content").Single().Str("text"));
        Assert.Equal(literal, ClaudeSessions.VisibleText(input));
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, input.GetRawText() + "\n");
            var transcript = ClaudeTranscript.Read(path, CancellationToken.None);
            Assert.Equal(literal, Assert.Single(transcript.History()).Text);
            Assert.Equal(literal, Assert.Single(transcript.Past()).Message.Text);
        }
        finally { File.Delete(path); }
    }
}

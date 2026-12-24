using System.Text.Json;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat.Antigravity;

/// <summary>The conversation of Skyreach's own chat, as the overlay showed it, from what Antigravity repeats when it loads one.</summary>
internal sealed partial class AntigravityTranscript
{
    private const int Turns = 10;

    /// <summary>
    /// Ends each message of Skyreach. Antigravity repeats neither its own IDs nor recordings, so this tells the messages apart and which
    /// of them were spoken.
    /// </summary>
    internal static string Mark(string id, bool spoken, bool joined) => $"<skyreach_message id=\"{id}\"{(spoken ? " spoken" : "")}{(joined ? " joined" : "")}/>";
    [GeneratedRegex("""^<skyreach_message id="([^"]+)"( spoken)?( joined)?/>$""")] private static partial Regex Marked();

    /// <summary>A message to Antigravity and what came after it.</summary>
    private sealed class Part(string id, string text, bool spoken, bool joined)
    {
        public readonly string Id = id, Text = text;
        public readonly bool Spoken = spoken;
        /// <summary>It was added to a reply that was running.</summary>
        public readonly bool Joined = joined;
        public readonly List<(string Id, string Text)> Texts = [];
        public readonly List<string> Speech = [];
        public string? Display, Transcript;
        public bool Ignored;
    }

    private readonly List<Part> _parts = [];
    private readonly List<string> _asked = [];

    public void Accept(JsonElement update)
    {
        switch (update.Str("sessionUpdate"))
        {
            case "user_message_chunk":
                var text = update.Prop("content").Str("text");
                if (Marked().Match(text.Trim()) is { Success: true } mark) Ask(mark.Groups[1].Value, mark.Groups[2].Success, mark.Groups[3].Success);
                else if (!IsHidden(text.TrimStart())) _asked.Add(text);
                break;
            case "agent_message_chunk":
                AskUnmarked();
                if (_parts.LastOrDefault() is not { } part) break;
                var (id, written) = (update.Str("messageId"), update.Prop("content").Str("text"));
                if (part.Texts.Count > 0 && part.Texts[^1].Id == id) part.Texts[^1] = (id, part.Texts[^1].Text + written);
                else part.Texts.Add((id, written));
                break;
            case "tool_call" or "tool_call_update":
                AskUnmarked();
                if (_parts.LastOrDefault() is { } asked && AntigravityTurn.Output(update) is var (tool, output)) Told(asked, tool, output);
                break;
        }
    }

    private static bool IsHidden(string text) => text.StartsWith($"<{ClaudeCli.HeardNote}>", StringComparison.Ordinal) || text.StartsWith($"<{ClaudeCli.SnapshotsNote}>", StringComparison.Ordinal);

    /// <summary>A message that the user wrote in a terminal has no mark.</summary>
    private void AskUnmarked() { if (_asked.Count > 0) Ask("", false, false); }

    private void Ask(string id, bool spoken, bool joined)
    {
        _parts.Add(new(id, string.Join("\n", _asked).Trim(), spoken, joined));
        _asked.Clear();
    }

    private void Told(Part part, string tool, string output)
    {
        switch (tool)
        {
            case "display_message": part.Display = output; break;
            case "show_transcript": part.Transcript = output; break;
            case "speak" when !part.Speech.Contains(output): part.Speech.Add(output); break;
            case CodexPresentation.IgnoreTool:
                // The call is about the latest message. A second one can be about a message that came right before it.
                for (var i = _parts.IndexOf(part); i >= 0; i--)
                {
                    if (!_parts[i].Ignored)
                    {
                        _parts[i].Ignored = true;
                        break;
                    }
                    if (!_parts[i].Joined) break;
                }
                break;
        }
    }

    public IReadOnlyList<ChatMessage> History()
    {
        AskUnmarked();
        var shown = new List<(Part Asked, List<Part> Answers)>();
        foreach (var part in _parts)
        {
            if (!part.Ignored) shown.Add((part, [part]));
            // Antigravity went on with the message before it.
            else if (part.Joined && shown.Count > 0) shown[^1].Answers.Add(part);
        }
        var messages = new List<ChatMessage>();
        foreach (var (asked, answers) in shown.TakeLast(Turns))
        {
            var message = AgentReport.Message(asked.Text);
            messages.Add(asked.Spoken ? message.Spoken(asked.Transcript) : message);
            var reply = answers.Select(p => p.Display).LastOrDefault(d => d != null)
                ?? string.Join("\n\n", answers.SelectMany(p => p.Texts).Select(t => t.Text.Trim()).Where(t => t.Length > 0));
            // An answer that was cut off before its text was written may already have been heard.
            if (reply.Length == 0) reply = string.Join("\n", answers.SelectMany(p => p.Speech));
            if (reply.Length > 0) messages.Add(CodexReply.Format(new ChatMessage("assistant", reply)));
        }
        return messages;
    }

    /// <summary>What became of a message. Null when the chat went on after it, or when it was not meant for Antigravity, so it needs no attention.</summary>
    /// <param name="answered">The last turn of the chat came to its end.</param>
    public RecoveredReply? Find(string message, bool answered)
    {
        AskUnmarked();
        var at = _parts.FindIndex(p => p.Id == message);
        if (at < 0) return RecoveredReply.Missing;
        if (_parts.Skip(at + 1).Any(p => !p.Joined) || _parts.Skip(at).All(p => p.Ignored)) return null;
        return answered ? RecoveredReply.Finished : RecoveredReply.Interrupted;
    }
}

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

    /// <summary>Has Antigravity shorten the chat. Skyreach sends it between messages, and the user never sees it.</summary>
    internal const string Compact = "/compact";

    /// <summary>A message to Antigravity and what came after it.</summary>
    private sealed class Part(string id, string text, bool spoken, bool joined, bool freeMic, DateTime? at)
    {
        /// <summary>Only known from the database.</summary>
        public readonly DateTime? At = at;
        public DateTime? Answered;
        public readonly string Id = id, Text = text;
        public readonly bool Spoken = spoken;
        /// <summary>It was added to a reply that was running.</summary>
        public readonly bool Joined = joined;
        public readonly List<(string Id, string Text)> Texts = [];
        public readonly List<string> Speech = [];
        public string? Display, Transcript, VoiceId, Original;
        public ChatMessage Question()
        {
            var message = AgentReport.Message(Text);
            if (!Spoken) return message.Correct(Transcript);
            return message.Spoken(Transcript, Original);
        }
        public readonly bool FreeMic = freeMic;
        public bool Ignored, Worked;
    }

    private readonly List<Part> _parts = [];
    private readonly List<string> _asked = [];
    private bool _freeMic;
    private string? _voiceId;
    private DateTime? _now;
    /// <summary>What comes next is about the shortening, until the next message.</summary>
    private bool _shortening;

    public void Accept(JsonElement update)
    {
        var kind = update.Str("sessionUpdate");
        if (_shortening && kind != "user_message_chunk") return;
        switch (kind)
        {
            case "user_message_chunk":
                Asked(update.Prop("content").Str("text"));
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
                if (_parts.LastOrDefault() is not { } asked) break;
                if (update.Str("name").Length > 0 && (AntigravityTurn.Own(update) is not var (own, _) || !CodexPresentation.IsQuiet(own))) asked.Worked = true;
                if (AntigravityTurn.Output(update) is var (tool, output)) Told(asked, tool, output);
                break;
        }
    }

    private void Asked(string text)
    {
        if (text.Trim() == Compact) AskUnmarked();
        _shortening = text.Trim() == Compact;
        if (Marked().Match(text.Trim()) is { Success: true } mark) Ask(mark.Groups[1].Value, mark.Groups[2].Success, mark.Groups[3].Success);
        else if (text.Trim() == ClaudeCli.OpenMicrophone) _freeMic = true;
        else if (!IsHidden(text.TrimStart()))
        {
            _voiceId ??= MessageStamp.ReadVoiceId(text);
            _asked.Add(MessageStamp.Remove(text));
        }
    }

    /// <summary>A message as the database has it.</summary>
    internal void AcceptSaved(DateTime? at, IReadOnlyList<string> texts)
    {
        AskUnmarked();
        _now = at;
        foreach (var text in texts) Asked(text);
        AskUnmarked();
    }

    /// <summary>A step of an answer as the database has it: what the agent wrote, and the calls of tools in it.</summary>
    internal void AcceptSaved(DateTime? at, string text, IEnumerable<(string Name, string Input)> calls)
    {
        if (_shortening || _parts.LastOrDefault() is not { } part) return;
        part.Answered = at ?? part.Answered;
        if (text.Length > 0) part.Texts.Add(("", text));
        foreach (var (name, input) in calls)
        {
            JsonElement arguments;
            try { arguments = JsonSerializer.Deserialize<JsonElement>(input.Length > 0 ? input : "{}"); }
            catch (JsonException) { continue; }
            var own = AntigravityTurn.Own(JsonSerializer.SerializeToElement(new { name, rawInput = arguments }));
            if (own is not var (tool, _) || !CodexPresentation.IsQuiet(tool)) part.Worked = true;
            if (own is var (told, said) && CodexPresentation.Text(told, said) is { } output) Told(part, told, output);
        }
    }

    private static bool IsHidden(string text) => text.StartsWith($"<{ClaudeCli.HeardNote}>", StringComparison.Ordinal) || text.StartsWith($"<{ClaudeCli.SnapshotsNote}>", StringComparison.Ordinal)
        || text.StartsWith($"<{ClaudeCli.HandoverNote}>", StringComparison.Ordinal) || text.Trim() == Compact || AntigravityQueue.IsWake(text);

    /// <summary>A message that the user wrote in a terminal has no mark.</summary>
    private void AskUnmarked() { if (_asked.Count > 0) Ask("", false, false); }

    private void Ask(string id, bool spoken, bool joined)
    {
        var text = string.Join("\n", _asked).Trim();
        _parts.Add(new(id, spoken ? RecordingNote.Remove(text) : text, spoken, joined, _freeMic, _now)
            { VoiceId = _voiceId, Original = spoken ? RecordingNote.Original(text) : null });
        _voiceId = null;
        _asked.Clear();
        _freeMic = false;
    }

    private void Told(Part part, string tool, string output)
    {
        switch (tool)
        {
            case "display_message": part.Display = output; break;
            case "show_transcript" when CodexPresentation.Addressed(output) is { } edit:
                for (var i = _parts.Count - 1; i >= 0; i--)
                {
                    var target = _parts[i];
                    if (target.VoiceId == edit.Id)
                    {
                        if (edit.Words != (target.Spoken ? target.Original : AgentReport.Message(target.Text).Text)) target.Transcript ??= edit.Words;
                        break;
                    }
                    if (!target.Joined) break;
                }
                break;
            case "show_transcript" when part.Spoken && part.Original == null: part.Transcript ??= output; break;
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

    /// <summary>
    /// One call can cover several messages that arrived together. When the open microphone picked up everything in a reply and nothing was done
    /// for any of it, the text after the last call is only about the ignored speech.
    /// </summary>
    private void IgnoreTheRest()
    {
        for (var start = 0; start < _parts.Count;)
        {
            var end = start + 1;
            while (end < _parts.Count && _parts[end].Joined) end++;
            var reply = _parts[start..end];
            if (reply[^1].Ignored && reply.All(p => (p.FreeMic || p.Spoken) && !p.Worked)) reply.ForEach(p => p.Ignored = true);
            start = end;
        }
    }

    public IReadOnlyList<ChatMessage> History() => Messages(Turns).Select(m => m.Message.IsReply ? CodexReply.Format(m.Message) : m.Message).ToList();

    /// <summary>All of the chat.</summary>
    public IReadOnlyList<PastMessage> Past() => Messages(int.MaxValue);

    private List<PastMessage> Messages(int turns)
    {
        AskUnmarked();
        IgnoreTheRest();
        var shown = new List<(Part Asked, List<Part> Answers)>();
        var going = false;
        foreach (var part in _parts)
        {
            if (!part.Joined) going = false;
            if (!part.Ignored)
            {
                shown.Add((part, [part]));
                going = true;
            }
            // Antigravity went on with the message before it.
            else if (going) shown[^1].Answers.Add(part);
        }
        var messages = new List<PastMessage>();
        foreach (var (asked, answers) in shown.TakeLast(turns))
        {
            messages.Add(new(asked.Id, asked.At, asked.Question()));
            var reply = answers.Select(p => p.Display).LastOrDefault(d => d != null)
                ?? string.Join("\n\n", answers.SelectMany(p => p.Texts).Select(t => t.Text.Trim()).Where(t => t.Length > 0));
            // An answer that was cut off before its text was written may already have been heard.
            if (reply.Length == 0) reply = string.Join("\n", answers.SelectMany(p => p.Speech));
            if (reply.Length > 0) messages.Add(new(asked.Id, answers.Max(p => p.Answered) ?? asked.At, new ChatMessage("assistant", reply)));
        }
        return messages;
    }

    /// <summary>Every message in the words of the user, oldest first. Without reports, ignored speech and recordings that nobody wrote down.</summary>
    public IReadOnlyList<string> Said()
    {
        AskUnmarked();
        IgnoreTheRest();
        return _parts.Where(p => !p.Ignored).Select(p => p.Spoken && p.Transcript == null && p.Original == null
                ? AgentReport.Message(p.Text) : p.Question())
            .Where(m => m.IsUser && m.Text.Length > 0).Select(m => m.Text).ToList();
    }

    /// <summary>What became of a message. Null when the chat went on after it, or when it was not meant for Antigravity, so it needs no attention.</summary>
    /// <param name="answered">The last turn of the chat came to its end.</param>
    public RecoveredReply? Find(string message, bool answered)
    {
        AskUnmarked();
        IgnoreTheRest();
        var at = _parts.FindIndex(p => p.Id == message);
        if (at < 0) return RecoveredReply.Missing;
        if (_parts.Skip(at + 1).Any(p => !p.Joined) || _parts.Skip(at).All(p => p.Ignored)) return null;
        return answered ? RecoveredReply.Finished : RecoveredReply.Interrupted;
    }
}

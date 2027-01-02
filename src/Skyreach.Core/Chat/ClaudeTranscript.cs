using System.Text.Json;

namespace Skyreach.Core.Chat;

/// <summary>The conversation of Skyreach's own chat, as the overlay showed it. Unlike <see cref="ClaudeSessions.History"/>, it knows Skyreach's tools.</summary>
internal sealed class ClaudeTranscript
{
    private const int Turns = 10;

    /// <summary>A message to Claude and what came after it.</summary>
    private sealed class Part(string id, string text, bool joined, bool freeMic, DateTime? at, string? voiceId = null, bool isVoice = false)
    {
        public readonly DateTime? At = at;
        /// <summary>When Claude last wrote something to it.</summary>
        public DateTime? Answered;
        public readonly string Id = id, Text = text;
        /// <summary>It was added to a reply that was running.</summary>
        public readonly bool Joined = joined;
        public readonly List<string> Texts = [], Speech = [];
        public readonly string? VoiceId = voiceId;
        public readonly bool IsVoice = isVoice;
        public string? Display, Correction;
        public readonly bool FreeMic = freeMic;
        public bool Ignored, Worked;
        /// <summary>The last message of Claude has no further step.</summary>
        public bool Ended;
    }

    private readonly List<Part> _parts = [];

    private sealed record Node(string Parent, JsonElement Row);

    public static ClaudeTranscript Read(string path, CancellationToken token)
    {
        var nodes = new Dictionary<string, Node>();
        var last = "";
        foreach (var row in ClaudeSessions.Rows(path, token, with: "\"uuid\""))
        {
            if (row.Bool("isSidechain") || row.Str("uuid") is not { Length: > 0 } id || row.Str("type") is not ("user" or "assistant" or "attachment" or "system")) continue;
            // A summary of a long chat starts a new chain, which names the last message before it.
            nodes[id] = new(row.Str("parentUuid", row.Str("logicalParentUuid")), row);
            if (row.Str("type") is "user" or "assistant" || IsJoined(row)) last = id;
        }
        var chain = new List<(string Id, JsonElement Row)>();
        while (nodes.Remove(last, out var node))
        {
            chain.Add((last, node.Row));
            last = node.Parent;
        }
        chain.Reverse();
        var transcript = new ClaudeTranscript();
        foreach (var (id, row) in chain) transcript.Add(id, row);
        return transcript;
    }

    private static bool IsJoined(JsonElement row) =>
        row.Str("type") == "attachment" && row.Prop("attachment") is var added && added.Str("type") == "queued_command" && added.Str("commandMode") == "prompt";

    private readonly Dictionary<string, (string Tool, JsonElement Input)> _calls = [];

    private void Add(string id, JsonElement row)
    {
        if (IsJoined(row))
        {
            var added = row.Prop("attachment");
            var freeMic = IsFreeMic(added.Prop("prompt"));
            if (UserText(added.Prop("prompt"), out var joinedId, out var joinedVoice) is { Length: > 0 } joined) _parts.Add(new(added.Str("source_uuid", id), joined, joined: true, freeMic, Time(row), joinedId, joinedVoice || freeMic));
            return;
        }
        var content = row.Prop("message").Prop("content");
        var part = _parts.LastOrDefault();
        switch (row.Str("type"))
        {
            case "user" when !row.Bool("isMeta") && !row.Bool("isCompactSummary"):
                foreach (var result in content.Items())
                    if (result.Str("type") == "tool_result" && _calls.Remove(result.Str("tool_use_id"), out var call) && part != null
                        && ClaudeTurn.IsAccepted(result) && CodexPresentation.Text(call.Tool, call.Input) is { } output)
                        switch (call.Tool)
                        {
                            case "show_transcript" when CodexPresentation.Addressed(output) is { } edit:
                                for (var i = _parts.Count - 1; i >= 0; i--)
                                {
                                    var target = _parts[i];
                                    if (target.VoiceId == edit.Id)
                                    {
                                        if (edit.Words != AgentReport.Message(target.Text).Text) target.Correction ??= edit.Words;
                                        break;
                                    }
                                    if (!target.Joined) break;
                                }
                                break;
                            case "display_message": part.Display = output; break;
                            case "speak" when !part.Speech.Contains(output): part.Speech.Add(output); break;
                            case CodexPresentation.IgnoreTool: Ignore(part); break;
                        }
                // Claude answers by itself when something that ran in the background has ended. That is no part of the answer before.
                if (row.Prop("origin").Str("kind") == "task-notification") _parts.Add(new(id, "", joined: false, freeMic: false, Time(row)));
                else if (UserText(content, out var voiceId, out var isVoice) is { Length: > 0 } text)
                {
                    var freeMic = IsFreeMic(content);
                    _parts.Add(new(id, text, joined: false, freeMic, Time(row), voiceId, isVoice || freeMic));
                }
                break;
            case "assistant" when part != null && !ClaudeSessions.IsFiller(row):
                var message = row.Prop("message");
                part.Answered = Time(row) ?? part.Answered;
                part.Ended = message.Str("stop_reason") is not ("" or "tool_use" or "pause_turn");
                part.Worked |= content.Items().Any(ClaudeTurn.IsWork);
                foreach (var item in content.Items())
                    if (item.Str("type") == "text" && item.Str("text").Trim() is { Length: > 0 } written) part.Texts.Add(written);
                    else if (item.Str("type") == "tool_use" && item.Str("name").StartsWith(ClaudeTurn.ToolPrefix, StringComparison.Ordinal))
                        _calls[item.Str("id")] = (item.Str("name")[ClaudeTurn.ToolPrefix.Length..], item.Prop("input"));
                break;
        }
    }

    /// <summary>The call is about the latest message. A second call can be about one that came right before it.</summary>
    private void Ignore(Part part)
    {
        for (var i = _parts.IndexOf(part); i >= 0; i--)
        {
            if (!_parts[i].Ignored)
            {
                _parts[i].Ignored = true;
                return;
            }
            if (!_parts[i].Joined) return;
        }
    }

    private static DateTime? Time(JsonElement row) => DateTime.TryParse(row.Str("timestamp"), System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    private static bool IsFreeMic(JsonElement content) => content.Items().Any(p => p.Str("text") == ClaudeCli.OpenMicrophone);

    private static string UserText(JsonElement content, out string? voiceId, out bool isVoice)
    {
        IEnumerable<string> parts = content.ValueKind == JsonValueKind.String ? [content.GetString()!]
            : content.Items().Where(p => p.Str("type") == "text").Select(p => p.Str("text"));
        var visible = parts.Where(p => !IsHidden(p.TrimStart())).ToList();
        voiceId = visible.Select(MessageStamp.ReadVoiceId).FirstOrDefault(id => id != null);
        isVoice = visible.Any(t => MessageStamp.ReadInput(t) is MessageInput.Voice or MessageInput.Mic);
        return string.Join("\n", visible.Select(MessageStamp.Remove)).Trim();
    }

    // What Skyreach or Claude Code adds to a message.
    private static readonly string[] Hidden = [$"<{ClaudeCli.HeardNote}>", $"<{ClaudeCli.SnapshotsNote}>", $"<{ClaudeCli.FreeMicNote}>", $"<{ClaudeCli.HandoverNote}>", "<system-reminder>", "<command-", "<local-command-", "<task-notification>",
        "[Request interrupted by user"];
    private static bool IsHidden(string text) => Hidden.Any(h => text.StartsWith(h, StringComparison.Ordinal));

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
            if (reply[^1].Ignored && reply.All(p => p.FreeMic && !p.Worked)) reply.ForEach(p => p.Ignored = true);
            start = end;
        }
    }

    public IReadOnlyList<ChatMessage> History() => Messages(Turns).Select(m => m.Message.IsReply ? CodexReply.Format(m.Message) : m.Message).ToList();

    /// <summary>All of the chat, also what Claude Code has shortened.</summary>
    public IReadOnlyList<PastMessage> Past() => Messages(int.MaxValue);

    private List<PastMessage> Messages(int turns)
    {
        IgnoreTheRest();
        var shown = new List<(string? Asked, Part Answer, List<Part> Later)>();
        var going = false;
        foreach (var part in _parts)
        {
            if (!part.Joined) going = false;
            if (!part.Ignored)
            {
                shown.Add((part.Text, part, []));
                going = true;
            }
            // Claude went on with the message before it.
            else if (going) shown[^1].Later.Add(part);
        }
        var messages = new List<PastMessage>();
        foreach (var (asked, answer, later) in shown.TakeLast(turns))
        {
            if (asked!.Length > 0)
            {
                var message = AgentReport.Message(asked);
                if (message.IsUser && answer.IsVoice) message = message with { IsVoice = true };
                messages.Add(new(answer.Id, answer.At, message.Correct(answer.Correction)));
            }
            List<Part> all = [answer, .. later];
            var reply = all.Select(p => p.Display).LastOrDefault(d => d != null) ?? string.Join("\n\n", all.SelectMany(p => p.Texts));
            // An answer that was cut off before its text was written may already have been heard.
            if (reply.Length == 0) reply = string.Join("\n", all.SelectMany(p => p.Speech));
            if (reply.Length > 0) messages.Add(new(answer.Id, all.Max(p => p.Answered) ?? answer.At, new ChatMessage("assistant", reply)));
        }
        return messages;
    }

    /// <summary>What became of a message. Null when the chat went on after it, or when it was not meant for Claude, so it needs no attention.</summary>
    /// <param name="running">A process still works on the chat.</param>
    public RecoveredReply? Find(string message, bool running)
    {
        IgnoreTheRest();
        var at = _parts.FindIndex(p => p.Id == message);
        if (at < 0) return RecoveredReply.Missing;
        if (_parts.Skip(at + 1).Any(p => !p.Joined) || _parts.Skip(at).All(p => p.Ignored)) return null;
        return running ? RecoveredReply.Following : _parts[^1].Ended ? RecoveredReply.Finished : RecoveredReply.Interrupted;
    }
}

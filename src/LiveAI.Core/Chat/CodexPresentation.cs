using System.Text.Json;

namespace LiveAI.Core.Chat;

/// <summary>Output tools have no access to LiveAI settings, windows, or other conversations.</summary>
internal sealed class CodexPresentation(Action<ChatMessage> display, Action<string, bool>? voice,
    Action<string> progress, Action<string> notify)
{
    internal const string Instructions = """
        You are replying in the LiveAI overlay. Use the liveai presentation tools in the user's language.
        For longer work use set_progress for brief public updates about what you are doing. Never expose private reasoning.
        Use speak once with a concise, natural spoken answer that stands alone. Give time-sensitive advice immediately.
        Use display_message for the full readable answer, including Markdown, code or tables where helpful.
        Use notify only for a time-sensitive alert the user needs during this turn. It cannot schedule future alerts.
        Keep the final chat message a useful summary for Codex history. If display_message fails or is unavailable,
        give the complete answer in the final message instead. Never narrate tool calls or ask for permission to present.
        """;

    internal const string Accepted = "LiveAI accepted this output.";
    internal static readonly Dictionary<string, (string Description, int Limit)> Tools = new()
    {
        ["display_message"] = ("Show the complete answer as Markdown in the overlay. Replaces the previous display.", 16000),
        ["speak"] = ("Deliver one short plain-language answer to the configured reader. Use once per turn.", 800),
        ["set_progress"] = ("Show a brief public status update until the reply arrives.", 200),
        ["notify"] = ("Show a timely, dismissible in-app notice. No sound or desktop notification.", 240)
    };

    internal static string? Text(string name, JsonElement args)
    {
        if (!Tools.TryGetValue(name, out var spec) || args.Prop("text").ValueKind != JsonValueKind.String) return null;
        var text = args.Str("text").Trim();
        if (text.Length == 0 || text.Length > spec.Limit || text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            return null;
        return name == "display_message" ? text : text.ReplaceLineEndings(" ");
    }

    // Only consume acknowledged calls from the matched turn. Failed calls and calls from
    // other servers must never suppress a normal reply or cause audio to play.
    private static string? Read(JsonElement item)
    {
        if (item.Str("type") != "mcpToolCall" || item.Str("server") != "liveai" || item.Str("status") != "completed"
            || item.Prop("result").Items("content").FirstOrDefault().Str("text") != Accepted) return null;
        return Text(item.Str("tool"), item.Prop("arguments"));
    }

    public static string? SavedDisplay(JsonElement turn) =>
        turn.Items("items").Where(i => i.Str("tool") == "display_message").Select(Read).LastOrDefault(t => t != null);

    private readonly HashSet<string> _seen = [];
    private string? _display;
    private string? _spoken;
    private string _fallback = "";

    public void Receive(JsonElement item)
    {
        if (Read(item) is not { } text || !_seen.Add(item.Str("id"))) return;
        switch (item.Str("tool"))
        {
            case "set_progress" when _display == null:
                progress(text);
                break;
            case "notify":
                notify(text);
                break;
            case "speak" when _spoken == null:
                _spoken = text;
                voice?.Invoke(text, true);
                break;
            case "display_message":
                _display = text;
                display(CodexReply.Format(new ChatMessage("assistant", text)));
                break;
        }
    }

    public void Update(string markdown)
    {
        if (_display != null) return;
        _fallback = markdown;
        display(CodexReply.Format(new ChatMessage("assistant", markdown)));
    }

    public void Finish()
    {
        // An explicit script can arrive after ordinary text. Defer inferred speech so
        // commentary and the saved Codex summary cannot be read a second time.
        var markdown = _display ?? _fallback;
        if (markdown.Length == 0 && _spoken != null) display(new ChatMessage("assistant", _spoken));
        if (_spoken != null || voice == null || markdown.Length == 0) return;
        if (CodexReply.ForSpeech(markdown) is { Length: > 0 } speech) voice(speech, true);
    }
}

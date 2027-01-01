using System.Text;
using System.Text.Json;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat.Antigravity;

/// <summary>What the main chat gets from a turn, in the order of the updates.</summary>
internal interface IAntigravityListener
{
    /// <summary>The first sign that Antigravity works on the message.</summary>
    void Started();
    /// <summary>The answer so far. Nobody knows yet whether it is the last message.</summary>
    void Writing(string markdown);
    /// <summary>A message that comes before further work.</summary>
    void Early(string markdown);
    void Answer(string markdown);
    /// <summary>Skyreach acknowledged a call of its own tools.</summary>
    void Output(string callId, string tool, string text);
    /// <summary>Antigravity uses a tool for the user. The same call can be reported again.</summary>
    void Worked(string callId);
    /// <summary>Antigravity named the conversation.</summary>
    void Named(string title);
}

/// <summary>Reads the updates of one turn of Skyreach's main chat.</summary>
internal sealed class AntigravityTurn(IAntigravityListener listener)
{
    /// <summary>Antigravity writes what went wrong as if it were the answer.</summary>
    private const char Warning = '⚠';
    private const string ToolPrefix = "mcp_skyreach_";
    private readonly HashSet<string> _calls = [], _earlier = [];
    private readonly StringBuilder _text = new();
    private string _message = "";
    // What was being written when the user added a message belongs to the answer before it.
    private string _before = "";
    private bool _writing;
    // When a message with an empty messageId was in flight across Restart(), drop its remaining chunks.
    private bool _skipUnnamed;
    // After restarting a turn that already presented via tools, any text arriving before the next turn's
    // thought, tool call or second message may be the earlier turn's trailing history summary.
    private bool _trailing;

    /// <summary>Whether the turn led to anything at all.</summary>
    public bool Empty { get; private set; } = true;
    /// <summary>What Antigravity says went wrong, such as a used-up limit.</summary>
    public string Problem { get; private set; } = "";

    /// <summary>What comes from here on answers a message that the user has just added.</summary>
    /// <param name="presented">The earlier part already presented its answer via speak or display_message, so trailing summary text may still arrive.</param>
    public void Restart(bool presented = false)
    {
        if (_trailing) _text.Clear();
        // The answer before may be complete, although nothing ended it.
        else Flush(last: _calls.Count == 0);
        _before = _message;
        _skipUnnamed = _writing && _message.Length == 0;
        _writing = false;
        _trailing |= presented;
        _earlier.UnionWith(_calls);
        _calls.Clear();
    }

    /// <summary>Take back what Antigravity wrote about an error, because the work goes on. Returns it, or "".</summary>
    public string TakeProblem()
    {
        var text = _text.ToString().Trim();
        if (text.Length == 0 || text[0] != Warning) return "";
        _text.Clear();
        return Reason(text);
    }

    /// <summary>What Antigravity wrote about an error instead of an answer, or null.</summary>
    internal static string? Warned(string text)
    {
        text = text.Trim();
        return text.Length > 0 && text[0] == Warning ? Reason(text.Length > 300 ? text[..299] + "…" : text) : null;
    }

    /// <summary>The same, but only about a used-up limit.</summary>
    internal static string? Limit(string text) => UserErrors.IsLimit(text) ? Warned(text) : null;

    private static string Reason(string warning) => warning.TrimStart(Warning, '\uFE0F', ' ');

    public void Accept(JsonElement update)
    {
        switch (update.Str("sessionUpdate"))
        {
            case "session_info_update" when update.Str("title").Trim() is { Length: > 0 } title:
                listener.Named(title);
                break;
            case "agent_thought_chunk" or "plan":
                listener.Started();
                _skipUnnamed = false;
                if (_trailing)
                {
                    if (_writing)
                    {
                        _text.Clear();
                        if (_message.Length > 0) _before = _message;
                    }
                    _trailing = false;
                }
                _writing = false;
                break;
            case "agent_message_chunk":
                listener.Started();
                var id = update.Str("messageId");
                if (id.Length > 0)
                {
                    _skipUnnamed = false;
                    if (id == _before) break;
                }
                else if (_skipUnnamed) break;
                if (_trailing && _writing && id != _message)
                {
                    // A new message started after a restart: what preceded it was the earlier turn's trailing summary.
                    _text.Clear();
                    _trailing = false;
                }
                else if (!_trailing && id != _message) Flush(last: false);
                _message = id;
                _writing = true;
                _text.Append(update.Prop("content").Str("text"));
                if (!_trailing && _text.ToString().Trim() is { Length: > 0 } text && text[0] != Warning) listener.Writing(text);
                break;
            case "tool_call":
                listener.Started();
                Empty = false;
                _skipUnnamed = false;
                _writing = false;
                // What comes right before ignoring speech, transcribing a new voice message, or any tool after
                // restarting a turn that already presented is never early speech for this turn.
                if (_trailing || Own(update) is (CodexPresentation.IgnoreTool or "show_transcript", _)) _text.Clear();
                _trailing = false;
                Flush(last: false);
                _calls.Add(update.Str("toolCallId"));
                Work(update);
                Finished(update);
                break;
            case "tool_call_update":
                Work(update);
                Finished(update);
                break;
        }
    }

    private void Work(JsonElement update)
    {
        var name = update.Str("name");
        // The first update of a call can lack its details.
        if (name.Length == 0 || name == "call_mcp_tool" && update.Prop("rawInput").Str("ToolName").Length == 0) return;
        if (Own(update) is not var (tool, _) || !CodexPresentation.IsQuiet(tool)) listener.Worked(update.Str("toolCallId"));
    }

    private void Finished(JsonElement update)
    {
        if (update.Str("status") is not ("completed" or "failed")) return;
        var id = update.Str("toolCallId");
        var current = _calls.Remove(id);
        if (!current && !_earlier.Remove(id)) return;
        if (Output(update) is var (tool, text) && (current || tool == "show_transcript" && CodexPresentation.Addressed(text) != null))
            listener.Output(id, tool, text);
    }

    /// <summary>What a call told Skyreach, if Skyreach took it.</summary>
    internal static (string Tool, string Text)? Output(JsonElement call)
    {
        if (call.Str("status") != "completed" || call.Str("rawOutput").Trim() != CodexPresentation.Accepted) return null;
        return Own(call) is var (name, input) && CodexPresentation.Text(name, input) is { } text ? (name, text) : null;
    }

    /// <summary>The tool of Skyreach that a call is for, or null.</summary>
    internal static (string Tool, JsonElement Input)? Own(JsonElement call)
    {
        var (name, input) = (call.Str("name"), call.Prop("rawInput"));
        // Antigravity offers the tools of a server directly, or only through one tool of its own.
        if (name == "call_mcp_tool" && input.Str("ServerName") == "skyreach") return OnDemandTools.Unwrap(input.Str("ToolName"), input.Prop("Arguments"));
        return name.StartsWith(ToolPrefix, StringComparison.Ordinal) ? OnDemandTools.Unwrap(name[ToolPrefix.Length..], input) : null;
    }

    /// <param name="result">What Antigravity answers when the turn is over.</param>
    public void End(JsonElement result)
    {
        var text = _text.ToString().Trim();
        // A model that really answered has used tokens.
        if (text.Length > 0 && text[0] == Warning && result.Prop("usage").ValueKind != JsonValueKind.Object)
        {
            Problem = Reason(text);
            _text.Clear();
            return;
        }
        _trailing = false;
        Flush(last: true);
    }

    private void Flush(bool last)
    {
        var text = _text.ToString().Trim();
        _text.Clear();
        if (text.Length == 0) return;
        Empty = false;
        if (last) listener.Answer(text);
        else listener.Early(text);
    }
}

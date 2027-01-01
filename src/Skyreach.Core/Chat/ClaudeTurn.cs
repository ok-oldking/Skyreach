using System.Text;
using System.Text.Json;

namespace Skyreach.Core.Chat;

/// <summary>What the main chat gets from a turn. Every call comes from the reader of the process, in the order of the rows.</summary>
internal interface IClaudeListener
{
    /// <summary>Claude Code runs the message with full access.</summary>
    void Started(JsonElement init);
    /// <summary>The answer so far, while a message is written. Nobody knows yet whether it is the last one.</summary>
    void Writing(string markdown);
    /// <summary>A message that comes before further work.</summary>
    /// <param name="begun">The work had already begun in an earlier message, so this is only a note about it.</param>
    void Early(string markdown, bool begun);
    void Answer(string markdown);
    /// <summary>Claude Code has ended the turn. It may still start another one for a message that was added late.</summary>
    void Completed();
    /// <summary>A turn ended with an error, but the process goes on, because it has or had work in the background.</summary>
    void Failed(string problem);
    /// <summary>The number of things that run in the background changed.</summary>
    void BackgroundChanged();
    void Compacted(string chat);
    void ReportUsage(string chat, ApiUsage usage, string? key) { }
    /// <summary>The process begins another turn.</summary>
    void Begins();
    /// <summary>Claude writes again after a complete answer: to a message that was added, or by itself about something that ran in the background.</summary>
    void Resumed();
    /// <summary>Claude uses a tool for the user. The same call can be reported again.</summary>
    void Worked(string callId);
    /// <summary>Skyreach acknowledged a call of its own tools.</summary>
    void Output(string callId, string tool, string text);
}

/// <summary>Reads the rows of one turn of Skyreach's main chat.</summary>
/// <param name="sent">The ID that the message was sent with, or "".</param>
internal sealed class ClaudeTurn(string id, IClaudeListener listener, string sent = "")
{
    private readonly ClaudeTurnOrder _order = new(sent);
    internal const string ToolPrefix = "mcp__skyreach__";
    private readonly Dictionary<string, (string Tool, JsonElement Input)> _calls = [];
    private readonly StringBuilder _text = new();
    private string _message = "";
    // The message that was being written when the user added another one belongs to the answer before it.
    private string _before = "";
    // The message with the first work for the answer. Its calls are reported before its text is complete.
    private string? _firstWork;
    private bool _started;

    public bool Finished { get; private set; }
    /// <summary>How many commands and agents run in the background.</summary>
    public int Background => _background;
    private volatile int _background;
    private bool _hadBackground;
    /// <summary>How often the chat was shortened.</summary>
    public int Compactions { get; private set; }
    /// <summary>The model that wrote the last message, or the one it started with.</summary>
    public string Model { get; private set; } = "";
    /// <summary>The size of the chat in tokens, or 0 while nothing told it.</summary>
    public int Context { get; private set; }
    /// <summary>How long the cache of its last call lasts. Null while no call told it.</summary>
    public TimeSpan? CacheLasts { get; private set; }
    /// <summary>What Claude Code says went wrong, such as a used-up limit.</summary>
    public string Problem { get; private set; } = "";

    /// <summary>The size of the chat after a row, live or saved. Null when the row does not tell.</summary>
    internal static int? ContextOf(JsonElement row)
    {
        if (row.Bool("isSidechain") || row.Str("parent_tool_use_id").Length > 0) return null;
        if (row.Str("subtype") == "compact_boundary")
            return (int)(row.Prop("compact_metadata").Num("post_tokens") ?? row.Prop("compactMetadata").Num("postTokens") ?? 0);
        var message = row.Prop("message");
        if (row.Str("type") != "assistant" || message.Str("model") == "<synthetic>") return null;
        long Count(string name) => (long)(message.Prop("usage").Num(name) ?? 0);
        var size = Count("input_tokens") + Count("cache_read_input_tokens") + Count("cache_creation_input_tokens") + Count("output_tokens");
        return size > 0 ? (int)size : null;
    }

    /// <summary>What comes from here on answers a message that the user has just added.</summary>
    public void Restart()
    {
        _before = _message;
        _firstWork = null;
        // An addressed correction still belongs to the previous bubble. Discard its other output.
        foreach (var (key, call) in _calls)
            if (!CodexPresentation.IsCorrection(call.Tool, call.Input)) _calls.Remove(key);
        _text.Clear();
    }

    /// <summary>Claude has the added message only now. What it did since <see cref="Restart"/> was still for the one before.</summary>
    public void Taken() => _firstWork = null;

    /// <summary>True when the answer is complete and nothing runs in the background.</summary>
    public bool Accept(JsonElement row)
    {
        Read(row);
        return Finished && _background == 0;
    }

    private readonly ApiUsageTracker _usage = new();

    private void Read(JsonElement row)
    {
        if (row.Str("session_id") is { Length: > 0 } session && session != id) throw new ClaudeError(ClaudeCodeBackend.Changed);
        if (_order.IsEarlier(row)) return;
        if (_usage.Claude(row, out var key) is { } usage) listener.ReportUsage(id, usage, key);
        Context = ContextOf(row) ?? Context;
        CacheLasts = CacheLife.OfClaude(row) ?? CacheLasts;
        // A subagent works for the answer, but does not write it.
        if (row.Str("parent_tool_use_id").Length > 0) return;
        switch (row.Str("type"))
        {
            case "system" when row.Str("subtype") == "init" && !_started:
                _started = true;
                Model = row.Str("model", Model);
                listener.Started(row);
                break;
            case "system" when row.Str("subtype") == "init":
                listener.Begins();
                break;
            case "system" when row.Str("subtype") == "background_tasks_changed":
                _background = row.Items("tasks").Count();
                _hadBackground |= _background > 0;
                listener.BackgroundChanged();
                break;
            case "system" when row.Str("subtype") == "compact_boundary":
                Compactions++;
                listener.Compacted(id);
                break;
            case "stream_event":
                Stream(row.Prop("event"));
                break;
            case "assistant":
                Written(row);
                break;
            case "user":
                foreach (var part in row.Prop("message").Items("content"))
                    if (part.Str("type") == "tool_result" && _calls.Remove(part.Str("tool_use_id"), out var call) && IsAccepted(part)
                        && CodexPresentation.Text(call.Tool, call.Input) is { } output)
                        listener.Output(part.Str("tool_use_id"), call.Tool, output);
                break;
            case "result":
                var failed = row.Bool("is_error") || row.Str("subtype") != "success";
                if (failed && row.Str("result") is { Length: > 0 } reason) Problem = reason;
                if (failed && _started && _hadBackground)
                {
                    Finished = true;
                    _text.Clear();
                    var problem = Problem;
                    Problem = "";
                    listener.Failed(problem);
                    break;
                }
                if (failed || !_started) throw new ClaudeError(ClaudeCli.Failed);
                Finished = true;
                listener.Completed();
                break;
        }
    }

    internal static bool IsAccepted(JsonElement result)
    {
        if (result.Bool("is_error")) return false;
        var content = result.Prop("content");
        return (content.ValueKind == JsonValueKind.String ? content.GetString() : content.Items().FirstOrDefault().Str("text")) == CodexPresentation.Accepted;
    }

    private void Stream(JsonElement data)
    {
        switch (data.Str("type"))
        {
            case "message_start":
                _message = data.Prop("message").Str("id");
                _text.Clear();
                // After an added message, or after a complete answer that the same turn goes on from.
                if (!Finished) break;
                Finished = false;
                listener.Resumed();
                break;
            case "content_block_start" when data.Prop("content_block").Str("type") == "text" && _text.Length > 0:
                _text.Append("\n\n");
                break;
            case "content_block_delta" when data.Prop("delta").Str("type") == "text_delta" && _message != _before:
                _text.Append(data.Prop("delta").Str("text"));
                listener.Writing(_text.ToString());
                break;
            case "message_delta" when data.Prop("delta").Str("stop_reason") is { Length: > 0 } reason && _message != _before:
                var text = _text.ToString().Trim();
                _text.Clear();
                if (text.Length == 0) break;
                if (reason is "tool_use" or "pause_turn")
                {
                    // What comes with the call that ignores speech is only about that speech.
                    if (_calls.Values.All(c => c.Tool != CodexPresentation.IgnoreTool)) listener.Early(text, begun: _firstWork != null && _firstWork != _message);
                }
                else listener.Answer(text);
                break;
        }
    }

    /// <summary>Whether a part of a message does something for the user. Claude Code can have to look up a tool of Skyreach before it calls it.</summary>
    internal static bool IsWork(JsonElement part) => part.Str("type") == "tool_use" && part.Str("name") is var name && name != "ToolSearch"
        && !(name.StartsWith(ToolPrefix, StringComparison.Ordinal) && CodexPresentation.IsQuiet(name[ToolPrefix.Length..]));

    private void Written(JsonElement row)
    {
        var message = row.Prop("message");
        if (row.Str("error") is { Length: > 0 } error)
        {
            if (error == "authentication_failed") throw new ClaudeError(ClaudeCli.SignedOut);
            // Claude Code writes the reason as a message. The result tells whether the turn is over.
            Problem = ClaudeCli.LimitIn(row) ?? string.Join("\n", message.Items("content").Select(p => p.Str("text")).Where(t => t.Length > 0));
            return;
        }
        if (message.Str("model") is { Length: > 0 } model && model != "<synthetic>") Model = model;
        foreach (var part in message.Items("content"))
            if (IsWork(part)) listener.Worked(part.Str("id"));
        var earlier = message.Str("id") == _before && _before.Length > 0;
        if (!earlier && message.Items("content").Any(IsWork)) _firstWork ??= message.Str("id");
        foreach (var part in message.Items("content"))
            if (part.Str("type") == "tool_use" && part.Str("name").StartsWith(ToolPrefix, StringComparison.Ordinal))
            {
                var call = OnDemandTools.Unwrap(part.Str("name")[ToolPrefix.Length..], part.Prop("input").Clone());
                if (!earlier || CodexPresentation.IsCorrection(call.Tool, call.Args)) _calls[part.Str("id")] = call;
            }
    }
}

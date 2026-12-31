using System.Text.Json;
using System.Text.RegularExpressions;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>What a task does now, or did last.</summary>
/// <param name="Text">Such as "Bash: dotnet test", or "" before its first action.</param>
/// <param name="Progress">When anything last came from its agent, in UTC.</param>
public sealed record AgentStep(string Text, DateTime Progress)
{
    /// <summary>One step can take a while. From here on, the user may want to look.</summary>
    public static readonly TimeSpan StallsAfter = TimeSpan.FromMinutes(5);
    /// <summary>How long nothing came, once that is long. Otherwise null.</summary>
    public TimeSpan? Stalled(DateTime now) => now - Progress is var quiet && quiet >= StallsAfter ? quiet : null;
}

/// <summary>One thing that an agent did or does, for the details of a task. It is no part of what the agent writes.</summary>
/// <param name="Started">In UTC, or null when nothing told.</param>
/// <param name="Ended">In UTC, or null while it runs and when nothing told.</param>
public sealed record AgentTaskStep(string Id, string Text, DateTime? Started, DateTime? Ended, bool Runs)
{
    /// <summary>How long it took, or has run so far. Null when that is not known.</summary>
    public TimeSpan? Took(DateTime now) => (Runs ? now : Ended) - Started is { } time ? time < TimeSpan.Zero ? TimeSpan.Zero : time : null;
}

/// <summary>Follows the steps of one task. Events come from any thread.</summary>
internal sealed partial class AgentSteps
{
    private const int Longest = 90;
    private volatile AgentStep? _now;
    public AgentStep? Now => _now;

    internal const int Kept = 10;
    private readonly Lock _gate = new();
    private readonly List<AgentTaskStep> _list = [];
    // An agent can hand over all steps of a turn again.
    private readonly HashSet<string> _dropped = [];
    private readonly Dictionary<string, bool> _items = [];
    private volatile IReadOnlyList<AgentTaskStep> _latest = [];
    /// <summary>The last steps in the order they began. One that still runs stays, however many came after it.</summary>
    public IReadOnlyList<AgentTaskStep> Latest => _latest;

    private void Track(string id, string text, bool done, DateTime? started, DateTime? ended)
    {
        if (id.Length == 0) return;
        lock (_gate)
        {
            var at = _list.FindIndex(s => s.Id == id);
            if (at < 0)
            {
                if (text.Length == 0 || _dropped.Contains(id)) return;
                _list.Add(new(id, text, started, done ? ended : null, !done));
                if (_list.Count > Kept)
                {
                    var old = Math.Max(0, _list.FindIndex(s => !s.Runs));
                    _dropped.Add(_list[old].Id);
                    _list.RemoveAt(old);
                }
            }
            else
            {
                var step = _list[at];
                _list[at] = step with
                {
                    Text = text.Length > 0 ? text : step.Text, Started = step.Started ?? started,
                    Ended = step.Runs && done ? ended : step.Ended, Runs = step.Runs && !done
                };
            }
            _latest = [.. _list];
        }
    }

    /// <summary>The turn is over. What never told its end does not run any more.</summary>
    public void Finish()
    {
        lock (_gate)
        {
            if (!_list.Any(s => s.Runs)) return;
            for (var i = 0; i < _list.Count; i++) _list[i] = _list[i] with { Runs = false };
            _latest = [.. _list];
        }
    }

    /// <param name="at">When it happened, or null for now. An agent can hand over old events again.</param>
    public void Seen(string text = "", DateTime? at = null)
    {
        _now = new(text.Length > 0 ? text : _beforeRetry ?? _now?.Text ?? "", at ?? DateTime.UtcNow);
        _beforeRetry = null;
    }

    private volatile string? _beforeRetry;
    /// <summary>The agent sends a request to its provider again by itself. That shows until anything else comes.</summary>
    private void Retrying(string cause, double? attempt, double? most)
    {
        _beforeRetry ??= _now?.Text ?? "";
        _now = new(attempt is { } number && most is { } all ? Localizer.T("Temporary API error ({0}), retry {1} of {2}", cause, number, all) : Localizer.T("Temporary API error ({0}), retrying", cause), DateTime.UtcNow);
    }

    /// <summary>Codex reports an error of its provider and goes on by itself.</summary>
    public void CodexRetries(JsonElement error) => Retrying(CodexThreads.ErrorKind(error) is var (kind, status) ? TurnFailure.Describe(kind, status) : "", null, null);

    /// <summary>A row of Claude Code's output or transcript. Its notes about a command that still runs are no progress.</summary>
    public void Claude(JsonElement row)
    {
        if (row.Str("subtype") == "api_retry")
            Retrying(TurnFailure.Describe(row.Str("error"), row.Num("error_status") is { } status ? (int)status : null), row.Num("attempt"), row.Num("max_retries"));
        if (row.Str("type") is not ("assistant" or "user" or "stream_event" or "result")) return;
        DateTime? at = DateTime.TryParse(row.Str("timestamp"), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var time) ? time : null;
        var text = "";
        if (row.Str("type") is "assistant" or "user")
            foreach (var part in row.Prop("message").Prop("content").Items())
                if (part.Str("type") == "tool_use") Track(part.Str("id"), text = OfTool(part.Str("name"), part.Prop("input")), false, at ?? DateTime.UtcNow, null);
                else if (part.Str("type") == "tool_result") Track(part.Str("tool_use_id"), "", true, null, at ?? DateTime.UtcNow);
        if (row.Str("type") == "result") Finish();
        Seen(text, at);
    }

    /// <summary>An item of a Codex turn. The same one can come again, which is no progress.</summary>
    /// <param name="times">What came with the item and can tell its times.</param>
    /// <param name="done">Whether it is over, or null when only its state tells.</param>
    /// <param name="seen">When it happened if Codex does not tell, or null when that is not known.</param>
    public void Codex(JsonElement item, JsonElement times = default, bool? done = null, DateTime? seen = null)
    {
        var (id, over) = (item.Str("id"), done ?? item.Str("status") != "inProgress");
        lock (_gate)
        {
            if (id.Length > 0 && _items.TryGetValue(id, out var before) && (before || !over)) return;
            if (id.Length > 0) _items[id] = over;
        }
        var text = OfItem(item);
        DateTime? Time(string field) => (Milliseconds(times, field) ?? Milliseconds(item, field)) is { } at ? DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime : null;
        var ended = over ? Time("completedAtMs") ?? seen : null;
        var started = Time("startedAtMs") ?? (over ? Milliseconds(item, "durationMs") is { } took ? ended?.AddMilliseconds(-took) : null : seen);
        Track(id, text, over, started, ended);
        Seen(text);
    }

    private static long? Milliseconds(JsonElement of, string field) =>
        of.Prop(field) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) && number is >= 0 and < 100_000_000_000_000 ? number : null;

    private static string OfItem(JsonElement item) => item.Str("type") switch
    {
        "commandExecution" => Looks(item) is { Length: > 0 } looks ? looks : Text("Shell", Command(item.Str("command"))),
        "fileChange" => Text("Edit", string.Join(", ", item.Items("changes").Select(c => FileName(c.Str("path"))).Where(p => p.Length > 0).Distinct())),
        "mcpToolCall" => Text(item.Str("server"), item.Str("tool")),
        "webSearch" => Text("WebSearch", item.Str("query")),
        "dynamicToolCall" => Text(item.Str("namespace"), item.Str("tool")),
        "collabAgentToolCall" => Text("Agent", item.Str("tool")),
        "imageView" => Text("View image", FileName(item.Str("path"))),
        _ => ""
    };

    /// <summary>What a command only looks at, which Codex tells in place of a description. "" when it may do anything else.</summary>
    private static string Looks(JsonElement item)
    {
        var parts = item.Items("commandActions").Select<JsonElement, (string Tool, string About)>(a => a.Str("type") switch
        {
            "read" => ("Read", a.Str("name", FileName(a.Str("path")))),
            "search" => ("Search", a.Str("query", a.Str("path"))),
            "listFiles" => ("List files", a.Str("path")),
            _ => ("", "")
        }).ToList();
        if (parts.Any(p => p.Tool.Length == 0)) return "";
        return Text("", string.Join(" · ", parts.GroupBy(p => p.Tool).Select(g => Text(g.Key, string.Join(", ", g.Select(p => p.About).Where(a => a.Length > 0).Distinct())))));
    }

    /// <summary>An update of a turn over ACP, from Antigravity or DeepSeek Harness.</summary>
    public void Acp(JsonElement update)
    {
        var kind = update.Str("sessionUpdate");
        if (kind is "tool_call" or "tool_call_update")
        {
            var (id, text, now) = (update.Str("toolCallId"), OfCall(update), DateTime.UtcNow);
            Track(id, text, update.Str("status") is "completed" or "failed", now, now);
            // An update can be about an earlier step.
            Seen(kind == "tool_call" || _latest is [.., var last] && last.Id == id ? text : "");
        }
        else if (kind is "agent_message_chunk" or "agent_thought_chunk" or "plan") Seen();
    }

    private static string OfCall(JsonElement call)
    {
        var input = call.Prop("rawInput");
        // Antigravity asks its model for a summary of each call.
        var about = input.Str("toolSummary", call.Str("kind") == "execute" ? input.Str("description") : "");
        if (about.Length == 0) about = call.Str("title");
        if (about.Length == 0 && input.Str("CommandLine") is { Length: > 0 } command) return Text("Shell", Command(command));
        return Text("", about.Length > 0 ? about : call.Str("name"));
    }

    internal static string OfTool(string name, JsonElement input)
    {
        if (name.StartsWith("mcp__", StringComparison.Ordinal) && name.Split("__", 3) is [_, var server, var tool]) return Text(server, tool);
        string First(params string[] fields) => fields.Select(f => input.Str(f)).FirstOrDefault(t => t.Length > 0) ?? "";
        // For an entry of the to-do list, the description is the work itself.
        if (name is "TaskCreate" or "TaskUpdate") return Text(name, First("subject"));
        if (input.Str("description").Trim() is { Length: > 0 } description) return Text("", description);
        return Text(name, name switch
        {
            "Bash" or "PowerShell" => Command(input.Str("command")),
            "Read" or "Edit" or "Write" or "NotebookEdit" => FileName(First("file_path", "notebook_path")),
            _ => First("pattern", "query", "url", "skill")
        });
    }

    [GeneratedRegex("""^(?:"[^"]*?|[^"\s]*?)\b(?:powershell|pwsh|cmd|bash|sh)(?:\.exe)?"?\s+(?:-(?!c\b|lc\b|command\b)\S+\s+)*(?:-command|-lc|-c|/c)\s+""", RegexOptions.IgnoreCase)] private static partial Regex Shell();
    [GeneratedRegex("""^cd\s+(?:"[^"]*"|'[^']*'|\S+)\s*(?:&&|;|\n)\s*""", RegexOptions.IgnoreCase)] private static partial Regex Folder();

    /// <summary>A command without the shell around it and the folder it goes to first. Those say nothing about the work.</summary>
    private static string Command(string command)
    {
        command = command.Trim();
        if (Shell().Match(command) is { Success: true } shell)
        {
            command = command[shell.Length..].Trim();
            if (command.Length > 1 && command[0] is '"' or '\'' && command[^1] == command[0]) command = command[1..^1];
        }
        return Folder().Replace(command, "");
    }

    private static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    private static string Text(string tool, string about)
    {
        about = string.Join(' ', about.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var text = tool.Length == 0 ? about : about.Length == 0 ? tool : $"{tool}: {about}";
        return text.Length <= Longest ? text : text[..(char.IsHighSurrogate(text[Longest - 2]) ? Longest - 2 : Longest - 1)] + "…";
    }
}

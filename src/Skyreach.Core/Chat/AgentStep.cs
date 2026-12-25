using System.Text.Json;
using System.Text.RegularExpressions;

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

/// <summary>Follows the steps of one task. Events come from any thread.</summary>
internal sealed partial class AgentSteps
{
    private const int Longest = 90;
    private volatile AgentStep? _now;
    public AgentStep? Now => _now;

    /// <param name="at">When it happened, or null for now. An agent can hand over old events again.</param>
    public void Seen(string text = "", DateTime? at = null) => _now = new(text.Length > 0 ? text : _now?.Text ?? "", at ?? DateTime.UtcNow);

    /// <summary>A row of Claude Code's output or transcript. Its notes about a command that still runs are no progress.</summary>
    public void Claude(JsonElement row)
    {
        if (row.Str("type") is not ("assistant" or "user" or "stream_event" or "result")) return;
        DateTime? at = DateTime.TryParse(row.Str("timestamp"), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var time) ? time : null;
        var tool = row.Str("type") == "assistant" ? row.Prop("message").Prop("content").Items().LastOrDefault(p => p.Str("type") == "tool_use") : default;
        Seen(tool.ValueKind == JsonValueKind.Object ? OfTool(tool.Str("name"), tool.Prop("input")) : "", at);
    }

    /// <summary>An item of a Codex turn.</summary>
    public void Codex(JsonElement item) => Seen(item.Str("type") switch
    {
        "commandExecution" => Text("Shell", Command(item.Str("command"))),
        "fileChange" => Text("Edit", string.Join(", ", item.Items("changes").Select(c => FileName(c.Str("path"))).Where(p => p.Length > 0).Distinct())),
        "mcpToolCall" => Text(item.Str("server"), item.Str("tool")),
        "webSearch" => Text("WebSearch", item.Str("query")),
        _ => ""
    });

    /// <summary>An update of an Antigravity turn.</summary>
    public void Antigravity(JsonElement update)
    {
        if (update.Str("sessionUpdate") == "tool_call") Seen(Text("", update.Str("title", update.Str("name"))));
        else if (update.Str("sessionUpdate") is "agent_message_chunk" or "agent_thought_chunk" or "tool_call_update" or "plan") Seen();
    }

    internal static string OfTool(string name, JsonElement input)
    {
        if (name.StartsWith("mcp__", StringComparison.Ordinal) && name.Split("__", 3) is [_, var server, var tool]) return Text(server, tool);
        string First(params string[] fields) => fields.Select(f => input.Str(f)).FirstOrDefault(t => t.Length > 0) ?? "";
        return Text(name, name switch
        {
            "Bash" or "PowerShell" => Command(input.Str("command")),
            "Read" or "Edit" or "Write" or "NotebookEdit" => FileName(First("file_path", "notebook_path")),
            _ => First("description", "pattern", "query", "url", "skill")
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

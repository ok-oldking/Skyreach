using System.Text.Json;

namespace Skyreach.Core.Chat;

/// <summary>Only Claude Code's final permission_denials establish which calls did not run.</summary>
internal sealed class ClaudeDenials
{
    private readonly Dictionary<string, string> _tools = [];
    private readonly Dictionary<string, string> _reasons = [];

    public void ObserveResult(JsonElement row)
    {
        foreach (var denial in row.Items("permission_denials"))
        {
            var id = denial.Str("tool_use_id");
            // Extension names, tool inputs and explanations can contain private or untrusted text.
            var name = denial.Str("tool_name");
            _tools[id] = name is "Bash" or "PowerShell" or "Read" or "Write" or "Edit" or "Glob" or "Grep"
                or "WebFetch" or "WebSearch" or "Agent" or "NotebookEdit" ? name : "Other tool";
            RecordReason(id, denial.Prop("permissionDecision"));
        }
    }

    public void ObserveDecision(JsonElement row)
    {
        if (row.Str("type") != "user" || row.Bool("isSidechain") || row.Bool("isReplay")) return;
        var decision = row.Prop("permissionDecision");
        if (decision.Str("decision") != "reject") return;
        // A row-level decision cannot be attributed to one of several tool results.
        var results = row.Prop("message").Items("content").Where(p => p.Str("type") == "tool_result").Take(2).ToArray();
        if (results is [var result] && result.Bool("is_error")) RecordReason(result.Str("tool_use_id"), decision);
    }

    private void RecordReason(string id, JsonElement decision)
    {
        if (id.Length == 0 || decision.Str("decision") != "reject" || decision.Str("reasonCode") != "safetyCheck") return;
        _reasons[id] = decision.Str("circuitBreaker") == "dangerousRemoval"
            ? "safety check for potentially dangerous deletion" : "safety check";
    }

    public string Note(ClaudeSessions sessions, string sessionId, string? transcript, long start)
    {
        if (_tools.Count == 0) return "";
        // Some versions keep the structured decision only in the local transcript. Read just this run.
        if (_tools.Keys.Any(id => id.Length > 0 && !_reasons.ContainsKey(id)) &&
            (transcript ?? sessions.Transcript(sessionId)) is { } path)
        {
            new LineReader(path, start).Read(line =>
            {
                if (!line.Contains("\"permissionDecision\"", StringComparison.Ordinal)) return;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.Str("sessionId") == sessionId) ObserveDecision(doc.RootElement);
                }
                catch (JsonException) { } // A missing decision still leaves the final denial.
            });
        }

        var groups = _tools.GroupBy(pair => (Tool: pair.Value, Reason: _reasons.GetValueOrDefault(pair.Key, "permission denied, specific reason unavailable")));
        return $"\n\n[Skyreach: Claude Code refused and did not run {_tools.Count} action(s). " +
            "Skyreach received no approval request for these calls and did not review them. " +
            string.Join(". ", groups.Select(g => $"{g.Key.Tool} ×{g.Count()} ({g.Key.Reason})")) +
            ". Tell the user which actions did not run. Do not try to get around the refusal.]";
    }
}

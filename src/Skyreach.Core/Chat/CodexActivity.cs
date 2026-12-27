using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>
/// Whether the running turn of a chat can be waiting for the user. The app server tells about approvals only the app that runs the
/// turn. The chat's file shows what is needed to rule most of them out: the turn's approval policy, and each tool call from when
/// it is made until it has its result. While Codex thinks or writes its answer, no call is open and nothing is saved for minutes.
/// </summary>
internal sealed partial class CodexActivity(string path)
{
    internal enum Wait
    {
        /// <summary>The file does not tell.</summary>
        Unknown,
        /// <summary>Codex works, and nothing it does now can wait for the user.</summary>
        None,
        /// <summary>A tool call takes long. It may be a long command, or it may wait for the user.</summary>
        Possible,
        /// <summary>The open tool call needs an approval. Whether the user has given it already is not saved.</summary>
        Approval,
        /// <summary>A synchronous request_user_input call has no answer yet.</summary>
        Question
    }

    private sealed record Call(DateTime Since, bool Question, bool Asks);
    private readonly LineReader _file = new(path);
    private readonly Dictionary<string, Call> _open = [];
    private bool _started, _running, _asksUser, _asksAlways;
    public string? RequestId { get; private set; }

    [GeneratedRegex("""sandbox_permissions["']?\s*:\s*["'`](require_escalated|with_additional_permissions)""")]
    private static partial Regex Escalates();

    /// <param name="after">How long a call may take before it counts.</param>
    public Wait Read(TimeSpan after)
    {
        RequestId = null;
        if (!_file.Read(Accept) || !_started) return Wait.Unknown;
        if (!_running) return Wait.None;
        RequestId = _open.FirstOrDefault(c => c.Value.Question).Key;
        if (RequestId != null) return Wait.Question;
        if (!_asksUser) return Wait.None;
        var calls = _open.Where(c => DateTime.UtcNow - c.Value.Since >= after).ToList();
        RequestId = calls.FirstOrDefault(c => c.Value.Asks || _asksAlways).Key;
        return calls.Count == 0 ? Wait.None : RequestId != null ? Wait.Approval : Wait.Possible;
    }

    private void Accept(string line)
    {
        if (!line.Contains("\"turn_context\"", StringComparison.Ordinal) && !line.Contains("\"task_", StringComparison.Ordinal)
            && !line.Contains("\"turn_aborted\"", StringComparison.Ordinal) && !line.Contains("_call", StringComparison.Ordinal)) return;
        JsonElement row;
        try { row = JsonSerializer.Deserialize<JsonElement>(line); }
        catch (JsonException) { return; }
        var data = row.Prop("payload");
        switch (row.Str("type"), data.Str("type"))
        {
            case ("turn_context", _):
                _started = true;
                var policy = data.Prop("approval_policy");
                // With "never", Codex refuses instead of asking. With another reviewer, that one is asked.
                _asksUser = policy.ValueKind != JsonValueKind.String || policy.GetString() != "never";
                if (data.Str("approvals_reviewer") is not ("" or "user")) _asksUser = false;
                _asksAlways = data.Str("approval_policy") == "untrusted";
                break;
            case ("event_msg", "task_started"):
                _running = true;
                _open.Clear();
                break;
            case ("event_msg", "task_complete" or "turn_aborted"):
                _running = false;
                break;
            case ("response_item", "function_call" or "custom_tool_call"):
                if (data.Str("name") == "sleep" || data.Str("call_id") is not { Length: > 0 } id) break;
                var since = DateTime.TryParse(row.Str("timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
                    ? at : DateTime.UtcNow;
                _open[id] = new(since, data.Str("name") == "request_user_input", Escalates().IsMatch(data.Str("arguments") + data.Str("input")));
                break;
            case ("response_item", "function_call_output" or "custom_tool_call_output"):
                _open.Remove(data.Str("call_id"));
                break;
        }
    }
}

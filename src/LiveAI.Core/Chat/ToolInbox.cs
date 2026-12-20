using System.Text.Json;
using LiveAI.Core.Configuration;

namespace LiveAI.Core.Chat;

/// <summary>Only the UI may approve a request. No model call writes settings or sends a message directly.</summary>
public sealed class ToolInbox
{
    public sealed record Request(string Id, string Tool, string Value, string? Setting = null,
        RecentChat? Target = null, ReviewedPreference? Memory = null, string? Evidence = null);
    private readonly Dictionary<string, string> _status = [];
    private readonly Dictionary<(string Tool, string Value, string? Target), string> _seen = [];
    public Request? Pending { get; private set; }
    public void Finish(string id, string status)
    {
        if (Pending?.Id == id) Pending = null;
        if (_status.ContainsKey(id)) _status[id] = status;
    }

    public ToolResult Propose(string name, JsonElement args, RecentChat? target, string? userMessage)
    {
        static string Field(JsonElement value, string key) =>
            value.Prop(key).ValueKind == JsonValueKind.String ? value.Str(key).Trim() : "";
        if (name == "request_status") return _status.TryGetValue(Field(args, "id"), out var status)
            ? new(status) : new("Unknown request.", true);
        var id = Guid.NewGuid().ToString("N");
        Request proposal;
        switch (name)
        {
            case "change_setting":
                var setting = Field(args, "setting");
                var value = args.Prop("value");
                if (!(setting == "auto_hide" && value.ValueKind is JsonValueKind.True or JsonValueKind.False ||
                      setting == "pet_idle_seconds" && value.ValueKind == JsonValueKind.Number &&
                      value.TryGetInt32(out var seconds) && seconds is >= 1 and <= 3600))
                    return new("Invalid setting or value.", true);
                proposal = new(id, name, value.GetRawText(), Setting: setting);
                break;
            case "memory_propose":
                var memory = new ReviewedPreference(Field(args, "topic"), Field(args, "preference"));
                var quote = Field(args, "evidence");
                if (!memory.Valid || quote.Length is < 3 or > 240 || userMessage?.Contains(quote, StringComparison.Ordinal) != true)
                    return new("Only explicit preferences in the current managed chat message can be proposed.", true);
                proposal = new(id, name, memory.ToString(), Memory: memory, Evidence: quote);
                break;
            case "send_to_session":
                var text = Field(args, "message");
                if (target == null || target.IsCurrent || target.StartsChat || target.Target.Length == 0 ||
                    target.Target != Field(args, "session") || text.Length is 0 or > 2000)
                    return new("Choose a destination in LiveAI first.", true);
                proposal = new(id, name, text, Target: target);
                break;
            default: return new("Unknown tool.", true);
        }

        var key = (name, proposal.Value, proposal.Target?.Target ?? proposal.Setting);
        if (_seen.TryGetValue(key, out var previous)) return new($"{previous} {_status[previous]}");
        if (Pending != null || _seen.Count >= 100) return new("Review the pending request or reconnect.", true);
        _seen[key] = id;
        _status[id] = "awaiting user review";
        Pending = proposal;
        return new($"Request {id} awaits review in LiveAI. Tell the user and finish this turn. Do not poll.");
    }
}

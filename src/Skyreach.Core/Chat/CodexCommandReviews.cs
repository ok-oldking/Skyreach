using System.Collections.Concurrent;
using System.Text.Json;

namespace Skyreach.Core.Chat;

/// <summary>One v2 callback. A retry or a subcommand can have the same itemId and a different RPC id.</summary>
internal sealed class CodexCommandReview(JsonElement id, JsonElement data, bool elicitation = false)
{
    public long Received { get; } = System.Diagnostics.Stopwatch.GetTimestamp();
    public const string Method = "item/commandExecution/requestApproval";
    public const string Elicitation = "mcpServer/elicitation/request";
    public bool IsMcp => elicitation;
    public JsonElement Id => id;
    public JsonElement Data => data;
    public string Thread => data.Str("threadId");
    public string Turn => data.Str("turnId");
    private readonly TaskCompletionSource<string?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<string?> Answer => _answer.Task;
    public bool Decide(bool allow) => _answer.TrySetResult(allow ? "accept" : CancelsTurn ? "cancel" : "decline");
    public void Cancel()
    {
        if (IsMcp) _answer.TrySetResult("cancel");
        else Decide(false);
    }
    public void Withdraw() => _answer.TrySetResult(null);

    private bool Offered(string value) => data.Prop("availableDecisions").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
        data.Items("availableDecisions").Any(d => d.ValueKind == JsonValueKind.String && d.GetString() == value);
    public bool CancelsTurn => !IsMcp && !Offered("decline") && Offered("cancel");

    // Only a one-shot tool approval. Never synthesize input for a form or follow a URL.
    private bool CanConfirmTool()
    {
        var schema = data.Prop("requestedSchema");
        var meta = data.Prop("_meta");
        static bool Text(JsonElement obj, string key) =>
            obj.Prop(key).ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(obj.Str(key));
        return Text(data, "threadId") && Text(data, "turnId") && Text(data, "serverName") && Text(data, "message")
            && data.Str("mode") == "form" && schema.Str("type") == "object"
            && schema.Prop("properties").ValueKind == JsonValueKind.Object && !schema.Prop("properties").EnumerateObject().Any()
            && (schema.Prop("required").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                || schema.Prop("required").ValueKind == JsonValueKind.Array && schema.Prop("required").GetArrayLength() == 0)
            && meta.Str("codex_approval_kind") == "mcp_tool_call"
            && (meta.Prop("codex_request_type").ValueKind == JsonValueKind.Undefined || meta.Str("codex_request_type") == "approval_request")
            && Text(meta, "tool_name") && meta.Prop("tool_params").ValueKind == JsonValueKind.Object
            && KnownPersistenceOptions(meta.Prop("persist"))
            && meta.Prop("codex_requires_user_input").ValueKind is JsonValueKind.Undefined or JsonValueKind.False
            && meta.Prop("codex_strict_auto_review").ValueKind is JsonValueKind.Undefined or JsonValueKind.False;
    }

    // Codex 0.180 offers these choices in the request. Only response _meta would select one.
    private static bool KnownPersistenceOptions(JsonElement persist) => persist.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null => true,
        JsonValueKind.String => persist.GetString() is "session" or "always",
        JsonValueKind.Array => persist.GetArrayLength() == 2
            && persist[0].ValueKind == JsonValueKind.String && persist[0].ValueEquals("session")
            && persist[1].ValueKind == JsonValueKind.String && persist[1].ValueEquals("always"),
        _ => false
    };

    // Never offer session grants, rule edits, extra permission profiles or a decision the server did not offer.
    public bool CanAsk
    {
        get
        {
            if (IsMcp) return CanConfirmTool();
            return Thread.Length > 0 && Turn.Length > 0 && data.Str("itemId").Length > 0
                && data.Str("kind", "command") == "command" && data.Prop("command").ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(data.Str("command"))
                && data.Prop("additionalPermissions").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                && data.Prop("networkApprovalContext").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                && Offered("accept") && (Offered("decline") || CancelsTurn);
        }
    }
}

/// <summary>Per connection. The reader must keep handling replies, withdrawals and other requests while the user decides.</summary>
internal sealed class CodexCommandReviews
{
    private readonly ConcurrentDictionary<string, CodexCommandReview> _pending = new();
    public Action<CodexCommandReview>? Requested { get; set; }

    internal TimeSpan ReviewTimeout { get; init; } = TimeSpan.FromMinutes(5);
    public bool Handles(string method) =>
        Requested != null && method is CodexCommandReview.Method or CodexCommandReview.Elicitation;

    public async Task<object?> ReplyAsync(JsonElement request)
    {
        var id = request.Prop("id");
        var review = new CodexCommandReview(id, request.Prop("params"), request.Str("method") == CodexCommandReview.Elicitation);
        var key = id.GetRawText();
        if (!_pending.TryAdd(key, review)) return null;
        try
        {
            if (Requested is not { } ask || !review.CanAsk)
                return new { jsonrpc = "2.0", id, error = new { code = -32601, message = review.IsMcp
                    ? "Skyreach cannot handle this MCP elicitation." : "Skyreach cannot review this command." } };
            ask(review);
            using var timeout = new CancellationTokenSource(ReviewTimeout);
            using var registration = timeout.Token.Register(review.Cancel);
            var decision = await review.Answer;
            if (decision == null) return null;
            if (review.IsMcp)
                return new { jsonrpc = "2.0", id, result = new { action = decision, content = decision == "accept" ? new { } : null } };
            return new { jsonrpc = "2.0", id, result = new { decision } };
        }
        finally { _pending.TryRemove(key, out _); }
    }

    public void Observe(string method, JsonElement data)
    {
        if (_pending.IsEmpty || method is not ("serverRequest/resolved" or "turn/completed" or "item/completed")) return;
        foreach (var review in _pending.Values)
        {
            if (review.Thread != data.Str("threadId")) continue;
            if (method == "serverRequest/resolved" && JsonElement.DeepEquals(review.Id, data.Prop("requestId"))
                || method == "turn/completed" && review.Turn == data.Prop("turn").Str("id")
                || method == "item/completed" && !review.IsMcp && review.Turn == data.Str("turnId") && review.Data.Str("itemId") == data.Prop("item").Str("id"))
                review.Withdraw();
        }
    }

    public void Close()
    {
        foreach (var review in _pending.Values) review.Withdraw();
    }
}

using System.Collections.Concurrent;
using System.Text.Json;

namespace Skyreach.Core.Chat;

/// <summary>One v2 callback. A retry or a subcommand can have the same itemId and a different RPC id.</summary>
internal sealed class CodexCommandReview(JsonElement id, JsonElement data)
{
    public long Received { get; } = System.Diagnostics.Stopwatch.GetTimestamp();
    public const string Method = "item/commandExecution/requestApproval";
    public JsonElement Id => id;
    public JsonElement Data => data;
    public string Thread => data.Str("threadId");
    public string Turn => data.Str("turnId");
    private readonly TaskCompletionSource<string?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<string?> Answer => _answer.Task;
    public bool Decide(bool allow) => _answer.TrySetResult(allow ? "accept" : CancelsTurn ? "cancel" : "decline");
    public void Withdraw() => _answer.TrySetResult(null);

    private bool Offered(string value) => data.Prop("availableDecisions").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
        data.Items("availableDecisions").Any(d => d.ValueKind == JsonValueKind.String && d.GetString() == value);
    public bool CancelsTurn => !Offered("decline") && Offered("cancel");

    // Never offer session grants, rule edits, extra permission profiles or a decision the server did not offer.
    public bool CanAsk
    {
        get
        {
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

    public async Task<object?> ReplyAsync(JsonElement request)
    {
        var id = request.Prop("id");
        var review = new CodexCommandReview(id, request.Prop("params"));
        var key = id.GetRawText();
        if (!_pending.TryAdd(key, review)) return null;
        try
        {
            if (Requested is not { } ask || !review.CanAsk)
                return new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Skyreach cannot review this command." } };
            ask(review);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            using var registration = timeout.Token.Register(() => review.Decide(false));
            var decision = await review.Answer;
            return decision == null ? null : new { jsonrpc = "2.0", id, result = new { decision } };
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
                || method == "item/completed" && review.Turn == data.Str("turnId") && review.Data.Str("itemId") == data.Prop("item").Str("id"))
                review.Withdraw();
        }
    }

    public void Close()
    {
        foreach (var review in _pending.Values) review.Withdraw();
    }
}

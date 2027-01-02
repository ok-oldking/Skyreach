using System.Collections.Concurrent;
using System.Text.Json;

namespace Skyreach.Core.Chat;

/// <summary>One v2 callback. A retry or a subcommand can have the same itemId and a different RPC id.</summary>
internal sealed class CodexCommandReview(JsonElement id, JsonElement data)
{
    public long Received { get; } = System.Diagnostics.Stopwatch.GetTimestamp();
    public const string Method = "item/commandExecution/requestApproval";
    public JsonElement Id => id;
    public TemporaryBuilds? Builds { get; set; }
    public JsonElement Data => data;
    public string Thread => data.Str("threadId");
    public string Turn => data.Str("turnId");
    // Keep no raw commands for replay detection. A new item or RPC id cannot undo a refusal.
    public string ActionKey => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new[] { Thread, Turn, data.Str("cwd"), data.Str("command") })));
    private readonly TaskCompletionSource<string?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<string?> Answer => _answer.Task;
    public Action? OnTimeout { get; set; }
    /// <summary>The answer "accept" is with Codex. Not called when it was withdrawn or could not be sent.</summary>
    public Action? OnAccepted { get; set; }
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
internal sealed class CodexCommandReviews(TimeProvider? clock = null)
{
    private readonly ConcurrentDictionary<string, CodexCommandReview> _pending = new();
    // One decision per RPC on this connection, including delayed duplicates after a refusal.
    private readonly HashSet<string> _seen = [];
    public Action<CodexCommandReview>? Requested { get; set; }

    public async Task<object?> ReplyAsync(JsonElement request) => (await AnswerAsync(request)).Reply;

    /// <summary>Sends the answer, if there is one, and only then tells that it was given.</summary>
    public async Task ReplyAsync(JsonElement request, Func<object, Task> send)
    {
        var (reply, accepted) = await AnswerAsync(request);
        if (reply == null) return;
        await send(reply);
        try { accepted?.Invoke(); }
        catch (Exception error) when (error is not OutOfMemoryException) { Diagnostics.Log.Warning($"Could not tell about an approved command ({error.GetType().Name})."); }
    }

    private async Task<(object? Reply, Action? Accepted)> AnswerAsync(JsonElement request)
    {
        var id = request.Prop("id");
        var review = new CodexCommandReview(id, request.Prop("params"));
        var key = id.ValueKind == JsonValueKind.String ? "s" + id.GetString() : id.GetRawText();
        lock (_seen)
        {
            if (!_seen.Add(key))
            {
                // A reused id with a different payload invalidates the original decision too.
                if (_pending.TryGetValue(key, out var prior) && prior.Data.GetRawText() != review.Data.GetRawText())
                    prior.Decide(false);
                return default;
            }
            _pending[key] = review;
        }
        try
        {
            if (Requested is not { } ask || !review.CanAsk)
                return (new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Skyreach cannot review this command." } }, null);
            ask(review);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5), clock ?? TimeProvider.System);
            // Only the winning decision counts. Finish recording it before sending the reply to Codex.
            using var registration = timeout.Token.Register(() =>
            {
                if (review.Decide(false)) review.OnTimeout?.Invoke();
            });
            var decision = await review.Answer;
            return decision == null ? default : (new { jsonrpc = "2.0", id, result = new { decision } }, decision == "accept" ? review.OnAccepted : null);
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

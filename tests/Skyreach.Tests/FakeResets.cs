using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>A Codex account that only exists here, with its limits and manual resets. No request leaves the test.</summary>
internal sealed class FakeResets : ICodexAppServer
{
    public int Used5Hours = 100, UsedWeek = 40;
    /// <summary>Null leaves the part out of the answer.</summary>
    public int? Available = 2;
    /// <summary>ID, status, and when it expires.</summary>
    public List<(string Id, string Status, DateTime? Expires)> Credits = [];
    public DateTime Resets5Hours = DateTime.UtcNow.AddHours(3);
    public bool NoLimits { get; set; }
    public bool NoDetails { get; set; }
    /// <summary>What the next requests to use a reset do instead of using one. Each entry is for one request.</summary>
    public readonly Queue<Func<FakeResets, CancellationToken, Task<string>>> Next = new();
    public readonly List<(string Key, string? Credit)> Requests = [];
    public readonly List<bool> Reads = [];
    /// <summary>The keys that used a reset.</summary>
    public readonly HashSet<string> Spent = [];
    public event Action<string, JsonElement>? Notified { add { } remove { } }

    /// <summary>What the provider does: a key uses one reset at most.</summary>
    public string Use(string key)
    {
        if (Spent.Contains(key)) return "alreadyRedeemed";
        if (Available is null or 0) return "noCredit";
        Spent.Add(key);
        (Available, Used5Hours, UsedWeek) = (Available - 1, 0, 0);
        return "reset";
    }

    public async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
    {
        var asked = JsonSerializer.SerializeToElement(parameters);
        switch (method)
        {
            case "account/rateLimits/read":
                var details = !asked.Bool("excludeResetCreditDetails");
                lock (Reads) Reads.Add(details);
                if (NoLimits) throw new CodexAppServerException("The usage service is away.", refused: true, code: -32603);
                if (details && NoDetails) throw new CodexAppServerException("There are no details.", refused: true, code: -32603);
                static long Unix(DateTime time) => new DateTimeOffset(time).ToUnixTimeSeconds();
                var answer = new Dictionary<string, object?>
                {
                    ["rateLimits"] = new
                    {
                        limitId = "codex",
                        primary = new { usedPercent = Used5Hours, windowDurationMins = 300, resetsAt = Unix(Resets5Hours) },
                        secondary = new { usedPercent = UsedWeek, windowDurationMins = 10080, resetsAt = Unix(DateTime.UtcNow.AddDays(5)) }
                    }
                };
                if (Available is { } count)
                    answer["rateLimitResetCredits"] = new
                    {
                        availableCount = count,
                        credits = details ? Credits.Select(c => new { id = c.Id, status = c.Status, resetType = "codexRateLimits", grantedAt = 1, expiresAt = c.Expires is { } at ? Unix(at) : (long?)null }).ToArray() : null
                    };
                return JsonSerializer.SerializeToElement(answer);
            case AgentTasks.UseResetMethod:
                var key = asked.Str("idempotencyKey");
                lock (Requests) Requests.Add((key, asked.Prop("creditId").GetStringOrNull()));
                var outcome = Next.TryDequeue(out var next) ? await next(this, token) : Use(key);
                return JsonSerializer.SerializeToElement(new { outcome });
            default:
                return JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() });
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static Func<FakeResets, CancellationToken, Task<string>> Says(string outcome) => (_, _) => Task.FromResult(outcome);
    public static Func<FakeResets, CancellationToken, Task<string>> Fails(int? code = null) =>
        (_, _) => throw new CodexAppServerException("Synthetic failure", refused: code != null, code: code);
    /// <summary>The reset is used, but the answer gets lost.</summary>
    public static Func<FakeResets, CancellationToken, Task<string>> UsesButFails() => (server, _) =>
    {
        server.Use(server.Requests[^1].Key);
        throw new CodexAppServerException("Synthetic lost connection");
    };
}

internal static class FakeResetsJson
{
    public static string? GetStringOrNull(this JsonElement element) => element.ValueKind == JsonValueKind.String ? element.GetString() : null;
}

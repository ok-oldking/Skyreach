using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Skyreach.Core.Chat.Antigravity;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>One limit of a subscription. Everything that uses the account counts towards it, not only Skyreach.</summary>
/// <param name="Group">The models it is for, or "" for all.</param>
/// <param name="Minutes">How long its window is, as the provider says, or 0 when it does not.</param>
/// <param name="Left">Percent of the limit that is left, from 0 to 100.</param>
/// <param name="Resets">In UTC, or null when the provider names no time.</param>
public sealed record UsageLimit(string Group, int Minutes, double Left, DateTime? Resets);

/// <param name="Read">When the limits were read, in UTC. Older than the last try when that failed.</param>
/// <param name="Problem">Why the last try gave nothing, or "".</param>
public sealed record AgentLimits(string App, IReadOnlyList<UsageLimit> Limits, DateTime Read, string Problem = "")
{
    // Keep just one previous sample alongside the reading, even across concurrent cache refreshes.
    internal AgentLimits? Previous { get; init; }

    /// <summary>What the user can redeem by hand, or null when the provider does not tell.</summary>
    public ManualResets? ManualResets { get; init; }

    /// <summary>
    /// A manual reset would help now: the account has one, and the 5-hour or the weekly limit is used up, or one is about to expire. A limit whose window has
    /// started again since, or one for a single model, does not count.
    /// </summary>
    /// <param name="retry">The user goes on with an attempt that they confirmed on current numbers, so the last ones count also when no new ones came.</param>
    public bool CanUseReset(DateTime now, bool retry = false) => ManualResets is { Available: > 0 } resets && (Problem.Length == 0 || retry) &&
        (resets.Expiring(now) != null || Limits.Any(l => l is { Group: "", Minutes: 5 * 60 or 7 * 24 * 60, Left: <= 0 } && (l.Resets == null || l.Resets > now)));

    internal static string? Family(string? model) => model == null ? null :
        new[] { "Gemini", "Claude", "GPT" }.FirstOrDefault(f => model.Contains(f, StringComparison.OrdinalIgnoreCase));

    // Antigravity reports independent groups. Default and unresolved tiers use Gemini.
    // Keep an explicit Claude/GPT selection bound to its own quota.
    internal AgentLimits ForModel(string? model)
    {
        if (App != AntigravityStore.App || !Limits.Any(l => Family(l.Group) != null)) return this;
        var family = Family(model) ?? "Gemini";
        return this with { Limits = Limits.Where(l => l.Group.Length == 0 ||
            l.Group.Contains(family, StringComparison.OrdinalIgnoreCase)).ToArray() };
    }
}

/// <summary>
/// How much of their subscriptions the agents have left. Each one is asked through its own program, without a model and without its sign-in ever reaching
/// Skyreach. A read can take seconds and start a process. Background refresh, rings and new tasks share one read per agent.
/// </summary>
public sealed class UsageLimits : IAsyncDisposable
{
    public const string NoLimits = "This sign-in has no subscription limits to show.",
        NotInstalled = "Not installed", SignedOut = "Not signed in", Failed = "Could not read the limits.";
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Minimum = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
    public static IReadOnlyList<(string App, string Name)> Agents =>
        ChatProviders.All.Select(p => (p.App, p.Name)).ToArray();

    // Unmetered routes can cost money. A missing meter is different from a temporarily failed reading.
    internal static bool ReportsUsage(string app) => app != Dsh.DshBackend.Id && CodexAccounts.Of(app)?.ReportsUsage != false;

    private sealed record Reading(IReadOnlyList<UsageLimit> Limits, ManualResets? Resets = null);

    private readonly IReadOnlyDictionary<string, Func<CancellationToken, Task<Reading>>> _readers;
    private readonly ConcurrentDictionary<string, AgentLimits> _known = new();
    // A short, in-memory history for comparing the work done between readings.
    // Do not retain manual reset details or collect any additional usage data.
    internal sealed record Sample(DateTime Started, DateTime Ended, IReadOnlyList<UsageLimit> Limits);
    private readonly Dictionary<string, Queue<Sample>> _recent = [];
    internal Sample[] Recent(string app)
    {
        lock (_gate) return _recent.TryGetValue(app, out var reads) ? reads.ToArray() : [];
    }
    private readonly Dictionary<string, Task<AgentLimits>> _running = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, DateTime> _retryAfter = [];
    private ITimer? _timer;
    private readonly Lock _gate = new();
    internal Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;

    /// <param name="codex">Asks Codex over a connection that may be open already.</param>
    public UsageLimits(Func<CancellationToken, Task<JsonElement>> codex) : this((_, token) => codex(token)) { }

    /// <param name="codex">Asks a Codex account ("codex" or "codex@id") over its connection.</param>
    /// <param name="resets">The same with the details of its manual resets. Only used for an account that has some.</param>
    public UsageLimits(Func<string, CancellationToken, Task<JsonElement>> codex, Func<string, CancellationToken, Task<JsonElement>>? resets = null) => _readers = BuildReaders(codex, resets);

    private static Dictionary<string, Func<CancellationToken, Task<Reading>>> BuildReaders(Func<string, CancellationToken, Task<JsonElement>> codex, Func<string, CancellationToken, Task<JsonElement>>? resets)
    {
        var readers = new Dictionary<string, Func<CancellationToken, Task<Reading>>>
        {
            [AntigravityStore.App] = async token => new(OfAntigravity(await AntigravityCli.UsageAsync(token)))
        };
        foreach (var account in ClaudeAccounts.All)
        {
            var current = account;
            readers[current.App] = async token =>
            {
                if (!ClaudeAccounts.Exists(current)) throw new AgentError(ClaudeAccounts.Missing(current.App));
                return new(OfClaude(await ClaudeCli.UsageAsync(ClaudeCli.Find() ?? throw new AgentError(NotInstalled), token, current)));
            };
        }
        foreach (var account in CodexAccounts.All)
        {
            var current = account;
            readers[current.App] = current.ReportsUsage
                ? async token =>
                {
                    var answer = await codex(current.App, token);
                    return new(OfCodex(answer), await WithDetailsAsync(ManualResets.Of(answer), resets, current.App, token));
                }
                : _ => Task.FromResult(new Reading([]));
        }
        return readers;
    }

    /// <summary>When each reset expires. The limits do not wait long for it and also count without it.</summary>
    private static async Task<ManualResets?> WithDetailsAsync(ManualResets? resets, Func<string, CancellationToken, Task<JsonElement>>? ask, string app, CancellationToken token)
    {
        if (resets is not { Available: > 0 } || ask == null) return resets;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            return resets with { Known = ManualResets.Of(await ask(app, limit.Token))?.Known ?? [] };
        }
        catch (Exception error)
        {
            Log.Warning($"Could not read when the manual resets of {app} expire ({error.GetType().Name}).");
            return resets;
        }
    }

    internal UsageLimits(IReadOnlyDictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>> readers) =>
        _readers = readers.ToDictionary(r => r.Key, r => (Func<CancellationToken, Task<Reading>>)(async token => new(await r.Value(token))));

    /// <summary>What was read last, or null.</summary>
    public AgentLimits? Known(string app) => _known.GetValueOrDefault(app);

    public void StartRefreshing(TimeProvider? clock = null)
    {
        lock (_gate)
        {
            if (_timer != null || _stop.IsCancellationRequested) return;
            _timer = (clock ?? TimeProvider.System).CreateTimer(_ => Refresh(), null, RefreshInterval, RefreshInterval);
        }
        Refresh();
    }

    // Explicit readings for a task or a reset are independent of background monitoring.
    internal Func<string, bool>? Monitored { get; set; }

    private void Refresh()
    {
        foreach (var app in _readers.Keys)
            if (Monitored?.Invoke(app) != false) _ = RefreshAsync(app);
    }

    // Hover and scheduled reads bypass the five-minute task cache, but share a
    // one-minute minimum since the last successful read, regardless of its source.
    public Task<AgentLimits> RefreshAsync(string app) => ReadAsync(app, Minimum);

    public async ValueTask DisposeAsync()
    {
        Task[] pending;
        lock (_gate)
        {
            _timer?.Dispose();
            if (_stop.IsCancellationRequested) return;
            _stop.Cancel();
            pending = _running.Values.ToArray();
        }
        await Task.WhenAll(pending).ConfigureAwait(false);
        _stop.Dispose();
    }

    /// <summary>It never throws. A failed try keeps what was known, with its time.</summary>
    /// <param name="again">Ask even when the last answer is recent.</param>
    public Task<AgentLimits> ReadAsync(string app, bool again = false) => ReadAsync(app, again ? TimeSpan.Zero : Fresh);

    /// <summary>
    /// Something has just changed the limits, so neither a read that began before nor the pause after a failed one counts.
    /// </summary>
    internal async Task<AgentLimits> ReadAnewAsync(string app)
    {
        Task? running;
        lock (_gate) running = _running.GetValueOrDefault(app);
        if (running != null) await running;
        lock (_gate) _retryAfter.Remove(app);
        return await ReadAsync(app, again: true);
    }

    private Task<AgentLimits> ReadAsync(string app, TimeSpan age)
    {
        lock (_gate)
        {
            if (_running.TryGetValue(app, out var running) && !running.IsCompleted) return running;
            if (_stop.IsCancellationRequested) return Task.FromResult(Known(app) ?? new(app, [], Now(), Failed));
            var now = Now();
            if (Known(app) is { } known)
            {
                if (known.Problem.Length > 0 && now < _retryAfter.GetValueOrDefault(app)) return Task.FromResult(known);
                if (known.Problem.Length == 0 && now - known.Read < age &&
                    (age == Minimum || known.Limits.All(l => l.Resets == null || l.Resets > now))) return Task.FromResult(known);
            }
            return _running[app] = Task.Run(async () =>
            {
                var result = await AskAsync(app);
                // Do not hammer a throttled service or repeatedly start a missing/signed-out CLI.
                if (result.Problem.Length > 0)
                    lock (_gate) _retryAfter[app] = Now().AddMinutes(result.Problem == Failed ? 15 : 30);
                return result;
            });
        }
    }

    private async Task<AgentLimits> AskAsync(string app)
    {
        string problem;
        try
        {
            if (app == Dsh.DshBackend.Id) return _known[app] = new(app, [], Now(), "Quota unknown");
            if (!_readers.TryGetValue(app, out var reader))
                return _known[app] = new(app, [], Now(), ClaudeAccounts.IsSecondary(app) ? ClaudeAccounts.Missing(app) : NoLimits);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(40));
            limit.Token.ThrowIfCancellationRequested();
            var started = Now();
            var (limits, resets) = await reader(limit.Token);
            if (limits.Count > 0)
            {
                var previous = Known(app);
                var current = new AgentLimits(app, limits, Now());
                lock (_gate)
                {
                    if (!_recent.TryGetValue(app, out var reads)) _recent[app] = reads = new();
                    reads.Enqueue(new(started, current.Read, limits));
                    while (reads.Count > 32 || current.Read - reads.Peek().Ended > TimeSpan.FromHours(5)) reads.Dequeue();
                }
                return _known[app] = current with
                {
                    ManualResets = resets,
                    Previous = previous is { Limits.Count: > 0 } ? previous with { Previous = null } : null
                };
            }
            // What was known belongs to another sign-in.
            lock (_gate) _recent.Remove(app);
            return _known[app] = new(app, [], Now(), NoLimits) { ManualResets = resets };
        }
        catch (Exception error)
        {
            // The message of an unknown error can name the account.
            if (_stop.IsCancellationRequested) return Known(app) ?? new(app, [], Now(), Failed);
            problem = error switch
            {
                AgentError { Message: NotInstalled or SignedOut or NoLimits } => error.Message,
                AgentError or ClaudeError when ClaudeAccounts.IsSignedOutError(error.Message) => SignedOut,
                AgentError or ClaudeError when ClaudeAccounts.IsMissingError(error.Message) => error.Message,
                AgentError or ClaudeError when error.Message is AntigravityCli.Missing or ClaudeCli.Missing => NotInstalled,
                CodexAppServerException { Refused: true } when error.Message.Contains("authentication required", StringComparison.OrdinalIgnoreCase) => NoLimits,
                _ => Failed
            };
            if (problem == Failed && Known(app)?.Problem != Failed) Log.Warning($"Could not read the limits of {app} ({error.GetType().Name}).");
        }
        lock (_gate) _recent.Remove(app);
        var before = problem == Failed ? _known.GetValueOrDefault(app) : null;
        return _known[app] = new(app, before?.Limits ?? [], before?.Read ?? Now(), problem) { ManualResets = before?.ManualResets };
    }

    private static UsageLimit Used(string group, double minutes, double used, DateTime? resets) => new(group, (int)minutes, Math.Clamp(100 - used, 0, 100), resets);

    internal static DateTime? Time(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time.UtcDateTime : null;

    /// <summary>The answer to "account/rateLimits/read". Which windows there are, and how long they are, depends on the plan.</summary>
    internal static IReadOnlyList<UsageLimit> OfCodex(JsonElement answer)
    {
        var all = answer.Prop("rateLimitsByLimitId") is { ValueKind: JsonValueKind.Object } several ? several.EnumerateObject().Select(p => p.Value).ToList() : [];
        if (all.Count == 0) all.Add(answer.Prop("rateLimits"));
        return all.OrderBy(l => l.Str("limitId") != "codex").SelectMany(limit => new[] { limit.Prop("primary"), limit.Prop("secondary") }
            .Where(w => w.Num("usedPercent") != null)
            .Select(w => Used(limit.Str("limitName", limit.Str("limitId") is "codex" ? "" : limit.Str("limitId")), w.Num("windowDurationMins") ?? 0, w.Num("usedPercent")!.Value,
                w.Num("resetsAt") is { } at ? DateTimeOffset.FromUnixTimeSeconds((long)at).UtcDateTime : null))).ToList();
    }

    /// <summary>The answer to "get_usage". Claude Code has no documentation for it, so what is missing is left out.</summary>
    internal static IReadOnlyList<UsageLimit> OfClaude(JsonElement answer)
    {
        var limits = answer.Prop("rate_limits");
        if (limits.ValueKind != JsonValueKind.Object)
            throw new AgentError(answer.Prop("rate_limits_available").ValueKind == JsonValueKind.False ? NoLimits : Failed);
        var found = new List<UsageLimit>();
        foreach (var (name, minutes) in new[] { ("five_hour", 5 * 60), ("seven_day", 7 * 24 * 60) })
            if (limits.Prop(name) is var window && (window.Num("utilization_precise") ?? window.Num("utilization")) is { } used)
                found.Add(Used("", minutes, used, Time(window.Str("resets_at"))));
        // Some plans limit single models too.
        foreach (var row in limits.Items("limits").Where(l => l.Str("kind") == "weekly_scoped"))
            if ((row.Num("percent_precise") ?? row.Num("percent")) is { } used && Label(row.Prop("scope")) is { Length: > 0 } label)
                found.Add(Used(label, 7 * 24 * 60, used, Time(row.Str("resets_at"))));
        return found;

        static string Label(JsonElement scope) => scope.ValueKind != JsonValueKind.Object ? "" : scope.Str("display_name") is { Length: > 0 } name ? name
            : scope.EnumerateObject().Select(p => Label(p.Value)).FirstOrDefault(l => l.Length > 0) ?? "";
    }

    /// <summary>What "agy usage --json" prints. The models of a group share its limits.</summary>
    internal static IReadOnlyList<UsageLimit> OfAntigravity(JsonElement answer) => answer.Prop("command").Prop("data").Items("groups")
        .SelectMany(group => group.Items("buckets").Where(b => b.Num("remaining_fraction") != null).Select(bucket =>
            new UsageLimit(group.Str("name"), Minutes(bucket.Str("window")), Math.Clamp(bucket.Num("remaining_fraction")!.Value * 100, 0, 100), Time(bucket.Str("reset_time"))))
            .OrderBy(l => l.Minutes == 0 ? int.MaxValue : l.Minutes)).ToList();

    private static int Minutes(string window) => window switch
    {
        "weekly" => 7 * 24 * 60,
        "daily" => 24 * 60,
        _ when window.Length > 1 && int.TryParse(window[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var number) =>
            window[^1] switch { 'm' => number, 'h' => number * 60, 'd' => number * 24 * 60, _ => 0 },
        _ => 0
    };
}

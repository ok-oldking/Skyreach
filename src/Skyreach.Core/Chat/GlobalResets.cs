using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>The provider has announced that it will reset the limits of everyone. The time can be the latest one, and not every account may get it.</summary>
/// <param name="At">In UTC.</param>
/// <param name="Site">The website that says so. Wherever this is shown, the site is named, with a link to <paramref name="Url"/>.</param>
public sealed record GlobalReset(DateTime At, string Site, string Url)
{
    internal bool EarlierThan(UsageLimit window, DateTime now) => At > now && window.Resets > At;
}

/// <summary>
/// Global resets that a provider has officially announced for a time to come. A website of the community collects those for Codex. The one for Claude Code
/// and Antigravity, claude-resets.com, only tells when something was announced and not when a reset comes, so nothing is asked for these two.
/// As with the limits, that only happens when the user looks, and an answer counts for a few minutes. The request says nothing about the user or the account.
/// </summary>
public sealed class GlobalResets(HttpClient http)
{
    public const string Site = "codex-resets.com", Url = "https://codex-resets.com";
    internal const string Api = Url + "/api/v1/status";
    /// <summary>How long to wait after a try that failed, unless the site asks for more.</summary>
    internal static readonly TimeSpan Pause = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private Task<GlobalReset?> _last = Task.FromResult<GlobalReset?>(null);
    private DateTime _askAgain;
    internal Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;

    public GlobalResets() : this(new HttpClient(new SocketsHttpHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1 << 20 }) { }

    /// <summary>The one that is announced for an agent. Null when there is none, and also when the site does not tell. It never throws.</summary>
    public Task<GlobalReset?> ReadAsync(string app)
    {
        if (!CodexAccounts.IsCodex(app)) return Task.FromResult<GlobalReset?>(null);
        lock (_gate) return _last.IsCompleted && Now() >= _askAgain ? _last = Task.Run(AskAsync) : _last;
    }

    // Ranking can use the same recent announcement as the rings. Never start a
    // website request for a task, wait for one, or use a stale or withdrawn notice.
    internal GlobalReset? Known(string app, DateTime now)
    {
        if (!CodexAccounts.IsCodex(app)) return null;
        lock (_gate)
            return _last.IsCompletedSuccessfully && now < _askAgain && _last.Result is { } reset && reset.At > now ? reset : null;
    }

    private async Task<GlobalReset?> AskAsync()
    {
        DateTime? at = null;
        TimeSpan? wait = null;
        try
        {
            using var answer = await http.GetAsync(Api);
            wait = answer.Headers.RetryAfter is { } later ? later.Delta ?? later.Date - Now() : null;
            answer.EnsureSuccessStatusCode();
            at = Announced(JsonSerializer.Deserialize<JsonElement>(await answer.Content.ReadAsStringAsync()));
            wait = UsageLimits.Fresh;
        }
        catch (Exception error)
        {
            Log.Warning($"Could not ask {Site} about a global reset ({error.GetType().Name}).");
        }
        lock (_gate) _askAgain = Now() + (wait > Pause ? wait.Value : Pause);
        return at is { } time ? new(time, Site, Url) : null;
    }

    /// <summary>
    /// "scheduled_reset" is an announcement that has not been carried out yet. A "banked" one is no global reset, because users redeem it themselves. "active_watch"
    /// is a forecast of the site and not read at all.
    /// </summary>
    internal static DateTime? Announced(JsonElement answer)
    {
        var reset = answer.Prop("data").Prop("scheduled_reset");
        if (reset.ValueKind == JsonValueKind.Undefined) throw new JsonException("There is no status in the answer.");
        // The site also lists what it only observed, without an announcement.
        var official = reset.Str("status") == "scheduled" && reset.Str("reset_type") == "regular" && reset.Prop("source").Str("type") == "x_post";
        return official ? UsageLimits.Time(reset.Str("scheduled_for")) : null;
    }
}

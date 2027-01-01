using System.Text.Json;

namespace Skyreach.Core.Chat;

/// <summary>One reset of the limits that the user has earned and can use at a time of their choice.</summary>
/// <param name="Expires">In UTC, or null when it does not expire.</param>
public sealed record ManualReset(string Id, DateTime? Expires);

/// <summary>
/// The resets that a Codex account can still use. Each one counts for this account only and has nothing to do with <see cref="GlobalResets"/>, which the provider
/// gives to everyone. Skyreach never uses one by itself.
/// </summary>
/// <param name="Known">The ones that Codex described. They can be fewer than <paramref name="Available"/>, and none when the details could not be read.</param>
public sealed record ManualResets(int Available, IReadOnlyList<ManualReset> Known)
{
    /// <summary>A reset that expires within this time is worth using, also when the limits are not used up.</summary>
    public static readonly TimeSpan ExpiresSoon = TimeSpan.FromHours(24);

    /// <summary>The part "rateLimitResetCredits" of the answer to "account/rateLimits/read", or null when it does not tell how many there are.</summary>
    internal static ManualResets? Of(JsonElement answer)
    {
        var resets = answer.Prop("rateLimitResetCredits");
        if (resets.Num("availableCount") is not { } count) return null;
        return new((int)Math.Clamp(count, 0, int.MaxValue), resets.Items("credits")
            .Where(c => c.Str("status") == "available" && c.Str("id").Length > 0)
            .Select(c => new ManualReset(c.Str("id"), c.Num("expiresAt") is { } at ? DateTime.UnixEpoch.AddSeconds(at) : null)).ToList());
    }

    /// <summary>The one that expires first, when that is soon.</summary>
    public ManualReset? Expiring(DateTime now) => Available == 0 ? null : Known.Where(r => r.Expires > now && r.Expires - now <= ExpiresSoon).MinBy(r => r.Expires);
}

/// <summary>What came of an attempt to use a manual reset.</summary>
public enum ManualResetOutcome
{
    /// <summary>One was used, and the limits started again.</summary>
    Reset,
    /// <summary>This attempt had used one already, so its repetition used no second one.</summary>
    AlreadyRedeemed,
    NothingToReset,
    NoCredit,
    /// <summary>Codex turned the request down before it asked for the reset.</summary>
    Refused,
    /// <summary>The request never left, so nothing was used.</summary>
    NotSent,
    /// <summary>The request left, but nobody knows what came of it.</summary>
    Unknown,
    /// <summary>The limits were read again before the request, and a reset was not worth using any more. Nothing was sent.</summary>
    Changed
}

using System.Globalization;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>Decision on whether and when a task that hit a usage limit should automatically resume.</summary>
/// <param name="ResumeAtUtc">When to resume in UTC (includes safety buffer or backoff), or null if Skyreach should not auto-wait.</param>
/// <param name="ResetAtUtc">Expected provider limit reset time in UTC when known.</param>
/// <param name="IsPostResetRetry">True when this wait is a short backoff retry after a post-reset attempt still hit a limit.</param>
/// <param name="SkipReason">Why auto-resume was skipped when <see cref="ResumeAtUtc"/> is null: "unknown_reset", "too_far", or "retry_limit".</param>
public sealed record LimitWaitPlan(DateTime? ResumeAtUtc, DateTime? ResetAtUtc, bool IsPostResetRetry, string SkipReason = "")
{
    public bool ShouldWait => ResumeAtUtc != null;
}

/// <summary>
/// Resolves when a provider usage/quota limit resets by combining <see cref="UsageLimits"/> data and parsing provider error messages,
/// applies a post-reset safety buffer, and enforces retry/wait caps so tasks never loop forever or stall for multi-day limits.
/// </summary>
public static partial class LimitReset
{
    /// <summary>Safety buffer added after the provider's reset time to absorb clock skew and propagation delay.</summary>
    public static readonly TimeSpan SafetyBuffer = TimeSpan.FromMinutes(2);
    /// <summary>Maximum wait allowed for automatic resume. Multi-day / weekly limits beyond this fail immediately so the user can act.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromHours(12);
    /// <summary>Maximum total auto-resume attempts per task chain.</summary>
    public const int MaxAutoResumes = 4;
    /// <summary>Maximum consecutive short retries when a post-reset resume still hits a usage limit.</summary>
    public const int MaxImmediateRetries = 3;
    /// <summary>Backoff delays for consecutive post-reset limit hits (provider reset propagation delay).</summary>
    internal static readonly TimeSpan[] RetryDelays = [TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5)];
    /// <summary>A window with at most this percent left counts as exhausted (accounts for rounding like 0.4%).</summary>
    internal const double ExhaustedThreshold = 1.0;
    /// <summary>If a clock-only reset time just passed within this grace window, treat reset as now rather than jumping 24 hours ahead.</summary>
    private static readonly TimeSpan ClockBoundaryGrace = TimeSpan.FromMinutes(2);

    /// <summary>Decides whether and when to automatically resume a task that failed due to a usage/quota limit.</summary>
    public static LimitWaitPlan Plan(string errorMessage, IReadOnlyList<UsageLimit>? limits, string? modelName,
        int resumeCount, int immediateLimitRetries, DateTimeOffset now, TimeZoneInfo? localZone = null)
    {
        if (resumeCount >= MaxAutoResumes) return new(null, null, false, "retry_limit");

        var nowUtc = now.UtcDateTime;
        var fromLimits = FromLimits(limits, errorMessage, modelName, now);
        var fromMessage = TryParseResetTime(errorMessage, now, localZone);
        var resetAt = (fromLimits, fromMessage) switch
        {
            (null, null) => (DateTime?)null,
            ({ } a, null) => a,
            (null, { } b) => b,
            // Take the later reset so a longer exhausted window (e.g. weekly) is never ignored in favor of a shorter one.
            ({ } a, { } b) => a >= b ? a : b
        };

        var retryDelay = NextRetryDelay(immediateLimitRetries);
        if (resetAt is { } reset)
        {
            var candidate = (reset > nowUtc ? reset : nowUtc) + SafetyBuffer;
            if (candidate - nowUtc > MaxWait) return new(null, reset, false, "too_far");

            if (resumeCount > 0 && candidate <= nowUtc + retryDelay)
            {
                if (immediateLimitRetries >= MaxImmediateRetries) return new(null, reset, true, "retry_limit");
                return new(nowUtc + retryDelay, reset, true);
            }
            return new(candidate, reset, false);
        }

        if (resumeCount > 0)
        {
            if (immediateLimitRetries >= MaxImmediateRetries) return new(null, null, true, "retry_limit");
            return new(nowUtc + retryDelay, null, true);
        }

        return new(null, null, false, "unknown_reset");
    }

    internal static TimeSpan NextRetryDelay(int immediateLimitRetries) =>
        RetryDelays[Math.Clamp(immediateLimitRetries, 0, RetryDelays.Length - 1)];

    /// <summary>Finds the blocking reset time from subscription usage limits, or null if none is clearly exhausted.</summary>
    public static DateTime? FromLimits(IReadOnlyList<UsageLimit>? limits, string errorMessage, string? modelName, DateTimeOffset now)
    {
        if (limits is not { Count: > 0 }) return null;
        var nowUtc = now.UtcDateTime;
        var exhausted = limits.Where(l => l.Resets is { } r && r > nowUtc && l.Left <= ExhaustedThreshold).ToList();
        if (exhausted.Count == 0) return null;

        var applicable = exhausted.Where(l => l.Group.Length == 0 || MatchesGroup(l.Group, errorMessage, modelName)).ToList();
        if (applicable.Count == 0)
        {
            // When all windows belong to named groups (e.g. Antigravity) and only one group is exhausted, use it.
            if (exhausted.Select(l => l.Group).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                applicable = exhausted;
            else return null;
        }
        return applicable.Max(l => l.Resets!.Value);
    }

    private static bool MatchesGroup(string group, string errorMessage, string? modelName)
    {
        if (errorMessage.Contains(group, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrWhiteSpace(modelName) && (modelName.Contains(group, StringComparison.OrdinalIgnoreCase) || group.Contains(modelName, StringComparison.OrdinalIgnoreCase))) return true;
        foreach (var token in group.Split([' ', '-', '_', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length < 3 || token.Equals("models", StringComparison.OrdinalIgnoreCase) || token.Equals("and", StringComparison.OrdinalIgnoreCase)) continue;
            if (errorMessage.Contains(token, StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrWhiteSpace(modelName) && modelName.Contains(token, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Parses a reset timestamp, relative duration, date, weekday, or clock time from a provider limit error message. Returns UTC or null.</summary>
    public static DateTime? TryParseResetTime(string message, DateTimeOffset now, TimeZoneInfo? localZone = null)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var zone = localZone ?? TimeZoneInfo.Local;

        // 1. ISO-8601 timestamp
        if (IsoReset().Match(message) is { Success: true } iso
            && DateTimeOffset.TryParse(iso.Groups["iso"].Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var isoTime))
            return isoTime.UtcDateTime;

        // 2. Relative duration ("resets in 2h 15m", "try again in 30 minutes", "reset after 1h 5m 10s")
        if (RelativeReset().Match(message) is { Success: true } rel)
        {
            var span = ParseDuration(rel.Groups["dur"].Value);
            if (span > TimeSpan.Zero) return now.UtcDateTime + span;
        }

        // 3. Explicit month + day ("resets Dec 26 at 3:00pm (Asia/Singapore)", "try again at Dec 26, 2026 1:01 AM")
        if (MonthDayReset().Match(message) is { Success: true } md)
        {
            if (!TryZone(md.Groups["tz"].Value, zone, out var targetZone)) return null;
            if (!TryParseMonth(md.Groups["month"].Value, out var month)) return null;
            if (!int.TryParse(md.Groups["day"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var day)) return null;
            var clockText = md.Groups["clock"].Value;
            var time = TimeOnly.MinValue;
            if (clockText.Length > 0 && !TryParseClock(clockText, out time)) return null;

            var localNow = TimeZoneInfo.ConvertTime(now, targetZone);
            var year = md.Groups["year"].Success && int.TryParse(md.Groups["year"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var y) ? y : localNow.Year;
            if (!TryDate(year, month, day, out var date)) return null;
            var candidate = ToUtc(date, time, targetZone);
            if (!md.Groups["year"].Success && candidate < now.UtcDateTime - TimeSpan.FromDays(1) && TryDate(year + 1, month, day, out var nextYear))
                candidate = ToUtc(nextYear, time, targetZone);
            return candidate;
        }

        // 4. Weekday ("resets Mon", "resets Monday at 3pm (Asia/Singapore)")
        if (WeekdayReset().Match(message) is { Success: true } wd)
        {
            if (!TryZone(wd.Groups["tz"].Value, zone, out var targetZone)) return null;
            if (!TryParseWeekday(wd.Groups["day"].Value, out var targetDay)) return null;
            var clockText = wd.Groups["clock"].Value;
            var time = TimeOnly.MinValue;
            if (clockText.Length > 0 && !TryParseClock(clockText, out time)) return null;

            var localNow = TimeZoneInfo.ConvertTime(now, targetZone);
            var today = DateOnly.FromDateTime(localNow.DateTime);
            var ahead = ((int)targetDay - (int)today.DayOfWeek + 7) % 7;
            var date = today.AddDays(ahead);
            var candidate = ToUtc(date, time, targetZone);
            if (candidate <= now.UtcDateTime)
            {
                if (ahead == 0 && clockText.Length > 0 && now.UtcDateTime - candidate <= ClockBoundaryGrace)
                    return now.UtcDateTime;
                candidate = ToUtc(date.AddDays(7), time, targetZone);
            }
            return candidate;
        }

        // 5. Clock time ("resets 7:20pm (Asia/Singapore)", "resets 3pm", "try again at 1:01 AM", "resets at 19:20")
        if (ClockReset().Match(message) is { Success: true } clk)
        {
            if (!TryZone(clk.Groups["tz"].Value, zone, out var targetZone)) return null;
            if (!TryParseClock(clk.Groups["clock"].Value, out var time)) return null;

            var localNow = TimeZoneInfo.ConvertTime(now, targetZone);
            var today = DateOnly.FromDateTime(localNow.DateTime);
            var candidate = ToUtc(today, time, targetZone);
            if (candidate > now.UtcDateTime) return candidate;
            if (now.UtcDateTime - candidate <= ClockBoundaryGrace) return now.UtcDateTime;
            return ToUtc(today.AddDays(1), time, targetZone);
        }

        return null;
    }

    private static TimeSpan ParseDuration(string text)
    {
        var total = TimeSpan.Zero;
        foreach (Match part in DurationPart().Matches(text))
        {
            if (!int.TryParse(part.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value)) continue;
            var unit = part.Groups["u"].Value.ToLowerInvariant();
            total += unit[0] switch
            {
                'd' => TimeSpan.FromDays(value),
                'h' => TimeSpan.FromHours(value),
                'm' => TimeSpan.FromMinutes(value),
                's' => TimeSpan.FromSeconds(value),
                _ => TimeSpan.Zero
            };
        }
        return total;
    }

    private static bool TryParseClock(string text, out TimeOnly time)
    {
        time = default;
        var match = ClockValue().Match(text.Trim());
        if (!match.Success) return false;
        if (!int.TryParse(match.Groups["h"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var hour)) return false;
        var minute = 0;
        if (match.Groups["m"].Success && (!int.TryParse(match.Groups["m"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out minute) || minute is < 0 or > 59))
            return false;
        if (match.Groups["ampm"].Success)
        {
            if (hour is < 1 or > 12) return false;
            var pm = match.Groups["ampm"].Value.Equals("pm", StringComparison.OrdinalIgnoreCase);
            hour = hour % 12 + (pm ? 12 : 0);
        }
        else if (hour is < 0 or > 23) return false;
        time = new TimeOnly(hour, minute);
        return true;
    }

    private static bool TryZone(string tzText, TimeZoneInfo fallback, out TimeZoneInfo zone)
    {
        tzText = tzText.Trim();
        if (tzText.Length == 0)
        {
            zone = fallback;
            return true;
        }
        if (tzText.Equals("UTC", StringComparison.OrdinalIgnoreCase) || tzText.Equals("GMT", StringComparison.OrdinalIgnoreCase) || tzText.Equals("Z", StringComparison.OrdinalIgnoreCase))
        {
            zone = TimeZoneInfo.Utc;
            return true;
        }
        if (FixedOffset().Match(tzText) is { Success: true } offsetMatch)
        {
            var sign = offsetMatch.Groups["sign"].Value == "-" ? -1 : 1;
            var hours = int.Parse(offsetMatch.Groups["h"].Value, CultureInfo.InvariantCulture);
            var mins = offsetMatch.Groups["m"].Success ? int.Parse(offsetMatch.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
            if (hours <= 14 && mins < 60)
            {
                var offset = new TimeSpan(sign * hours, sign * mins, 0);
                zone = TimeZoneInfo.CreateCustomTimeZone(tzText, offset, tzText, tzText);
                return true;
            }
        }
        var mapped = tzText.ToUpperInvariant() switch
        {
            "SGT" or "HKT" => "Asia/Singapore",
            "JST" => "Asia/Tokyo",
            "KST" => "Asia/Seoul",
            "PST" or "PDT" or "PT" => "America/Los_Angeles",
            "EST" or "EDT" or "ET" => "America/New_York",
            "CET" or "CEST" => "Europe/Berlin",
            _ => tzText
        };
        if (TimeZoneInfo.TryFindSystemTimeZoneById(mapped, out var found))
        {
            zone = found;
            return true;
        }
        zone = fallback;
        return false;
    }

    private static DateTime ToUtc(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(time);
        var offset = zone.IsInvalidTime(local) ? zone.GetUtcOffset(local.AddHours(-3))
            : zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max()
            : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).UtcDateTime;
    }

    private static bool TryDate(int year, int month, int day, out DateOnly date)
    {
        if (day >= 1 && day <= DateTime.DaysInMonth(year, month))
        {
            date = new DateOnly(year, month, day);
            return true;
        }
        date = default;
        return false;
    }

    private static bool TryParseMonth(string text, out int month)
    {
        month = text[..3].ToLowerInvariant() switch
        {
            "jan" => 1, "feb" => 2, "mar" => 3, "apr" => 4, "may" => 5, "jun" => 6,
            "jul" => 7, "aug" => 8, "sep" => 9, "oct" => 10, "nov" => 11, "dec" => 12,
            _ => 0
        };
        return month > 0;
    }

    private static bool TryParseWeekday(string text, out DayOfWeek day)
    {
        day = text[..3].ToLowerInvariant() switch
        {
            "sun" => DayOfWeek.Sunday, "mon" => DayOfWeek.Monday, "tue" => DayOfWeek.Tuesday,
            "wed" => DayOfWeek.Wednesday, "thu" => DayOfWeek.Thursday, "fri" => DayOfWeek.Friday,
            "sat" => DayOfWeek.Saturday, _ => (DayOfWeek)(-1)
        };
        return (int)day >= 0;
    }

    [GeneratedRegex(@"(?:resets?|try\s+again|available|until)\b[^.\r\n]{0,30}?(?<iso>\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2})?(?:\.\d+)?(?:Z|[+-]\d{2}:?\d{2}))", RegexOptions.IgnoreCase)]
    private static partial Regex IsoReset();

    [GeneratedRegex(@"(?:resets?\s+(?:in|after)|try\s+again\s+in|retry\s+(?:in|after)|available\s+in)\s+(?<dur>(?:\d+\s*(?:days?|d|hours?|hrs?|hr|h|minutes?|mins?|min|m|seconds?|secs?|sec|s)\b(?:[,\s]+and\s+|[,\s]+)?)+)", RegexOptions.IgnoreCase)]
    private static partial Regex RelativeReset();

    [GeneratedRegex(@"(?<n>\d+)\s*(?<u>days?|d|hours?|hrs?|hr|h|minutes?|mins?|min|m|seconds?|secs?|sec|s)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DurationPart();

    [GeneratedRegex(@"(?:resets?|try\s+again|available|until)\b(?:\s+(?:at|on))?\s+(?<month>Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:t(?:ember)?)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)\.?\s+(?<day>\d{1,2})(?:st|nd|rd|th)?(?:,?\s+(?<year>\d{4}))?(?:(?:,?\s+|\s+at\s+)(?<clock>\d{1,2}(?::\d{2})?\s*(?:am|pm)|\d{1,2}:\d{2}))?(?:\s*\((?<tz>[^)]+)\))?", RegexOptions.IgnoreCase)]
    private static partial Regex MonthDayReset();

    [GeneratedRegex(@"(?:resets?|try\s+again|available|until)\b(?:\s+(?:at|on))?\s+(?<day>Mon(?:day)?|Tue(?:s(?:day)?)?|Wed(?:nesday)?|Thu(?:rs(?:day)?)?|Fri(?:day)?|Sat(?:urday)?|Sun(?:day)?)\.?(?:(?:,?\s+|\s+at\s+)(?<clock>\d{1,2}(?::\d{2})?\s*(?:am|pm)|\d{1,2}:\d{2}))?(?:\s*\((?<tz>[^)]+)\))?", RegexOptions.IgnoreCase)]
    private static partial Regex WeekdayReset();

    [GeneratedRegex(@"(?:resets?|try\s+again|available|until)\b(?:\s+at)?\s+(?<clock>\d{1,2}(?::\d{2})?\s*(?:am|pm)|\d{1,2}:\d{2})(?:\s*\((?<tz>[^)]+)\))?", RegexOptions.IgnoreCase)]
    private static partial Regex ClockReset();

    [GeneratedRegex(@"^(?<h>\d{1,2})(?::(?<m>\d{2}))?\s*(?<ampm>am|pm)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ClockValue();

    [GeneratedRegex(@"^(?:(?:UTC|GMT))?(?<sign>[+-])(?<h>\d{1,2})(?::?(?<m>\d{2}))?$", RegexOptions.IgnoreCase)]
    private static partial Regex FixedOffset();
}

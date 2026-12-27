using Skyreach.Core.Platform;

namespace Skyreach.Core.Chat;

public sealed record Observation(string Goal, string Instructions, string PreviousAlert, WindowFrame Frame,
    string Notes = "", string Conversation = "", string RecentHints = "",
    int MinutesSinceLastHint = 0);

/// <summary>What start_proactive asks for. It travels as one text like that of every other output tool: the focus, which has no line breaks,
/// and on a second line the window, if the agent chose one.</summary>
public sealed record WatchRequest(string Focus, string Window = "")
{
    public static WatchRequest Parse(string text) => text.Split('\n', 2) is [var focus, var window] ? new(focus, window) : new(text);
    public override string ToString() => Window.Length > 0 ? Focus + "\n" + Window : Focus;
}

/// <summary>Looks at frames of the watched window. It must not act, and never feeds the chat or speech streams.</summary>
public interface IWindowObserver : IAsyncDisposable
{
    /// <summary>Why the last check spoke or stayed silent. May describe the window, so only --dev saves it.</summary>
    string LastReason { get; }
    /// <summary>A hint for the user, or null. The next check after disposal starts over.</summary>
    Task<string?> CheckAsync(Observation observation, CancellationToken token);
}

/// <summary>Serial sampling bounds both memory and usage. A slow turn cannot build a queue of frames.</summary>
public sealed class ObservationRun(int budget, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private byte[]? _last;
    private byte[]? _candidate;
    private DateTimeOffset _lastCheck = DateTimeOffset.MinValue;
    private DateTimeOffset _lastNotice = DateTimeOffset.MinValue;
    public string PreviousAlert { get; private set; } = "";
    public int Remaining { get; private set; } = Math.Clamp(budget, 1, MaxChecks);
    public const int MaxChecks = 120;
    private static readonly TimeSpan NoticeGap = TimeSpan.FromSeconds(25);
    private int _quiet;
    private int _unsettled;
    /// <summary>Checks slow down while nothing is worth saying, so a session lasts and uses less of the account.</summary>
    internal TimeSpan Interval => TimeSpan.FromSeconds(Math.Min(30, 15 + 5 * (_quiet / 3)));
    /// <summary>The user asked for something new, so look again soon.</summary>
    public void Refocus()
    {
        _quiet = 0;
        _last = null;
    }

    // Average absolute channel difference on a small BGRA thumbnail.
    internal static double Difference(byte[] a, byte[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 255;
        long delta = 0;
        for (var i = 0; i < a.Length; i++) delta += Math.Abs(a[i] - b[i]);
        return (double)delta / a.Length;
    }

    /// <summary>
    /// Share of the BGRA thumbnail's cells that changed visibly. A health bar, a warning or a new chat line covers
    /// a few cells and disappears in an average over the whole window.
    /// </summary>
    internal static double Changed(byte[] a, byte[] b, int threshold)
    {
        if (a.Length != b.Length || a.Length == 0) return 1;
        int cells = 0, changed = 0;
        for (var i = 0; i < a.Length; i += 4, cells++)
        {
            var most = 0;
            for (var j = i; j < Math.Min(i + 3, a.Length); j++) most = Math.Max(most, Math.Abs(a[j] - b[j]));
            if (most >= threshold) changed++;
        }
        return (double)changed / cells;
    }

    /// <summary>Any small change is enough after a minute without a look.</summary>
    private bool LooksTheSame(byte[] last, byte[] sample, TimeSpan age) =>
        age >= TimeSpan.FromMinutes(1) ? Changed(last, sample, 8) == 0 : Changed(last, sample, 20) < 0.005;

    /// <summary>Why the last hint was not shown, for the log.</summary>
    public string Rejection { get; private set; } = "";

    public bool ShouldCheck(byte[] sample)
    {
        var now = _clock.GetUtcNow();
        // A hint found now could not be shown yet, so do not spend a check on it.
        if (Remaining == 0 || now - _lastCheck < Interval || now - _lastNotice < NoticeGap) return false;
        if (_last != null && LooksTheSame(_last, sample, now - _lastCheck))
        {
            _candidate = null;
            return false;
        }
        // Wait for a transition to finish, but a game in motion never settles.
        if (_candidate == null || (Difference(_candidate, sample) >= 15 && _unsettled++ < 2))
        {
            _candidate = sample;
            return false;
        }
        _quiet++;
        return TryShare(sample);
    }

    public bool TryShare(byte[] sample)
    {
        var now = _clock.GetUtcNow();
        if (Remaining == 0 || now - _lastCheck < TimeSpan.FromSeconds(15)) return false;
        _candidate = null;
        _unsettled = 0;
        _last = sample;
        _lastCheck = now;
        Remaining--;
        return true;
    }

    public bool ShouldNotify(string? message, byte[] current)
    {
        var now = _clock.GetUtcNow();
        Rejection = string.IsNullOrWhiteSpace(message) ? "nothing to say"
            : string.Equals(message, PreviousAlert, StringComparison.OrdinalIgnoreCase) ? "repeated"
            : now - _lastNotice < NoticeGap ? "too soon after the last hint"
            : now - _lastCheck > TimeSpan.FromSeconds(20) ? "too late"
            // Turning the camera is fine. A different scene is not.
            : _last == null || Difference(_last, current) >= 60 ? "the window changed" : "";
        if (Rejection.Length > 0) return false;
        _lastNotice = now;
        _quiet = 0;
        PreviousAlert = message!;
        return true;
    }
}

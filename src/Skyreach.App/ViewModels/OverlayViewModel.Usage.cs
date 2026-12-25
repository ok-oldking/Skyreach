using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>One limit in the panel. What is used fills its bar, and the text tells what is used and what is left.</summary>
/// <param name="Group">Set on the first limit of a group of models.</param>
/// <param name="Used">In percent, or NaN when the window has started again since the limits were read.</param>
/// <param name="InRing">The ring of the agent shows this one.</param>
public sealed record UsageRow(string Group, string Window, double Used, string Text, string Resets, bool InRing)
{
    public bool IsHigh => UsageAgent.High(Used);
    public bool IsCritical => UsageAgent.Critical(Used);
}

/// <summary>What one agent has used of its subscription. Its ring shows the limit that is used most, because that one stops the agent first.</summary>
public sealed partial class UsageAgent(string app, string name) : ObservableObject
{
    /// <summary>From here on the color warns.</summary>
    public const double HighFrom = 75, CriticalFrom = 90;
    internal static bool High(double used) => used is >= HighFrom and < CriticalFrom;
    internal static bool Critical(double used) => used >= CriticalFrom;

    public string App => app;
    public string Name => name;
    /// <summary>What the texts were made from.</summary>
    internal AgentLimits? Limits { get; set; }
    /// <summary>When the rings last had them read, in UTC.</summary>
    internal DateTime Asked { get; set; }
    /// <summary>Its limits are being read, which <see cref="Note"/> says.</summary>
    internal bool IsReading { get; set; }
    [ObservableProperty] private IReadOnlyList<UsageRow> _rows = [];
    /// <summary>When the limits were read, that they are being read, or why there are none.</summary>
    [ObservableProperty] private string _note = "";
    /// <summary>In percent, or NaN while nothing is known.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RingIsHigh), nameof(RingIsCritical))] private double _ringUsed = double.NaN;
    /// <summary>The same in words, for screen readers.</summary>
    [ObservableProperty] private string _ringTip = T("{0} account, not a single task", name) + "\n" + T("Its limits are not known yet. Click to see more.");
    public bool RingIsHigh => High(RingUsed);
    public bool RingIsCritical => Critical(RingUsed);
}

/// <summary>The panel with the limits of the subscriptions. They belong to the accounts. The ring on a task is about the account of its agent, not about the task.</summary>
public sealed partial class OverlayViewModel
{
    public const double UsageHeight = 440;
    /// <summary>Less than <see cref="UsageHeight"/> when the screen has no room for it.</summary>
    [ObservableProperty] private double _usageMaxHeight = UsageHeight;
    [ObservableProperty] private bool _usageOpen;
    public IReadOnlyList<UsageAgent> UsageAgents { get; } = UsageLimits.Agents.Select(a => new UsageAgent(a.App, a.Name)).ToList();

    /// <summary>The agent of the main chat. Its ring is always in the header. Its tip also tells about the whole conversation.</summary>
    public UsageAgent? ChatUsage => UsageOf(_host.Chat.ProviderId switch { CodexAppServerBackend.Id => "codex", ClaudeCodeBackend.Id => "claude", var id => id });
    public bool ShowChatUsage => ChatUsage != null;
    private UsageAgent? UsageOf(string app) => UsageAgents.FirstOrDefault(a => a.App == app);

    /// <summary>The panel shall show this one, also when it has to scroll.</summary>
    public event Action<UsageAgent>? UsageRequested;

    /// <summary>A click on the ring of an agent.</summary>
    [RelayCommand]
    private void ToggleUsage(UsageAgent? agent)
    {
        UsageOpen = !UsageOpen;
        if (UsageOpen && agent != null) UsageRequested?.Invoke(agent);
    }

    /// <summary>How old what a ring shows may get while the user can see it.</summary>
    internal static readonly TimeSpan RingLifetime = TimeSpan.FromMinutes(10);

    /// <summary>Only the agents whose rings are on the screen are asked, and only now and then: it takes a process for each.</summary>
    internal void KeepRingsFresh(DateTime now)
    {
        if (_usageIsMadeUp || !IsExpanded || !OverlayShown) return;
        // The time until a reset gets shorter, also while nothing is read.
        foreach (var agent in UsageAgents)
            if (agent is { Limits: { } limits, IsReading: false }) ShowUsage(agent, limits, now);
        IEnumerable<UsageAgent?> seen = [ChatUsage, .. ActiveTasks.Concat(EndedOpen ? EndedTasks : []).Select(t => t.Usage)];
        // The reports in the conversation, which the details of a task cover.
        if (!HasOpenTask) seen = seen.Concat(History.Select(m => m.Task).Append(ShowPromptReport ? PromptTask : null).Select(r => UsageAgents.FirstOrDefault(a => a.Name == r?.App)));
        foreach (var agent in seen.OfType<UsageAgent>().Distinct())
        {
            var startedAgain = agent.Limits?.Limits.Any(l => l.Resets > agent.Asked && l.Resets <= now) == true;
            if (now - agent.Asked < RingLifetime && !startedAgain) continue;
            agent.Asked = now;
            _ = ReadUsageAsync(agent, again: false);
        }
    }

    /// <summary>Only one panel is above the conversation.</summary>
    private void ClosePanels() => CompanionOpen = UsageOpen = false;

    partial void OnCompanionOpenChanged(bool value)
    {
        if (value) UsageOpen = false;
    }

    partial void OnUsageOpenChanged(bool value)
    {
        if (!value) return;
        CompanionOpen = false;
        if (!_usageIsMadeUp) _ = ReadUsageAsync(again: false);
    }

    private bool _usageIsMadeUp;
    /// <summary>For the snapshots: show these without asking any agent.</summary>
    internal void ShowUsagePanel(IReadOnlyList<AgentLimits> limits)
    {
        _usageIsMadeUp = true;
        foreach (var agent in UsageAgents) ShowUsage(agent, limits.First(l => l.App == agent.App), DateTime.UtcNow);
        UsageOpen = true;
    }

    /// <summary>Ask the agents now, however recent the last answer is.</summary>
    [RelayCommand]
    private Task RefreshUsageAsync() => ReadUsageAsync(again: true);

    // One that answers late does not hold up the others.
    private Task ReadUsageAsync(bool again) => Task.WhenAll(UsageAgents.Select(agent => ReadUsageAsync(agent, again)));

    private async Task ReadUsageAsync(UsageAgent agent, bool again)
    {
        var reading = _host.Limits.ReadAsync(agent.App, again);
        if (!reading.IsCompleted)
        {
            if (_host.Limits.Known(agent.App) is { } known) ShowUsage(agent, known, DateTime.UtcNow);
            agent.Note = T("Reading…");
            agent.IsReading = true;
        }
        var limits = await reading;
        agent.IsReading = false;
        ShowUsage(agent, limits, DateTime.UtcNow);
    }

    /// <summary>After the language has changed.</summary>
    private void RefreshUsageTexts()
    {
        foreach (var agent in UsageAgents) ShowUsage(agent, agent.Limits ?? new(agent.App, [], default), DateTime.UtcNow);
    }

    internal static void ShowUsage(UsageAgent agent, AgentLimits limits, DateTime now)
    {
        agent.Limits = limits;
        bool Known(UsageLimit limit) => limit.Resets == null || limit.Resets > now;
        string Resets(UsageLimit limit) => limit.Resets is not { } at ? "" : ResetsIn(at - now);
        var ring = limits.Limits.Where(Known).MinBy(l => l.Left);
        var group = "";
        var rows = limits.Limits.Select(limit =>
        {
            var row = new UsageRow(limit.Group == group ? "" : limit.Group, Window(limit.Minutes), Known(limit) ? 100 - limit.Left : double.NaN,
                Known(limit) ? UsedAndLeft(limit.Left) : "–", Resets(limit), ReferenceEquals(limit, ring));
            group = limit.Group;
            return row;
        }).ToList();
        // An open tip or panel is only built again when it says something else.
        if (!rows.SequenceEqual(agent.Rows)) agent.Rows = rows;
        var asOf = T("As of {0}", limits.Read.ToLocalTime().ToString("t", CultureInfo.CurrentCulture));
        agent.Note = limits.Read == default ? "" : limits.Problem.Length == 0 ? asOf : limits.Limits.Count > 0 ? $"{T(limits.Problem)} {asOf}" : T(limits.Problem);

        agent.RingUsed = ring == null ? double.NaN : 100 - ring.Left;
        List<string> tip = [T("{0} account, not a single task", agent.Name)];
        if (ring == null) tip.Add(limits.Problem.Length > 0 ? T(limits.Problem) : T("Its limits are not known yet. Click to see more."));
        else
        {
            tip.Add(string.Join(" · ", new[] { ring.Group, Window(ring.Minutes), UsedAndLeft(ring.Left), Resets(ring) }.Where(p => p.Length > 0)));
            tip.Add(T("This is its most used limit. Click to see all.") + " " + agent.Note);
        }
        agent.RingTip = string.Join("\n", tip);
    }

    private static string UsedAndLeft(double left) => T("{0}% used · {1}% left", PercentUsed(left), Percent(left));

    /// <summary>What <see cref="Percent"/> does not leave, so that both make 100.</summary>
    internal static string PercentUsed(double left) => left is > 0 and < 1 ? ">99" : (100 - Math.Floor(left + 1e-6)).ToString(CultureInfo.InvariantCulture);

    /// <summary>Rounded down, so that it never promises more than there is.</summary>
    internal static string Percent(double left) => left is > 0 and < 1 ? "<1" : Math.Floor(left + 1e-6).ToString(CultureInfo.InvariantCulture);

    internal static string Window(int minutes) => minutes switch
    {
        <= 0 => T("Limit"),
        7 * 24 * 60 => T("Week"),
        24 * 60 => T("Day"),
        60 => T("1 hour"),
        _ when minutes % (24 * 60) == 0 => T("{0} days", minutes / (24 * 60)),
        _ when minutes % 60 == 0 => T("{0} hours", minutes / 60),
        _ => T("{0} min", minutes)
    };

    /// <summary>How long until a limit starts again, in its two largest units and rounded down.</summary>
    internal static string ResetsIn(TimeSpan left) => left <= TimeSpan.Zero ? T("already reset") : T("resets in {0}", left switch
    {
        { TotalMinutes: < 1 } => T("< 1m"),
        { TotalHours: < 1 } => T("{0}m", left.Minutes),
        { TotalDays: < 1, Minutes: 0 } => T("{0}h", left.Hours),
        { TotalDays: < 1 } => T("{0}h {1}m", left.Hours, left.Minutes),
        { Hours: 0 } => T("{0}d", left.Days),
        _ => T("{0}d {1}h", left.Days, left.Hours)
    });
}

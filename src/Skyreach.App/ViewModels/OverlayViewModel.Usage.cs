using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <param name="Group">Set on the first limit of a group of models.</param>
/// <param name="IsKnown">False when the window has started again since the limits were read.</param>
public sealed record UsageRow(string Group, string Window, double Left, string LeftText, string Resets, bool IsKnown);

/// <summary>What one agent has left of its subscription.</summary>
public sealed partial class UsageAgent(string app, string name) : ObservableObject
{
    public string App => app;
    public string Name => name;
    [ObservableProperty] private IReadOnlyList<UsageRow> _rows = [];
    /// <summary>When the limits were read, that they are being read, or why there are none.</summary>
    [ObservableProperty] private string _note = "";
}

/// <summary>The panel with the limits of the subscriptions. They belong to the accounts, so they are never shown with a task.</summary>
public sealed partial class OverlayViewModel
{
    public const double UsageHeight = 390;
    [ObservableProperty] private bool _usageOpen;
    public IReadOnlyList<UsageAgent> UsageAgents { get; } = UsageLimits.Agents.Select(a => new UsageAgent(a.App, a.Name)).ToList();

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
    private Task ReadUsageAsync(bool again) => Task.WhenAll(UsageAgents.Select(async agent =>
    {
        var reading = _host.Limits.ReadAsync(agent.App, again);
        if (!reading.IsCompleted)
        {
            if (_host.Limits.Known(agent.App) is { } known) ShowUsage(agent, known, DateTime.UtcNow);
            agent.Note = T("Reading…");
        }
        ShowUsage(agent, await reading, DateTime.UtcNow);
    }));

    internal static void ShowUsage(UsageAgent agent, AgentLimits limits, DateTime now)
    {
        var group = "";
        agent.Rows = limits.Limits.Select(limit =>
        {
            var known = limit.Resets == null || limit.Resets > now;
            var row = new UsageRow(limit.Group == group ? "" : limit.Group, Window(limit.Minutes), known ? limit.Left : 0, known ? T("{0}% left", Percent(limit.Left)) : "–",
                limit.Resets is not { } at ? "" : known ? T("resets {0}", When(at.ToLocalTime(), now.ToLocalTime())) : T("has started again"), known);
            group = limit.Group;
            return row;
        }).ToList();
        var read = limits.Read.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
        agent.Note = limits.Problem.Length == 0 ? T("As of {0}", read) : limits.Limits.Count > 0 ? $"{T(limits.Problem)} {T("As of {0}", read)}" : T(limits.Problem);
    }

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

    private static string When(DateTime at, DateTime now)
    {
        var time = at.ToString("t", CultureInfo.CurrentCulture);
        // The names of days follow the language of Skyreach, and the clock follows Windows.
        var names = CultureInfo.GetCultureInfo(Instance.Language == "zh" ? "zh-CN" : "en-US");
        return at.Date == now.Date ? time : $"{at.ToString(at - now < TimeSpan.FromDays(6) ? "ddd" : "MMM d", names)} {time}";
    }
}

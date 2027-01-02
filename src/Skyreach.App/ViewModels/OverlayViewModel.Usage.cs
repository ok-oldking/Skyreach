using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>One limit in a tip. What is used fills its bar, and the text tells what is used and what is left.</summary>
/// <param name="Group">Set on the first limit of a group of models.</param>
/// <param name="Used">In percent, or NaN when the window has started again since the limits were read.</param>
/// <param name="InRing">The ring of the agent shows this one.</param>
/// <param name="IsGlobal">It would start again later by itself, so it shows the time of the announced global reset.</param>
public sealed record UsageRow(string Group, string Window, double Used, string Text, string Resets, bool InRing, bool IsGlobal)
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
    [ObservableProperty] private bool _showName = true;
    /// <summary>It runs the main chat.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Title), nameof(CanTakeOver))] private bool _isMain;
    public string Title => IsMain ? T("{0} (main chat)", name) : name;
    public bool CanTakeOver => !IsMain;
    public string TakeOverLabel => T("Use {0} for the main chat", name);
    internal void Translate()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(TakeOverLabel));
        OnPropertyChanged(nameof(RingNote));
        TranslateResets();
    }
    /// <summary>What the texts were made from.</summary>
    internal AgentLimits? Limits { get; set; }
    internal GlobalReset? Announced { get; set; }
    /// <summary>When the rings last had them read, in UTC.</summary>
    internal DateTime Asked { get; set; }
    /// <summary>Its limits are being read, which <see cref="Note"/> says.</summary>
    internal bool IsReading { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsUnknown))] private IReadOnlyList<UsageRow> _rows = [];
    /// <summary>When the limits were read, that they are being read, or why there are none.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsUnknown))] private string _note = "";
    /// <summary>The announced global reset while a row shows its time, or null.</summary>
    [ObservableProperty] private GlobalReset? _globalReset;
    /// <summary>There is neither a limit nor a reason why not.</summary>
    public bool IsUnknown => Rows.Count == 0 && Note.Length == 0;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RingNote))] private string? _modelFamily;
    public string RingNote => T("The ring shows the most used limit of {0}.", ModelFamily ?? name);
    /// <summary>In percent, or NaN while nothing is known.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RingIsHigh), nameof(RingIsCritical))] private double _ringUsed = double.NaN;
    /// <summary>The same in words, for screen readers.</summary>
    [ObservableProperty] private string _ringTip = T("{0} account, not a single task", name) + "\n" + T("Its limits are not known yet.");
    public bool RingIsHigh => High(RingUsed);
    public bool RingIsCritical => Critical(RingUsed);
}

/// <summary>The limits of the subscriptions. They belong to the accounts. The ring on a task is about the account of its agent, not about the task.</summary>
public sealed partial class OverlayViewModel
{
    public IReadOnlyList<UsageAgent> UsageAgents { get; } = UsageLimits.Agents.Select(a => new UsageAgent(a.App, a.Name)).ToList();

    /// <summary>The agent of the main chat. Its ring is always in the header. Its tip tells about the whole conversation and about all agents.</summary>
    public UsageAgent? ChatUsage => UsageOf(_host.Provider.App);
    public bool ShowChatUsage => ChatUsage != null;
    private UsageAgent? UsageOf(string app) => UsageAgents.FirstOrDefault(a => a.App == app);

    public bool SingleAgent => _host.Agents.Roster.Only == _host.Provider.App;
    public string? OnlyAccountName => _host.Agents.Roster.Only is { } app ? UsageOf(app)?.Name : null;
    public IReadOnlyList<UsageAgent>? HeaderAccounts => SingleAgent ? null :
        UsageAgents.Where(a => a == ChatUsage || _host.Agents.Roster.Empty || _host.Agents.Roster.Includes(a.App)).ToArray();
    public string ModelMenuLabel => SingleAgent ? T("Model") : T("Agent and model");
    public string ModelMenuTip => SingleAgent ? T("Model") : T("Change the agent or the model");

    private void ShowMainAgent()
    {
        foreach (var agent in UsageAgents)
        {
            agent.IsMain = agent == ChatUsage;
            agent.ShowName = _host.Agents.Roster.Only != agent.App;
        }
        foreach (var name in new[] { nameof(SingleAgent), nameof(OnlyAccountName), nameof(HeaderAccounts),
            nameof(AgentModelLabel), nameof(ModelMenuLabel), nameof(ModelMenuTip) }) OnPropertyChanged(name);
        RefreshModelQuota();
    }

    partial void OnModelLabelChanged(string value) => RefreshModelQuota();
    partial void OnModelStateChanged(ModelPickerState value) => RefreshModelQuota();

    private void RefreshModelQuota()
    {
        if (UsageOf("antigravity") is not { } agent) return;
        // A tier's resolved model takes precedence over the stored preference.
        var family = agent.IsMain ? AgentLimits.Family(ModelState.Current) ?? AgentLimits.Family(ModelState.SelectedModelId)
            ?? AgentLimits.Family(ModelLabel) ?? AgentLimits.Family(_host.ChatModel.Model) ?? "Gemini" : "Gemini";
        if (agent.ModelFamily == family) return;
        agent.ModelFamily = family;
        if (agent.Limits != null) ShowUsage(agent, agent.Limits, DateTime.UtcNow);
    }

    /// <summary>Why the agent was not changed in the tip of the header's ring.</summary>
    [ObservableProperty] private string _takeOverError = "";

    /// <summary>The conversation goes on with this agent, as when it is chosen in the settings. One that is not ready says so then.</summary>
    [RelayCommand]
    private void TakeOver(UsageAgent agent)
    {
        if (ChatProviders.All.FirstOrDefault(p => p.App == agent.App) is { } provider)
            TakeOverError = _host.SwitchProvider(provider) ? "" : T("Wait until the reply and your message are finished, then change the agent.");
    }

    /// <summary>The tip of a ring opens. What it shows is read again unless that is recent.</summary>
    [RelayCommand]
    private void LookAtUsage(IReadOnlyList<UsageAgent> agents)
    {
        TakeOverError = "";
        // Nobody confirms a question from the last time by accident.
        foreach (var agent in agents) agent.ConfirmsReset = false;
        if (_usageIsMadeUp) return;
        foreach (var agent in agents) _ = ReadUsageAsync(agent, hover: true);
    }

    /// <summary>How old what a ring shows may get while the user can see it.</summary>
    internal static readonly TimeSpan RingLifetime = UsageLimits.RefreshInterval;

    /// <summary>Show background readings as they arrive. Visible rings can also refresh at a reset.</summary>
    internal void KeepRingsFresh(DateTime now)
    {
        if (_usageIsMadeUp || !IsExpanded || !OverlayShown) return;
        // The time until a reset gets shorter, also while nothing is read.
        foreach (var agent in UsageAgents)
            if (agent is { Limits: { } limits, IsReading: false }) ShowUsage(agent, limits, now);
        IEnumerable<UsageAgent?> seen = [ChatUsage];
        // The details of a task cover the list and the reports in the conversation.
        if (!HasOpenTask) seen = seen.Concat(VisibleTasks.Select(t => t.Usage)).Concat(History.Select(m => m.Task).Append(ShowPromptReport ? PromptTask : null).Select(r => UsageAgents.FirstOrDefault(a => a.Name == r?.App)));
        foreach (var agent in seen.OfType<UsageAgent>().Distinct())
        {
            if (agent.IsReading) continue;
            if (_host.Limits.Known(agent.App) is { } latest && latest != agent.Limits)
            {
                ShowUsage(agent, latest, now);
                agent.Asked = latest.Problem.Length == 0 ? latest.Read : now;
            }
            var startedAgain = agent.Limits?.Limits.Any(l => l.Resets > agent.Asked && l.Resets <= now) == true;
            if (now - agent.Asked < RingLifetime && !startedAgain) continue;
            agent.Asked = now;
            _ = ReadUsageAsync(agent);
        }
    }

    private void ClosePanels() { }

    private bool _usageIsMadeUp;
    /// <summary>For the snapshots: show these without asking any agent.</summary>
    internal void ShowMadeUpUsage(IReadOnlyList<AgentLimits> limits, GlobalReset? announced = null)
    {
        _usageIsMadeUp = true;
        foreach (var agent in UsageAgents)
        {
            agent.Announced = CodexAccounts.IsCodex(agent.App) ? announced : null;
            ShowUsage(agent, limits.FirstOrDefault(l => l.App == agent.App) ?? new(agent.App, [], default, UsageLimits.NoLimits), DateTime.UtcNow);
        }
    }

    private async Task ReadUsageAsync(UsageAgent agent, bool hover = false)
    {
        if (agent.IsReading) return;
        var reading = hover ? _host.Limits.RefreshAsync(agent.App) : _host.Limits.ReadAsync(agent.App);
        if (!reading.IsCompleted)
        {
            if (_host.Limits.Known(agent.App) is { } known) ShowUsage(agent, known, DateTime.UtcNow);
            agent.Note = T("Reading…");
            agent.IsReading = true;
        }
        var limits = await reading;
        agent.IsReading = false;
        ShowUsage(agent, limits, DateTime.UtcNow);
        // Without a limit, a global reset would change nothing here. The limits do not wait for a slow website.
        if (limits.Limits.Count == 0) return;
        agent.Announced = await _host.GlobalResets.ReadAsync(agent.App);
        if (!agent.IsReading) ShowUsage(agent, agent.Limits!, DateTime.UtcNow);
    }

    /// <summary>After the language has changed.</summary>
    private void RefreshUsageTexts()
    {
        TakeOverError = "";
        foreach (var agent in UsageAgents)
        {
            agent.Translate();
            ShowUsage(agent, agent.Limits ?? new(agent.App, [], default), DateTime.UtcNow);
        }
    }

    internal static void ShowUsage(UsageAgent agent, AgentLimits limits, DateTime now)
    {
        agent.Limits = limits;
        bool Known(UsageLimit limit) => limit.Resets == null || limit.Resets > now;
        var global = agent.Announced is { } announced && announced.At > now ? announced : null;
        // One that resets earlier by itself keeps its own time.
        bool IsGlobal(UsageLimit limit) => global?.EarlierThan(limit, now) == true;
        string Resets(UsageLimit limit) => IsGlobal(limit) ? T("global reset in {0}", Countdown(global!.At - now)) : limit.Resets is not { } at ? "" : ResetsIn(at - now);
        // Keep all account rows in the popover. Only the active model's windows
        // compete for the main ring. Never borrow an exhausted sibling bucket.
        var ring = limits.ForModel(agent.ModelFamily).Limits.Where(Known).MinBy(l => l.Left);
        var group = "";
        var rows = limits.Limits.Select(limit =>
        {
            var row = new UsageRow(limit.Group == group ? "" : limit.Group, Window(limit.Minutes), Known(limit) ? 100 - limit.Left : double.NaN,
                Known(limit) ? UsedAndLeft(limit.Left) : "–", Resets(limit), ReferenceEquals(limit, ring), IsGlobal(limit));
            group = limit.Group;
            return row;
        }).ToList();
        // An open tip is only built again when it says something else.
        if (!rows.SequenceEqual(agent.Rows)) agent.Rows = rows;
        agent.GlobalReset = rows.Any(r => r.IsGlobal) ? global : null;
        var asOf = T("As of {0}", limits.Read.ToLocalTime().ToString("t", CultureInfo.CurrentCulture));
        agent.Note = limits.Read == default ? "" : limits.Problem.Length == 0 ? asOf : limits.Limits.Count > 0 ? $"{T(limits.Problem)} {asOf}" : T(limits.Problem);

        agent.ShowManualResets(limits, now);

        agent.RingUsed = ring == null ? double.NaN : 100 - ring.Left;
        List<string> tip = [T("{0} account, not a single task", agent.Name)];
        if (ring == null) tip.Add(limits.Problem.Length > 0 ? T(limits.Problem) : T("Its limits are not known yet."));
        else
        {
            tip.Add(string.Join(" · ", new[] { ring.Group, Window(ring.Minutes), UsedAndLeft(ring.Left), Resets(ring) }.Where(p => p.Length > 0)));
            tip.Add(T("This is its most used limit.") + " " + agent.Note);
            if (IsGlobal(ring)) tip.Add(string.Join(" ", T("A global reset was officially announced. It may come earlier or later, and may not include every account."), T("Source:"), global!.Site));
        }
        if (agent.HasManualResets) tip.Add(agent.ManualResets);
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
    internal static string ResetsIn(TimeSpan left) => left <= TimeSpan.Zero ? T("already reset") : T("resets in {0}", Countdown(left));

    /// <summary>A countdown duration in its two largest units, rounded down.</summary>
    internal static string Countdown(TimeSpan left) => left switch
    {
        { TotalMinutes: < 1 } => T("< 1m"),
        { TotalHours: < 1 } => T("{0}m", left.Minutes),
        { TotalDays: < 1, Minutes: 0 } => T("{0}h", left.Hours),
        { TotalDays: < 1 } => T("{0}h {1}m", left.Hours, left.Minutes),
        { Hours: 0 } => T("{0}d", left.Days),
        _ => T("{0}d {1}h", left.Days, left.Hours)
    };
}

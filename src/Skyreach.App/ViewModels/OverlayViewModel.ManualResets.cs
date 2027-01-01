using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>One use of a manual reset that the user confirmed. Its key makes sure that trying it again cannot use a second one.</summary>
internal sealed record ResetAttempt(string Key, string? Reset, DateTime Began)
{
    /// <summary>A request of it left without an answer, so it may have used the reset.</summary>
    public bool MayHaveUsed { get; set; }
}

/// <summary>The resets that the account can still use, and the button for one.</summary>
public sealed partial class UsageAgent
{
    /// <summary>How long an answer stays below the limits.</summary>
    internal static readonly TimeSpan ResultStays = TimeSpan.FromMinutes(5);
    /// <summary>How long an attempt without an answer can be tried again. After that, the numbers tell what came of it, and a new one can begin.</summary>
    internal static readonly TimeSpan AttemptStays = TimeSpan.FromHours(1);

    /// <summary>How many there are, or "".</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasManualResets))] private string _manualResets = "";
    public bool HasManualResets => ManualResets.Length > 0;
    /// <summary>Using one makes sense now.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsUseReset), nameof(OffersReset))] private bool _canUseReset;
    /// <summary>The user pressed the button and has not confirmed yet.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsUseReset), nameof(OffersReset))] private bool _confirmsReset;
    /// <summary>From the confirmation until the limits are read again.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsUseReset), nameof(OffersReset), nameof(ResetResult), nameof(HasResetResult))] private bool _usesReset;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(OffersReset), nameof(ResetResult), nameof(HasResetResult), nameof(ResetFailed))] private ManualResetOutcome? _resetOutcome;
    internal DateTime ResetEnded { get; set; }
    /// <summary>The one that can be tried again, or null.</summary>
    internal ResetAttempt? ResetAttempt { get; set; }

    public bool ShowsUseReset => CanUseReset && !ConfirmsReset && !UsesReset;
    /// <summary>There is something to press or an answer to read, so the mouse needs to get there.</summary>
    public bool OffersReset => CanUseReset || UsesReset || ResetOutcome != null;
    public string UseResetText => ResetAttempt == null ? T("Use reset") : T("Try again");
    public string UseResetLabel => T("Use a manual reset of {0}", name);
    public string ResetQuestion => ResetAttempt == null ? T("Use a manual reset of {0}? This spends one reset and cannot be undone.", name)
        : T("Try the last attempt for {0} again? It spends one reset at most, never a second one, and cannot be undone.", name);
    public bool HasResetResult => ResetResult.Length > 0;
    public bool ResetFailed => ResetOutcome is not (null or ManualResetOutcome.Reset or ManualResetOutcome.AlreadyRedeemed);
    public string ResetResult => ResetOutcome switch
    {
        null => UsesReset ? T("Using a manual reset…") : "",
        ManualResetOutcome.Reset => T("One manual reset was used, and the limits were reset."),
        ManualResetOutcome.AlreadyRedeemed => T("This attempt had already used one manual reset. No second one was used."),
        ManualResetOutcome.NothingToReset => T("There was nothing to reset, so no manual reset was used."),
        ManualResetOutcome.NoCredit => T("There was no manual reset to use any more. None was used."),
        ManualResetOutcome.Refused => T("Codex refused the request. No manual reset was used."),
        ManualResetOutcome.NotSent => T("Codex could not be reached. No manual reset was used."),
        ManualResetOutcome.Changed => T("The limits have changed since, so no manual reset was used."),
        _ => T("It is not known whether the manual reset was used. Compare the limits and the number of resets. Trying again cannot use a second one.")
    };

    /// <summary>Set by the overlay. Runs after the confirmation.</summary>
    internal Func<UsageAgent, Task>? UseReset { get; set; }

    [RelayCommand]
    private void AskReset()
    {
        if (!ShowsUseReset) return;
        ResetOutcome = null;
        ConfirmsReset = true;
    }

    [RelayCommand] private void CancelReset() => ConfirmsReset = false;

    /// <summary>The only way to a request. A second click finds no question to confirm.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ConfirmResetAsync()
    {
        if (!ConfirmsReset || UsesReset || UseReset == null) return;
        UsesReset = true;
        ConfirmsReset = false;
        try { await UseReset(this); }
        finally { UsesReset = false; }
    }

    internal void ShowManualResets(AgentLimits limits, DateTime now)
    {
        if (!UsesReset)
        {
            if (ResetAttempt is { } attempt && now - attempt.Began >= AttemptStays) ResetAttempt = null;
            if (ResetOutcome != null && (ResetAttempt == null || ResetOutcome != ManualResetOutcome.Unknown) && now - ResetEnded >= ResultStays) ResetOutcome = null;
        }
        var count = limits.ManualResets?.Available ?? 0;
        var text = count switch { <= 0 => "", 1 => T("1 manual reset available"), _ => T("{0} manual resets available", count) };
        if (count > 0 && limits.ManualResets!.Expiring(now) is { Expires: { } expires })
            text += " · " + (count == 1 ? T("expires in {0}", OverlayViewModel.Countdown(expires - now)) : T("one expires in {0}", OverlayViewModel.Countdown(expires - now)));
        ManualResets = text;
        CanUseReset = limits.CanUseReset(now, retry: ResetAttempt != null);
        // What the user is asked must still be true.
        if (!CanUseReset) ConfirmsReset = false;
        TranslateResets();
    }

    private void TranslateResets()
    {
        OnPropertyChanged(nameof(UseResetText));
        OnPropertyChanged(nameof(UseResetLabel));
        OnPropertyChanged(nameof(ResetQuestion));
        OnPropertyChanged(nameof(ResetResult));
    }
}

public sealed partial class OverlayViewModel
{
    /// <summary>The user has confirmed it for this account. The limits are read before, to see whether it still makes sense, and after.</summary>
    private async Task UseResetAsync(UsageAgent agent)
    {
        if (_usageIsMadeUp) return;
        var limits = await _host.Limits.RefreshAsync(agent.App);
        var now = DateTime.UtcNow;
        ShowUsage(agent, limits, now);
        var outcome = limits.Problem.Length == 0 ? ManualResetOutcome.Changed : ManualResetOutcome.NotSent;
        if (agent.CanUseReset)
        {
            var attempt = agent.ResetAttempt ??= new(Guid.NewGuid().ToString(), limits.ManualResets?.Expiring(now)?.Id, now);
            outcome = await _host.Agents.UseManualResetAsync(agent.App, attempt.Key, attempt.Reset);
        }
        if (outcome == ManualResetOutcome.Unknown) agent.ResetAttempt!.MayHaveUsed = true;
        // Not getting through this time does not tell what came of the time before.
        else if (outcome is ManualResetOutcome.Changed or ManualResetOutcome.NotSent or ManualResetOutcome.Refused && agent.ResetAttempt is { MayHaveUsed: true }) outcome = ManualResetOutcome.Unknown;
        if (outcome is not (ManualResetOutcome.Unknown or ManualResetOutcome.NotSent or ManualResetOutcome.Changed)) agent.ResetAttempt = null;
        agent.ResetEnded = DateTime.UtcNow;
        agent.ResetOutcome = outcome;
        ShowUsage(agent, await _host.Limits.ReadAnewAsync(agent.App), DateTime.UtcNow);
    }
}

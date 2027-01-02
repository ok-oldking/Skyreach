using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>
/// Another agent or account for a task that waits for its usage limit. Skyreach only offers it. Without an answer the task waits and goes on by itself as before.
/// </summary>
public sealed partial class AgentTasks
{
    /// <summary>What was offered for one limit. It stays over the tries after the reset, so that nobody is asked twice about the same one.</summary>
    internal sealed record LimitOffer(string[] Apps, bool Declined = false);

    /// <summary>Who has enough quota for a task that its agent has just refused, the best one first. An account whose quota nobody knows is not offered.</summary>
    private async Task<string[]> AlternativesAsync(AgentTask task, RelayResult result)
    {
        // Work that arrived stays where it is, as in LockedTarget, so there is nothing to ask the providers about.
        if (UsageLimits is not { } reader || result.Sent || task.ResumeDelivered || task.RanHere || task.Pc || task.Scheduled != null || task.OldChat != null) return [];
        string[] apps;
        int demand;
        lock (_gate)
        {
            apps = [.. CodexAccounts.All.Select(a => a.App).Concat(_others.Select(o => o.App).Where(UsageLimits.ReportsUsage)).Distinct()
                .Where(app => app != task.App && Unavailable(task, app) == null)];
            demand = DemandOf(task);
        }
        if (apps.Length == 0) return [];
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(task.Stop.Token, _shutdown.Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            timeout.CancelAfter(LimitsLookupTimeout);
            var results = await Task.WhenAll(apps.Select(app => QuotaAsync(reader, app, task.Folder, demand, Choice(app), QuotaRead.Start, timeout.Token, stop.Token)));
            return [.. Ranked(results).Select(r => r.App)];
        }
        catch (OperationCanceledException) { return []; }
    }

    /// <summary>Keeps the offer with a task that has just begun to wait. True when the user has not heard of it yet. Call it inside the lock.</summary>
    private bool OfferSwitch(AgentTask task, string[] apps)
    {
        var known = task.IsPostResetRetry ? task.Offer : null;
        if (known?.Declined == true) return false;
        task.Offer = apps.Length > 0 && LockedTarget(task) == null ? new(apps) : known == null ? null : new([]);
        if (known != null || task.Offer == null) return false;
        task.OfferTurn = _userTurn;
        return true;
    }

    /// <summary>What can be chosen now instead of waiting. Call it inside the lock.</summary>
    private string[] OffersOf(AgentTask task) =>
        !_denied && task is { Ended: null, ResumeAt: not null, Offer: { Declined: false, Apps: { Length: > 0 } apps } } && LockedTarget(task) == null
            ? [.. apps.Where(app => app != task.App && Unavailable(task, app) == null)] : [];

    private string OfferNote(AgentTask task)
    {
        string[] apps;
        lock (_gate) apps = OffersOf(task);
        return apps.Length == 0 ? "" : $"These have enough quota for it now: {string.Join(", ", apps.Select(a => $"{AppName(a)} ({a})"))}. Ask the user whether to switch or to wait. " +
            $"Only after they chose one, use steer_task with id {task.Id} and app. Never switch by yourself. ";
    }

    /// <summary>The user rather waits. The offer does not come back for this limit.</summary>
    public void KeepWaiting(string id)
    {
        lock (_gate)
        {
            if (_tasks.FirstOrDefault(t => t.Id == id) is not { ResumeAt: not null, Offer: { Declined: false } offer } task) return;
            task.Offer = offer with { Declined = true };
            Save();
        }
        Changed?.Invoke();
    }

    /// <summary>The user chose one of the offers. Its quota can be gone since, so it is looked at again. Null when the task starts there, and otherwise why it still waits.</summary>
    public async Task<string?> SwitchAtLimitAsync(string id, string app, CancellationToken token = default)
    {
        AgentTask? task;
        DateTime? resumes;
        int demand;
        lock (_gate)
        {
            task = _tasks.FirstOrDefault(t => t.Id == id);
            if (_closing || task == null || !OffersOf(task).Contains(app)) return Localizer.T("It has already started or ended.");
            (resumes, demand) = (task.ResumeAt, DemandOf(task));
        }
        if (UsageLimits is { } reader)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
            timeout.CancelAfter(LimitsLookupTimeout);
            var quota = await QuotaAsync(reader, app, task.Folder, demand, Choice(app), QuotaRead.Start, timeout.Token, token);
            if (quota is { Enough: false, Unknown: false })
            {
                lock (_gate)
                    if (task.ResumeAt == resumes && task.Offer is { } offer)
                    {
                        task.Offer = offer with { Apps = [.. offer.Apps.Where(a => a != app)] };
                        Save();
                    }
                Changed?.Invoke();
                return Localizer.T("{0} cannot take this task now: {1}. It keeps waiting.", AppName(app), quota.Problem);
            }
        }
        lock (_gate)
        {
            // The reset can have come first. Whoever holds the lock first decides, so the task never starts twice.
            if (_closing || task.ResumeAt != resumes || !OffersOf(task).Contains(app)) return Localizer.T("It has already started or ended.");
            if (!StoreAssignment(task, app, new(), picked: true)) return Localizer.T("Could not save this. The task stays in the queue.");
        }
        Log.Info($"Task {id} goes to {app} instead of waiting for its usage limit");
        Changed?.Invoke();
        return null;
    }
}

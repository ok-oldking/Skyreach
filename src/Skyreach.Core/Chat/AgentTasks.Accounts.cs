using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>
/// Which Claude Code account a queued task runs on. That is decided when its turn comes, because the quota at that time counts and not the one when it was sent.
/// It never becomes another provider, and work that has begun stays with its account and chat.
/// </summary>
public sealed partial class AgentTasks
{
    /// <param name="Chosen">Skyreach chose the account, so it may choose another one while nothing was done.</param>
    /// <param name="Tried">The accounts whose limit the start itself has shown.</param>
    /// <param name="Wait">Set when no account has enough. The task then waits for the reset like one that hit a limit, and nothing was sent.</param>
    private sealed record AccountChoice(bool Chosen, HashSet<string> Tried, RelayResult? Wait = null);

    /// <summary>Remembers that a task had to wait for its turn, also for a restart.</summary>
    private void NoteWait(AgentTask task)
    {
        lock (_gate)
        {
            if (task.Development is not { Queued: false } entry || Blocker(task) == null) return;
            task.Development = entry with { Queued = true };
        }
        Save();
        Changed?.Invoke();
    }

    // Call these inside _gate.

    private List<string> ClaudeApps() => _others.Select(o => o.App).Where(IsClaude).ToList();

    /// <summary>Somebody named this account, and not Skyreach by its quota.</summary>
    private static bool IsNamed(AgentTask task) => task.Selection.Length == 0 || task.Selection == YourChoice || task.Selection == Localizer.T(YourChoice);

    /// <summary>A new Claude task that has not started. An account that was named for a task that starts at once stays.</summary>
    private bool ChoosesAccount(AgentTask task) => PreferQuota && UsageLimits != null && IsClaude(task.App)
        && task is { Ended: null, Chat.Length: 0, Followed: false, Integrates.Length: 0, Here: null, Pc: false, ResumeDelivered: false, ResumesAction: null } && !IsOwn(task.Folder)
        && (task.Development is { Queued: true } || task.Awaited.Length > 0 || !IsNamed(task))
        && Before(task).All(t => t.Delivery == Delivery.NotSent) && ClaudeApps().Count > 1;

    /// <summary>Its account is not chosen yet, so the list must not name one as if it were.</summary>
    private bool AccountIsOpen(AgentTask task) => task is { Composed: false, ResumeAt: null } && ChoosesAccount(task);

    private string ShownApp(AgentTask task) => AccountIsOpen(task) ? ClaudeCodeBackend.Name : AppName(task.App);
    private string ShownSelection(AgentTask task) => AccountIsOpen(task) ? Localizer.T("The Claude account is chosen when the task starts, by the quota left then") : task.Selection;

    private static int DemandOf(AgentTask task) =>
        Math.Max(task.Development?.Demand ?? 0, FiveHourDemand(task.Message + string.Concat((task.Development?.Requests ?? []).Skip(1).Select(r => r.Message)), "", null));

    /// <summary>The model and level that the task had stay with it, also where the other account has a different setting.</summary>
    private static void UseAccount(AgentTask task, string app, ModelChoice choice, string reason)
    {
        if (task.App != app) task.Overrides = choice;
        (task.App, task.Selection) = (app, reason);
    }

    private async Task<Quota[]> AccountsAsync(UsageLimits reader, IEnumerable<string> apps, string folder, int demand, ModelChoice choice, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(LimitsLookupTimeout);
        var results = await Task.WhenAll(apps.Select(app => QuotaAsync(reader, app, folder, demand, Merge(Choice(app), choice), true, timeout.Token, token)));
        token.ThrowIfCancellationRequested();
        return results;
    }

    /// <summary>The turn of the task has come. From the end of this on, nothing about its request can change any more.</summary>
    private async Task<AccountChoice> ChooseAccountAsync(AgentTask task, CancellationToken token)
    {
        while (true)
        {
            string app;
            ModelChoice choice;
            int demand;
            List<string> apps;
            lock (_gate)
            {
                if (!ChoosesAccount(task))
                {
                    task.Composed = true;
                    return new(false, []);
                }
                (app, choice, demand, apps) = (task.App, Effective(task), DemandOf(task), ClaudeApps());
            }
            var results = await AccountsAsync(UsageLimits!, apps, FolderOf(task), demand, choice, token);
            RelayResult? wait = null;
            lock (_gate)
            {
                // The user may have changed it meanwhile.
                if (task.App != app || Effective(task) != choice || DemandOf(task) != demand) continue;
                task.Composed = true;
                var details = Describe(results, AppName);
                if (IsNamed(task) && results.FirstOrDefault(r => r.App == app) is { Enough: true } named)
                    UseAccount(task, app, choice, Localizer.T("This account was set and has enough quota ({0}% left)", named.Budget.Left!.Value.ToString("0.#")) + details);
                else if (Best(results) is { } best) UseAccount(task, best.App, choice, Localizer.T("Chosen when it started: {0}", Reason(best.Budget)) + details);
                else if (results.Any(r => r.Unknown))
                    UseAccount(task, (results.FirstOrDefault(r => r.App == app && r.Unknown) ?? results.First(r => r.Unknown)).App, choice, Localizer.T("Fallback because fresh quota is unavailable") + details);
                // Without any reset the start itself has to tell what is wrong, as before.
                else if (results.Where(r => r.Budget.Until != null).MinBy(r => r.Budget.Until) is { } first)
                {
                    UseAccount(task, first.App, choice, Localizer.T("No Claude account has enough quota. This one resets first") + details);
                    wait = new(false, $"{AppName(first.App)} usage limit: no configured account has enough quota. Resets at {DateTime.SpecifyKind(first.Budget.Until!.Value, DateTimeKind.Utc).ToString("O", System.Globalization.CultureInfo.InvariantCulture)}", "");
                }
            }
            Log.Info($"Task {task.Id} account={task.App} queued for={app} estimate={demand}% waits={wait != null}");
            Save();
            Changed?.Invoke();
            return new(true, [], wait);
        }
    }

    /// <summary>
    /// The start showed a limit that the quota had not told. While nothing was done, the task starts on another account with quota, in the same place of the queue.
    /// The turn before has certainly ended then, so it never runs twice.
    /// </summary>
    private async Task<bool> MoveAccountAsync(AgentTask task, RelayResult result, HashSet<string> tried, CancellationToken token)
    {
        if (result is not { Unsure: false, Error: { } error, Answer: "" } || !UserErrors.IsLimit(error) || result.Sent && result.Failure is not { Untouched: true }) return false;
        string app;
        ModelChoice choice;
        int demand;
        List<string> apps;
        lock (_gate)
        {
            if (_closing || _denied || task.Added.Count > 0 || !PreferQuota || UsageLimits == null) return false;
            tried.Add(app = task.App);
            (choice, demand, apps) = (Effective(task), DemandOf(task), ClaudeApps().Where(a => !tried.Contains(a)).ToList());
        }
        if (apps.Count == 0) return false;
        var results = await AccountsAsync(UsageLimits!, apps, FolderOf(task), demand, choice, token);
        if (Best(results) is not { } best) return false;
        IAgentRelay? old;
        lock (_gate)
        {
            if (_closing || _denied || token.IsCancellationRequested || task.Added.Count > 0) return false;
            old = task.Relay;
            UseAccount(task, best.App, choice, Localizer.T("{0} hit its limit before any work was done. {1}", AppName(app), Reason(best.Budget)) + Describe(results, AppName));
            (task.Relay, task.Chat, task.ClientId, task.Delivery, task.RanHere, task.Run, task.Actual, task.Began) = (null, "", "", Delivery.Sending, false, null, null, null);
            if (task.Development is { } entry) task.Development = entry with { Sending = false };
        }
        Log.Info($"Task {task.Id} moves from {app} to {best.App}, because a limit ended it before any work");
        Save();
        Changed?.Invoke();
        if (old != null) await old.DisposeAsync();
        return true;
    }
}

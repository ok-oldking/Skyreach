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
    /// <param name="Wait">Set when no account has enough. The task then waits for the reset like one that hit a limit, and nothing was sent.</param>
    private sealed record AccountChoice(bool Chosen, RelayResult? Wait = null);

    /// <summary>Remembers that a task had to wait for its turn, also for a restart.</summary>
    private void NoteWait(AgentTask task)
    {
        lock (_gate)
        {
            if (task.Development is not { Queued: false } entry || !QueueBlocked(task)) return;
            task.Development = entry with { Queued = true };
        }
        Save();
        Changed?.Invoke();
    }

    // Call these inside _gate.

    private List<string> ClaudeApps() => _others.Select(o => o.App).Where(IsClaude).Where(Roster.Includes).ToList();

    /// <summary>Somebody named this account, and not Skyreach by its quota.</summary>
    private static bool IsNamed(AgentTask task) => task.Selection.Length == 0 || task.Selection == YourChoice || task.Selection == Localizer.T(YourChoice);

    private static bool WasQueued(AgentTask task) => task.Development is { Queued: true } || task.Awaited.Length > 0;

    /// <summary>A new Claude task that has not started. An account that was named for a task that starts at once stays.</summary>
    private bool ChoosesAccount(AgentTask task) => Roster.Multiple && Roster.Includes(task.App) && !task.PickedAgent && PreferQuota && UsageLimits != null && IsClaude(task.App)
        && task is { Ended: null, Chat.Length: 0, Followed: false, Integrates.Length: 0, Here: null, Pc: false, ResumeDelivered: false, ResumesAction: null } && !IsOwn(task.Folder)
        && (WasQueued(task) || !IsNamed(task) && ClaudeApps().Count > 1)
        && Before(task).All(t => t.Delivery == Delivery.NotSent);

    /// <summary>Its account is not chosen yet, so the list must not name one as if it were.</summary>
    private bool AccountIsOpen(AgentTask task) => task is { IsDraft: false, Composed: false, ResumeAt: null } && ChoosesAccount(task);

    private string ShownApp(AgentTask task) => task.PendingApp is { } app ? AppName(app) : AccountIsOpen(task) ? ClaudeCodeBackend.Name :
        IsCodex(task.App) || IsClaude(task.App) || _others.Any(o => o.App == task.App) ? AppName(task.App) : "";
    private string ShownSelection(AgentTask task)
    {
        if (Roster.Only != null) return "";
        var reason = task.PendingApp != null ? Localizer.T(YourChoice) : AccountIsOpen(task) ? Localizer.T("The Claude account is chosen when the task starts, by the quota left then")
            : task.Selection == YourChoice ? Localizer.T(YourChoice) : task.Selection;
        if (task.Development?.Requests is not { Length: > 1 }) return reason;
        var inherited = Localizer.T("Added requirements inherit the group's provider without a separate quota ranking");
        return reason.Length > 0 ? $"{inherited} · {reason}" : inherited;
    }

    private static int DemandOf(AgentTask task) =>
        Math.Max(task.Development?.Demand ?? 0, FiveHourDemand(task.Message + string.Concat((task.Development?.Requests ?? []).Skip(1).Select(r => r.Message)), "", null));

    /// <summary>The model and level that the task had stay with it, also where the other account has a different setting.</summary>
    private static void UseAccount(AgentTask task, string app, ModelChoice choice, string reason)
    {
        // An empty override inherits the destination's setting. Keep an explicit default instead.
        if (task.App != app) task.Overrides = new(choice.Model.Length == 0 ? "default" : choice.Model, choice.Effort.Length == 0 ? "default" : choice.Effort);
        (task.App, task.Selection) = (app, reason);
    }

    private async Task<Quota[]> AccountsAsync(UsageLimits reader, IEnumerable<string> apps, string folder, int demand, ModelChoice choice, QuotaRead when, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(LimitsLookupTimeout);
        var results = await Task.WhenAll(apps.Select(app => QuotaAsync(reader, app, folder, demand, choice, when, timeout.Token, token)));
        token.ThrowIfCancellationRequested();
        return results;
    }

    /// <summary>The turn of the task has come. From the end of this on, nothing about its request can change any more.</summary>
    private async Task<AccountChoice> ChooseAccountAsync(AgentTask task, CancellationToken token)
    {
        await InitialDiscovery.WaitAsync(token);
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
                    // A wait can outlive the reading at submission. Honor known exhaustion without
                    // polling other accounts or replacing the destination of an existing chat.
                    if (Roster.Only == task.App && WasQueued(task) && task.Chat.Length == 0 && task.ResumeCount == 0 &&
                        DirectProblem(task.App, Effective(task), queued: true) is { } problem)
                        return new(false, new(false, problem, ""));
                    return new(false);
                }
                (app, choice, demand, apps) = (task.App, Effective(task), DemandOf(task), ClaudeApps());
            }
            var when = WasQueued(task) ? QuotaRead.AfterWaitOrLimit : QuotaRead.Start;
            var results = await AccountsAsync(UsageLimits!, apps, FolderOf(task), demand, choice, when, token);
            RelayResult? wait = null;
            lock (_gate)
            {
                // The user may have changed it meanwhile.
                if (!ChoosesAccount(task) || !apps.SequenceEqual(ClaudeApps()) || task.App != app || Effective(task) != choice || DemandOf(task) != demand) continue;
                task.Composed = true;
                var details = Describe(results, AppName);
                if (IsNamed(task) && results.FirstOrDefault(r => r.App == app) is { Enough: true } named)
                    UseAccount(task, app, choice, Localizer.T("This account was set and has enough quota ({0}% left)", named.Budget.Left!.Value.ToString("0.#")) + details);
                else if (Best(results) is { } best) UseAccount(task, best.App, choice, Localizer.T("Chosen when it started: {0}", Reason(best.Budget)) + details);
                else if (results.Any(r => r.Unknown))
                    UseAccount(task, (results.FirstOrDefault(r => r.App == app && r.Unknown) ?? results.First(r => r.Unknown)).App, choice, Localizer.T("Fallback because fresh quota is unavailable") + details);
                else if (FirstReset(results) is { } first) wait = WaitForAccount(task, first, choice, details);
                else
                {
                    task.Selection = Localizer.T("No eligible agent. Nothing was sent.") + details;
                    wait = new(false, task.Selection, "");
                }
            }
            Log.Info($"Task {task.Id} account={task.App} queued for={app} estimate={demand}% waits={wait != null}");
            Save();
            Changed?.Invoke();
            return new(true, wait);
        }
    }

    private static Quota? FirstReset(IEnumerable<Quota> results) =>
        results.Where(r => r.Budget.Until != null).MinBy(r => r.Budget.Until);

    private RelayResult WaitForAccount(AgentTask task, Quota first, ModelChoice choice, string details)
    {
        UseAccount(task, first.App, choice, Localizer.T("No Claude account has enough quota. This one resets first") + details);
        var reset = DateTime.SpecifyKind(first.Budget.Until!.Value, DateTimeKind.Utc);
        return new(false, $"{AppName(first.App)} usage limit: no configured account has enough quota. Resets at {reset:O}", "");
    }

    /// <summary>Only a settled refusal before any work may start the task on a different account. Each gets at most one start.</summary>
    private async Task<RelayResult> StartOnAccountAsync(AgentTask task, string message, CancellationToken token)
    {
        var tried = new Dictionary<string, Quota>();
        while (true)
        {
            var result = await DeliverAsync(task, message, token);
            if (result is not { Unsure: false, Error: { } error, Answer: "" } || !UserErrors.IsLimit(error)) return result;
            if (result.Failure is { } failure ? !failure.Settled || !failure.Untouched : result.Sent) return result;
            string app;
            ModelChoice choice;
            int demand;
            List<string> apps;
            lock (_gate)
            {
                if (_closing || _denied || task.Added.Count > 0 || !Roster.Multiple || !PreferQuota || UsageLimits == null) return result;
                app = task.App;
                var until = LimitReset.TryParseResetTime(error, NowOffset, _clock.LocalTimeZone);
                tried[app] = new(app, new Budget(0, false, Until: until), Localizer.T("Quota exhausted"));
                (choice, demand, apps) = (Effective(task), DemandOf(task), ClaudeApps().Where(a => !tried.ContainsKey(a)).ToList());
            }
            var results = await AccountsAsync(UsageLimits!, apps, FolderOf(task), demand, choice, QuotaRead.AfterWaitOrLimit, token);
            var best = Best(results);
            var remaining = tried.Values.Concat(results);
            var first = FirstReset(remaining);
            if (best == null && first == null) return result;
            IAgentRelay? old;
            RelayResult? wait = null;
            lock (_gate)
            {
                if (_closing || _denied || token.IsCancellationRequested || task.Added.Count > 0 || !Roster.Multiple || !PreferQuota) return result;
                old = task.Relay;
                if (best == null) wait = WaitForAccount(task, first!, choice, Describe(remaining, AppName));
                else UseAccount(task, best.App, choice, Localizer.T("{0} hit its limit before any work was done. {1}", AppName(app), Reason(best.Budget)) + Describe(results, AppName));
                (task.Relay, task.Chat, task.ClientId, task.Delivery, task.RanHere, task.Run, task.Actual, task.Began, task.Waited, task.WaitsSince) = (null, "", "", Delivery.Sending, false, null, null, null, TimeSpan.Zero, null);
                task.Reached = false;
                if (task.Development is { } entry) task.Development = entry with { Sending = false };
            }
            Log.Info($"Task {task.Id} hit a limit before any work app={app} next={task.App} waits={wait != null}");
            if (old != null) await old.DisposeAsync();
            if (wait != null) return wait;
            Save();
            Changed?.Invoke();
        }
    }
}

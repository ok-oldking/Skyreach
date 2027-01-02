namespace Skyreach.Core.Chat;

internal sealed record CheckoutHold(string Top, string Reason, string Ours = "", string Theirs = "");
internal sealed class CheckoutBlocked(CheckoutHold hold) : Exception(hold.Reason)
{
    public CheckoutHold Hold => hold;
}

public sealed partial class AgentTasks
{
    // A checkout repair never takes over the waiting request or its dependents.
    private const string CheckoutPrefix = "checkout:";
    private const string RepairOnly = "Only diagnose or resolve the reported checkout blocker. Do not start the waiting task. "
        + "Respect existing permissions and approvals. If ownership is unclear, report it and ask before changing anything. "
        + "Never blanket commit, stash, reset or discard work. Leave active writers alone.\n\n";

    private AgentTask? CheckoutTarget(string id) => id.StartsWith(CheckoutPrefix, StringComparison.Ordinal)
        ? _tasks.FirstOrDefault(t => t.Id == id[CheckoutPrefix.Length..] && t is { Ended: null, Checkout: not null }) : null;

    // A continuation alone cannot identify who owns the changes now. Require an explicit repair link.
    private bool RepairsCheckout(AgentTask task, string top)
    {
        lock (_gate)
        {
            if (CheckoutTarget(task.Repairs)?.Checkout is { } hold) return Same(hold.Top);
            if (task.Repairs.Length > 0)
            {
                var prior = _tasks.FirstOrDefault(t => t.Id == task.Repairs);
                if (prior?.Place is { } place && Same(place.Top) && (Paused(prior) || LeftUnsynced(prior)
                    || IsBlocked(prior) && (prior.Repairs.Length > 0 || place.IsOwn && task.Earlier == prior))) return true;
                var merges = prior != null ? Owned(prior).Merges : [];
                if (task.Repairs.StartsWith(MergePrefix, StringComparison.Ordinal) && _merges.Find(task.Repairs[MergePrefix.Length..]) is { } merge)
                    merges.Add(merge);
                if (merges.Any(m => m.NeedsUser && (m.Need == MergeNeed.Folder && Same(m.ProjectTop) || m.Need == MergeNeed.Commit && Same(m.Top)))) return true;
            }
            return false;
        }

        bool Same(string path) => path.Equals(top, StringComparison.OrdinalIgnoreCase);
    }

    private async Task RequireCleanAsync(AgentTask task, string top, CancellationToken token)
    {
        string? reason;
        try { reason = await RepoWorktrees.CheckoutProblemAsync(top, token); }
        catch (AgentError error)
        {
            // A failed status must not put its own repair back through the same admission loop.
            reason = $"Cannot verify {top}. {CheckOutput.Hide(error.Message)}";
            if (task.Repairs.Length > 0 && !task.Read) throw new AgentError(reason);
        }
        if (reason == null) return;
        if (RepairsCheckout(task, top))
        {
            if (!task.Read && HeldWriter(top, task) is { } owner)
                throw new AgentError($"Task {owner.Id} still owns {top}. Nothing was sent.");
            task.SyncNote = RepairOnly + reason + "\n\n";
            return;
        }
        if (task.Repairs.StartsWith(CheckoutPrefix, StringComparison.Ordinal))
            throw new AgentError($"The repair cannot start while a different checkout is blocked. {reason}");
        throw new CheckoutBlocked(new(top, reason));
    }

    private async Task CheckProjectAsync(AgentTask task, CancellationToken token)
    {
        // Rejoining or recovering a delivered turn must not classify its own edits as a new request.
        if (task.Reached || task.ResumeDelivered || task.LimitChange != null || task.Followed || IsOwn(task.Folder) || task.Place is { Snapshot: true }) return;
        var project = RepoWorktrees.TopOf(task.Folder);
        if (project == null && (task.Development?.Git == true || task.Place is { Plain: false })) throw new AgentError("The project repository is missing.");
        // What starts from a commit in a worktree of its own takes nothing from the project's checkout. Merging into that one has its own checks.
        if (project != null && !StartsElsewhere(task)) await RequireCleanAsync(task, project, token);
        if (task.Place is { Plain: false } place && !place.Top.Equals(project, StringComparison.OrdinalIgnoreCase))
            await RequireCleanAsync(task, place.Top, token);
    }

    // One delivery worker owns the request throughout. Park without a ticket, a repository gate or a serial claim.
    private async Task WaitForCheckoutAsync(AgentTask task, CheckoutHold hold, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        task.Turn?.Dispose();
        task.Turn = null;
        lock (_gate)
        {
            task.Checkout = hold;
            task.Ticket = null;
            task.Rechecking = false;
            task.Composed = false;
            task.Delivery = Delivery.Queued;
            if (task.Development is { } entry) task.Development = entry with { Claimed = false, Sending = false, Queued = true };
            if (!Save()) throw new AgentError("Could not save the project queue. Nothing was sent.");
        }
        Changed?.Invoke();
        string? told = null;
        var direct = !StartsElsewhere(task);
        while (true)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            Task changed;
            bool busy;
            // The user has taken it out of the queue, so it no longer waits for this checkout.
            if (direct && StartsElsewhere(task)) break;
            lock (_gate)
            {
                if (_denied) throw new AgentError(NotAllowed);
                if (task.JoinedTo.Length > 0) throw new OperationCanceledException();
                busy = _tasks.Any(t => t != task && t is { Ended: null, Read: false, IsDraft: false, After: null, Checkout: null }
                    && (t.Reached || t.ResumeDelivered || t.Followed || t.Turn != null)
                    && (t.Place?.Top ?? RepoWorktrees.TopOf(t.Folder))?.Equals(hold.Top, StringComparison.OrdinalIgnoreCase) == true);
                changed = _developmentChanged.Task;
            }
            if (!busy)
            {
                string? reason;
                try
                {
                    reason = await RepoWorktrees.CheckoutProblemAsync(hold.Top, lifetime.Token);
                    if (reason == null && hold.Theirs.Length > 0 &&
                        (!await BranchMerges.HasAsync(hold.Top, hold.Theirs, "HEAD", lifetime.Token)
                        || !await BranchMerges.HasAsync(hold.Top, hold.Ours, "HEAD", lifetime.Token))) reason = hold.Reason;
                }
                catch (AgentError error) { reason = CheckOutput.Hide(error.Message); }
                if (reason == null || hold.Theirs.Length == 0 && RepairsCheckout(task, hold.Top)) break;
                if (reason != told)
                {
                    told = reason;
                    lock (_gate)
                    {
                        if (task.Checkout?.Reason != reason)
                        {
                            task.Checkout = hold with { Reason = reason };
                            if (!Save()) throw new AgentError("Could not save the project queue. Nothing was sent.");
                        }
                        task.StatePrompt = NewPrompt(task, $"{reason} Task {task.Id} remains queued. Verify ownership in the main conversation. "
                            + $"For diagnosis or cleanup only, use repairs={task.Id}. Skyreach will recheck Git before resuming.") with { Conversation = task.Conversation };
                    }
                    Changed?.Invoke();
                    ReportReady?.Invoke();
                }
            }
            // External edits have no queue event.
            try { await changed.WaitAsync(TimeSpan.FromSeconds(3), _clock, lifetime.Token); }
            catch (TimeoutException) { }
        }
        lock (_gate)
        {
            task.Rechecking = true;
            task.Checkout = null;
            task.StatePrompt = null;
        }
    }
}

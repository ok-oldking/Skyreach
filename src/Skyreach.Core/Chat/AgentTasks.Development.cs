namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    // Null on old records. Only an admitted edit can hold a project or resume from this queue.
    internal sealed record Development(string Key, int Order, string Branch, bool Git, bool Manual = false,
        bool Claimed = false, bool Sending = false, bool Released = false, string Target = "", bool Now = true, TaskRequirement[]? Requests = null, bool Isolated = false,
        bool Parallel = false, string[]? Files = null,
        // What it probably needs of a usage window, in percent, and whether it had to wait for its turn.
        int Demand = 0, bool Queued = false);
    internal sealed record DevelopmentResult(string Ended, DateTime At, Delivery Delivery, string? Problem, string Result,
        string? Attention, bool Waiting, bool? Done, WorkLog? Work, string? PublicRun, bool Unread = false);

    private TaskCompletionSource _developmentChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Called under _gate after a durable change. No agent, Git or desktop resource is held while waiting.
    private void WakeDevelopment()
    {
        if (_developmentChanged.TrySetResult())
            _developmentChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static bool SameProject(Development a, Development b) => a.Key.Equals(b.Key, StringComparison.OrdinalIgnoreCase);

    // A finished turn proves neither success nor exclusive ownership of the checkout.
    private static bool Verified(AgentTask task) => task is
        { Ended: "completed", Done: true, Delivery: Delivery.Active, Attention: null, Problem: null or "" }
        && task.Work?.Open is not { Length: > 0 }
        && task.Development?.Requests?.All(r => r.Outcome == "pass") != false;

    /// <summary>
    /// Its turn is over, and its message certainly arrived. What is still unverified, missing or expected from outside goes along as context,
    /// and the next task decides what of that matters. Work that failed, was stopped, never arrived or broke off without an answer is no result to go on from.
    /// </summary>
    private static bool LetsGo(AgentTask task) => Verified(task) ||
        task is { Ended: "completed" or Unverified, Delivery: Delivery.Active, Problem: not NoAnswer } && !LeftUnsynced(task);

    private static bool NeedsInspection(AgentTask task) => task is
        { Ended: not null, Development: { Released: false, Claimed: true, Parallel: false }, Problem: not BecameBusy }
        && (task.Delivery == Delivery.Unconfirmed || task.Development.Git && !Verified(task)
            && (task.Delivery != Delivery.NotSent || task.ResumeDelivered));

    private bool Paused(AgentTask task) => task.Development is { Released: false, Parallel: false } && (WasHeld(task.Problem) || LeftUnsynced(task)) || NeedsInspection(task) &&
        (task.Delivery == Delivery.Unconfirmed || Memory.Left.GetValueOrDefault(task.Id) is not { Length: 0 });

    // Resuming independent work does not discharge an unsatisfied dependency. Keep even
    // a pre-dispatch failure (no chat id) until its last dependent is cancelled or transferred.
    private bool NeededByQueue(AgentTask task) => Paused(task) || IsNeeded(task) ||
        task.Ended != null && _tasks.Any(t => t.Ended == null && (t.After == task.Id || t.Shares == task.Id)) || IsAwaited(task);

    /// <summary>What it reported goes along with a task that waited for it and was not sent yet.</summary>
    private bool IsAwaited(AgentTask task) => task is { Ended: not null, JoinedTo.Length: 0 } && _tasks.Any(t => t is { Ended: null, Delivery: Delivery.Sending or Delivery.Queued or Delivery.NotSent, Awaited.Length: > 0 }
        && (t.Awaited == task.Id || AwaitedBy(t.Awaited) == task));

    /// <summary>The task that answers for an ID somebody waited for, also after it was combined or continued.</summary>
    private AgentTask? AwaitedBy(string id) => Newest(Holder(id)?.Id ?? id);

    private static bool Pending(AgentTask task) => task is { Ended: null, Development: { Claimed: false, Parallel: false } };

    private IEnumerable<AgentTask> Line(Development entry) => _tasks
        .Where(t => t.Development is { Parallel: false } d && SameProject(d, entry) && (t.Ended == null || Paused(t)))
        .OrderBy(t => !t.Development!.Claimed).ThenBy(t => t.Development!.Order);

    private AgentTask? Blocker(AgentTask task)
    {
        if (!Pending(task)) return null;
        if (Needed(task) is { } needed) return needed;
        // What it repairs or goes on with cannot hold it up.
        var recovery = Targets(task).ToHashSet();
        var line = Line(task.Development!).TakeWhile(t => t != task);
        // A repair can be linked after it was queued. Keep the order of ordinary requests intact.
        if (task.Repairs.Length > 0 && line.FirstOrDefault(t => Pending(t) && !t.IsDraft && t.After == null && Needed(t) == null) is { Checkout: { } hold }
            && RepairsCheckout(task, hold.Top)) line = line.Where(t => !Pending(t));
        return line.FirstOrDefault(t => !(Paused(t) && recovery.Contains(t.Id)) && !t.IsDraft && t.After == null && Needed(t) == null)
            ?? MergeBlocker(task.Development!);
    }

    /// <summary>The failed task that holds this one up and whose card the user took away. The first task that waits for it offers to go on in its place.</summary>
    private AgentTask? HiddenPause(AgentTask task) => task.Development is { } entry && Blocker(task) is { } first && Paused(first) && (Front(first.Id) ?? first).Hidden
        && Line(entry).FirstOrDefault(t => Pending(t) && Blocker(t) == first) == task ? first : null;

    private string? DevelopmentWait(AgentTask task)
    {
        lock (_gate)
        {
            if (ManuallyPaused(task) && (Pending(task) || task.WaitingForResume)) return "waiting for the user to resume the project queue";
            if (Blocker(task) is not { } first) return null;
            if (first == task) return $"waiting for missing prerequisite {Memory.Needs[task.Id]}";
            var shown = Front(first.Id) ?? first;
            return Paused(first) && (shown == first || shown.Ended != null) ? $"paused by task {first.Id}: {PauseReason(first)}"
                : HoldReason(shown) is { Length: > 0 } reason ? $"task {shown.Id} ({shown.Label}) has to be continued or repaired first: {reason}" : $"waiting for task {shown.Id} ({shown.Label})";
        }
    }

    private async Task ClaimDevelopmentAsync(AgentTask task, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                // Another card has this request now and sends it.
                if (task.JoinedTo.Length > 0) throw new OperationCanceledException();
                if (_denied) throw new AgentError(NotAllowed);
                if (!QueueBlocked(task))
                {
                    task.Development = task.Development! with { Claimed = true };
                    task.Delivery = Delivery.Sending;
                    break;
                }
                task.Delivery = Delivery.Queued;
                changed = _developmentChanged.Task;
            }
            await changed.WaitAsync(lifetime.Token);
        }
        LookAtFiles(task);
        Changed?.Invoke();
    }

    private ToolResult? Enqueue(AgentTask task, string key, bool git, string branch, string before, bool manual, string acceptance)
    {
        var prior = task.Earlier ?? task.ResumesAction;
        var shared = _tasks.FirstOrDefault(t => t.Id == task.Shares);
        var source = prior ?? shared;
        if (source?.Development is { } original)
        {
            if (branch.Length > 0 && branch != (original.Target.Length > 0 ? original.Target : original.Branch))
                return new("This branch conflicts with the task whose files you requested.", true);
            branch = original.Branch;
        }
        // What goes on with work in a worktree of its own needs those files and leaves the queue alone as well.
        var apart = source?.Development?.Parallel == true;
        var isolated = source?.Development?.Isolated == true || task.HoldMerge && source == null && task.Chat.Length == 0 && git && branch.Length == 0;
        var entry = new Development(key, 0, branch, git, Manual: manual, Now: task.Now, Target: source?.Development?.Target ?? "", Isolated: isolated, Parallel: apart,
            Requests: prior?.Development?.Requests?.Select(r => r with { Outcome = "", Revision = "", Configuration = "", Evidence = "" }).ToArray()
                ?? (acceptance.Length > 0 ? [Requirement(task, acceptance)] : null));
        var pending = Line(entry).Where(Pending).ToList();
        var index = pending.Count;
        if (prior?.Development is { } previous && SameProject(entry, previous)
            && NeededByQueue(prior))
        {
            // A continuation takes the failed slot once it has started. An unrelated request never releases it.
            index = 0;
        }
        // It holds the place until the repair has started. See TakeOver.
        else if (_tasks.Any(t => t.Id == task.Repairs && Paused(t))) index = 0;
        else if (before.Length > 0)
        {
            var at = pending.FindIndex(t => t.Id == before);
            if (at >= 0 && (manual || !pending.Skip(at).Any(t => t.Development!.Manual))
                && !pending.Skip(at).Any(t => t.Id == task.After || t.Id == task.Shares))
                index = at;
        }
        task.Development = entry;
        pending.Insert(index, task);
        Number(pending);
        return null;
    }

    private void TransferSlot(AgentTask previous, AgentTask next)
    {
        if (previous.Development is { } entry) previous.Development = entry with { Released = true };
        foreach (var follow in _tasks.Where(t => t.Ended == null && t.After == previous.Id))
        {
            follow.After = next.Id;
            if (follow.Shares == previous.Id) follow.Shares = next.Id;
        }
        var affected = Memory.Needs.Where(n => n.Value == previous.Id).Select(n => n.Key).ToArray();
        foreach (var waiting in affected) Memory.Needs[waiting] = next.Id;
        if (affected.Length > 0) Remember();
    }

    private static void Number(List<AgentTask> pending)
    {
        for (var i = 0; i < pending.Count; i++)
            pending[i].Development = pending[i].Development! with { Order = i + 1 };
    }

    /// <param name="optimize">Skyreach's agent moves it to save work. Then every position that the user chose stays as it is.</param>
    public bool MoveTask(string id, string relative, bool after, bool optimize = false)
    {
        lock (_gate)
        {
            if (_closing || _denied || id == relative || _tasks.FirstOrDefault(t => t.Id == id) is not { Development: { } entry } task || !Pending(task)) return false;
            var pending = Line(entry).Where(Pending).ToList();
            if (optimize && entry.Manual) return false;
            var ahead = pending.TakeWhile(t => t != task).Where(t => t.Development!.Manual).ToList();
            pending.Remove(task);
            var at = pending.FindIndex(t => t.Id == relative);
            if (at < 0) return false;
            pending.Insert(after ? at + 1 : at, task);
            if (pending.Where((t, i) => pending.Skip(i + 1).Any(p => p.Id == t.After || p.Id == t.Shares || p.Id == Memory.Needs.GetValueOrDefault(t.Id))).Any()) return false;
            if (optimize && !pending.TakeWhile(t => t != task).Where(t => t.Development!.Manual).SequenceEqual(ahead)) return false;
            var old = pending.Select(t => t.Development).ToArray();
            Number(pending);
            if (!optimize) task.Development = task.Development! with { Manual = true };
            if (!Save())
            {
                for (var i = 0; i < pending.Count; i++) pending[i].Development = old[i];
                return false;
            }
        }
        Changed?.Invoke();
        return true;
    }

    private bool CanDetach(AgentTask task) => task is { Ended: null, After: { } id } &&
        _tasks.All(t => t.Id != id || t.Ended != null && t.Delivery != Delivery.Unconfirmed && !Paused(t));

    private bool Detach(string id)
    {
        AgentTask task;
        lock (_gate)
        {
            if (_closing || _denied || _tasks.FirstOrDefault(t => t.Id == id) is not { } found || !CanDetach(found)) return false;
            task = found;
            var old = (task.After, task.Shares, task.Delivery);
            if (task.Shares == task.After) task.Shares = "";
            task.After = null;
            if (!task.IsDraft) task.Delivery = Delivery.Sending;
            if (!Save())
            {
                (task.After, task.Shares, task.Delivery) = old;
                return false;
            }
            if (!task.IsDraft) StartFollowUps([task]);
        }
        Changed?.Invoke();
        return true;
    }

    /// <param name="id">The paused task, a card that stands for it, or a merge that waits for its folder.</param>
    public bool ResumeProject(string id, bool verifiedIdle = false)
    {
        if (LetGo(id) || Detach(id)) return true;
        lock (_gate)
        {
            var found = id.StartsWith(MergePrefix, StringComparison.Ordinal) ? _merges.Find(id[MergePrefix.Length..]) is { } merge ? PausedHolder(merge) : null
                : _tasks.FirstOrDefault(t => t.Id == id) is { } card ? PausedBy(card) ?? HiddenPause(card) ?? Owned(card).Merges.Select(PausedHolder).FirstOrDefault(t => t != null) ?? card : null;
            if (_closing || _denied || found is not { Development: { } entry } task
                || !Paused(task) || task.Delivery == Delivery.Unconfirmed && !verifiedIdle) return false;
            task.Development = entry with { Released = true };
            if (!Save())
            {
                task.Development = entry;
                return false;
            }
            // A merge that waits for the folder gets its ticket before the next writer can claim it.
            PumpMerges();
        }
        Changed?.Invoke();
        return true;
    }

    private object? QueueInfo(AgentTask task) => task.Development is not { } d ? null : new
    {
        position = Line(d).ToList().IndexOf(task) + 1, movable = Pending(task), manual = d.Manual,
        branch = d.Isolated ? task.Place?.Branch : FirstText(d.Target, d.Branch, d.Git ? "master or repository default" : ""),
        parallel = AdviceOf(task) is { } advice ? new { running = d.Parallel ? true : (bool?)null, possible = advice.Possible, recommended = advice.Recommended, reason = advice.Reason } : null,
        prerequisite = task.After, paused = Paused(task), manually_paused = ManuallyPaused(task) ? true : (bool?)null, blocked = DevelopmentWait(task),
        requirements = d.Requests?.Select(r => new { id = r.Id, summary = r.Summary, acceptance = r.Acceptance, reason = r.Reason,
            outcome = r.Outcome, revision = r.Revision, configuration = r.Configuration, evidence = r.Evidence })
    };

    // Save a reviewed investigation with its draft in the same snapshot. Even if cancelled
    // before the report is announced, startup must never rejoin and offer the result again.
    private static DevelopmentResult? OutcomeOf(AgentTask t) => t.EndedAt is { } at && t.Ended != null
        ? new(t.Ended, at, t.Delivery, t.Problem, t.Result, t.Attention, t.Waiting, t.Done, t.Work, t.PublicRun, t.Unread) : null;
}

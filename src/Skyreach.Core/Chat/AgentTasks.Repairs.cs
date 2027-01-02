using System.Text.Json;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>
/// A task that replaces or repairs blocked work takes its card over: once its message has certainly arrived, it alone shows how far that is, what still
/// fails and what the user has to do. The blocked work itself keeps its state, checks and history, and shows itself again when nothing stands for it any more.
/// </summary>
public sealed partial class AgentTasks
{
    internal const string NoRepair = "none";
    private const int MostBlockers = 5;

    /// <summary>The agent has the message. One that waits, was refused or may have been lost takes nothing over.</summary>
    private static bool Took(AgentTask task) => task is { IsDraft: false, Followed: false } && task.Problem != BecameBusy
        && (task.Delivery is Delivery.Active or Delivery.NewTurn || task.Ended == null && task.Reached);

    /// <summary>What it goes on with or repairs, by task or merge ID.</summary>
    private static IEnumerable<string> Targets(AgentTask task)
    {
        foreach (var part in Before(task).Prepend(task))
        {
            if (part != task) yield return part.Id;
            if (part.Repairs.Length > 0) yield return part.Repairs;
            if (part.ResumesAction != null) yield return part.ResumesAction.Id;
        }
    }

    /// <summary>The task that shows this one, or null while it shows itself. Call it inside the lock.</summary>
    private AgentTask? Front(string id)
    {
        AgentTask? front = null;
        for (var steps = 0; steps < _tasks.Count && _tasks.LastOrDefault(t => t != front && t.Id != id && Took(t) && Targets(t).Contains(id)) is { } next; steps++) (front, id) = (next, next.Id);
        return front;
    }

    /// <summary>The same for a merge. Whoever worked in its worktree last without a link to it starts something new there. Call it inside the lock.</summary>
    private AgentTask? Front(BranchMerge merge)
    {
        var id = MergePrefix + merge.Id;
        return _tasks.LastOrDefault(t => Took(t) && (Targets(t).Contains(id) || !t.Read && MergeOf(t)?.Id == merge.Id)) is { } last && Targets(last).Any() ? Front(last.Id) ?? last : null;
    }

    private bool NeedsCare(AgentTask task) => !task.Dismissed && (task.IsOpen || Paused(task));

    /// <summary>Another card shows this one. Nothing that is open goes away together with that card.</summary>
    private bool IsShownElsewhere(AgentTask task) => Continuation(task) is { } next && (task.Delivery == Delivery.NotSent || GoesOn(next))
        || Front(task.Id) is { } front && !(front.Dismissed && NeedsCare(task)) || LaterCheck(task) != null;

    /// <summary>It is the same work after an interruption, so one card is enough from its turn on, also when it cannot be sent. One that waits or was cancelled hides nothing.</summary>
    private static bool GoesOn(AgentTask next) => Took(next) || next.Ended is not (null or "stopped") || next is { Ended: null, IsDraft: false, After: null } && !Pending(next);
    private bool IsShownElsewhere(BranchMerge merge) => Front(merge) != null;

    /// <summary>The blocked work that a task shows on its own card. Call it inside the lock.</summary>
    private (List<AgentTask> Tasks, List<BranchMerge> Merges) Owned(AgentTask task)
    {
        List<AgentTask> tasks = [];
        List<BranchMerge> merges = [];
        if (!Took(task) || !Targets(task).Any()) return (tasks, merges);
        var open = new Queue<string>(Targets(task));
        HashSet<string> seen = [task.Id];
        Add(MergeOf(task));
        while (open.TryDequeue(out var id))
        {
            if (!seen.Add(id)) continue;
            if (id.StartsWith(MergePrefix, StringComparison.Ordinal)) Add(_merges.Find(id[MergePrefix.Length..]));
            else if (_tasks.FirstOrDefault(t => t.Id == id) is { } prior && Front(id) == task)
            {
                tasks.Add(prior);
                Add(MergeOf(prior));
                foreach (var next in Targets(prior)) open.Enqueue(next);
            }
        }
        return (tasks, merges);

        void Add(BranchMerge? merge)
        {
            if (merge != null && IsAuto(merge) && merges.All(m => m.Id != merge.Id) && Front(merge) == task) merges.Add(merge);
        }
    }

    /// <summary>Something that this card stands for is not settled, so it stays, also after a restart.</summary>
    private bool Carries(AgentTask task) => task.Ended != null && !task.Dismissed && Owned(task) is var (tasks, merges) && (tasks.Any(t => NeedsCare(t) || !t.Dismissed && NeededByQueue(t)) || merges.Any(m => !m.Dismissed && (m.NeedsUser || IsUnderWay(m))));

    private static bool IsUnderWay(BranchMerge merge) => merge.Hold == null && !merge.NeedsUser && (merge.State is not (MergeState.Merged or MergeState.Nothing) || merge.Regression is RegressionState.Pending or RegressionState.Running);

    /// <summary>The task whose failure holds the project's queue, behind this card.</summary>
    private AgentTask? PausedBy(AgentTask task) => Paused(task) ? task : task.Ended == null ? null : Owned(task).Tasks.FirstOrDefault(t => !t.Dismissed && Paused(t));

    /// <summary>Its own result does not end the work: the blocked task or merge does.</summary>
    private AgentTaskView Carry(AgentTask task, AgentTaskView view)
    {
        view = view with { Continues = Before(task).Where(IsShownElsewhere).Select(t => t.Id).ToList(), Repairs = task.Repairs.Length > 0 ? LabelOf(task.Repairs) : "" };
        var (tasks, merges) = Owned(task);
        if (tasks.Count + merges.Count == 0) return view;
        // While it runs, nobody has to do anything about them.
        if (task.Ended == null)
            return view with { StillOpen = string.Join("\n", tasks.Where(t => t is { IsOpen: true, Dismissed: false }).SelectMany(Criteria).Select(c => c.Text)
                .Concat(merges.Where(m => m is { NeedsUser: true, Dismissed: false }).Select(Told)).Distinct().Select(t => "• " + t)) };
        List<WorkCriterion> open = task.IsOpen ? [.. Criteria(task)] : [];
        // The merge only waits because one of these tasks is not done, which is told already.
        var unclear = view.Stage != AgentTaskStage.Completed || tasks.Any(t => t is { IsOpen: true, Dismissed: false });
        var more = tasks.Where(t => t is { IsOpen: true, Dismissed: false }).SelectMany(Criteria)
            .Concat(merges.Where(m => m is { NeedsUser: true, Dismissed: false } && !(unclear && m.Need == MergeNeed.Task)).Select(m => new WorkCriterion(0, "user", Told(m)))).ToList();
        foreach (var item in more)
            if (!open.Any(c => (c.Owner, c.Text, c.Target) == (item.Owner, item.Text, item.Target)))
                open.Add(item);
        var paused = tasks.FirstOrDefault(t => !t.Dismissed && Paused(t));
        if (paused != null) view = view with { PausedProject = true, CanResumeProject = view.CanResumeProject || paused.Delivery != Delivery.Unconfirmed };
        if (more.Count > 0)
        {
            var owner = new[] { "user", "review", "external" }.FirstOrDefault(o => open.Any(c => c.Owner == o)) ?? "optional";
            return view with
            {
                Stage = view.Stage is AgentTaskStage.Completed or AgentTaskStage.Unfinished ? AgentTaskStage.Unresolved : view.Stage, Waiting = open.All(c => c.Owner == "external"),
                RequiresAttention = true, Attention = DescribeWork(open), Work = new(owner, task.Work?.Revision ?? 0, [.. open], null)
            };
        }
        if (view.Stage != AgentTaskStage.Completed || merges.FirstOrDefault(IsUnderWay) is not { } going) return view;
        var (stage, blocker, step) = Progress(going);
        var frees = ReleasableHolder(going) != null;
        return view with { Stage = stage, WaitsFor = blocker ?? "", Step = step, Ended = null, Blocked = PausedFolderWait(going, localized: true) ?? view.Blocked,
            CanResumeProject = view.CanResumeProject || frees, FreesFolder = frees && !view.CanResumeProject };
    }

    private string LabelOf(string id) => CheckoutTarget(id)?.Label ?? (id.StartsWith(MergePrefix, StringComparison.Ordinal)
        ? _merges.Find(id[MergePrefix.Length..]) is { } merge ? Localizer.T("Merge: {0}", merge.Label) : id
        : _tasks.FirstOrDefault(t => t.Id == id)?.Label ?? id);

    /// <summary>What the blocked merges behind a card printed and say, for its details.</summary>
    private string OwnedDetails(AgentTask task)
    {
        List<BranchMerge> merges;
        lock (_gate) merges = task.Ended == null ? [] : Owned(task).Merges;
        return string.Join("\n\n", merges.Select(m => $"**{Localizer.T("Merge: {0}", m.Label.ReplaceLineEndings(" "))}**\n\n{ReadMerge(MergePrefix + m.Id)?.Text}"));
    }

    /// <summary>What Skyreach does now with one of them, such as another try of its check.</summary>
    private MergeProgress? OwnedProgress(AgentTask task)
    {
        lock (_gate) return task.Ended == null ? null : Owned(task).Merges.Where(IsUnderWay).Select(ProgressOf).FirstOrDefault(p => p?.Step != null);
    }

    /// <summary>A saved task whose card shows something open, however long ago it ended.</summary>
    private bool StandsForOpen(Interrupted task, List<Interrupted> history)
    {
        if (task.Dismissed) return false;
        var open = new Queue<Interrupted>([task]);
        HashSet<string> seen = [task.Id];
        while (open.TryDequeue(out var next))
            foreach (var id in new[] { next.Repairs, next.ResumesAction, next.Continues })
            {
                if (id == null || !seen.Add(id)) continue;
                if (id.StartsWith(MergePrefix, StringComparison.Ordinal))
                {
                    if (_merges.Find(id[MergePrefix.Length..]) is { Dismissed: false, State: not (MergeState.Merged or MergeState.Nothing) }) return true;
                }
                else if (history.Find(i => i.Id == id) is { } prior)
                {
                    if (prior is { Ended: "completed", Attention: not null, Dismissed: false }) return true;
                    open.Enqueue(prior);
                }
            }
        return false;
    }

    // Linking

    /// <summary>Why the named work cannot be taken over, or null with what to link to. Nothing is guessed from a text. Call it inside the lock.</summary>
    private string? FindBlocker(AgentTask task, string id, out string target)
    {
        target = "";
        if (_tasks.FirstOrDefault(t => t.Id == id) is { Ended: null, Checkout: { } checkout } held)
        {
            if (held == task || !SameProject(task, held) || held.Repairs.StartsWith(CheckoutPrefix, StringComparison.Ordinal))
                return "Choose the original blocked task in this project.";
            if (_tasks.Any(t => t != task && t.Ended == null && CheckoutTarget(t.Repairs)?.Checkout?.Top.Equals(checkout.Top, StringComparison.OrdinalIgnoreCase) == true))
                return "A diagnosis or repair is already queued for this checkout.";
            target = CheckoutPrefix + held.Id;
            return null;
        }
        if (task.Read || IsOwn(task.Folder)) return "Only a task that can change a project repairs something there.";
        BranchMerge? merge = null;
        if (id.StartsWith(MergePrefix, StringComparison.Ordinal)) merge = _merges.Find(id[MergePrefix.Length..]);
        else
        {
            // The last attempt has what is wrong now.
            var prior = _tasks.FirstOrDefault(t => t.Id == id);
            if (prior != null) prior = Front(id) ?? prior;
            if (prior == task) return "A task cannot repair itself.";
            if (prior != null && IsBlocked(prior))
            {
                if (!SameProject(task, prior)) return $"Task {prior.Id} belongs to another project.";
                target = prior.Id;
                return Targets(prior).Contains(task.Id) ? "These tasks would wait for each other." : null;
            }
            if (prior is { Ended: null }) return $"Task {prior.Id} has not ended, so it blocks nothing yet.";
            merge = prior != null && Owned(prior).Merges.FirstOrDefault(m => m.NeedsUser) is { } behind ? behind : prior != null ? MergeOf(prior) : _merges.Find(id);
        }
        if (merge is not { NeedsUser: true }) return "Nothing with that id is blocked now. task_status shows what is.";
        if (!task.Folder.Equals(_worktrees.ProjectOf(merge.Project), StringComparison.OrdinalIgnoreCase)) return "That merge belongs to another project.";
        if (Front(merge) is { Ended: null } busy && busy != task) return $"Task {busy.Id} works on that already.";
        // The card of the last attempt goes together with the merge that it stands for.
        target = Front(merge) is { Ended: not null } last && last != task ? last.Id : MergePrefix + merge.Id;
        return null;
    }

    /// <summary>One whose message may have arrived is looked at first, so nothing takes its place.</summary>
    private static bool IsBlocked(AgentTask task) => task is { Ended: not null, Followed: false, Dismissed: false, Integrates: "", Here: null } && task.Delivery != Delivery.Unconfirmed
        && (task.Ended is "failed" or "stopped" or Unverified || task.IsOpen);

    /// <summary>Links a task that exists already. Null when it is saved, and otherwise why not.</summary>
    private string? LinkRepair(AgentTask task, string id)
    {
        lock (_gate)
        {
            if (task.Ended != null) return $"Task {task.Id} has ended.";
            var target = "";
            if (id != NoRepair && FindBlocker(task, id, out target) is { } no) return no;
            if (task.Repairs == target) return null;
            if (target.StartsWith(CheckoutPrefix, StringComparison.Ordinal) && (!Unstarted(task) || task.Checkout != null || task.Development?.Isolated == true || task.After != null))
                return "Send a separate repair for the blocked checkout.";
            if (id == NoRepair && Took(task)) return "The task has already started and taken over that card.";
            var before = task.Repairs;
            task.Repairs = target;
            if (!Save())
            {
                task.Repairs = before;
                return "Could not save the link.";
            }
            if (Took(task)) TakeOver(task);
        }
        Changed?.Invoke();
        return null;
    }

    /// <summary>
    /// The repair has started, so it holds the place in the queue that the failed task held, and what waited for that one waits for it. What is open
    /// in a completed task still needs evidence. Call it inside the lock.
    /// </summary>
    private void TakeOver(AgentTask task)
    {
        if (task.Development == null && task is not { Ended: "completed", Done: true, IsOpen: false }) return;
        // What only goes on with interrupted work holds that place itself, also when it could not be sent.
        var before = Before(task).ToList();
        foreach (var id in Took(task) ? Targets(task).ToList() : task.Ended == "failed" ? before.Select(t => t.Id).ToList() : [])
        {
            if (_tasks.FirstOrDefault(t => t.Id == id) is not { } prior || !NeededByQueue(prior)) continue;
            if (task.Development == null && before.Contains(prior)) continue;
            Log.Info($"Task {task.Id} takes over from task {prior.Id}");
            TransferSlot(prior, task);
        }
    }

    /// <summary>The repair is in the main branch or was made right there, so the merges that it was for are tried once more. Another failure waits again.</summary>
    private void RetryRepaired(AgentTask task)
    {
        List<BranchMerge> blocked;
        lock (_gate)
        {
            if (task is not { Ended: "completed", Done: true, IsOpen: false, Delivery: Delivery.Active, Read: false } || task.Repairs.Length == 0) return;
            var own = MergeOf(task);
            if (own is { State: not (MergeState.Merged or MergeState.Nothing) }) return;
            blocked = Owned(task).Merges.Where(m => m.Id != own?.Id && m is { State: MergeState.Blocked, Need: MergeNeed.Conflict }).ToList();
        }
        foreach (var merge in blocked)
        {
            Log.Info($"Merge {merge.Id} is tried again after task {task.Id}");
            _merges.Update(merge, m => m.At(MergeState.Queued) with { Passed = "", On = "", Candidate = "" });
        }
    }

    private void RetryRepaired(BranchMerge landed)
    {
        List<AgentTask> repairs;
        lock (_gate) repairs = _tasks.Where(t => t.Repairs.Length > 0 && MergeOf(t)?.Id == landed.Id).ToList();
        foreach (var task in repairs) RetryRepaired(task);
        if (repairs.Count > 0) PumpMerges(landed.Repo);
    }

    /// <summary>What is blocked in a task's project and has nobody, so that the agent can say whether the task is for one of them. Call it inside the lock.</summary>
    private string BlockersFor(AgentTask task)
    {
        if (task.Repairs.Length > 0 || task.Read || Targets(task).Any()) return "";
        var tasks = _tasks.Where(t => t != task && IsBlocked(t) && SameProject(task, t) && (t.IsOpen || Paused(t)) && Front(t.Id) == null)
            .OrderByDescending(t => t.EndedAt).Select(object (t) => new { id = t.Id, summary = t.Label, problem = Short(t.Attention ?? t.Problem ?? t.Ended!) });
        var merges = _merges.All.Where(m => m is { NeedsUser: true, Dismissed: false } && IsAuto(m) && Front(m) == null && task.Folder.Equals(_worktrees.ProjectOf(m.Project), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(m => m.Changed).Select(object (m) => new { id = MergePrefix + m.Id, summary = m.Label, problem = Short(m.Text) });
        var rows = merges.Concat(tasks).Take(MostBlockers).ToList();
        return rows.Count == 0 ? "" : "If this task replaces or repairs one of these blocked items, link it now with steer_task and repairs. Otherwise leave them.\nBlocked: " + JsonSerializer.Serialize(rows, Compact) + "\n";
    }
}

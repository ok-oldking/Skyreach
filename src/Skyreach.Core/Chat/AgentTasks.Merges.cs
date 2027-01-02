using System.Text.RegularExpressions;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

public sealed record MergeAction(string Id, string Branch, string Reason, bool CanRetry, bool CanHold, bool NeedsReview);

/// <summary>
/// Automatic mode: what a task commits in its own worktree goes into the local main branch by itself once the task is clearly done, one merge at a time for each repository.
/// See <see cref="BranchMerges"/> for the Git side.
/// </summary>
public sealed partial class AgentTasks
{
    internal const string MergePrefix = "merge:";
    private const string FolderBusy = "It waits until the project's folder is free.";
    private const int MostOutput = 3000, MostTurns = 3, MostReturns = 2;
    private static readonly TimeSpan MergedShown = TimeSpan.FromHours(1);
    private readonly BranchMerges _merges;
    internal BranchMerges Merges => _merges;
    internal TimeSpan MergeRetry { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>For tests: what happens right before a step of a merge.</summary>
    internal Func<string, Task>? MergeStep { get; init; }
    // One worker per repository. Keep the same checkout reservation across eligible tasks and any requested regression, including the handoff from an active writer.
    private sealed class MergePump
    {
        public Task Work = Task.CompletedTask;
        public TaskCompletionSource Again = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Dictionary<string, WorkQueue<AgentTask>.Ticket> Folders = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<Task> Waiting = [];
    }

    private readonly Dictionary<string, MergePump> _pumps = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _checks = new(1);
    // The chats from before the last start have their files again.
    private volatile bool _restored;
    private Task _mergeLoop = Task.CompletedTask;

    [GeneratedRegex(@"^[ \t]*SKYREACH-HOLD\b[ \t|:]*(.*?)[ \t\r]*$\n?", RegexOptions.Multiline)] private static partial Regex HoldLine();

    /// <summary>A task can ask not to be merged, but never the other way round.</summary>
    private static string? TakeHold(ref string answer)
    {
        if (HoldLine().Matches(answer) is not { Count: > 0 } lines) return null;
        var why = lines[^1].Groups[1].Value.Trim();
        answer = HoldLine().Replace(answer, "").Trim();
        return why.Length == 0 ? "The task asked to look at it first." : why.Length > 300 ? why[..300] + "…" : why;
    }

    private BranchMerge? MergeOf(AgentTask task) => task is { Followed: false, Integrates: "", Place: { IsOwn: true } place } ? _merges.Of(place.Top) : null;
    private bool IsAuto(BranchMerge merge) => _merges.IsAuto(merge.ProjectTop);

    /// <summary>A new worktree from the last commit of the main branch, or null when automatic mode is off or not for the state of this project.</summary>
    private async Task<WorkPlace?> CreateCommittedAsync(AgentTask task, RepoWorktrees.Repository repo, string upstream, CancellationToken token)
    {
        if (!_merges.IsAuto(repo.Top)) return null;
        if (await BranchMerges.TargetAsync(repo.Top, token) is not { } target)
        {
            Log.Warning($"Task {task.Id} is not merged automatically, because the project's folder is not on the main branch.");
            return null;
        }
        return (await _worktrees.CreateAsync(repo, task.Id, task.Folder, token, (work, start) => _merges.Add(new()
        {
            Id = work.Id, Repo = work.Repo, Project = work.Project, ProjectTop = work.ProjectTop, Top = work.Top, Branch = work.Branch, Target = target, Start = start,
            Label = task.Label, State = MergeState.Working, Hold = task.HoldMerge ? AskedToHold : null
        }), upstream)).Place;
    }
    private const string AskedToHold = "It was sent with the wish not to merge it yet.";

    /// <summary>A task goes on in the worktree, so what was queued from there is no longer the last word. Its commits stay pinned.</summary>
    private void WorksAgain(AgentTask task)
    {
        // One that stopped halfway is finished first. The task gets its turn for the files after that, and is looked at when it ends.
        if (task.Read || MergeOf(task) is not { State: not MergeState.Landing } merge) return;
        if (_merges.Update(merge.Id, m => m.State == MergeState.Landing ? m : m.At(MergeState.Working) with
        {
            Hold = m.Hold ?? (task.HoldMerge ? AskedToHold : null), ApprovedTip = "", Accepted = "", Passed = "", On = "", Candidate = "",
            Regression = m.Regression == RegressionState.Pending ? RegressionState.Pending : RegressionState.None,
            TestedRevision = "", RegressionKey = ""
        }) == null)
            throw new AgentError("Skyreach could not save its merge queue, so the task was not started.");
    }

    private string MergeNote(BranchMerge merge) => $"""
        Skyreach gave this task a Git worktree of its own, because other tasks work in the same repository now. Work only in {merge.Top}, on its branch {merge.Branch}. Never change
        files in the project's own folder {merge.Project} or in another worktree, also when the message names paths there: use the same path in your worktree. Do not switch
        branches, rebase, reset, push or remove the worktree, and never take commits from another task's branch. Your worktree began with the last commit of {merge.Target}.{(merge.Missing.Count == 0 ? "" : $"""
         These files had uncommitted changes in the project's folder, which are not here: {BranchMerges.List(merge.Missing)}. If the work needs them, do not copy them. Stop, and end with attention and what is missing.
        """)} Files that Git ignores, such as installed packages, build output and local secrets, are not here.
        When you are done, Skyreach merges your commits into the local {merge.Target} by itself, when the main writer finishes. It only takes commits: commit all of your
        finished work, and leave nothing uncommitted in the worktree. Never merge into {merge.Target} yourself. Only when Skyreach or the user reports a conflict with {merge.Target}, merge {merge.Target} into your branch, resolve it, check and commit.
        Run focused checks here. Respect explicit tests and independent project checks. For full regression of the integrated result, do not run it on this branch or the old base.
        When that regression is required, add SKYREACH-REGRESSION on its own line before SKYREACH-CHECK or the footer. Skyreach schedules it after merging. This is not a pass.
        When this must not be merged yet, such as a preview, one of several versions to choose from, or when the message says so, add this line right before the last line of your answer:
        SKYREACH-HOLD <short reason in the user's language>
        Say in your answer what you changed and checked, and that it is not in {merge.Target} yet.


        """;

    // After a task

    /// <summary>Call it inside the lock. A task that works there or is about to.</summary>
    private bool IsUsed(string top)
    {
        return _tasks.Any(t => t is { Ended: null, Read: false, Followed: false, IsDraft: false, Integrates: "" } && Leads(t));
        bool At(AgentTask? task) => task?.Place?.Top.Equals(top, StringComparison.OrdinalIgnoreCase) == true;
        bool Leads(AgentTask task)
        {
            if (task.Place != null) return At(task);
            if (task.Chat.Length > 0) return RepoWorktrees.IsUnder(task.Folder, top);
            return Before(task).Any(At) || At(_tasks.FirstOrDefault(t => t.Id == task.Shares)) || At(_tasks.FirstOrDefault(t => t.Id == task.After));
        }
    }

    /// <summary>Decides what becomes of the commits in a worktree in which nobody works any more.</summary>
    private async Task ReviewMergeAsync(string id, CancellationToken token)
    {
        if (_merges.Find(id) is not { } merge || merge.State is MergeState.Landing or MergeState.Merged) return;
        AgentTask? last;
        lock (_gate)
        {
            if (IsUsed(merge.Top)) return;
            last = _tasks.Where(t => t is { Ended: not null, Read: false, Followed: false, Integrates: "" } && t.Place?.Top.Equals(merge.Top, StringComparison.OrdinalIgnoreCase) == true && t.Delivery != Delivery.NotSent)
                .OrderBy(t => t.EndedAt).LastOrDefault();
        }
        BranchMerge next;
        try { next = await BranchMerges.AssessAsync(merge, token); }
        catch (AgentError error) { next = Stuck(merge, error.Message); }
        if (next.State == MergeState.Queued && merge.Commit.Length > 0 && merge.State != MergeState.Working && merge.Need != MergeNeed.Commit && merge.Commit != next.Commit)
            next = next.At(MergeState.Blocked, MergeNeed.Task, "There are new commits on its branch since the task ended.");
        else if (next.State == MergeState.Queued && next.Accepted != next.Commit && Unclear(last) is var (reason, part))
            next = next.At(MergeState.Blocked, MergeNeed.Task, reason, part);
        if (next is { State: MergeState.Queued, Hold: { } why }) next = Held(next, why);
        if (next.State == MergeState.Queued) next = next with { ApprovedTip = next.Commit };
        // What only resolves a conflict is still the same work for the user.
        if (last != null && last.Label.Length > 0 && next.Returns == 0) next = next with { Label = last.Label };
        // It is looked at again and again while something is not committed. The same is no news.
        if (next.ApprovedTip == merge.ApprovedTip && (next.State, next.Need, next.Text, next.Commit, next.Label) == (merge.State, merge.Need, merge.Text, merge.Commit, merge.Label)) return;
        _merges.Update(merge, _ => next);
        Log.Info($"Merge {id} is {next.State} {next.Need}");
        Changed?.Invoke();
    }

    private static BranchMerge Stuck(BranchMerge merge, string problem) => merge.At(MergeState.Blocked, MergeNeed.Manual, "{0}", problem);
    private static BranchMerge Held(BranchMerge merge, string why) => merge.At(MergeState.Blocked, MergeNeed.Hold, why.Replace("{", "{{").Replace("}", "}}"), "") with { Hold = why };

    /// <summary>Only a clear "done" lets a task's work go on without the user.</summary>
    private static (string Reason, string Part)? Unclear(AgentTask? task) => task switch
    {
        null => ("Skyreach no longer knows how this task ended. Look at its commits first.", ""),
        { Ended: not "completed" } => ("The task did not complete its work: {0}.", task.Ended!),
        { Delivery: not Delivery.Active } => ("It is not certain that the task got its message.", ""),
        { SupersededBy: not null } => ("This work has been superseded.", ""),
        { Done: not true } when Passive(task) => null,
        { Done: not true } => task.Attention is { Length: > 0 } open ? ("The task left something open: {0}", open) : ("The task did not say that it is done.", ""),
        _ => null
    };

    // Only structured external waits, optional follow-ups and the generated reminder about
    // missing evidence can be passive. Leave the requirement open and keep its original evidence.
    private static bool Passive(AgentTask task)
    {
        if (task.Development?.Requests?.Any(r => r.Outcome == "open" && ReportsError(r.Evidence)) == true) return false;
        var points = task.IsOpen ? Criteria(task) : task.Work?.History.LastOrDefault(h => h.Kind == Retired)?.Before;
        return points is { Length: > 0 } && points.All(c => !ReportsError(c.Text) && (c.Owner is "external" or "optional"
            || c.Text.StartsWith("Verification outstanding for ", StringComparison.Ordinal) || c.Text.StartsWith("以下需求仍待验证：", StringComparison.Ordinal)));
    }

    /// <summary>Called when a task has ended, while it still holds its worktree.</summary>
    private async Task SettleMergeAsync(AgentTask task)
    {
        if (task.Read || MergeOf(task) is not { } merge) return;
        try { await ReviewMergeAsync(merge.Id, _shutdown.Token); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Log.Warning($"Could not look at the work of task {task.Id} ({error.GetType().Name})."); }
    }

    // The queue

    private void PumpMerges(bool periodic = false)
    {
        if (_merges.Failed) return;
        // Settings can be applied before Start has restored the running chats, or while it does.
        if (!_restored) lock (_gate) if (_started != 0 || _tasks.Count == 0) return;
        foreach (var repo in _merges.All.Where(IsPending).Select(m => m.Repo).Distinct(StringComparer.OrdinalIgnoreCase)) PumpMerges(repo, periodic);
    }

    private static bool IsPending(BranchMerge merge) => merge.State == MergeState.Landing || merge.Hold == null && !merge.Dismissed && (merge.State is MergeState.Queued or MergeState.Waiting || merge is { State: MergeState.Blocked, Need: MergeNeed.Conflict } || merge is { State: MergeState.Merged, Regression: RegressionState.Pending });

    private void PumpMerges(string repo, bool periodic = false)
    {
        lock (_pumps)
        {
            if (_closing) return;
            // A timer tick during a long check must not extend the reservation indefinitely.
            if (_pumps.TryGetValue(repo, out var pump) && periodic && !pump.Work.IsCompleted) return;
            if (pump == null) _pumps.Add(repo, pump = new());
            foreach (var merge in _merges.All.Where(m => IsPending(m) && m.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase)))
                if (merge.State == MergeState.Landing || !_denied && merge.Hold == null && IsAuto(merge)) EnterFolder(merge);
            if (!pump.Work.IsCompleted) pump.Again.TrySetResult();
            else pump.Work = Task.Run(() => PumpAsync(repo, pump));
        }
    }

    private async Task PumpAsync(string repo, MergePump pump)
    {
        try
        {
            while (!_closing)
            {
                pump.Waiting.Clear();
                await RoundAsync();
                Task wake;
                lock (_pumps)
                {
                    if (pump.Again.Task.IsCompleted)
                    {
                        pump.Again = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        continue;
                    }
                    // Release even on a failed merge. Only a merge that actually waited for a
                    // writer keeps its place. A new request or a grant wakes this same worker.
                    foreach (var (top, ticket) in pump.Folders.ToList())
                        if (!pump.Waiting.Contains(ticket.Turn.Task))
                        {
                            pump.Folders.Remove(top);
                            ticket.Dispose();
                        }
                    if (pump.Waiting.Count == 0)
                    {
                        _pumps.Remove(repo);
                        return;
                    }
                    wake = Task.WhenAny(pump.Waiting.Append(pump.Again.Task));
                }
                // Another folder of this repository may be free now.
                lock (_gate) WakeDevelopment();
                await wake.WaitAsync(_shutdown.Token);
                lock (_pumps) pump.Again = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        finally
        {
            lock (_pumps)
            {
                if (_pumps.GetValueOrDefault(repo) == pump) _pumps.Remove(repo);
                foreach (var ticket in pump.Folders.Values) ticket.Dispose();
            }
            lock (_gate) WakeDevelopment();
        }

        async Task RoundAsync()
        {
            // Complete interrupted moves before combining any more work with this branch.
            foreach (var merge in _merges.All.Where(m => m.State == MergeState.Landing && m.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase)))
                try { await RecoverAsync(merge, _shutdown.Token); }
                catch (Exception error) when (!_shutdown.IsCancellationRequested) { Log.Warning($"Could not finish merge {merge.Id} ({error.GetType().Name})."); }
            // Each one once in a round, oldest first. One that has to wait does not hold up the others.
            foreach (var id in _merges.All.Where(m => IsPending(m) && m.State is not (MergeState.Landing or MergeState.Merged) && m.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase)).OrderBy(m => m.Created).Select(m => m.Id).ToList())
            {
                if (_closing || _shutdown.IsCancellationRequested) return;
                try { await MergeNowAsync(id, _shutdown.Token); }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    Log.Warning($"Merge {id} failed ({error.GetType().Name}).");
                    // What is half on its way is looked at again. It is never taken for done or given up.
                    _merges.Update(id, m => m.State == MergeState.Landing ? m : Stuck(m, error is AgentError ? error.Message : "Skyreach could not go on with this merge. See its log."));
                }
                Changed?.Invoke();
            }
            if (!pump.Again.Task.IsCompleted && pump.Waiting.Count == 0)
                await RunRegressionsAsync(repo, _shutdown.Token);
        }
    }

    private async Task MergeNowAsync(string id, CancellationToken token)
    {
        if (_merges.Find(id) is not { } merge) return;
        if (merge.State is MergeState.Landing or MergeState.Merged || !IsPending(merge) || _denied || !IsAuto(merge)) return;
        lock (_gate) if (IsUsed(merge.Top)) return;
        lock (_gate)
        {
            if (WorkerOf(merge) is { SupersededBy: not null })
            {
                _merges.Update(merge, m => m.At(MergeState.Nothing));
                return;
            }
        }
        if (merge.ApprovedTip != merge.Commit || merge.Commit.Length == 0)
        {
            await ReviewMergeAsync(id, token);
            if (_merges.Find(id) is not { State: MergeState.Queued } reviewed || reviewed.ApprovedTip != reviewed.Commit) return;
            merge = reviewed;
        }
        var ticket = EnterFolder(merge);
        if (ticket.Granted) await RecheckPausedAsync(merge.ProjectTop, token);
        if (!ticket.Granted || HeldWriter(merge.ProjectTop) != null)
        {
            if (!ticket.Granted) lock (_pumps) _pumps[merge.Repo].Waiting.Add(ticket.Turn.Task);
            if (!merge.NeedsUser) Wait(MergeNeed.None, FolderBusy);
            return;
        }
        if (merge.State == MergeState.Blocked)
        {
            // Only a new state of the main branch can change these.
            var now = await RepoWorktrees.GitAsync(merge.ProjectTop, token, "rev-parse", "refs/heads/" + merge.Target);
            if (now.Code != 0 || now.Output.Trim() == merge.On || Set(merge.At(MergeState.Queued)) == null) return;
        }
        await GoOnAsync();

        async Task GoOnAsync()
        {
            for (var turn = 0; turn < MostTurns; turn++)
            {
                if (Set(await BranchMerges.CombineAsync(merge, token)) is not { State: not MergeState.Blocked })
                {
                    if (merge is { State: MergeState.Blocked, Need: MergeNeed.Conflict }) ReturnConflict(merge);
                    return;
                }
                if (merge.State == MergeState.Merged)
                {
                    _worktrees.Integrated(merge.Top, merge.Commit);
                    return;
                }
                var landing = await LandAsync([merge], merge.On, merge.Candidate, token);
                if (landing.Moved == false) return;
                merge = landing.Group[0];
            }
            Wait(MergeNeed.None, "The main branch changed during integration. It is tried again.");
        }

        // Everything below goes on from the state that was saved last, and stops when somebody else changed it.
        BranchMerge? Set(BranchMerge next)
        {
            if (ReferenceEquals(next, merge)) return merge;
            if (_merges.Update(merge, _ => next) is not { } saved) return null;
            merge = saved;
            Changed?.Invoke();
            return saved;
        }

        void Wait(MergeNeed need, string reason, params string[] parts) => WaitAs(merge.At(MergeState.Waiting, need, reason, parts));
        // The same reason again is no news.
        void WaitAs(BranchMerge next)
        {
            if ((merge.State, merge.Need, merge.Text) != (next.State, next.Need, next.Text)) Set(next);
        }

    }

    // A changed main branch requires a new combination under the same checkout reservation.
    private async Task<(bool Moved, List<BranchMerge> Group)> LandAsync(List<BranchMerge> group, string on, string candidate, CancellationToken token)
    {
        await StepAsync("land");
        var whole = group[0] with { On = on, Candidate = candidate };
        var ticket = EnterFolder(whole);
        if (!ticket.Granted)
        {
            lock (_pumps) _pumps[whole.Repo].Waiting.Add(ticket.Turn.Task);
            return Wait(FolderBusy);
        }
        if (HeldWriter(whole.ProjectTop) != null) return Wait(FolderBusy);
        if (await BranchMerges.NotReadyAsync(whole, token) is { } early) return Later(early);
        if (await OutsiderAsync(whole.ProjectTop, token) is { } outsider) return Wait("Another chat is working in the project's folder now ({0}).", outsider);
        List<WorkQueue<AgentTask>.Ticket> ours = [];
        try
        {
            foreach (var merge in group)
            {
                if (Worktree(merge) is not { } free) return Over();
                ours.Add(free);
            }
            if (!IsAuto(whole) || _denied) return Over();
            var gate = _worktrees.Gate(whole.Repo);
            await gate.WaitAsync(token);
            try
            {
                using var only = BranchMerges.LockFile(whole.Repo, "skyreach-integrate.lock");
                if (only == null) return Wait("Something else is integrating into this repository.");
                foreach (var merge in group.ToList())
                {
                    // The worktree may have changed since the task ended.
                    var seen = await BranchMerges.AssessAsync(merge, token);
                    if (seen.State == MergeState.Queued && seen.Commit == merge.Commit) continue;
                    Set(merge, seen.State == MergeState.Queued ? seen.At(MergeState.Blocked, MergeNeed.Task, "There are new commits on its branch since the task ended.") : seen);
                    return Over();
                }
                // Everything can have changed since preparation, so all of it is looked at again right before the move.
                var target = await RepoWorktrees.GitAsync(whole.ProjectTop, token, "rev-parse", "refs/heads/" + whole.Target);
                if (target.Code == 0 && target.Output.Trim() != whole.On) return (true, group);
                if (await BranchMerges.NotReadyAsync(whole, token) is { } not) return Later(not);
                if (!IsAuto(whole) || _denied) return Over();
                foreach (var merge in group.ToList())
                    if (merge.Hold != null || !Set(merge, merge.At(MergeState.Landing) with { On = on, Candidate = candidate, Passed = "" }))
                    {
                        // Nothing has moved yet, so none of them is on its way.
                        foreach (var begun in group.Where(m => m.State == MergeState.Landing).ToList()) Set(begun, begun.At(MergeState.Queued));
                        return Over();
                    }
                await StepAsync("move");
                if (_denied || !IsAuto(whole))
                {
                    foreach (var merge in group.ToList()) Set(merge, merge.At(MergeState.Queued));
                    return Over();
                }
                foreach (var merge in group.ToList())
                {
                    var dirty = await BranchMerges.DirtyAsync(merge.Top, token);
                    if (dirty.Count == 0 && (await RepoWorktrees.MustAsync(merge.Top, token, "rev-parse", "HEAD")).Trim() == merge.Commit) continue;
                    foreach (var other in group.Where(m => m != merge).ToList()) Set(other, other.At(MergeState.Queued));
                    Set(merge, merge.At(MergeState.Blocked, MergeNeed.Commit, "The worktree changed before merging: {0}.", merge.Top));
                    return Over();
                }
                foreach (var merge in group) BeginLanding(merge);
                BranchMerge? problem;
                try { problem = await BranchMerges.LandAsync(whole); }
                finally { foreach (var merge in group) ProgressOf(merge)?.End(); }
                foreach (var merge in group) Landed(merge, problem);
                return Over();
            }
            finally { gate.Release(); }
        }
        finally { foreach (var free in ours) free.Dispose(); }

        (bool, List<BranchMerge>) Over() => (false, group);

        (bool, List<BranchMerge>) Later(BranchMerge why)
        {
            foreach (var merge in group.ToList()) Set(merge, merge.At(why.State, why.Need, why.Reason, why.Parts));
            return Over();
        }

        (bool, List<BranchMerge>) Wait(string reason, params string[] parts)
        {
            foreach (var merge in group.ToList()) Set(merge, merge.At(MergeState.Waiting, MergeNeed.None, reason, parts));
            return Over();
        }

        bool Set(BranchMerge seen, BranchMerge next)
        {
            // The same reason again is no news.
            if (next.State == MergeState.Waiting && (seen.State, seen.Need, seen.Text) == (next.State, next.Need, next.Text)) return true;
            if (_merges.Update(seen, _ => next) is not { } saved) return false;
            group[group.IndexOf(seen)] = saved;
            Changed?.Invoke();
            return true;
        }
    }

    /// <summary>
    /// The chat that did the work knows best how both sides belong together. After a few attempts the user has to look at it.
    /// </summary>
    private void ReturnConflict(BranchMerge merge)
    {
        AgentTask? last;
        lock (_gate)
        {
            if (_denied || _closing || IsUsed(merge.Top)) return;
            last = _tasks.Where(t => t is { Ended: "completed", Read: false, Followed: false, Integrates: "", Chat.Length: > 0, Delivery: Delivery.Active } && t.Place?.Top.Equals(merge.Top, StringComparison.OrdinalIgnoreCase) == true)
                .OrderBy(t => t.EndedAt).LastOrDefault();
            if (last == null || _tasks.Any(t => t is { Ended: null, IsDraft: false } && t.Chat == last.Chat)) return;
        }
        var files = merge.Parts.ElementAtOrDefault(1) ?? "";
        if (merge.Returns >= MostReturns)
        {
            _merges.Update(merge, m => m.At(MergeState.Blocked, MergeNeed.Conflict, "It still conflicts with {0} in: {1}. Its chat has tried to resolve that {2} times, so Skyreach stopped. Look at branch {3} or tell the chat how to resolve it.",
                merge.Target, files, merge.Returns.ToString(), merge.Branch));
            return;
        }
        // Saved first, so that no crash makes this go on for ever.
        if (_merges.Update(merge, m => m with { Returns = m.Returns + 1 }) == null) return;
        Log.Info($"The conflict of merge {merge.Id} goes back to its chat, attempt {merge.Returns + 1}.");
        var label = merge.Label.ReplaceLineEndings(" ").Trim();
        _ = SendBackAsync();

        async Task SendBackAsync()
        {
            try
            {
                var sent = await SendAsync("", last.Chat, "", $"""
                    Skyreach could not merge your finished work into the local {merge.Target}, because both changed the same places in: {files}
                    Work in your worktree {merge.Top} on its branch {merge.Branch}. Merge the local branch {merge.Target} into it and resolve the conflicts so that the intent of both sides is kept. Read the commits of the other side for that.
                    Run the checks that fit and commit the result. Change nothing else, do not rebase or reset, and do not touch the project's own folder. Skyreach then tries the merge again.
                    If the two sides cannot both be kept, commit nothing, describe the decision that is needed and end with attention. Answer in the language of this chat.
                    """, AgentTools.Queue, Localization.Localizer.T("Resolve merge conflict: {0}", label), "", "", _shutdown.Token, bypassDraft: true, work: AgentTools.WorkEdit, repairs: MergePrefix + merge.Id);
                if (sent.Error) Log.Warning($"The conflict of merge {merge.Id} could not be sent to its chat.");
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Log.Warning($"The conflict of merge {merge.Id} could not be sent to its chat ({error.GetType().Name})."); }
        }
    }

    private Task StepAsync(string step) => MergeStep?.Invoke(step) ?? Task.CompletedTask;

    // Keep a queued edit movable (including the user's option to run it separately).
    // The checkout ticket still decides ownership if admission and a merge race.
    private AgentTask? MergeBlocker(Development entry)
    {
        if (!entry.Git || entry.Isolated) return null;
        lock (_pumps)
        {
            if (!_pumps.TryGetValue(entry.Key, out var pump)) return null;
            var branch = FirstText(entry.Target, entry.Branch);
            return pump.Folders.Values.Select(t => t.Owner).FirstOrDefault(owner =>
                branch.Length == 0 || _merges.Find(owner.Integrates)?.Target == branch);
        }
    }

    // Shared with read-only tasks. The repository pump serializes the merges themselves.
    private WorkQueue<AgentTask>.Ticket EnterFolder(BranchMerge merge)
    {
        lock (_pumps)
        {
            var folders = _pumps[merge.Repo].Folders;
            return folders.TryGetValue(merge.ProjectTop, out var ticket) ? ticket
                : folders[merge.ProjectTop] = _queue.EnterMerge(Stand(merge), new(merge.ProjectTop, Shared: true, Path: RepoWorktrees.RealPath(merge.ProjectTop)));
        }
    }

    /// <summary>The worktree itself, or null when a task is using it. That one decides anew when it ends, so nobody waits for it here.</summary>
    private WorkQueue<AgentTask>.Ticket? Worktree(BranchMerge merge)
    {
        lock (_gate) if (IsUsed(merge.Top)) return null;
        var ticket = _queue.Enter(Stand(merge), new WorkQueue<AgentTask>.Claim(merge.Top, Shared: true));
        if (ticket.Granted) return ticket;
        ticket.Dispose();
        return null;
    }

    private static AgentTask Stand(BranchMerge merge) => new("", MergePrefix + merge.Id, "", "", DateTime.UtcNow) { Integrates = merge.Id, Folder = merge.Project, Summary = merge.Label };

    private void Landed(BranchMerge merge, BranchMerge? problem)
    {
        if (problem == null)
        {
            _merges.Update(merge.Id, m => m.At(MergeState.Merged) with { Merged = DateTime.UtcNow, Returns = 0 });
            _worktrees.Integrated(merge.Top, merge.Commit);
            RetryRepaired(merge);
        }
        else _merges.Update(merge.Id, m => m.At(problem.State, problem.Need, problem.Reason, problem.Parts));
        Log.Info($"Merge {merge.Id} landed={problem == null}");
        Changed?.Invoke();
    }

    /// <summary>Skyreach ended while the project's folder was moved to the checked commit. Git tells how far that came, never the saved state alone.</summary>
    private async Task RecoverAsync(BranchMerge merge, CancellationToken token)
    {
        var ticket = EnterFolder(merge);
        await ticket.WaitAsync(token);
        var gate = _worktrees.Gate(merge.Repo);
        await gate.WaitAsync(token);
        try
        {
            using var only = BranchMerges.LockFile(merge.Repo, "skyreach-integrate.lock");
            if (only == null) return;
            if (await BranchMerges.LandedAsync(merge))
            {
                Landed(merge, null);
                return;
            }
            // A saved candidate may predate new work or a branch switch. Never force the old
            // tree back over local edits. Recombine from the pinned tip under the normal guards.
            _merges.Update(merge, m => m.Hold is { } why ? Held(m, why) : m.At(MergeState.Queued) with { Passed = "" });
        }
        finally { gate.Release(); }
    }

    private async Task ReconcileMergeAsync(BranchMerge merge, CancellationToken token)
    {
        if (merge.State is MergeState.Landing or MergeState.Nothing or MergeState.Merged || merge.Dismissed) return;
        lock (_gate)
        {
            if (IsUsed(merge.Top)) return;
            if (WorkerOf(merge) is { SupersededBy: not null } || !Directory.Exists(merge.Top))
            {
                if (_merges.Update(merge, m => m.At(MergeState.Nothing)) != null) Changed?.Invoke();
                return;
            }
        }
        try
        {
            var branch = await RepoWorktrees.GitAsync(merge.ProjectTop, token, "show-ref", "--verify", "--quiet", "refs/heads/" + merge.Branch);
            if (branch.Code == 1 && BranchMerges.RepoOf(merge.ProjectTop)?.Equals(BranchMerges.Key(merge.Repo), StringComparison.OrdinalIgnoreCase) == true)
            {
                if (_merges.Update(merge, m => m.At(MergeState.Nothing)) != null) Changed?.Invoke();
                return;
            }
            if (merge.State == MergeState.Working || merge.Need == MergeNeed.Commit)
                await ReviewMergeAsync(merge.Id, token);
            else if (merge.NeedsUser && merge.Commit.Length > 0)
            {
                var tip = await RepoWorktrees.GitAsync(merge.ProjectTop, token, "rev-parse", "--verify", "refs/heads/" + merge.Branch);
                if (await BranchMerges.HasAsync(merge.ProjectTop, merge.Commit, "refs/heads/" + merge.Target, token))
                {
                    if (_merges.Update(merge, m => m.At(MergeState.Nothing)) != null) Changed?.Invoke();
                }
                else if (merge.Need == MergeNeed.Task && merge.Reason != "There are new commits on its branch since the task ended." && tip.Code == 0 && tip.Output.Trim() == merge.Commit)
                    await ReviewMergeAsync(merge.Id, token);
            }
        }
        catch (AgentError error) { Log.Warning($"Cannot reconcile merge {merge.Id} ({error.GetType().Name})."); }
    }

    private async Task MergeLoopAsync(CancellationToken token)
    {
        if (_merges.Failed)
        {
            Log.Warning("The merge queue cannot be read. Nothing is merged automatically.");
            return;
        }
        try
        {
            using var timer = new PeriodicTimer(MergeRetry);
            do
            {
                foreach (var merge in _merges.All)
                    if (merge.State is MergeState.Working or MergeState.Blocked or MergeState.Waiting)
                        await ReconcileMergeAsync(merge, token);
                PumpMerges(periodic: true);
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (Exception) when (token.IsCancellationRequested) { }
    }

    private async Task StopMergesAsync()
    {
        Task[] running;
        lock (_pumps) running = _pumps.Values.Select(p => p.Work).Append(_mergeLoop).ToArray();
        await Task.WhenAll(running);
    }

    // What the user and the main chat see and decide

    /// <summary>The saved queue cannot be read. Automatic merges are off until the user looks at the file.</summary>
    public bool MergesFailed => _merges.Failed;

    /// <summary>Whether finished tasks are merged by themselves, in all projects.</summary>
    public bool AutoMerge => _merges.Auto;

    /// <summary>The user's switch for all projects. Null when it is saved, and otherwise what went wrong.</summary>
    public string? SetAutoMerge(bool auto)
    {
        if (!_merges.SetAuto(auto)) return NotSaved;
        Log.Info($"Automatic merging is {(auto ? "on" : "off")}.");
        PumpMerges();
        Changed?.Invoke();
        return null;
    }
    private const string NotSaved = "Skyreach could not save this.";

    private MergeAction ActionFor(BranchMerge m) => new(m.Id, m.Branch, Told(m),
        !_denied && m.State != MergeState.Merged && m.Need is not (MergeNeed.Check or MergeNeed.Baseline),
        !_denied && m.State != MergeState.Merged, m.Need is MergeNeed.Task or MergeNeed.Script);

    private AgentTask? MergeOwner(BranchMerge merge) => Front(merge) ??
        (WorkerOf(merge) is { Ended: not null, Dismissed: false, Hidden: false } task &&
            (task.IsOpen || Paused(task) || task.Ended is "failed" or Unverified) ? task : null);

    /// <summary>The ended task whose unfinished work keeps this merge waiting for the folder.</summary>
    private AgentTask? PausedHolder(BranchMerge merge)
    {
        if (merge is not { State: MergeState.Waiting, Need: MergeNeed.None, Reason: FolderBusy } || !IsAuto(merge)) return null;
        lock (_gate) return HeldWriter(merge.ProjectTop) is { } writer && Paused(writer) ? writer : null;
    }

    /// <summary>The ended task that the user can let go of the folder, so that this merge goes on.</summary>
    private AgentTask? ReleasableHolder(BranchMerge merge) => PausedHolder(merge) is { } writer && writer.Delivery != Delivery.Unconfirmed ? writer : null;

    /// <summary>
    /// The user may have committed or undone what a paused writer left since it ended, and nothing else tells about that. Call it with the ticket of the folder.
    /// A folder that cannot be checked stays held, like one with changes of that work.
    /// </summary>
    private async Task RecheckPausedAsync(string top, CancellationToken token)
    {
        HashSet<string> seen = [];
        while (true)
        {
            AgentTask? writer;
            lock (_gate)
                if ((writer = HeldWriter(top)) is not { Settling: false } || !Paused(writer) || WasHeld(writer.Problem) || writer.Delivery == Delivery.Unconfirmed || !seen.Add(writer.Id)) return;
            var (left, _) = await LeftAsync(writer, token);
            lock (_gate)
            {
                if (left == null || !Paused(writer) || Memory.Left.GetValueOrDefault(writer.Id)?.SequenceEqual(left) == true) return;
                Keep(writer, left);
                Remember();
                if (left.Count == 0)
                {
                    Log.Info($"Task {writer.Id} no longer has unfinished files, so it holds the folder no more.");
                    WakeDevelopment();
                }
            }
            Changed?.Invoke();
            if (left.Count > 0) return;
        }
    }

    // The owner and the inspection result can change while the saved wait stays the same.
    private string? PausedFolderWait(BranchMerge merge, bool localized)
    {
        lock (_gate)
        {
            if (PausedHolder(merge) is not { } writer) return null;
            var count = Memory.Left.GetValueOrDefault(writer.Id)?.Length;
            var format = count switch
            {
                null => "Paused task {0} holds the main folder. The number of unfinished files is unknown.",
                1 => "Paused task {0} holds the main folder (1 unfinished file).",
                _ => "Paused task {0} holds the main folder ({1} unfinished files)."
            };
            object[] parts = count is { } n ? [writer.Id, n] : [writer.Id];
            return localized ? Localization.Localizer.T(format, parts) : string.Format(format, parts);
        }
    }

    private string MergeText(BranchMerge merge) => PausedFolderWait(merge, localized: false) ?? merge.Text;
    private string Explain(BranchMerge merge) => !IsAuto(merge) && merge.State != MergeState.Merged ? Localization.Localizer.T(MergeOff) : PausedFolderWait(merge, localized: true) ?? Told(merge);
    private const string MergeOff = "Automatic merging is off, so this stays on its branch.";
    private static string Told(BranchMerge merge) => merge.Reason.Length == 0 ? "" : Localization.Localizer.T(merge.Reason, [.. merge.Parts]);

    /// <summary>
    /// The user wants this merged: explicitly accept only the revision that was reviewed. Null when it goes on, and otherwise why not.
    /// </summary>
    /// <param name="looked">The user clicked it below the reason. Only a user can acknowledge changes to project scripts.</param>
    public async Task<string?> ReleaseMergeAsync(string id, bool looked = false, CancellationToken token = default)
    {
        if (_merges.Find(id) is not { } merge) return "Skyreach does not know this work.";
        if (!IsAuto(merge)) return "Automatic merging is off.";
        var check = merge is { State: MergeState.Blocked, Need: MergeNeed.Check or MergeNeed.Baseline or MergeNeed.Script };
        if (merge.Need is MergeNeed.Check or MergeNeed.Baseline || check && !looked) return merge.Text;
        if (merge.Dismissed) return "This merge is no longer active.";
        if (merge.State is MergeState.Landing or MergeState.Merged) return null;
        if (_denied) return NotAllowed;
        lock (_gate)
            if (IsUsed(merge.Top)) return "A task is still using this worktree.";
        var tip = await RepoWorktrees.GitAsync(merge.ProjectTop, token, "rev-parse", "refs/heads/" + merge.Branch);
        if (_denied) return NotAllowed;
        if (tip.Code != 0 || merge.Need != MergeNeed.Commit && merge.Commit.Length > 0 && tip.Output.Trim() != merge.Commit) return "The task branch changed. Review the new commits first.";
        if (_merges.Update(merge, m => m.At(MergeState.Working) with { Hold = null, Accepted = merge.Need is MergeNeed.Task or MergeNeed.Hold ? tip.Output.Trim() : merge.Accepted, Passed = "", On = "", Candidate = "" }) == null) return NotSaved;
        await ReviewMergeAsync(id, token);
        PumpMerges();
        return _merges.Find(id) is { State: MergeState.Blocked } still ? still.Text : null;
    }

    /// <summary>Do not merge this until the user says so. Null when it is held, and otherwise why not.</summary>
    public string? HoldMerge(string id, string why = "You asked not to merge it yet.")
    {
        if (_merges.Find(id) is not { } merge) return "Skyreach does not know this work.";
        if (merge.State is MergeState.Landing or MergeState.Merged) return "It is merged already.";
        var held = _merges.Update(id, m => m.State is MergeState.Landing or MergeState.Merged ? m : m.State is MergeState.Working or MergeState.Nothing or MergeState.Blocked ? m with { Hold = why }
            : Held(m, why));
        lock (_pumps) _pumps.GetValueOrDefault(merge.Repo)?.Again.TrySetResult();
        Changed?.Invoke();
        return held == null ? NotSaved : held.Hold == null ? "It is merged already." : null;
    }

    private async Task<ToolResult?> MergeByHandAsync(string id, string merge, CancellationToken token)
    {
        BranchMerge? found;
        lock (_gate) found = _tasks.FirstOrDefault(t => t.Id == id) is { } task ? MergeOf(task) : _merges.Find(id);
        if (found == null || !IsAuto(found)) return merge == AgentTools.MergeHold ? new("This task is not merged automatically, so there is nothing to hold.", true) : null;
        if (merge == AgentTools.MergeHold) return HoldMerge(found.Id) is { } no ? new(no, true) : new($"Held. The commits on {found.Branch} are not merged until the user wants it.");
        return await ReleaseMergeAsync(found.Id, token: token) is { } problem ? new($"Not merged: {problem}", true)
            : new($"Skyreach merges the commits on {found.Branch} into the local {found.Target} as soon as nobody works on them. No tests are implied by a merge. task_status shows how far it is. Tell the user in one sentence, then end your turn.");
    }

    /// <summary>What the list of tasks shows about merges: what goes on, what needs the user, and for a while what is done.</summary>
    private IEnumerable<AgentTaskView> MergeRows()
    {
        HashSet<string> shown = [];
        foreach (var merge in _merges.All)
        {
            if (merge.Hold != null || merge.Need == MergeNeed.Hold || merge.Dismissed || merge.State is MergeState.Working or MergeState.Nothing || !IsAuto(merge)) continue;
            if (merge.State == MergeState.Merged && !merge.NeedsUser && !(DateTime.UtcNow - merge.Merged < MergedShown) || IsShownElsewhere(merge)) continue;
            if (merge.State != MergeState.Merged && !Directory.Exists(merge.Top)) continue;
            if (merge.State == MergeState.Merged && merge.RegressionKey.Length > 0 && !shown.Add(merge.RegressionKey)) continue;
            if (WorkerOf(merge) is { SupersededBy: not null }) continue;
            var needs = merge.NeedsUser;
            var finished = merge.State == MergeState.Merged && merge.Regression is not (RegressionState.Pending or RegressionState.Running);
            if (needs && MergeOwner(merge) != null) continue;
            var (stage, blocker, step) = Progress(merge);
            yield return new(MergePrefix + merge.Id, "", "Skyreach", "", merge.Branch, Path.GetFileName(merge.Project), Localization.Localizer.T("Merge: {0}", merge.Label),
                needs ? AgentTaskStage.Unresolved : finished ? AgentTaskStage.Completed : stage,
                "", "", blocker ?? "", merge.Changed, finished || needs ? merge.Merged ?? merge.Changed : null, false, false, false, [])
            {
                MergeActions = needs ? [ActionFor(merge)] : [],
                Here = true, NeverSent = true, ProjectFolder = merge.Repo, Attention = needs ? Told(merge) : "",
                Blocked = PausedFolderWait(merge, localized: true) ?? "",
                CanResumeProject = ReleasableHolder(merge) != null, FreesFolder = ReleasableHolder(merge) != null,
                Work = needs ? new("user", 0, [new(1, "user", Told(merge))], null) : null,
                Step = step, Clock = stage == AgentTaskStage.Working ? new(TimeSpan.Zero, merge.Changed) : null
            };
        }
    }

    /// <summary>How far a merge is that needs nobody now.</summary>
    private (AgentTaskStage Stage, string? Blocker, AgentStep? Step) Progress(BranchMerge merge)
    {
        string? blocker = null;
        lock (_pumps) if (merge.State == MergeState.Waiting && _pumps.TryGetValue(merge.Repo, out var pump)
            && pump.Folders.TryGetValue(merge.ProjectTop, out var ticket)) blocker = ticket.Blocker?.Label;
        return (blocker != null ? AgentTaskStage.WaitsForTask : merge.State is MergeState.Checking or MergeState.Landing or MergeState.Working || merge.Regression == RegressionState.Running ? AgentTaskStage.Working : AgentTaskStage.Queued,
            blocker, StepOf(merge));
    }

    /// <summary>Which files the user would have to look at before the folder is free.</summary>
    private string HolderOf(BranchMerge merge)
    {
        lock (_gate)
            return PausedHolder(merge) is not { } writer ? "" : Memory.Left.GetValueOrDefault(writer.Id) is { Length: > 0 } left
                ? writer.Label + "\n\n" + Localization.Localizer.T("Unfinished changes: {0}", BranchMerges.List(left)) : writer.Label;
    }

    private AgentTaskContent? ReadMerge(string id) => !id.StartsWith(MergePrefix, StringComparison.Ordinal) || _merges.Find(id[MergePrefix.Length..]) is not { } merge ? null
        : new("", string.Join("\n\n", new[]
        {
            Explain(merge), HolderOf(merge), $"`{merge.Branch}` → `{merge.Target}`" + (merge.Commit.Length > 0 ? $" · `{merge.Commit[..7]}`" : "") + (merge is { State: MergeState.Merged, Candidate.Length: > 0 } ? $" · `{merge.Candidate[..7]}`" : ""),
            merge.Output.Length > 0 ? CheckOutput.Block(CheckOutput.Hide(merge.Output)) : ProgressOf(merge)?.Text ?? ""
        }.Where(t => t.Length > 0)), merge.State == MergeState.Merged || merge.NeedsUser, false) { Folder = merge.Project, Steps = ProgressOf(merge)?.Steps ?? [], Output = ProgressOf(merge)?.Output };

    private object[]? MergeStatus() => _merges.All.Where(m => !m.Dismissed && (m.State is not (MergeState.Working or MergeState.Nothing or MergeState.Merged) || m.Regression != RegressionState.None))
        .OrderByDescending(m => m.NeedsUser).ThenByDescending(m => m.Changed).Take(10).Select(object (m) => new
        {
            id = m.Id, task = m.Label, branch = m.Branch, into = m.Target, state = m.State.ToString().ToLowerInvariant(), needs = m.Need == MergeNeed.None ? null : m.Need.ToString().ToLowerInvariant(),
            regression = m.Regression.ToString().ToLowerInvariant(), tested_revision = Optional(m.TestedRevision), taken_over_by = Front(m)?.Id, reason = Optional(IsAuto(m) || m.State == MergeState.Merged ? MergeText(m) : MergeOff), commit = Optional(m.Commit), merge_commit = m.State == MergeState.Merged ? Optional(m.Candidate) : null
        }).ToArray() is { Length: > 0 } rows ? rows : null;
}

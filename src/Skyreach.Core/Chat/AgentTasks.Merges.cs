using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>One repository in the settings.</summary>
/// <param name="Command">What the user wants to run instead of the check that Skyreach finds, or "".</param>
public sealed record MergeProjectView(string Top, string Name, string Command);

/// <summary>The commits of one task on their way into the main branch, for the settings.</summary>
public sealed record MergeView(string Id, string ProjectTop, string Summary, string Branch, string Target, MergeState State, MergeNeed Need, string Reason, bool CanMerge, bool CanHold);

/// <summary>
/// Automatic mode: what a task commits in its own worktree goes into the local main branch by itself once the task is clearly done, one merge at a time for each repository.
/// See <see cref="BranchMerges"/> for the Git side.
/// </summary>
public sealed partial class AgentTasks
{
    internal const string MergePrefix = "merge:";
    private const int MostOutput = 3000, MostTurns = 3, MostReturns = 2;
    private static readonly TimeSpan MergedShown = TimeSpan.FromHours(1);
    private readonly BranchMerges _merges;
    internal BranchMerges Merges => _merges;
    internal TimeSpan MergeRetry { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>For tests: what happens right before a step of a merge.</summary>
    internal Func<string, Task>? MergeStep { get; init; }
    private readonly Dictionary<string, (Task Work, bool Again)> _pumps = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _checks = new(1);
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
    private async Task<WorkPlace?> CreateCommittedAsync(AgentTask task, RepoWorktrees.Repository repo, CancellationToken token)
    {
        if (!_merges.IsAuto(repo.Top)) return null;
        if (await BranchMerges.TargetAsync(repo.Top, token) is not { } target)
        {
            Log.Warning($"Task {task.Id} is not merged automatically, because the project's folder is not on the main branch.");
            return null;
        }
        var missing = await BranchMerges.DirtyAsync(repo.Top, token);
        return (await _worktrees.CreateAsync(repo, task.Id, task.Folder, null, token, (work, start) => _merges.Add(new()
        {
            Id = work.Id, Repo = work.Repo, Project = work.Project, ProjectTop = work.ProjectTop, Top = work.Top, Branch = work.Branch, Target = target, Start = start,
            Missing = missing.Take(20).ToList(), Label = task.Label, State = MergeState.Working, Hold = task.HoldMerge ? AskedToHold : null
        }))).Place;
    }
    private const string NoCheck = "Skyreach found no build or test that it can run for this project. Look at the changes on {0} and choose Merge in Settings under Other chats, or enter a check command there.";
    private const string MergedUnchecked = "Skyreach knows no build or test for this project, so none ran before this was merged.";
    private const string Unchecked = "none";
    private const string AskedToHold = "It was sent with the wish not to merge it yet.";

    /// <summary>A task goes on in the worktree, so what was queued from there is no longer the last word. Its commits stay pinned.</summary>
    private void WorksAgain(AgentTask task)
    {
        // One that stopped halfway is finished first. The task gets its turn for the files after that, and is looked at when it ends.
        if (task.Read || MergeOf(task) is not { State: not MergeState.Landing } merge) return;
        if (_merges.Update(merge.Id, m => m.State == MergeState.Landing ? m : m.At(MergeState.Working) with { Hold = m.Hold ?? (task.HoldMerge ? AskedToHold : null) }) == null)
            throw new AgentError("Skyreach could not save its merge queue, so the task was not started.");
    }

    private string MergeNote(BranchMerge merge) => $"""
        Skyreach gave this task a Git worktree of its own, because other tasks work in the same repository now. Work only in {merge.Top}, on its branch {merge.Branch}. Never change
        files in the project's own folder {merge.Project} or in another worktree, also when the message names paths there: use the same path in your worktree. Do not switch
        branches, rebase, reset, push or remove the worktree, and never take commits from another task's branch. Your worktree began with the last commit of {merge.Target}.{(merge.Missing.Count == 0 ? "" : $"""
         These files had uncommitted changes in the project's folder, which are not here: {BranchMerges.List(merge.Missing)}. If the work needs them, do not copy them. Stop, and end with attention and what is missing.
        """)} Files that Git ignores, such as installed packages, build output and local secrets, are not here.
        When you are done, Skyreach merges your commits into the local {merge.Target} by itself, after the project's check has passed on the result. It only takes commits: commit all of your
        finished work, and leave nothing uncommitted in the worktree. Never merge into {merge.Target} yourself. Only when Skyreach or the user reports a conflict with {merge.Target}, merge {merge.Target} into your branch, resolve it, check and commit.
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
        if (_merges.Find(id) is not { } merge || merge.State is MergeState.Landing) return;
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
        if (next is { State: not (MergeState.Nothing or MergeState.Merged) } && next.Accepted != next.Commit && Unclear(last) is var (reason, part))
            next = next.At(MergeState.Blocked, MergeNeed.Task, reason, part);
        else if (next is { State: MergeState.Queued, Hold: { } why }) next = Held(next, why);
        // What only resolves a conflict is still the same work for the user.
        if (last != null && last.Label.Length > 0 && next.Returns == 0) next = next with { Label = last.Label };
        // It is looked at again and again while something is not committed. The same is no news.
        if ((next.State, next.Need, next.Text, next.Commit, next.Label) == (merge.State, merge.Need, merge.Text, merge.Commit, merge.Label)) return;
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
        { Done: not true } => task.Attention is { Length: > 0 } open ? ("The task left something open: {0}", open) : ("The task did not say that it is done.", ""),
        _ => null
    };

    /// <summary>Called when a task has ended, while it still holds its worktree.</summary>
    private async Task SettleMergeAsync(AgentTask task)
    {
        if (task.Read || MergeOf(task) is not { } merge) return;
        try { await ReviewMergeAsync(merge.Id, _shutdown.Token); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Log.Warning($"Could not look at the work of task {task.Id} ({error.GetType().Name})."); }
    }

    // The queue

    private void PumpMerges()
    {
        if (_merges.Failed) return;
        foreach (var repo in _merges.All.Where(IsPending).Select(m => m.Repo).Distinct(StringComparer.OrdinalIgnoreCase)) PumpMerges(repo);
    }

    private static bool IsPending(BranchMerge merge) => merge.State is MergeState.Queued or MergeState.Waiting or MergeState.Landing || merge is { State: MergeState.Blocked, Need: MergeNeed.Conflict or MergeNeed.Baseline or MergeNeed.Command };

    private void PumpMerges(string repo)
    {
        lock (_pumps)
        {
            if (_closing) return;
            if (_pumps.TryGetValue(repo, out var running) && !running.Work.IsCompleted) _pumps[repo] = (running.Work, true);
            else _pumps[repo] = (Task.Run(() => PumpAsync(repo)), false);
        }
    }

    private async Task PumpAsync(string repo)
    {
        while (true)
        {
            DropTurns();
            IReadOnlyList<string> together = [];
            try { together = await MergeTogetherAsync(repo, _shutdown.Token); }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
            // Each of them still goes on by itself.
            catch (Exception error) { Log.Warning($"Could not check merges together ({error.GetType().Name})."); }
            // Each one once in a round, oldest first. One that has to wait does not hold up the others.
            foreach (var id in _merges.All.Where(m => IsPending(m) && m.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase)).OrderBy(m => m.Created).Select(m => m.Id).Except(together).ToList())
            {
                if (_closing || _shutdown.IsCancellationRequested) return;
                try { await MergeAsync(id, _shutdown.Token); }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    Log.Warning($"Merge {id} failed ({error.GetType().Name}).");
                    // What is half on its way is looked at again. It is never taken for done or given up.
                    _merges.Update(id, m => m.State == MergeState.Landing ? m : Stuck(m, error is AgentError ? error.Message : "Skyreach could not go on with this merge. See its log."));
                }
                Changed?.Invoke();
            }
            lock (_pumps)
            {
                if (!_pumps.TryGetValue(repo, out var me) || !me.Again)
                {
                    _pumps.Remove(repo);
                    return;
                }
                _pumps[repo] = (me.Work, false);
            }
        }
    }

    private async Task MergeAsync(string id, CancellationToken token)
    {
        try { await MergeNowAsync(id, token); }
        finally { LeaveTurn(id); }
    }

    private async Task MergeNowAsync(string id, CancellationToken token)
    {
        if (_merges.Find(id) is not { } merge) return;
        if (merge.State == MergeState.Landing)
        {
            await RecoverAsync(merge, null, token);
            return;
        }
        if (!IsPending(merge) || _denied || !IsAuto(merge)) return;
        lock (_gate) if (IsUsed(merge.Top)) return;
        if (merge.State == MergeState.Blocked)
        {
            // Only a new state of the main branch can change these.
            var now = await RepoWorktrees.GitAsync(merge.ProjectTop, token, "rev-parse", "refs/heads/" + merge.Target);
            if (now.Code != 0 || now.Output.Trim() == merge.On || Set(merge.At(MergeState.Queued)) == null) return;
        }
        try { await GoOnAsync(); }
        finally
        {
            // Another turn takes it up, unless the next start does.
            if (!token.IsCancellationRequested && _merges.Find(id) is { State: MergeState.Checking } left) _merges.Update(left, m => m.At(MergeState.Queued));
        }

        async Task GoOnAsync()
        {
            for (var turn = 0; turn < MostTurns; turn++)
            {
                // The work in the project's folder went on faster than the checks. Its turn there keeps the next task from starting until this is in.
                if (turn == MostTurns - 1) EnterFolder(merge);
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
                // From the main branch that it is combined with, never from the task's side.
                var project = _merges.ProjectOf(merge.Repo, merge.ProjectTop);
                var check = project.Key is { } own ? new ProjectCheck(project.Command, Path.GetRelativePath(merge.ProjectTop, merge.Project), own)
                    : await ProjectCheck.FindAsync(BranchMerges.Key(merge.Repo), merge.ProjectTop, merge.On, token);
                if (check == null)
                {
                    if (merge.Reviewed != merge.Commit && !(await BranchMerges.ChangesAsync(merge.ProjectTop, merge.On, merge.Candidate, token)).All(c => ProjectCheck.IsDocument(c.File)))
                    {
                        Set(merge.At(MergeState.Blocked, MergeNeed.Command, NoCheck, merge.Branch));
                        return;
                    }
                    if (merge.Passed != Unchecked && Set(merge with { Passed = Unchecked }) == null) return;
                }
                else if (merge.Passed != check.Key)
                {
                    if (merge.Reviewed != merge.Commit && await BranchMerges.ScriptsAsync(merge, check.Command, token) is { Count: > 0 } scripts)
                    {
                        Set(merge.At(MergeState.Blocked, MergeNeed.Script, "The task changes what the project's check runs: {0}. Look at that on {1}, then choose Merge in Settings under Other chats.", BranchMerges.List(scripts), merge.Branch));
                        return;
                    }
                    if (Set(merge.At(MergeState.Checking)) == null || !await CheckAsync(check)) return;
                }
                var landing = await LandAsync([merge], merge.On, merge.Candidate, merge.Passed, project.Key, token);
                if (landing.Moved == false) return;
                merge = landing.Group[0];
            }
            Wait(MergeNeed.None, "The main branch changed each time while the merge was checked. It is tried again.");
            bool behind;
            lock (_folderTickets) behind = _folderTickets.GetValueOrDefault(merge.Id) is { Granted: false };
            // Without a task in front of it, it would only hold up the others.
            if (behind) StayInLine(merge);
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

        async Task<bool> CheckAsync(ProjectCheck check)
        {
            await _checks.WaitAsync(token);
            try
            {
                await StepAsync("check");
                var (passed, output) = await CheckTwiceAsync([merge], merge.Candidate, check, token);
                if (output == null) Wait(MergeNeed.None, "Another Skyreach checks something in this repository.");
                else if (passed) return Set(merge with { Passed = check.Key }) != null;
                else
                {
                    if (!AreCurrent([merge])) return false;
                    // Whether the main branch passes on its own tells whose failure this is.
                    var (before, _) = await BranchMerges.CheckAsync(merge, merge.On, check, token);
                    token.ThrowIfCancellationRequested();
                    Set(merge.At(MergeState.Blocked, before ? MergeNeed.Check : MergeNeed.Baseline, before ? "The check fails with this task's changes, but passes on {0} without them. Let the task's chat fix it."
                        : "The check fails on {0} already, so it cannot show whether these changes are fine. It is tried again when {0} changes.", merge.Target) with { Output = output.Length > MostOutput ? output[^MostOutput..] : output });
                }
                return false;
            }
            catch (AgentError error)
            {
                // Such as a program from the last check that still holds a file there. The project itself is not touched.
                Wait(MergeNeed.Folder, "The check could not be prepared: {0}", error.Message);
                return false;
            }
            finally { _checks.Release(); }
        }
    }

    /// <summary>A check can fail for a reason that has nothing to do with the change, so it gets a second try.</summary>
    private async Task<(bool Passed, string? Output)> CheckTwiceAsync(List<BranchMerge> group, string commit, ProjectCheck check, CancellationToken token)
    {
        var merge = group[0];
        var result = await BranchMerges.CheckAsync(merge, commit, check, token);
        token.ThrowIfCancellationRequested();
        if (result is { Passed: false, Output: not null } && AreCurrent(group))
        {
            Log.Info($"The check of merge {merge.Id} failed and is tried once more.");
            result = await BranchMerges.CheckAsync(merge, commit, check, token);
            token.ThrowIfCancellationRequested();
        }
        return result;
    }

    /// <summary>Whether nobody has changed them since, such as the user who put one on hold. Otherwise nothing uses the result of another long check.</summary>
    private bool AreCurrent(List<BranchMerge> group) => group.All(m => ReferenceEquals(_merges.Find(m.Id), m));

    /// <summary>
    /// Moves the project's folder to a checked commit that has the work of one or more tasks. A task of the serial queue may go on there meanwhile: only files that it has not changed
    /// are written, and Git itself refuses anything else. Moved is true when the main branch is another one now, so that it has to be combined and checked again.
    /// </summary>
    private async Task<(bool Moved, List<BranchMerge> Group)> LandAsync(List<BranchMerge> group, string on, string candidate, string passed, string? own, CancellationToken token)
    {
        await StepAsync("land");
        var whole = group[0] with { On = on, Candidate = candidate };
        var ticket = EnterFolder(whole);
        var works = _queue.HeldBy(ticket).FirstOrDefault(t => WorksOn(t, whole));
        if (await BranchMerges.NotReadyAsync(whole, token) is { } early) return Later(early);
        if (!ticket.Granted && _queue.HeldBy(ticket).Any(t => !WorksOn(t, whole)))
        {
            Changed?.Invoke();
            StayInLine(whole);
            return Wait("It waits until the project's folder is free.");
        }
        if (await OutsiderAsync(whole.ProjectTop, token) is { } outsider) return Wait("Another chat is working in the project's folder now ({0}).", outsider);
        List<WorkQueue<AgentTask>.Ticket> ours = [];
        try
        {
            foreach (var merge in group)
            {
                if (Worktree(merge) is not { } free) return Over();
                ours.Add(free);
            }
            if (!IsAuto(whole) || _denied || _merges.ProjectOf(whole.Repo, whole.ProjectTop).Key != own) return Over();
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
                // Everything can have changed while the check ran, so all of it is looked at again right before the move.
                var target = await RepoWorktrees.GitAsync(whole.ProjectTop, token, "rev-parse", "refs/heads/" + whole.Target);
                if (target.Code == 0 && target.Output.Trim() != whole.On) return (true, group);
                if (await BranchMerges.NotReadyAsync(whole, token) is { } not) return Later(not);
                if (!IsAuto(whole)) return Over();
                foreach (var merge in group.ToList())
                    if (merge.Hold != null || !Set(merge, merge.At(MergeState.Landing) with { On = on, Candidate = candidate, Passed = passed }))
                    {
                        // Nothing has moved yet, so none of them is on its way.
                        foreach (var begun in group.Where(m => m.State == MergeState.Landing).ToList()) Set(begun, begun.At(MergeState.Queued));
                        return Over();
                    }
                await StepAsync("move");
                var problem = await BranchMerges.LandAsync(whole);
                foreach (var merge in group) Landed(merge, problem);
                return Over();
            }
            finally { gate.Release(); }
        }
        finally { foreach (var free in ours) free.Dispose(); }

        (bool, List<BranchMerge>) Over() => (false, group);

        // A running task that is in the way is no reason to bother the user. This is next in line behind it, before the rest of the queue.
        (bool, List<BranchMerge>) Later(BranchMerge why)
        {
            if (works == null)
            {
                foreach (var merge in group.ToList()) Set(merge, merge.At(why.State, why.Need, why.Reason, why.Parts));
                return Over();
            }
            StayInLine(whole);
            return Wait("The running task has changes in the same files, or is in the middle of a step in Git ({0}). This is merged when that task is done.", why.Parts.FirstOrDefault() ?? "");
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

    private static bool WorksOn(AgentTask task, BranchMerge merge) => task is { Ended: null, Development: { Git: true, Isolated: false } entry } && entry.Target == merge.Target;

    // What passed together but could not go into the project's folder yet, so that it is not checked again for nothing.
    private readonly ConcurrentDictionary<string, (string On, string Work, string Candidate, string Passed)> _together = new(StringComparer.OrdinalIgnoreCase);
    private bool PassedTogether(BranchMerge merge) => merge is { State: MergeState.Waiting, Need: MergeNeed.None } && _together.TryGetValue(merge.Repo, out var known) && known.Work.Contains(merge.Commit, StringComparison.Ordinal);

    /// <summary>
    /// Checks all finished tasks of a repository at once and brings them in with one step. When that fails, or something conflicts, each of them goes on by itself, so only the one with the
    /// problem stays behind. Returns those that passed and wait together for the project's folder.
    /// </summary>
    private async Task<IReadOnlyList<string>> MergeTogetherAsync(string repo, CancellationToken token)
    {
        string? first = null;
        List<BranchMerge> group = [];
        try
        {
            for (var turn = 0; turn < MostTurns; turn++)
            {
                group = [];
                ProjectCheck? check = null;
                string? own = null;
                foreach (var queued in _merges.All.Where(m => m.Hold == null && (m.State == MergeState.Queued || PassedTogether(m)) && m.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase)).OrderBy(m => m.Created))
                {
                    if (_denied || !IsAuto(queued) || group.Count > 0 && (queued.Target, queued.ProjectTop) != (group[0].Target, group[0].ProjectTop)) continue;
                    lock (_gate) if (IsUsed(queued.Top)) continue;
                    if (await BranchMerges.CombineAsync(queued, token) is not { State: MergeState.Queued or MergeState.Waiting, Candidate.Length: > 0 } ready || group.Count > 0 && ready.On != group[0].On) continue;
                    if (group.Count == 0)
                    {
                        var project = _merges.ProjectOf(ready.Repo, ready.ProjectTop);
                        own = project.Key;
                        check = own != null ? new(project.Command, Path.GetRelativePath(ready.ProjectTop, ready.Project), own) : await ProjectCheck.FindAsync(BranchMerges.Key(ready.Repo), ready.ProjectTop, ready.On, token);
                        if (check == null) return [];
                    }
                    // These need a decision, or can go in at once.
                    if (ready.Passed == check!.Key || await BranchMerges.NotReadyAsync(ready, token) != null
                        || ready.Reviewed != ready.Commit && await BranchMerges.ScriptsAsync(ready, check.Command, token) is { Count: > 0 }) continue;
                    if (_merges.Update(queued, _ => ready) is { } saved) group.Add(saved);
                }
                if (group.Count < 2) return [];
                var (candidate, members) = await BranchMerges.CombineAllAsync(group, token);
                if (members.Count < 2) return [];
                group = members;
                if (turn == MostTurns - 1) EnterFolder(group[0]);
                first ??= group[0].Id;
                var (on, work) = (group[0].On, string.Join(' ', group.Select(m => m.Commit)));
                if (_together.TryGetValue(repo, out var known) && (known.On, known.Work, known.Passed) == (on, work, check!.Key)) candidate = known.Candidate;
                else
                {
                    for (var i = 0; i < group.Count; i++)
                    {
                        if (_merges.Update(group[i], m => m.At(MergeState.Checking)) is not { } saved) return [];
                        group[i] = saved;
                    }
                    Changed?.Invoke();
                    Log.Info($"{group.Count} merges are checked together.");
                    await _checks.WaitAsync(token);
                    bool passed;
                    try
                    {
                        await StepAsync("check");
                        (passed, _) = await CheckTwiceAsync(group, candidate, check!, token);
                    }
                    finally { _checks.Release(); }
                    if (!passed)
                    {
                        Log.Info("They do not pass together, so each is checked by itself.");
                        return [];
                    }
                    _together[repo] = (on, work, candidate, check!.Key);
                }
                var landing = await LandAsync(group, on, candidate, check!.Key, own, token);
                group = landing.Group;
                if (!landing.Moved) return group.Where(m => m is { State: MergeState.Waiting, Need: MergeNeed.None }).Select(m => m.Id).ToList();
                Requeue();
            }
            return [];
        }
        finally
        {
            if (!token.IsCancellationRequested) Requeue();
            if (first != null) LeaveTurn(first);
        }

        void Requeue()
        {
            foreach (var merge in group)
                if (_merges.Find(merge.Id) is { State: MergeState.Checking } left)
                    _merges.Update(left, m => m.At(MergeState.Queued));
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
                    """, AgentTools.Queue, Localization.Localizer.T("Resolve merge conflict: {0}", label), "", "", _shutdown.Token, bypassDraft: true, work: AgentTools.WorkEdit);
                if (sent.Error) Log.Warning($"The conflict of merge {merge.Id} could not be sent to its chat.");
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Log.Warning($"The conflict of merge {merge.Id} could not be sent to its chat ({error.GetType().Name})."); }
        }
    }

    private Task StepAsync(string step) => MergeStep?.Invoke(step) ?? Task.CompletedTask;

    /// <summary>Its turn in the project's folder, behind the tasks that work there.</summary>
    private async Task<WorkQueue<AgentTask>.Ticket> FolderAsync(BranchMerge merge, CancellationToken token)
    {
        var ticket = EnterFolder(merge);
        try
        {
            if (!ticket.Granted) Changed?.Invoke();
            await ticket.WaitAsync(token);
            return ticket;
        }
        catch
        {
            ticket.Dispose();
            throw;
        }
        finally { lock (_folderTickets) _folderTickets.Remove(merge.Id); }
    }

    private readonly Dictionary<string, WorkQueue<AgentTask>.Ticket> _folderTickets = [];
    private readonly HashSet<string> _inLine = [];

    /// <summary>Its place in the line for the project's folder. It keeps the one that it has.</summary>
    private WorkQueue<AgentTask>.Ticket EnterFolder(BranchMerge merge)
    {
        lock (_folderTickets)
            return _folderTickets.TryGetValue(merge.Id, out var ticket) ? ticket
                : _folderTickets[merge.Id] = _queue.Enter(Stand(merge), new WorkQueue<AgentTask>.Claim(merge.ProjectTop, Path: RepoWorktrees.RealPath(merge.ProjectTop)));
    }

    /// <summary>Keeps the place when this attempt is over. The next task in the project then starts after this merge, and it goes on as soon as the folder is free.</summary>
    private void StayInLine(BranchMerge merge)
    {
        WorkQueue<AgentTask>.Ticket? ticket;
        lock (_folderTickets)
        {
            if (!_folderTickets.TryGetValue(merge.Id, out ticket)) return;
            _inLine.Add(merge.Id);
        }
        _ = GoOnAsync();

        async Task GoOnAsync()
        {
            try { await ticket.WaitAsync(_shutdown.Token); }
            catch (OperationCanceledException) { return; }
            PumpMerges(merge.Repo);
        }
    }

    private void LeaveTurn(string id)
    {
        lock (_folderTickets)
            if (!_inLine.Remove(id) && _folderTickets.Remove(id, out var ticket)) ticket.Dispose();
    }

    /// <summary>What was held, taken back or switched off must not keep the project's folder.</summary>
    private void DropTurns()
    {
        lock (_folderTickets)
            foreach (var id in _folderTickets.Keys.Where(id => _merges.Find(id) is not { } merge || !IsPending(merge) || !IsAuto(merge)).ToList()) LeaveTurn(id);
    }

    /// <summary>The worktree itself, or null when a task is using it. That one decides anew when it ends, so nobody waits for it here.</summary>
    private WorkQueue<AgentTask>.Ticket? Worktree(BranchMerge merge)
    {
        lock (_gate) if (IsUsed(merge.Top)) return null;
        var ticket = _queue.Enter(Stand(merge), new WorkQueue<AgentTask>.Claim(merge.Top));
        if (ticket.Granted) return ticket;
        ticket.Dispose();
        return null;
    }

    private static AgentTask Stand(BranchMerge merge) => new("", MergePrefix + merge.Id, "", "", DateTime.UtcNow) { Integrates = merge.Id, Folder = merge.Project, Summary = merge.Label };

    private void Landed(BranchMerge merge, string? problem)
    {
        if (problem == null)
        {
            _merges.Update(merge.Id, m => m.At(MergeState.Merged, MergeNeed.None, m.Passed == Unchecked ? MergedUnchecked : "") with { Merged = DateTime.UtcNow, Returns = 0 });
            _worktrees.Integrated(merge.Top, merge.Commit);
        }
        else _merges.Update(merge.Id, m => m.At(MergeState.Waiting, MergeNeed.Folder, "{0}", problem));
        Log.Info($"Merge {merge.Id} landed={problem == null}");
        Changed?.Invoke();
    }

    /// <summary>Skyreach ended while the project's folder was moved to the checked commit. Git tells how far that came, never the saved state alone.</summary>
    private async Task RecoverAsync(BranchMerge merge, WorkQueue<AgentTask>.Ticket? entered, CancellationToken token)
    {
        using var ticket = entered ?? await FolderAsync(merge, token);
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
            // Finishing the same move is safest. When Git refuses, the files go back to how they were.
            if (IsAuto(merge) && merge.Hold == null && !_denied && await BranchMerges.LandAsync(merge) is var failed)
            {
                if (failed == null) Landed(merge, null);
                else
                {
                    Log.Info($"Merge {merge.Id} was interrupted before it landed.");
                    _merges.Update(merge.Id, m => m.At(MergeState.Queued));
                }
                return;
            }
            var left = await BranchMerges.TakeBackAsync(merge);
            _merges.Update(merge.Id, m => left.Count > 0 ? m.At(MergeState.Blocked, MergeNeed.Manual, "A merge was interrupted, and these files need a look: {0}.", BranchMerges.List(left)) : m.Hold is { } why ? Held(m, why) : m.At(MergeState.Queued));
        }
        finally { gate.Release(); }
    }

    /// <summary>Before any task from before the last start gets its files back, a merge that stopped halfway has its turn. Call it in <see cref="Start"/>.</summary>
    private List<(BranchMerge Merge, WorkQueue<AgentTask>.Ticket Ticket)> InterruptedMerges() =>
        _merges.All.Where(m => m.State == MergeState.Landing).Select(m => (m, EnterFolder(m))).ToList();

    private async Task MergeLoopAsync(List<(BranchMerge Merge, WorkQueue<AgentTask>.Ticket Ticket)> interrupted, CancellationToken token)
    {
        if (_merges.Failed)
        {
            Log.Warning("The merge queue cannot be read. Nothing is merged automatically.");
            return;
        }
        foreach (var (merge, ticket) in interrupted)
            try { await RecoverAsync(merge, ticket, token); }
            catch (Exception error) when (!token.IsCancellationRequested) { Log.Warning($"Could not finish merge {merge.Id} ({error.GetType().Name})."); }
            finally { lock (_folderTickets) _folderTickets.Remove(merge.Id); ticket.Dispose(); }
        try
        {
            foreach (var merge in _merges.All)
            {
                if (merge.State == MergeState.Checking) _merges.Update(merge.Id, m => m.At(MergeState.Queued));
                // Its task ended while Skyreach was closed, or nobody knows it any more.
                else if (merge.State == MergeState.Working) await ReviewMergeAsync(merge.Id, token);
            }
            PumpMerges();
            using var timer = new PeriodicTimer(MergeRetry);
            while (await timer.WaitForNextTickAsync(token))
            {
                foreach (var merge in _merges.All)
                    // The user or an agent may have put it right in the worktree.
                    if (merge is { State: MergeState.Working } or { State: MergeState.Blocked, Need: MergeNeed.Commit } && Directory.Exists(merge.Top)) await ReviewMergeAsync(merge.Id, token);
                PumpMerges();
            }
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

    /// <summary>The Git projects that Skyreach knows.</summary>
    public IReadOnlyList<MergeProjectView> MergeProjects()
    {
        List<string> folders;
        lock (_gate) folders = _tasks.Where(t => !IsOwn(t.Folder)).Select(t => t.Folder).ToList();
        return _merges.Tops().Concat(folders.Select(RepoWorktrees.TopOf).OfType<string>()).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(top => (Top: top, Repo: BranchMerges.RepoOf(top))).Where(p => p.Repo != null).DistinctBy(p => p.Repo, StringComparer.OrdinalIgnoreCase)
            .Select(p => (p.Top, Repo: p.Repo!, Project: _merges.ProjectOf(p.Repo!, p.Top)))
            .Select(p => new MergeProjectView(p.Top, Path.GetFileName(p.Top), p.Project.Key != null ? p.Project.Command : ""))
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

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

    /// <summary>The user wants another check for a project than the one that Skyreach finds, or that one again with "". No agent can do that.</summary>
    public string? ConfirmMergeCommand(string top, string command)
    {
        command = command.Trim();
        if (command.Length > 1000 || command.Any(char.IsControl)) return "Write the command in one line.";
        if (BranchMerges.RepoOf(top) is not { } repo || !_merges.Confirm(repo, top, command)) return NotSaved;
        Log.Info("The user changed the check command of a project.");
        PumpMerges();
        Changed?.Invoke();
        return null;
    }

    public IReadOnlyList<MergeView> MergeList() => _merges.All.Where(m => m.State is not (MergeState.Nothing or MergeState.Working) && (m.State != MergeState.Merged || DateTime.UtcNow - m.Merged < MergedShown))
        .OrderByDescending(m => m.Changed).Select(m => new MergeView(m.Id, m.ProjectTop, m.Label, m.Branch, m.Target, m.State, m.Need, Explain(m), IsAuto(m) && m.State == MergeState.Blocked, IsAuto(m) && m.Hold == null && m.State is MergeState.Queued or MergeState.Waiting or MergeState.Checking)).ToList();

    private string Explain(BranchMerge merge) => !IsAuto(merge) && merge.State != MergeState.Merged ? Localization.Localizer.T(MergeOff) : Told(merge);
    private const string MergeOff = "Automatic merging is off, so this stays on its branch.";
    private static string Told(BranchMerge merge) => merge.Reason.Length == 0 ? "" : Localization.Localizer.T(merge.Reason, [.. merge.Parts]);

    /// <summary>
    /// The user wants this merged: whatever the task said, but never without the check that the project has. Null when it goes on, and otherwise why not.
    /// </summary>
    /// <param name="looked">The user clicked it below the reason. An agent cannot say that a changed or missing check is fine.</param>
    public async Task<string?> ReleaseMergeAsync(string id, bool looked = false, CancellationToken token = default)
    {
        if (_merges.Find(id) is not { } merge) return "Skyreach does not know this work.";
        if (!IsAuto(merge)) return "Automatic merging is off.";
        var check = merge is { State: MergeState.Blocked, Need: MergeNeed.Script or MergeNeed.Command };
        if (check && !looked) return merge.Text;
        if (merge.State is MergeState.Landing or MergeState.Merged) return null;
        lock (_gate)
            if (IsUsed(merge.Top)) return _merges.Update(id, m => m with { Hold = null }) == null ? NotSaved : null;
        var tip = await RepoWorktrees.GitAsync(merge.ProjectTop, token, "rev-parse", "refs/heads/" + merge.Branch);
        // A failed check runs again, because the user may know why it failed.
        if (tip.Code != 0 || _merges.Update(id, m => m with { Hold = null, Reviewed = check ? merge.Commit : m.Reviewed, Accepted = tip.Output.Trim(), Passed = "", On = "", Candidate = "" }) == null) return NotSaved;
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
            : new($"Skyreach merges the commits on {found.Branch} into the local {found.Target} as soon as nobody works on them and the project's check has passed. verify and conflicts have no effect here. task_status shows how far it is. Tell the user in one sentence, then end your turn.");
    }

    /// <summary>What the list of tasks shows about merges: what goes on, what needs the user, and for a while what is done.</summary>
    private IEnumerable<AgentTaskView> MergeRows()
    {
        foreach (var merge in _merges.All)
        {
            if (merge.Dismissed || merge.State is MergeState.Working or MergeState.Nothing || !IsAuto(merge)) continue;
            if (merge.State == MergeState.Merged && !(DateTime.UtcNow - merge.Merged < MergedShown)) continue;
            string? blocker = null;
            lock (_folderTickets) if (_folderTickets.TryGetValue(merge.Id, out var ticket)) blocker = ticket.Blocker?.Label;
            var needs = merge.NeedsUser;
            yield return new(MergePrefix + merge.Id, "", "Skyreach", "", merge.Branch, Path.GetFileName(merge.Project), Localization.Localizer.T("Merge: {0}", merge.Label),
                merge.State == MergeState.Merged ? AgentTaskStage.Completed : needs ? AgentTaskStage.Unresolved : blocker != null ? AgentTaskStage.WaitsForTask
                    : merge.State is MergeState.Checking or MergeState.Landing ? AgentTaskStage.Working : AgentTaskStage.Queued,
                "", "", blocker ?? "", merge.Changed, merge.State == MergeState.Merged || needs ? merge.Merged ?? merge.Changed : null, false, false, false, [])
            {
                Here = true, NeverSent = true, Attention = needs ? Told(merge) : "",
                Work = needs ? new("user", 0, [new(1, "user", Told(merge))], null) : null,
                Step = merge.State == MergeState.Checking ? new(Localization.Localizer.T("verifying"), merge.Changed) : null
            };
        }
    }

    private AgentTaskContent? ReadMerge(string id) => !id.StartsWith(MergePrefix, StringComparison.Ordinal) || _merges.Find(id[MergePrefix.Length..]) is not { } merge ? null
        : new("", string.Join("\n\n", new[]
        {
            Explain(merge), $"`{merge.Branch}` → `{merge.Target}`" + (merge.Commit.Length > 0 ? $" · `{merge.Commit[..7]}`" : "") + (merge is { State: MergeState.Merged, Candidate.Length: > 0 } ? $" · `{merge.Candidate[..7]}`" : ""),
            merge.Output.Length > 0 ? "```\n" + merge.Output.Replace("```", "'''") + "\n```" : ""
        }.Where(t => t.Length > 0)), merge.State == MergeState.Merged || merge.NeedsUser, false) { Folder = merge.Project };

    private object[]? MergeStatus() => _merges.All.Where(m => m.State is not (MergeState.Working or MergeState.Nothing) && (m.State != MergeState.Merged || DateTime.UtcNow - m.Merged < MergedShown))
        .OrderByDescending(m => m.NeedsUser).ThenByDescending(m => m.Changed).Take(10).Select(object (m) => new
        {
            id = m.Id, task = m.Label, branch = m.Branch, into = m.Target, state = m.State.ToString().ToLowerInvariant(), needs = m.Need == MergeNeed.None ? null : m.Need.ToString().ToLowerInvariant(),
            reason = Optional(IsAuto(m) || m.State == MergeState.Merged ? m.Text : MergeOff), commit = Optional(m.Commit), merge_commit = m.State == MergeState.Merged ? Optional(m.Candidate) : null
        }).ToArray() is { Length: > 0 } rows ? rows : null;
}

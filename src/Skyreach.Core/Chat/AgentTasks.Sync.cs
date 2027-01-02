using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>
/// Before new development starts from a project's main branch, Skyreach itself brings that branch up to its upstream. When both have commits of their own or uncommitted files are
/// in the way, the task starts once all the same, and its own agent solves that first, in the same turn. Anything else, such as no connection, another chat in the checkout or an
/// unfinished Git operation, keeps the task from starting, and its report says why.
/// </summary>
public sealed partial class AgentTasks
{
    internal const string SyncHold = "Skyreach did not start this task, because the project's main branch could not be brought up to date.";
    internal const string SyncOpen = "The task ended, but Skyreach could not confirm that the project's main branch was brought up to date safely.";
    private const string SyncNext = "Nothing was merged, reset, stashed or pushed, and Skyreach does not try again by itself. Solve this first and then continue this task. "
        + "If that needs a task in this project, send it with repairs and the id of this one, so that it can start as things are.";

    private static bool WasHeld(string? problem) => problem?.Contains(SyncHold, StringComparison.Ordinal) == true;

    /// <summary>
    /// Only new development from the main branch. Work that has begun keeps the state that it began with. What a schedule starts, such as a daily review, stays as the user set it up.
    /// </summary>
    private static bool NeedsSync(AgentTask task) => task is { Read: false, Scheduled: null, Reached: false, ResumeDelivered: false };

    /// <summary>Call it inside the repository's gate. It throws when the task must not start from what is there.</summary>
    /// <param name="holds">The task has the checkout for itself, so its files may change.</param>
    /// <param name="apart">The task is to get a worktree of its own.</param>
    private async Task<RepoWorktrees.BaseSync> SyncBaseAsync(AgentTask task, string common, string top, bool holds, bool apart, CancellationToken token)
    {
        task.SyncNote = "";
        if (!NeedsSync(task)) return new();
        task.Sync = null;
        var branch = await RepoWorktrees.BranchAsync(top, token);
        if (branch.Length == 0 || !await RepoWorktrees.IsMainAsync(top, branch, token)) return new();
        RepoWorktrees.BaseSync sync;
        try { sync = await RepoWorktrees.SyncAsync(common, top, branch, holds ? () => UserOfAsync(task, top, token) : null, LandingFiles, token); }
        catch (AgentError error) { sync = new(Problem: $"{branch} in {top} could not be compared with its upstream. {CheckOutput.Hide(error.Message)}"); }
        if (sync.Problem.Length == 0) return sync;

        bool goes;
        lock (_gate) goes = RepairsSync(task) || sync.LocalChanges && Before(task).Any(t => t.Delivery != Delivery.NotSent && t.Ended != "completed" && t.Sync == null);
        if (!goes && sync.Work is { } work) return await HandSyncAsync(task, sync, work, top, holds, apart, token);
        Log.Warning($"The main branch is not up to date for task {task.Id}, starts={goes}. {sync.Problem}");
        if (!goes) throw new AgentError($"{SyncHold} {sync.Problem} {SyncNext}");
        // It is the one that solves this, or its own unfinished work is what stands in the way.
        task.SyncNote = $"Skyreach could not bring the main branch up to date before this task, which was sent to repair that or to go on with unfinished work: {sync.Problem} "
            + "Keep that in mind, and do not overwrite, reset or push anything for it unless the message says so.\n\n";
        return new();
    }

    /// <summary>The task's own agent solves it before the task. It gets that with its message, so nothing is sent twice.</summary>
    private async Task<RepoWorktrees.BaseSync> HandSyncAsync(AgentTask task, RepoWorktrees.BaseSync sync, SyncWork work, string top, bool holds, bool apart, CancellationToken token)
    {
        lock (_gate)
        {
            // Nobody else tries what one agent could not solve, until the user lets the queue go on or something has changed.
            var mine = Targets(task).ToHashSet();
            if (_tasks.LastOrDefault(t => t != task && LeftUnsynced(t) && !t.Dismissed && t.Development?.Released != true && !mine.Contains(t.Id) && t.Sync!.IsSame(work)) is { } tried)
                throw new AgentError($"{SyncHold} {sync.Problem} Task {tried.Id} (\"{tried.Label}\") could not solve this: {PauseReason(tried)} Continue that task when this is decided.");
            // One that solves it in the checkout now.
            if (apart && !holds && _tasks.Any(t => t != task && t is { Ended: null, Sync: not null, Place: { IsOwn: false } at } && at.Top.Equals(top, StringComparison.OrdinalIgnoreCase)))
                return new(NeedsCheckout: true);
        }
        if (apart && !(_merges.IsAuto(top) && await BranchMerges.TargetAsync(top, token) == work.Branch))
        {
            // Such a worktree comes back as uncommitted changes, which would mix the upstream's commits with the task.
            if (task.HoldMerge || task.Development?.Isolated == true)
                throw new AgentError($"{SyncHold} {sync.Problem} A separate worktree cannot solve this while Skyreach does not merge by itself. Run this task in the project's folder or solve it there first.");
            return new(InFolder: true);
        }
        if (!apart)
            try { work = work with { Backup = (await RepoWorktrees.SnapshotAsync(top, "sync/" + task.Id, token)).Commit }; }
            catch (AgentError error) { throw new AgentError($"{SyncHold} {sync.Problem} Skyreach could not keep a copy of the checkout first. {CheckOutput.Hide(error.Message)} {SyncNext}"); }
        task.Sync = work;
        Log.Info($"Task {task.Id} brings {work.Branch} up to date first ahead={work.Ahead} behind={work.Behind} files={work.Files.Length} worktree={apart}");
        return new(Work: work);
    }

    /// <summary>What the agent does before the task itself, for its first message.</summary>
    private static string SyncFirst(AgentTask task)
    {
        if (task.Sync is not { } sync) return "";
        var own = task.Place is { IsOwn: true };
        var diverged = sync.Ahead > 0;
        List<string> facts =
        [
            $"Project checkout: {sync.Top}, branch {sync.Branch}, at {sync.Ours}.",
            $"Upstream: {sync.Upstream} at {sync.Theirs}, already fetched as {sync.Ref}. Commits only local: {sync.Ahead}, only upstream: {sync.Behind}."
        ];
        if (sync.Commits.Length > 0) facts.Add($"Only local: {string.Join("; ", sync.Commits)}{(sync.Ahead > sync.Commits.Length ? "; and more" : "")}.");
        if (sync.Files.Length > 0) facts.Add($"Uncommitted files in the project checkout: {BranchMerges.List(sync.Files)}. " + (sync.Clash.Length > 0 ? $"Upstream changes these too: {BranchMerges.List(sync.Clash)}." : "Upstream changes none of them."));
        if (own) facts.Add($"You work in the separate worktree {task.Place!.Top} on branch {task.Place.Branch}, which began at {sync.Ours}.");
        if (sync.Backup.Length > 0) facts.Add($"Copy of the checkout before you, with its uncommitted and new files: commit {sync.Backup}. Keep it.");
        var merge = diverged ? $"git merge --no-edit {sync.Theirs}" : $"git merge --ff-only {sync.Theirs}";
        var how = own
            ? $"Run `{merge}` in your worktree. This one merge is allowed, whatever is said below about merging. Leave the project checkout and its uncommitted files alone: Skyreach updates it when it merges your branch."
            : $"Run `{merge}` in the checkout. Git keeps uncommitted files that the merge does not touch. " + (sync.Files.Length > 0
                ? "Only if it refuses because of uncommitted files, set exactly those aside with `git stash push -u -- <files>`, merge, and apply that stash again with its index. Drop that one stash only after you have seen that every change is back. "
                  + "They belong to the user: they stay uncommitted, and you never commit or discard them for this."
                : "");
        return $"""
            Before the task itself, bring the latest {sync.Upstream} into {(own ? "your branch" : "the project's " + sync.Branch)}. Skyreach could not do that safely by itself. Do both in this turn, in this order.
            - {string.Join("\n- ", facts)}
            1. Check these facts first. If they no longer hold, treat that as unclear. If {sync.Theirs[..10]} is already in the branch, only do step 3.
            2. {how.TrimEnd()} Resolve a conflict only when the code and the history make clear what both sides want, and keep both.
            3. Verify: `git merge-base --is-ancestor {sync.Theirs} HEAD` and `git merge-base --is-ancestor {sync.Ours} HEAD` both succeed, no merge or conflict is open, and every uncommitted change is still there. After a conflict, also run the focused check for it.
            4. Only then do the task, once. Say in your answer how you brought both together.
            If this is unclear, two changes contradict each other, a permission is refused or the task forbids such a commit: take back only your own step, such as with `git merge --abort`, and restore what you set aside. Do not begin the task. End with attention and name the commits, the files and the decision that is needed.
            This allows nothing beyond it. Never reset, rebase, force, clean, discard, drop commits, push or publish for it. The task keeps its scope, permissions and approvals.


            """;
    }

    /// <summary>It ended without bringing the main branch up to date, so nobody else starts from there.</summary>
    private static bool LeftUnsynced(AgentTask task) => task is { Ended: not null, Sync.Open: true };

    /// <summary>What the work that this one goes on with left open in the same worktree.</summary>
    private SyncWork? LeftSync(AgentTask task)
    {
        lock (_gate) return Before(task).FirstOrDefault() is { } prior && LeftUnsynced(prior) ? prior.Sync! with { Open = false } : null;
    }

    /// <summary>Looks at the branch and the files itself, whatever the agent says. Null when both sides are in it and nothing that was uncommitted is lost, and otherwise what is wrong.</summary>
    private async Task<string?> UnsyncedAsync(AgentTask task, RelayResult result)
    {
        if (task is not { Sync: { } sync, Place: { } place } || !result.Sent && !result.Unsure) return null;
        var top = place.IsOwn ? place.Top : sync.Top;
        var kept = sync.Backup.Length > 0 ? $" The checkout as it was before is in commit {sync.Backup}." : "";
        try
        {
            var head = place.IsOwn ? "HEAD" : "refs/heads/" + sync.Branch;
            if (BranchMerges.UnfinishedIn((await RepoWorktrees.MustAsync(top, _shutdown.Token, "rev-parse", "--absolute-git-dir")).Trim()) is { } open) return $"A Git operation is not finished in {top} ({open}).{kept}";
            if (!await BranchMerges.HasAsync(top, sync.Ours, head, _shutdown.Token)) return $"The local commit {sync.Ours[..10]} is no longer in the branch in {top}.{kept}";
            if (!await BranchMerges.HasAsync(top, sync.Theirs, head, _shutdown.Token)) return $"{sync.Upstream} at {sync.Theirs[..10]} is not in the branch in {top}.{kept}";
            return !place.IsOwn && await LostAsync(sync, _shutdown.Token) is { Count: > 0 } lost ? $"These files had uncommitted changes that are in neither {top} nor a new commit: {BranchMerges.List(lost)}.{kept}" : null;
        }
        catch (Exception error) when (error is AgentError or IOException or OperationCanceledException or ObjectDisposedException or System.ComponentModel.Win32Exception) { return $"Skyreach could not check {top}.{kept}"; }
    }

    /// <summary>What was not committed before, is no longer there, and was not committed since either. The task itself may have changed or committed it.</summary>
    private static async Task<List<string>> LostAsync(SyncWork sync, CancellationToken token)
    {
        if (sync.Files.Length == 0 || sync.Backup.Length == 0) return [];
        var still = (await BranchMerges.DirtyAsync(sync.Top, token)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        still.UnionWith((await RepoWorktrees.MustAsync(sync.Top, token, "log", "--no-merges", "--no-renames", "--name-only", "--format=", "-z", "HEAD", "--not", sync.Ours, sync.Theirs, "--"))
            .Split(['\0', '\n'], StringSplitOptions.RemoveEmptyEntries));
        List<string> lost = [];
        foreach (var file in sync.Files.Where(f => !still.Contains(f)))
        {
            // The upstream can have the same change, and a file can be ignored by now.
            var before = await RepoWorktrees.GitAsync(sync.Top, token, "rev-parse", "-q", "--verify", $"{sync.Backup}:{file}") is (0, var old, _) ? old.Trim() : "";
            var now = !File.Exists(Path.Combine(sync.Top, file)) ? "" : (await RepoWorktrees.MustAsync(sync.Top, token, "hash-object", "--", file)).Trim();
            if (now != before) lost.Add(file);
        }
        return lost;
    }

    /// <summary>Call it inside the lock, once it is known how the task ended.</summary>
    private static void LeaveSync(AgentTask task, string? unsynced)
    {
        if (task.Sync is not { } sync) return;
        // The message never arrived, so nobody has tried it.
        if (task.Delivery == Delivery.NotSent) task.Sync = null;
        // The user stopped it. The next one may try.
        else if (unsynced != null && task.Ended != "stopped")
        {
            task.Sync = sync with { Open = true };
            if (task is { Ended: "completed", Attention: null }) (task.Ended, task.Problem, task.Done) = (Unverified, $"{SyncOpen} {unsynced}", false);
        }
    }

    /// <summary>Somebody who still needs the files of a checkout as they are, although the queue has given it to this task.</summary>
    private async Task<string?> UserOfAsync(AgentTask task, string top, CancellationToken token)
    {
        if (HeldWriter(top, task) is { } held) return $"Task {held.Id} (\"{held.Label}\") has unfinished work there and waits for its usage limit.";
        return await OutsiderAsync(top, token) is { } outsider ? $"Another chat uses this checkout: {outsider}." : null;
    }

    /// <summary>A writer waiting for its usage limit or resuming after it. Merges also respect paused writers.</summary>
    private AgentTask? HeldWriter(string top, AgentTask? except = null)
    {
        lock (_gate)
            return _tasks.FirstOrDefault(t => t != except && t is { Read: false, Followed: false, Place: { IsOwn: false } at } && (t.Ended == null && (t.ResumeAt != null || t.ResumeCount > 0 && t.Turn == null) || except == null && Paused(t))
                && at.Top.Equals(top, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>It was sent to solve what held another task up. A new try of that one is no repair. Call it inside the lock.</summary>
    private bool RepairsSync(AgentTask task)
    {
        var open = new Queue<AgentTask>([task]);
        HashSet<string> seen = [];
        while (open.TryDequeue(out var next))
            foreach (var part in Before(next).Prepend(next))
            {
                if (part.Repairs.Length == 0 || !seen.Add(part.Repairs) || _tasks.FirstOrDefault(t => t.Id == part.Repairs) is not { } target) continue;
                if (WasHeld(target.Problem) || LeftUnsynced(target)) return true;
                open.Enqueue(target);
            }
        return false;
    }
}

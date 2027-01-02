using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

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
    private static bool NeedsSync(AgentTask task) => task is { Read: false, Scheduled: null, Reached: false, ResumeDelivered: false, LimitChange: null };

    /// <summary>Call it inside the repository's gate. It throws when the task must not start from what is there.</summary>
    /// <param name="holds">The task has the checkout for itself, so its files may change.</param>
    private async Task<RepoWorktrees.BaseSync> SyncBaseAsync(AgentTask task, string common, string top, bool holds, CancellationToken token)
    {
        if (!NeedsSync(task) || task.SyncNote.Length > 0) return new();
        task.Sync = null;
        var branch = await RepoWorktrees.BranchAsync(top, token);
        if (branch.Length == 0 || !await RepoWorktrees.IsMainAsync(top, branch, token)) return new();
        RepoWorktrees.BaseSync sync;
        try { sync = await RepoWorktrees.SyncAsync(common, top, branch, holds ? () => UserOfAsync(task, top, token) : null, token); }
        catch (AgentError error) { sync = new(Problem: $"{branch} in {top} could not be compared with its upstream. {CheckOutput.Hide(error.Message)}"); }
        // A fetch, hook or failed update can have changed the checkout.
        // A worktree only needs a clean one while its main branch has to move first.
        if (!StartsElsewhere(task) || sync.NeedsCheckout || sync.Problem.Length > 0) await RequireCleanAsync(task, top, token);
        if (sync.Problem.Length > 0) throw new AgentError($"{SyncHold} {sync.Problem} {SyncNext}");
        return sync;
    }

    // Keep checking already delivered sync work from earlier versions on rejoin.
    /// <summary>It ended without bringing the main branch up to date, so nobody else starts from there.</summary>
    private static bool LeftUnsynced(AgentTask task) => task is { Ended: not null, Sync.Open: true };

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

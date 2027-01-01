using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>
/// Before new development starts from a project's main branch, Skyreach itself brings that branch up to its upstream. No agent is asked for it. Only when that is not safely
/// possible, the task does not start, and its report says why.
/// </summary>
public sealed partial class AgentTasks
{
    internal const string SyncHold = "Skyreach did not start this task, because the project's main branch could not be brought up to date.";
    private const string SyncNext = "Nothing was merged, reset, stashed or pushed, and Skyreach does not try again by itself. Solve this first and then continue this task. "
        + "If that needs a task in this project, send it with repairs and the id of this one, so that it can start as things are.";

    private static bool WasHeld(string? problem) => problem?.Contains(SyncHold, StringComparison.Ordinal) == true;

    /// <summary>
    /// Only new development from the main branch. Work that has begun keeps the state that it began with. What a schedule starts, such as a daily review, stays as the user set it up.
    /// </summary>
    private static bool NeedsSync(AgentTask task) => task is { Read: false, Scheduled: null, Reached: false, ResumeDelivered: false };

    /// <summary>Call it inside the repository's gate. It throws when the task must not start from what is there.</summary>
    /// <param name="holds">The task has the checkout for itself, so its files may change.</param>
    private async Task<RepoWorktrees.BaseSync> SyncBaseAsync(AgentTask task, string common, string top, bool holds, CancellationToken token)
    {
        task.SyncNote = "";
        if (!NeedsSync(task)) return new();
        var branch = await RepoWorktrees.BranchAsync(top, token);
        if (branch.Length == 0 || !await RepoWorktrees.IsMainAsync(top, branch, token)) return new();
        RepoWorktrees.BaseSync sync;
        try { sync = await RepoWorktrees.SyncAsync(common, top, branch, holds ? () => UserOfAsync(task, top, token) : null, token); }
        catch (AgentError error) { sync = new(Problem: $"{branch} in {top} could not be compared with its upstream. {CheckOutput.Hide(error.Message)}"); }
        if (sync.Problem.Length == 0) return sync;

        bool goes;
        lock (_gate) goes = RepairsSync(task) || sync.LocalChanges && Before(task).Any(t => t.Delivery != Delivery.NotSent && t.Ended != "completed");
        Log.Warning($"The main branch is not up to date for task {task.Id}, starts={goes}. {sync.Problem}");
        if (!goes) throw new AgentError($"{SyncHold} {sync.Problem} {SyncNext}");
        // It is the one that solves this, or its own unfinished work is what stands in the way.
        task.SyncNote = $"Skyreach could not bring the main branch up to date before this task, which was sent to repair that or to go on with unfinished work: {sync.Problem} "
            + "Keep that in mind, and do not overwrite, reset or push anything for it unless the message says so.\n\n";
        return new();
    }

    /// <summary>Somebody who still needs the files of a checkout as they are, although the queue has given it to this task.</summary>
    private async Task<string?> UserOfAsync(AgentTask task, string top, CancellationToken token)
    {
        if (HeldWriter(top, task) is { } held) return $"Task {held.Id} (\"{held.Label}\") has unfinished work there and waits for its usage limit.";
        return await OutsiderAsync(top, token) is { } outsider ? $"Another chat uses this checkout: {outsider}." : null;
    }

    /// <summary>A writer that waits for its usage limit, or is about to go on after it. It still owns the folder with its half-done work.</summary>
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
                if (WasHeld(target.Problem)) return true;
                open.Enqueue(target);
            }
        return false;
    }
}

using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>
/// A task that only reads works in a copy of the last commit. So it needs no clean checkout, takes no place in the queue of edits and runs beside any number of others.
/// What looks at the project as it is now keeps its folder: repairs, tasks on the desktop, older chats there, and those that were given the files of another task.
/// </summary>
public sealed partial class AgentTasks
{
    private static bool MayReadCopy(AgentTask task) => task is { Read: true, Followed: false, Pc: false, Repairs: "", Integrates: "" } && !IsOwn(task.Folder)
        && (task.Chat.Length == 0 || task.Place is { Snapshot: true });

    /// <summary>It starts in a place of its own, so what is not committed in the project's checkout does not matter to it.</summary>
    private static bool StartsElsewhere(AgentTask task) => MayReadCopy(task) || task.Development is { Isolated: true } || task.Place is { IsOwn: true };

    /// <summary>Where earlier work of this task or the work that it builds on is. Nobody builds on a copy that was only read. Call it inside the lock.</summary>
    private WorkPlace? Inherited(AgentTask task)
    {
        return Before(task).Select(t => Kept(t)).FirstOrDefault(p => p != null) ?? Kept(task.Handed) ?? Kept(_tasks.FirstOrDefault(t => t.Id == task.Shares && task.Shares.Length > 0));

        static WorkPlace? Kept(AgentTask? other) => other?.Place is { Snapshot: false } place ? place : null;
    }

    /// <summary>The ticket of a task that reads a copy, which it has then. Null for one that reads the project's folder or the worktree of another task.</summary>
    private async Task<IDisposable?> TakeCopyAsync(AgentTask task, CancellationToken token)
    {
        if (!MayReadCopy(task) || !Directory.Exists(task.Folder)) return null;
        var repo = await RepoWorktrees.FindAsync(task.Folder, token);
        // Once it has begun, it goes on with the state that it began with.
        var begun = task.Reached || task.ResumeDelivered || task.LimitChange != null;
        if (task.Place is not { Snapshot: true } && begun || !task.HasCopy && !begun && !await ReadsCopyAsync(task, repo, token)) return null;
        if (repo is not { HasCommits: true }) throw new AgentError("The project repository is missing.");

        var gate = _worktrees.CopyGate(repo.Common);
        await gate.WaitAsync(token);
        try
        {
            var at = task.Place is { Snapshot: true } place ? place : null;
            if (at != null && _worktrees.CopyAt(at.Top) is { Removing: false } copy && Directory.Exists(copy.Top))
            {
                bool shared;
                lock (_gate) shared = _tasks.Any(t => t != task && t is { Ended: null, IsDraft: false } && (t.HasCopy || t.Reached || t.ResumeDelivered) && IsAt(t, copy.Top));
                if (!begun && !shared)
                {
                    if (await _worktrees.CopyProblemAsync(copy, token) is { } problem) throw new AgentError($"The separate copy of this chat is no longer as Skyreach made it. {problem} Nothing was sent, and nothing there was removed. Look at it first, or ask in a new chat.");
                    if (!task.HasCopy) await _worktrees.MoveCopyAsync(copy, (await RepoWorktrees.MustAsync(repo.Top, token, "rev-parse", "HEAD")).Trim(), token);
                }
            }
            else
            {
                if (at != null && _worktrees.CopyAt(at.Top) is { Removing: true } half && !await _worktrees.RemoveCopyAsync(half, token))
                    throw new AgentError($"A program still uses {at.Top}, so this chat cannot get a new copy of the project there. Nothing was sent. Try again when it has ended.");
                copy = await _worktrees.CreateCopyAsync(repo, task.Id, task.Folder, at?.Top ?? "", begun ? at!.Base ?? "" : "", token);
            }
            lock (_gate) (task.Place, task.HasCopy) = (copy.Place, true);
        }
        finally { gate.Release(); }
        Save();
        Log.Info($"Task {task.Id} app={task.App} reads a copy of commit {task.Place!.Base![..10]}");
        return await WaitAsync(task, _queue.Enter(task, ClaimsOf(task, task.Place)), token);
    }

    private static bool IsAt(AgentTask task, string top) => task.Place?.Top.Equals(top, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>It throws while the work that this one is about is not committed yet: no copy would have it.</summary>
    private async Task<bool> ReadsCopyAsync(AgentTask task, RepoWorktrees.Repository? repo, CancellationToken token)
    {
        List<AgentTask> writers;
        lock (_gate)
        {
            var shared = task.Shares.Length == 0 ? null : _tasks.FirstOrDefault(t => t.Id == task.Shares);
            var before = new[] { task.Awaited.Length > 0 ? AwaitedBy(task.Awaited) : null, task.Handed, task.ResumesAction }.OfType<AgentTask>().Concat(Before(task)).ToList();
            // The agent of the chat named the task whose files it should see.
            if (shared is { Read: false } && shared.Id != task.Awaited && !before.Contains(shared)) return false;
            if (task.Chat.Length == 0 && Inherited(task) is { IsOwn: true }) return false;
            writers = before.Append(shared).OfType<AgentTask>().Distinct().Where(t => t is { Read: false, Followed: false } && t.Delivery != Delivery.NotSent).ToList();
        }
        if (repo is not { HasCommits: true } || !await RepoWorktrees.HasFolderAsync(repo, task.Folder, token)) return false;
        foreach (var writer in writers)
            if ((await LeftAsync(writer, token)).Files is not { Count: 0 })
            {
                await RequireCleanAsync(task, repo.Top, token);
                break;
            }
        return true;
    }

    /// <summary>
    /// Work that changes files goes on from a chat that only read a copy. Its agent cannot leave that folder, so the work gets a new session in the project, which
    /// learns what the chat before found out.
    /// </summary>
    private async Task LeaveCopyAsync(AgentTask task, CancellationToken token)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (task is not { Read: false, Followed: false, Place.Snapshot: true, Reached: false, ResumeDelivered: false }) return;
                if (!_tasks.TakeWhile(t => t != task).Any(t => t is { Ended: null, IsDraft: false, After: null } && t.Chat.Length > 0 && t.Chat == task.Chat))
                {
                    if (task.Chat.Length > 0) task.Left ??= new(task.App, task.Chat, task.Title);
                    (task.Chat, task.Place, task.NewSession, task.Now) = ("", null, true, true);
                    Log.Info($"Task {task.Id} changes files, so it starts a new session in the project");
                    break;
                }
                // It was sent to wait for what runs in that chat.
                task.Delivery = Delivery.Queued;
                changed = _developmentChanged.Task;
            }
            try { await changed.WaitAsync(TimeSpan.FromSeconds(3), _clock, token); }
            catch (TimeoutException) { }
        }
        lock (_gate) task.Delivery = Delivery.Sending;
        Save();
        Changed?.Invoke();
    }

    /// <summary>Removes the copy when no task needs it any more. What was changed there stays.</summary>
    private async Task CleanCopyAsync(string top)
    {
        try
        {
            if (_worktrees.CopyAt(top) is not { } copy) return;
            var gate = _worktrees.CopyGate(copy.Repo);
            await gate.WaitAsync(_shutdown.Token);
            try
            {
                lock (_gate) if (_closing || _tasks.Any(t => t.Ended == null && IsAt(t, top))) return;
                await _worktrees.RemoveCopyAsync(copy, _shutdown.Token);
            }
            finally { gate.Release(); }
        }
        catch (Exception error) when (error is AgentError or OperationCanceledException or ObjectDisposedException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            if (!_closing) Log.Warning($"Could not remove the copy of a task ({error.GetType().Name}).");
        }
    }
}

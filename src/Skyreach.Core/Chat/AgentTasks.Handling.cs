using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    internal const string OnlyReport = "This message is a report, not a request from the user. Suggest the change and let the user decide.";
    /// <summary>The task and what it goes on with, the newest first.</summary>
    private static IEnumerable<AgentTask> Chain(AgentTask task)
    {
        for (AgentTask? part = task; part != null; part = part.Earlier ?? part.ResumesAction) yield return part;
    }


    /// <summary>What an ended task means for the ones that wait. It holds back only its own report.</summary>
    private async Task LookAtRestAsync(AgentTask task)
    {
        try
        {
            var (left, _) = await LeftAsync(task, _shutdown.Token);
            lock (_gate)
            {
                Keep(task, left);
                Remember();
                // Give a waiting merge its ticket before waking the next writer.
                PumpMerges();
                WakeDevelopment();
            }
        }
        catch (Exception error) when (error is AgentError or OperationCanceledException or ObjectDisposedException or IOException or System.ComponentModel.Win32Exception) { Log.Warning($"Could not look at what task {task.Id} left ({error.GetType().Name})."); }
        finally
        {
            lock (_gate) task.Settling = false;
            Changed?.Invoke();
        }
    }

    private void Keep(AgentTask task, IReadOnlyList<string>? left)
    {
        if (left == null) Memory.Left.Remove(task.Id);
        else Memory.Left[task.Id] = [.. left];
    }

    /// <summary>Why the queue waits, for the user.</summary>
    private string PauseReason(AgentTask task) => (task.Attention ?? task.Problem ?? "") + (Memory.Left.GetValueOrDefault(task.Id) is { Length: > 0 } left ? " " + Localizer.T("Unfinished changes: {0}", BranchMerges.List(left)) : "");

    /// <summary>The files with changes of this work that are not committed. Null with the reason when nobody can tell them from others.</summary>
    private async Task<(IReadOnlyList<string>? Files, string Why)> LeftAsync(AgentTask task, CancellationToken token)
    {
        // Attempts before this one may have left something too.
        AgentTask? first = null;
        lock (_gate)
            foreach (var part in Chain(task))
            {
                if (part != task && Memory.Left.GetValueOrDefault(part.Id) is { Length: 0 }) break;
                if (part.Delivery != Delivery.NotSent || part.ResumeDelivered) first = part;
            }
        if (first == null) return ([], "");
        if (first.Place is not { } place) return (null, "Skyreach does not know where the task worked.");
        if (place.IsOwn) return ([], "");
        if (place.Plain) return (null, "The project has no Git repository, so nobody can tell what the task left unfinished.");
        try
        {
            var dirty = await BranchMerges.DirtyAsync(place.Top, token);
            if (dirty.Count == 0) return ([], "");
            if (place.Base is not { } start) return (null, "The project has uncommitted changes, and nobody can tell whose they are.");
            string now;
            var gate = _worktrees.Gate(place.Repo);
            await gate.WaitAsync(token);
            try { now = (await RepoWorktrees.SnapshotAsync(place.Top, "left/" + HashOf(place.Top.ToUpperInvariant()), token)).Commit; }
            finally { gate.Release(); }
            var changed = (await RepoWorktrees.MustAsync(place.Top, token, "diff", "--name-only", "-z", "--no-renames", start, now)).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            List<string> left = [];
            foreach (var file in dirty.Where(changed.Contains))
                // The task may have committed only its own part of a file that had other changes before.
                if (left.Count >= 20 || await LinesAsync(start, file) != await LinesAsync(now, file)) left.Add(file);
            return (left, "");
        }
        catch (Exception error) when (error is AgentError or IOException or System.ComponentModel.Win32Exception) { return (null, "Skyreach could not check the project for unfinished changes. " + (error is AgentError ? error.Message : "")); }

        // What was not committed then, without the places, which move.
        async Task<string> LinesAsync(string snapshot, string file)
        {
            var diff = await RepoWorktrees.MustAsync(place.Top, token, "diff", "-U0", "--no-color", "--no-ext-diff", "--no-renames", "--binary", snapshot + "^", snapshot, "--", ":(top,literal)" + file);
            var from = diff.IndexOf("\n@@", StringComparison.Ordinal);
            return from < 0 ? diff : string.Join('\n', diff[from..].Split('\n').Where(l => !l.StartsWith("@@", StringComparison.Ordinal)));
        }
    }

    // Waiting for what was set aside

    /// <summary>The task whose result this one still waits for since that was set aside, or null.</summary>
    private AgentTask? Needed(AgentTask task)
    {
        if (!Pending(task) || !Memory.Needs.TryGetValue(task.Id, out var id)) return null;
        // Unknown ownership is a hold on this row alone. Never silently drop a lost link.
        var needed = Newest(id);
        return needed == null ? task : Verified(needed) ? null : needed;
    }

    /// <summary>The user no longer wants the waiting tasks to wait for this one, or this one to wait. The agent decided that they do.</summary>
    private bool LetGo(string id)
    {
        lock (_gate)
        {
            if (_closing || _denied || _tasks.FirstOrDefault(t => t.Id == id) is not { } task || Paused(task)) return false;
            var waiting = Memory.Needs.Where(n => n.Key == id || Newest(n.Value) == task).ToList();
            if (waiting.Count == 0) return false;
            foreach (var need in waiting) Memory.Needs.Remove(need.Key);
            if (!Remember())
            {
                foreach (var need in waiting) Memory.Needs[need.Key] = need.Value;
                return false;
            }
            // This lets the queue look again.
            Save();
        }
        Changed?.Invoke();
        return true;
    }

    private bool IsNeeded(AgentTask task) => Memory.Needs.Count > 0 && Memory.Needs.Any(n => n.Value == task.Id && _tasks.Any(t => t.Id == n.Key && t.Ended == null));
}

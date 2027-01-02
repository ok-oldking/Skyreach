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
                // When Git cannot tell now, what was found before still holds.
                if (left != null || !Memory.Left.ContainsKey(task.Id)) Keep(task, left);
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

    /// <summary>Why the queue waits, for the user. Open points of work that ended hold nothing, so only the files it left are named then.</summary>
    private string PauseReason(AgentTask task)
    {
        var files = !Memory.Left.TryGetValue(task.Id, out var left) ? LetsGo(task) ? Localizer.T("It is not known which changes it left uncommitted.") : ""
            : left.Length == 0 ? "" : Localizer.T("Unfinished changes: {0}", BranchMerges.List(left));
        return string.Join(" ", new[] { HoldReason(task), files }.Where(t => t.Length > 0));
    }

    /// <summary>What went wrong with an ended task, so that nothing can go on from it, or "".</summary>
    private static string HoldReason(AgentTask task) => task.Ended == null || LetsGo(task) ? "" : task switch
    {
        { Delivery: Delivery.Unconfirmed } => Localizer.T("Delivery not certain"),
        { Problem: { Length: > 0 } problem } when problem != "Stopped" => Localizer.T(problem),
        { Ended: "stopped" } => Localizer.T("Stopped"),
        { Delivery: Delivery.NotSent } => Localizer.T("Not delivered"),
        _ => Localizer.T("Failed")
    };

    /// <summary>Why a task does not start yet because of another one, for the user.</summary>
    private static string WaitReason(AgentTask first) => HoldReason(first) is { Length: > 0 } reason
        ? Localizer.T("“{0}” did not finish: {1}", first.Label, reason) : Localizer.T("Waiting for {0}", first.Label);

    /// <summary>
    /// The files with changes of this work that are not committed. Null with the reason when nobody can tell them from others.
    /// Each attempt only answers for what changed between its own start and end, because others change the same checkout after it.
    /// </summary>
    private async Task<(IReadOnlyList<string>? Files, string Why)> LeftAsync(AgentTask task, CancellationToken token)
    {
        // Attempts before this one may have left something too.
        List<(AgentTask Task, string? End)> parts = [];
        string[]? known;
        lock (_gate)
        {
            known = Memory.Left.GetValueOrDefault(task.Id);
            foreach (var part in Chain(task))
            {
                if (Memory.Left.GetValueOrDefault(part.Id) is { Length: 0 }) break;
                if ((part == task || !part.Read) && (part.Delivery != Delivery.NotSent || part.ResumeDelivered)) parts.Add((part, Memory.Ends.GetValueOrDefault(part.Id)));
            }
        }
        HashSet<string> left = [];
        Dictionary<string, (List<string> Dirty, string Now)> tops = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (part, saved) in parts)
            {
                if (part.Place is not { } place) return (null, "Skyreach does not know where the task worked.");
                if (place.IsOwn || place.Snapshot) continue;
                if (place.Plain) return (null, "The project has no Git repository, so nobody can tell what the task left unfinished.");
                if (!tops.TryGetValue(place.Top, out var top))
                {
                    var dirty = await BranchMerges.DirtyAsync(place.Top, token);
                    tops[place.Top] = top = (dirty, dirty.Count == 0 ? "" : await NowAsync(place));
                }
                if (top.Dirty.Count == 0) continue;
                if (place.Base is not { } start) return (null, "The project has uncommitted changes, and nobody can tell whose they are.");
                var end = saved ?? await NextStartAsync(part, place.Top, token) ?? top.Now;
                if (part == task && saved == null)
                    lock (_gate) Memory.Ends[task.Id] = end;
                var changed = (await RepoWorktrees.MustAsync(place.Top, token, "diff", "--name-only", "-z", "--no-renames", start, end)).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
                foreach (var file in top.Dirty.Where(f => changed.Contains(f) && !left.Contains(f) && known?.Contains(f) != false))
                    if (end == top.Now && left.Count >= 20 || await IsLeftAsync(place.Top, file, start, end, top.Now, token)) left.Add(file);
            }
            return ([.. left.Order(StringComparer.Ordinal)], "");
        }
        catch (Exception error) when (error is AgentError or IOException or System.ComponentModel.Win32Exception) { return (null, "Skyreach could not check the project for unfinished changes. " + (error is AgentError ? error.Message : "")); }

        async Task<string> NowAsync(WorkPlace place)
        {
            var gate = _worktrees.Gate(place.Repo);
            await gate.WaitAsync(token);
            try { return (await RepoWorktrees.SnapshotAsync(place.Top, "left/" + HashOf(place.Top.ToUpperInvariant()), token)).Commit; }
            finally { gate.Release(); }
        }
    }

    /// <summary>The checkout as the next task found it. That bounds the work of one that ended before Skyreach kept such a snapshot itself.</summary>
    private async Task<string?> NextStartAsync(AgentTask task, string top, CancellationToken token)
    {
        if (task.EndedAt is not { } ended) return null;
        string[] starts;
        lock (_gate)
            starts = [.. _tasks.Where(t => t != task && t.Place is { IsOwn: false, Base: not null } at && at.Top.Equals(top, StringComparison.OrdinalIgnoreCase)).Select(t => t.Place!.Base!).Distinct()];
        if (starts.Length == 0) return null;
        // Git keeps whole seconds, and may have removed old ones.
        var from = new DateTimeOffset(ended).ToUnixTimeSeconds();
        return (await RepoWorktrees.MustAsync(top, token, ["log", "--no-walk", "--ignore-missing", "--format=%ct %H", .. starts])).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim().Split(' ')).Where(l => long.Parse(l[0]) >= from).MinBy(l => long.Parse(l[0]))?[1];
    }

    /// <summary>The task changed what was not committed in this file, and some of that is still not committed.</summary>
    private static async Task<bool> IsLeftAsync(string top, string file, string start, string end, string now, CancellationToken token)
    {
        var (before, after) = (await LinesAsync(start), await LinesAsync(end));
        // The task may have committed only its own part of a file that had other changes before.
        if (before.SequenceEqual(after)) return false;
        if (end == now) return true;
        var current = await LinesAsync(now);
        if (current.SequenceEqual(after)) return true;
        // Without lines to compare, such as in a picture, only a commit tells that it is no longer open.
        if (!HasLines(after) || !HasLines(current)) return (await RepoWorktrees.MustAsync(top, token, "diff", "--name-only", "--no-renames", end + "^", now + "^", "--", ":(top,literal)" + file)).Length == 0;
        // Others may have changed more in the same file since then, or the work was committed and the file changed again.
        var own = after.Except(before).ToList();
        if (own.Where(l => l.Any(char.IsLetterOrDigit)).ToList() is { Count: > 0 } telling) own = telling;
        return own.Intersect(current).Any();

        // A diff without hunks keeps its header.
        static bool HasLines(string[] lines) => lines.Length > 0 && !lines[0].StartsWith("diff ", StringComparison.Ordinal);

        // What was not committed then, without the places, which move.
        async Task<string[]> LinesAsync(string snapshot)
        {
            var diff = await RepoWorktrees.MustAsync(top, token, "diff", "-U0", "--no-color", "--no-ext-diff", "--no-renames", "--binary", snapshot + "^", snapshot, "--", ":(top,literal)" + file);
            var from = diff.IndexOf("\n@@", StringComparison.Ordinal);
            return from < 0 ? diff.Split('\n', StringSplitOptions.RemoveEmptyEntries) : [.. diff[(from + 1)..].Split('\n').Where(l => !l.StartsWith("@@", StringComparison.Ordinal))];
        }
    }

    // Waiting for what was set aside

    /// <summary>The task whose result this one still waits for since that was set aside, or null.</summary>
    private AgentTask? Needed(AgentTask task)
    {
        if (!Pending(task) || !Memory.Needs.TryGetValue(task.Id, out var id)) return null;
        // Unknown ownership is a hold on this row alone. Never silently drop a lost link.
        var needed = Newest(id);
        return needed == null ? task : LetsGo(needed) ? null : needed;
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

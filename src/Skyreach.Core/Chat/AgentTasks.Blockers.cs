using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>A queued task that cannot start because of a blocker.</summary>
/// <param name="Direct">It waits for the blocker itself and not only for something behind it.</param>
public sealed record BlockedWork(string Id, string Summary, bool Direct);

/// <summary>What one card keeps from starting after its work has ended without being settled.</summary>
/// <param name="Affected">Each queued task once, those that wait for the card itself first.</param>
/// <param name="Handled">Another task finishes that work now, or is queued to do so.</param>
/// <param name="Reason">What keeps them from starting, such as an error or the files it left. Never only that something is unverified.</param>
public sealed record WorkBlocker(IReadOnlyList<BlockedWork> Affected, bool Handled, string Reason);

/// <summary>
/// Which cards hold up queued work and need somebody. It is worked out from the saved dependencies and takeovers each time and never saved,
/// so nothing of it can outlive its reason. It only looks and never changes the queue.
/// </summary>
public sealed partial class AgentTasks
{
    /// <summary>What a task goes on with, repairs or was handed.</summary>
    private static IEnumerable<string> Links(AgentTask task) => task.Handed is { } handed ? Targets(task).Append(handed.Id) : Targets(task);

    /// <summary>An ended task holds others up only because it did not finish or still owns files, never because something is open.</summary>
    private bool Holds(AgentTask task) => task.ResolvedBy == null && (!LetsGo(task) || Paused(task));

    private static bool Unsettled(AgentTask task) => task.Ended != null && task.ResolvedBy == null && !Verified(task);

    /// <summary>It goes on with work that ended without being settled.</summary>
    private bool Recovers(AgentTask task) => Links(task).ToHashSet() is { Count: > 0 } links && _tasks.Any(t => links.Contains(t.Id) && !t.Dismissed && Unsettled(t));

    /// <summary>The task that answers for this work now, also while it still waits for its turn.</summary>
    private AgentTask Responsible(AgentTask task)
    {
        HashSet<AgentTask> seen = [task];
        while (Unsettled(task) && _tasks.LastOrDefault(t => !seen.Contains(t) && (t.Ended == null ? t is { IsDraft: false, Followed: false, JoinedTo.Length: 0 } : Took(t) && !t.Dismissed)
            && Links(t).Contains(task.Id)) is { } next) seen.Add(task = next);
        return task;
    }

    /// <summary>The card that shows this work, by the same rules as the list.</summary>
    private AgentTask Card(AgentTask task)
    {
        HashSet<AgentTask> seen = [task];
        while (IsShownElsewhere(task) && (Front(task.Id) ?? LaterCheck(task) ?? Continuation(task)) is { } next && seen.Add(next)) task = next;
        return task;
    }

    /// <summary>A later attempt at the same open action, which stands for one that only read.</summary>
    private AgentTask? LaterCheck(AgentTask task) => task is { Read: true, Ended: not null, ResumesAction: { } action }
        && Front(action.Id) is { Dismissed: false } front && front != task ? front : null;

    /// <summary>What keeps a queued task from starting. Taken over means that it waited for the work before somebody took that over.</summary>
    private IEnumerable<(AgentTask Task, bool TakenOver)> HeldBy(AgentTask task)
    {
        // One that just ended and lets it go is about to release it.
        if (task.After is { } after && (Holder(after) ?? _tasks.FirstOrDefault(t => t.Id == after)) is { } first && (first.Ended == null || !LetsGo(first)))
            yield return (first, task.Awaited.Length > 0 && task.Awaited != first.Id && Recovers(first));
        if (!Pending(task) || Blocker(task) is not { } holder) yield break;
        if (Needed(task) == holder) yield return (holder, Recovers(holder));
        // A paused task holds its project once it is known what it left. Everything else in the line is the usual order.
        else if (holder.Ended == null || Paused(holder) && !holder.Settling) yield return (holder, holder.Ended == null && task.Created < holder.Created && Recovers(holder));
    }

    /// <summary>By the ID of the card. Call it inside the lock.</summary>
    private Dictionary<string, WorkBlocker> Blockers()
    {
        Dictionary<AgentTask, (bool Handled, string Reason, List<BlockedWork> Affected)> found = [];
        foreach (var waiting in _tasks.Where(t => t is { Ended: null, IsDraft: false, Followed: false, JoinedTo.Length: 0 } && (t.After != null || Pending(t))))
        {
            Dictionary<AgentTask, (bool Handled, bool Direct, string Reason)> causes = [];
            HashSet<AgentTask> seen = [waiting];
            Look(waiting, true);
            foreach (var (card, (handled, direct, reason)) in causes)
            {
                // The user took it off the list, or it is the waiting task itself.
                if (card == waiting || card.Dismissed || card.Hidden) continue;
                if (!found.TryGetValue(card, out var known)) known = (true, reason, []);
                known.Affected.Add(new(waiting.Id, waiting.Label, direct));
                found[card] = (known.Handled && handled, known.Reason, known.Affected);
            }

            // Only the first cause counts. What merely waits in between is no blocker.
            bool Look(AgentTask task, bool direct)
            {
                var any = false;
                foreach (var (held, takenOver) in HeldBy(task))
                {
                    var now = Responsible(held);
                    if (now == waiting || now.Ended != null && !Holds(now)) continue;
                    var handled = now.Ended == null;
                    if (handled)
                    {
                        if (!seen.Add(now)) continue;
                        if (Look(now, false)) { any = true; continue; }
                        if (now == held && !takenOver) continue;
                    }
                    var card = Card(held);
                    causes[card] = causes.TryGetValue(card, out var known) ? (known.Handled && handled, known.Direct || direct, known.Reason) : (handled, direct, handled ? "" : PauseReason(now));
                    any = true;
                }
                return any;
            }
        }
        return found.ToDictionary(f => f.Key.Id, f => new WorkBlocker([.. f.Value.Affected.OrderByDescending(a => a.Direct)], f.Value.Handled, f.Value.Reason));
    }
}

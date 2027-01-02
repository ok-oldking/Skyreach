using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>A queued task that cannot start because of a blocker.</summary>
/// <param name="Direct">It waits for the blocker itself and not only for something behind it.</param>
public sealed record BlockedWork(string Id, string Summary, bool Direct);

/// <summary>What one card keeps from starting after its work has ended without being settled.</summary>
/// <param name="Affected">Each queued task once, those that wait for the card itself first.</param>
/// <param name="Handled">Another task finishes or checks that work now, or is queued to do so.</param>
/// <param name="CanVerify">The user can have the open points checked again in the same chat.</param>
public sealed record WorkBlocker(IReadOnlyList<BlockedWork> Affected, bool Handled, bool CanVerify);

/// <summary>
/// Which cards hold up queued work and need somebody. It is worked out from the saved dependencies and takeovers each time and never saved,
/// so nothing of it can outlive its reason. It only looks and never changes the queue.
/// </summary>
public sealed partial class AgentTasks
{
    /// <summary>What a task goes on with, repairs or was handed.</summary>
    private static IEnumerable<string> Links(AgentTask task) => task.Handed is { } handed ? Targets(task).Append(handed.Id) : Targets(task);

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
        if (task.After is { } after && (Holder(after) ?? _tasks.FirstOrDefault(t => t.Id == after)) is { } first)
            yield return (first, task.Awaited.Length > 0 && task.Awaited != first.Id && Recovers(first));
        if (!Pending(task) || Blocker(task) is not { } holder) yield break;
        if (Needed(task) == holder) yield return (holder, Recovers(holder));
        // A paused task holds its project once it is known what it left. Everything else in the line is the usual order.
        else if (holder.Ended == null || Paused(holder) && !holder.Settling) yield return (holder, holder.Ended == null && task.Created < holder.Created && Recovers(holder));
    }

    /// <summary>By the ID of the card. Call it inside the lock.</summary>
    private Dictionary<string, WorkBlocker> Blockers()
    {
        Dictionary<AgentTask, (bool Handled, List<BlockedWork> Affected)> found = [];
        foreach (var waiting in _tasks.Where(t => t is { Ended: null, IsDraft: false, Followed: false, JoinedTo.Length: 0 } && (t.After != null || Pending(t))))
        {
            Dictionary<AgentTask, (bool Handled, bool Direct)> causes = [];
            HashSet<AgentTask> seen = [waiting];
            Look(waiting, true);
            foreach (var (card, (handled, direct)) in causes)
            {
                // The user took it off the list, or it is the waiting task itself.
                if (card == waiting || card.Dismissed || card.Hidden) continue;
                if (!found.TryGetValue(card, out var known)) known = (true, []);
                known.Affected.Add(new(waiting.Id, waiting.Label, direct));
                found[card] = (known.Handled && handled, known.Affected);
            }

            // Only the first cause counts. What merely waits in between is no blocker.
            bool Look(AgentTask task, bool direct)
            {
                var any = false;
                foreach (var (held, takenOver) in HeldBy(task))
                {
                    var now = Responsible(held);
                    if (now == waiting || now.Ended != null && !Unsettled(now)) continue;
                    var handled = now.Ended == null;
                    if (handled)
                    {
                        if (!seen.Add(now)) continue;
                        if (Look(now, false)) { any = true; continue; }
                        if (now == held && !takenOver) continue;
                    }
                    var card = Card(held);
                    causes[card] = causes.TryGetValue(card, out var known) ? (known.Handled && handled, known.Direct || direct) : (handled, direct);
                    any = true;
                }
                return any;
            }
        }
        return found.ToDictionary(f => f.Key.Id, f => new WorkBlocker([.. f.Value.Affected.OrderByDescending(a => a.Direct)], f.Value.Handled,
            !f.Value.Handled && VerifyTarget(f.Key) != null));
    }

    /// <summary>The open work behind a card that a check can settle, or null. What only the user can do is no check.</summary>
    private AgentTask? VerifyTarget(AgentTask card)
    {
        if (_closing || _denied || card.Ended == null) return null;
        var open = Owned(card).Tasks.Prepend(card).Where(t => t is { IsOpen: true, Dismissed: false }).ToList();
        if (open.SelectMany(Criteria).Any(c => c.Owner == "user")) return null;
        return open.Where(t => t is { CanGoOn: true, Pc: false, Followed: false, Integrates.Length: 0 } && !_continuing.Contains(t.Id) && !_tasks.Any(n => n.Ended == null && Links(n).Contains(t.Id)))
            .OrderByDescending(NeededByQueue).FirstOrDefault();
    }

    /// <summary>
    /// The user asked to check again what a blocking card left open. That is an ordinary task in the same chat, which reads only and so takes no place in the queue.
    /// Only its verified result settles anything. False when nothing was sent.
    /// </summary>
    public async Task<bool> VerifyBlockerAsync(string id)
    {
        AgentTask? task;
        string message;
        lock (_gate)
        {
            if (Blockers().GetValueOrDefault(id) is not { CanVerify: true } || _tasks.FirstOrDefault(t => t.Id == id) is not { } card || (task = VerifyTarget(card)) == null) return false;
            message = VerifyRequest(task);
            _continuing.Add(task.Id);
        }
        try
        {
            var result = await SendAsync("", task.Chat, "", message, AgentTools.Now, task.Summary, "", task.Id, _shutdown.Token,
                bypassDraft: true, overrides: task.Overrides, work: AgentTools.WorkRead);
            Log.Info($"The user asked to verify blocking task {task.Id} again sent={!result.Error}");
            return !result.Error;
        }
        catch (Exception error) when (error is CodexAppServerException or OperationCanceledException or IOException or AgentError or ClaudeError)
        {
            Log.Warning($"Blocking task {task.Id} could not be verified again ({error.GetType().Name}).");
            return false;
        }
        finally
        {
            lock (_gate) _continuing.Remove(task.Id);
            Changed?.Invoke();
        }
    }

    private static string VerifyRequest(AgentTask task)
    {
        var requirements = (task.Development?.Requests ?? []).Select(r => $"- {r.Id} {HandoverNote.Short(r.Summary, 240)} · Acceptance: {HandoverNote.Short(r.Acceptance, 1000)}");
        var open = Criteria(task).Where(c => c.Text.Length > 0).Select(c => "- " + HandoverNote.Short(c.Text, 1000));
        return HandoverNote.Short($"Verify again what task {task.Id} left open, because queued work waits for it. Only check. Do not change files, start other work or bypass a refusal. "
            + "Check each point individually and give the revision, the configuration, the check and its result. Reuse earlier results only for the same revision and configuration. "
            + "Say done only when every point is verified. Otherwise name what is still open.\n\n"
            + string.Join("\n", open.Prepend("Open:").Concat(requirements.Any() ? requirements.Prepend("Requirements:") : [])), AgentTools.MessageLimit);
    }
}

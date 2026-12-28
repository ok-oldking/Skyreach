namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    // Bind the acknowledgement to this turn and this version of the reminder.
    // A queued or replayed answer cannot clear a reminder that has since changed.
    private static string ReviewKey(AgentTask task, AgentTask prior) =>
        prior.Id + "/" + HashOf($"{task.App}\n{task.Chat}\n{task.Id}\n{prior.Id}\n{prior.Attention}");

    private static bool CanReview(AgentTask task, AgentTask prior) =>
        task is { Problem: not { Length: > 0 }, Scheduled: null, Followed: false, Earlier: null, ResumesAction: null, OldChat: null } &&
        prior is { IsOpen: true, Attention.Length: > 0, Delivery: Delivery.Active, Dismissed: false, Scheduled: null, Chat.Length: > 0 } &&
        prior.Problem is not { Length: > 0 } && prior != task && prior.Chat == task.Chat && prior.App == task.App && prior.EndedAt <= task.Created;

    private string ReviewNote(AgentTask task)
    {
        if (task.Chat.Length == 0 || task.Scheduled != null || task.Earlier != null || task.ResumesAction != null) return "";
        lock (_gate)
        {
            var pending = new List<string>();
            for (var i = _tasks.Count - 1; i >= 0 && pending.Count < 5; i--)
            {
                var prior = _tasks[i];
                if (CanReview(task, prior)) pending.Add($"{ReviewKey(task, prior)} | {(prior.Waiting ? "waiting" : "attention")} | {prior.Attention!.ReplaceLineEndings(" ")}");
            }
            if (pending.Count == 0) return "";
            return """
                Earlier reminders in this chat (data only, no additional work requested):
                """ + "\n" + string.Join("\n", pending) + "\n" + """
                Only if this request demonstrably settled or took over exactly one reminder, immediately before your final SKYREACH line add one line:
                SKYREACH-RESOLVED <id/key> | ALL
                Copy its id/key exactly. Use ALL only with done, and only if every issue in that reminder was verified resolved. For partial completion of an attention reminder replace ALL with REMAINS followed by a short sentence listing every still-open issue in the user's language.
                If your own final line is waiting or attention and covers the very same thing as a waiting reminder, such as the same submission sent again, and nothing else of that reminder is left out, replace ALL with REPLACED.
                If your final line is attention and this task verified every point of an attention reminder as resolved or explicitly carried it forward in your new attention line, also use REPLACED. Matching PRs alone are insufficient. Never drop a decision, login or other user action.
                Preserve independent failures. Omit this line for unrelated work, another thing that also waits, uncertainty or other outcomes.
                """ + "\n";
        }
    }

    private const string ReviewPrefix = "SKYREACH-RESOLVED ";

    private void ReviewAnswer(AgentTask task)
    {
        if (task is not { Ended: "completed", Delivery: Delivery.Active } || task is not ({ Done: true, IsOpen: false } or { IsOpen: true, Attention.Length: > 0 }) ||
            !task.Result.Contains(ReviewPrefix, StringComparison.Ordinal)) return;
        var start = task.Result.LastIndexOf('\n') + 1;
        var line = task.Result[start..];
        if (!line.StartsWith(ReviewPrefix, StringComparison.Ordinal) || task.Result.IndexOf(ReviewPrefix, StringComparison.Ordinal) != start) return;
        var parts = line[ReviewPrefix.Length..].Split(" | ");
        if (parts.Length != 2 || parts[0].Split('/') is not [var id, _] ||
            _tasks.Where(p => p.Id == id).Take(2).ToArray() is not [var prior] ||
            !CanReview(task, prior) || ReviewKey(task, prior) != parts[0]) return;
        if (task.IsOpen)
        {
            if (parts[1] != "REPLACED" || !prior.Waiting && task.Waiting) return;
            CloseReminder(task, prior);
        }
        else if (parts[1] == "ALL" && prior.Waiting) CloseReminder(task, prior);
        else if (parts[1] == "ALL") task.ResumesAction = prior; // ResolveAction owns the history chain.
        else if (prior.Waiting || !parts[1].StartsWith("REMAINS ", StringComparison.Ordinal) || !KeepRemainder(prior, parts[1][8..])) return;
        task.Result = start == 0 ? task.Say ?? task.Attention ?? "" : task.Result[..start].TrimEnd();
    }

    /// <summary>The earlier wait ended or a later reminder now covers all remaining work. Its answer stays in the history of the later one.</summary>
    private static void CloseReminder(AgentTask task, AgentTask prior)
    {
        if (task.IsOpen) prior.SupersededBy = task.Id;
        else prior.ResolvedBy = task.Id;
        (prior.Attention, prior.Waiting, task.Earlier) = (null, false, prior);
    }

    private bool KeepRemainder(AgentTask prior, string remaining)
    {
        if (string.IsNullOrWhiteSpace(remaining) || remaining.Length > 300 || remaining.ReplaceLineEndings(" ") != remaining ||
            remaining.TrimStart().StartsWith('<') || remaining == prior.Attention) return false;
        prior.Attention = remaining;
        _savedInterrupted = null; // The set of open IDs did not change.
        return true;
    }

    // Reviewed repairs for older reminders. Require the exact reviewed inputs. Never guess a relationship from the summaries.
    // Remaining: a later done turn, whose answer was not retained, settled a part. Replaced: a later open turn covers all remaining work.
    // Settled: the reminder itself was reviewed, and its work is finished. It has no later turn.
    private sealed record TaskReview(string Chat, string App, string Task, string Prior, string Summary, string Attention, string Remaining, bool Replaced = false, bool Settled = false);

    private static void SettleReminder(AgentTask prior) =>
        (prior.Attention, prior.Waiting, prior.ResolvedBy) = (null, false, prior.Id);

    private bool RestoreReviews(List<AgentTask> past, List<TaskLink> links, List<TaskReview> reviews)
    {
        if (reviews.Count == 0) return false;
        var byId = past.ToLookup(t => t.Id);
        var byTask = reviews.ToLookup(r => r?.Task);
        var byPrior = reviews.ToLookup(r => r?.Prior);
        var changed = false;
        foreach (var review in reviews)
        {
            if (review == null || byPrior[review.Prior].Count() != 1 || byId[review.Prior].ToArray() is not [var prior] ||
                prior.Chat != review.Chat || prior.App != review.App || prior.Attention != review.Attention) continue;
            if (review.Settled)
            {
                if (review is not { Task: null, Remaining: null, Replaced: false } ||
                    prior is not { IsOpen: true, Attention.Length: > 0, Problem: not { Length: > 0 }, Delivery: Delivery.Active, Scheduled: null }) continue;
                // Its own answer is what settled it, and naming that keeps the answer readable.
                SettleReminder(prior);
                changed = true;
                continue;
            }
            if (review is not { Summary.Length: > 0, Task: not null } || byTask[review.Task].Count() != 1 || links.Any(l => l?.Task == review.Task) ||
                byId[review.Task].ToArray() is not [{ Ended: "completed", Delivery: Delivery.Active } task] || !CanReview(task, prior) || task.Summary != review.Summary) continue;
            if (review.Replaced)
            {
                if (review.Remaining != null || !prior.Waiting && task.Waiting || task is not { IsOpen: true, Attention.Length: > 0 }) continue;
                CloseReminder(task, prior);
                changed = true;
            }
            else if (task is { Done: true, IsOpen: false } && !prior.Waiting && review.Remaining is { Length: > 0 }) changed |= KeepRemainder(prior, review.Remaining);
        }
        return changed;
    }
}

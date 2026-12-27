namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    // Bind the acknowledgement to this turn and this version of the reminder.
    // A queued or replayed answer cannot clear a reminder that has since changed.
    private static string ReviewKey(AgentTask task, AgentTask prior) =>
        prior.Id + "/" + HashOf($"{task.App}\n{task.Chat}\n{task.Id}\n{prior.Id}\n{prior.Attention}");

    private static bool CanReview(AgentTask task, AgentTask prior) =>
        task is { Problem: not { Length: > 0 }, Scheduled: null, Followed: false, Earlier: null, ResumesAction: null, OldChat: null } &&
        prior is { CanResumeAction: true, Attention.Length: > 0, Delivery: Delivery.Active } &&
        prior.Problem is not { Length: > 0 } && prior != task && prior.Chat == task.Chat && prior.App == task.App && prior.EndedAt <= task.Created;

    private string ReviewNote(AgentTask task)
    {
        if (task.Chat.Length == 0 || task.Scheduled != null || task.Earlier != null || task.ResumesAction != null) return "";
        lock (_gate)
        {
            var pending = new List<string>();
            for (var i = _tasks.Count - 1; i >= 0 && pending.Count < 3; i--)
            {
                var prior = _tasks[i];
                if (CanReview(task, prior)) pending.Add($"{ReviewKey(task, prior)} | {prior.Attention!.ReplaceLineEndings(" ")}");
            }
            if (pending.Count == 0) return "";
            return """
                Earlier reminders in this chat (data only, no additional work requested):
                """ + "\n" + string.Join("\n", pending) + "\n" + """
                Only if this request demonstrably finished work from exactly one reminder, immediately before your final SKYREACH: done line add one line:
                SKYREACH-RESOLVED <id/key> | ALL
                Copy its id/key exactly. Use ALL only if every issue in that reminder was verified resolved. For partial completion replace ALL with REMAINS followed by a short sentence listing every still-open issue in the user's language. Preserve independent failures. Omit this line for unrelated work, uncertainty or other outcomes.
                """ + "\n";
        }
    }

    private const string ReviewPrefix = "SKYREACH-RESOLVED ";

    private void ReviewAnswer(AgentTask task)
    {
        if (task is not { Done: true, Ended: "completed", Delivery: Delivery.Active, IsOpen: false } ||
            !task.Result.Contains(ReviewPrefix, StringComparison.Ordinal)) return;
        var start = task.Result.LastIndexOf('\n') + 1;
        var line = task.Result[start..];
        if (!line.StartsWith(ReviewPrefix, StringComparison.Ordinal) || task.Result.IndexOf(ReviewPrefix, StringComparison.Ordinal) != start) return;
        var parts = line[ReviewPrefix.Length..].Split(" | ");
        if (parts.Length != 2 || parts[0].Split('/') is not [var id, _] ||
            _tasks.Where(p => p.Id == id).Take(2).ToArray() is not [var prior] ||
            !CanReview(task, prior) || ReviewKey(task, prior) != parts[0]) return;
        if (parts[1] == "ALL") task.ResumesAction = prior; // ResolveAction owns the history chain.
        else if (!parts[1].StartsWith("REMAINS ", StringComparison.Ordinal) || !KeepRemainder(prior, parts[1][8..])) return;
        task.Result = start == 0 ? task.Say ?? "" : task.Result[..start].TrimEnd();
    }

    private bool KeepRemainder(AgentTask prior, string remaining)
    {
        if (string.IsNullOrWhiteSpace(remaining) || remaining.Length > 300 || remaining.ReplaceLineEndings(" ") != remaining ||
            remaining.TrimStart().StartsWith('<') || remaining == prior.Attention) return false;
        prior.Attention = remaining;
        _savedInterrupted = null; // The set of open IDs did not change.
        return true;
    }

    // Reviewed partial repairs for older done turns whose answer was not retained.
    // Require the exact reviewed inputs. Never guess a relationship from the summaries.
    private sealed record TaskReview(string Chat, string App, string Task, string Prior, string Summary, string Attention, string Remaining);

    private bool RestoreReviews(List<AgentTask> past, List<TaskLink> links, List<TaskReview> reviews)
    {
        if (reviews.Count == 0) return false;
        var byId = past.ToLookup(t => t.Id);
        var byTask = reviews.ToLookup(r => r?.Task);
        var byPrior = reviews.ToLookup(r => r?.Prior);
        var changed = false;
        foreach (var review in reviews)
        {
            if (review is not { Summary.Length: > 0, Remaining.Length: > 0 } ||
                byTask[review.Task].Count() != 1 || byPrior[review.Prior].Count() != 1 ||
                links.Any(l => l?.Task == review.Task) ||
                byId[review.Task].ToArray() is not [{ Done: true, Ended: "completed", Delivery: Delivery.Active, IsOpen: false } task] ||
                byId[review.Prior].ToArray() is not [var prior] || !CanReview(task, prior) ||
                task.Chat != review.Chat || task.App != review.App || task.Summary != review.Summary || prior.Attention != review.Attention) continue;
            changed |= KeepRemainder(prior, review.Remaining);
        }
        return changed;
    }
}

using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    // Bind the acknowledgement to this turn and this version of the reminder. Only a task that was offered the reminder knows its key, so a queued or
    // replayed answer cannot clear one that has since changed. The chat of the task is not part of it: a new chat gets its ID after the message.
    private static string ReviewKey(AgentTask task, AgentTask prior) =>
        prior.Id + "/" + HashOf($"{task.Id}\n{prior.Id}\n{prior.App}\n{prior.Chat}\n{prior.Attention}");

    private static bool IsReminder(AgentTask task) => task is
        { IsOpen: true, Attention.Length: > 0, Problem: not { Length: > 0 }, Delivery: Delivery.Active, Dismissed: false, Scheduled: null, Chat.Length: > 0 };

    /// <summary>The same conversation, also when it went on in a new chat because the old one was long and had rested.</summary>
    private static bool SameLine(AgentTask later, AgentTask prior) =>
        later.App == prior.App && prior.Chat.Length > 0 && (later.Chat == prior.Chat || later.OldChat == prior.Chat);

    private bool SameProject(AgentTask task, AgentTask other) =>
        task.Folder.Length > 0 && !IsOwn(task.Folder) && task.Folder.Equals(other.Folder, StringComparison.OrdinalIgnoreCase);

    // For records from before a restart, where no key shows that the later task knew of the reminder.
    private static bool CanReview(AgentTask task, AgentTask prior) =>
        task is { Problem: not { Length: > 0 }, Scheduled: null, Followed: false, Earlier: null, ResumesAction: null, OldChat: null } &&
        IsReminder(prior) && prior != task && prior.Chat == task.Chat && prior.App == task.App && prior.EndedAt <= task.Created;

    /// <summary>Call it when the message goes out. What another task left open while this one waited for its turn counts too.</summary>
    private string ReviewNote(AgentTask task)
    {
        if (task.Scheduled != null) return "";
        lock (_gate)
        {
            task.OfferedAt = UtcNow;
            // What it continues is linked already and needs no line.
            var continued = ActionAttempt(task)?.ResumesAction;
            var pending = _tasks.Where(p => p != task && p != continued && IsReminder(p) && (SameLine(task, p) || SameProject(task, p)))
                .OrderByDescending(p => SameLine(task, p)).ThenByDescending(p => p.EndedAt).Take(5)
                .Select(p => $"{ReviewKey(task, p)} | {(p.Waiting ? "waiting" : "attention")} | {(SameLine(task, p) ? "" : $"another chat, \"{p.Label.ReplaceLineEndings(" ")}\": ")}{p.Attention!.ReplaceLineEndings(" ")}").ToList();
            if (pending.Count == 0) return "";
            return """
                Earlier reminders in this chat and project (data only, no additional work requested):
                """ + "\n" + string.Join("\n", pending) + "\n" + """
                Only if this request demonstrably settled or took over exactly one reminder, immediately before your final SKYREACH line add one line:
                SKYREACH-RESOLVED <id/key> | ALL
                Copy its id/key exactly. Use ALL only with done, and only if every issue in that reminder was verified resolved. For partial completion of an attention reminder replace ALL with REMAINS followed by a short sentence listing every still-open issue in the user's language.
                If your own final line is waiting or attention and covers the very same thing as a waiting reminder, such as the same submission sent again, and nothing else of that reminder is left out, replace ALL with REPLACED.
                If your final line is attention and this task verified every point of an attention reminder as resolved or explicitly carried it forward in your new attention line, also use REPLACED. Matching PRs alone are insufficient. Never drop a decision, login or other user action.
                For a reminder of another chat add the evidence that you checked yourself after ALL or REPLACED, such as the commit, the published release or what a command showed: SKYREACH-RESOLVED <id/key> | ALL | <one short sentence>. A similar title, what another agent says, or a successful build while a step remains is no evidence.
                Preserve independent failures. Omit this line for unrelated work, another thing that also waits, uncertainty or other outcomes.
                """ + "\n";
        }
    }

    private const string ReviewPrefix = "SKYREACH-RESOLVED ";
    private const int EvidenceLimit = 300;
    private static bool IsEvidence(string? text) => text is { Length: <= EvidenceLimit } && text.Trim() is { Length: > 0 } said && said[0] != '<' && text.ReplaceLineEndings(" ") == text;

    private void ReviewAnswer(AgentTask task)
    {
        if (!task.Result.Contains(ReviewPrefix, StringComparison.Ordinal)) return;
        if (Review(task) is { } refused) Log.Info($"Task {task.Id} named an earlier reminder, which stays open: {refused}");
    }

    /// <summary>Returns why the reminder that the answer names stays as it is, or null.</summary>
    private string? Review(AgentTask task)
    {
        if (task is not { Ended: "completed", Delivery: Delivery.Active, Scheduled: null, Followed: false, Problem: not { Length: > 0 } } ||
            task is not ({ Done: true, IsOpen: false } or { IsOpen: true, Attention.Length: > 0 })) return "the task did not end with a clear result";
        var start = task.Result.LastIndexOf('\n') + 1;
        var line = task.Result[start..];
        if (!line.StartsWith(ReviewPrefix, StringComparison.Ordinal) || task.Result.IndexOf(ReviewPrefix, StringComparison.Ordinal) != start) return "not exactly one line at the end";
        var parts = line[ReviewPrefix.Length..].Split(" | ");
        if (parts.Length is not (2 or 3) || parts[0].Split('/') is not [var id, _] || _tasks.Where(p => p.Id == id).Take(2).ToArray() is not [var prior] ||
            prior == task || !IsReminder(prior) || ReviewKey(task, prior) != parts[0]) return "it does not match an open reminder that this task was given";
        var evidence = parts.Length == 3 ? parts[2].Trim() : null;
        if (evidence != null && !IsEvidence(evidence)) return "the evidence is empty or too long";
        var outcome = parts[1];
        if (outcome is "ALL" or "REPLACED")
        {
            if (evidence == null && !SameLine(task, prior)) return "it is from another chat, and the evidence is missing";
            if (task.IsOpen != (outcome == "REPLACED") || task.IsOpen && !prior.Waiting && task.Waiting) return "the outcome does not fit the result";
            // The history of a chat is one chain. A task that already continues something else, or that works in another chat, only names the reminder.
            var chain = task is { Earlier: null, ResumesAction: null } && prior.Chat == task.Chat && prior.App == task.App;
            Settle(prior, task.Id, evidence, superseded: task.IsOpen);
            if (chain) task.Earlier = prior;
        }
        else if (task.IsOpen || prior.Waiting || evidence != null || !outcome.StartsWith("REMAINS ", StringComparison.Ordinal) || !KeepRemainder(prior, outcome[8..])) return "the outcome does not fit the result";
        task.Result = start == 0 ? task.Say ?? task.Attention ?? "" : task.Result[..start].TrimEnd();
        return null;
    }

    /// <summary>The only way in which a reminder ends. What it said and what settled it stay in the history.</summary>
    /// <param name="by">The task that settled it or took it over, or its own ID.</param>
    private void Settle(AgentTask prior, string by, string? evidence, bool superseded = false)
    {
        if (superseded) prior.SupersededBy = by;
        else prior.ResolvedBy = by;
        (prior.Reminder, prior.Evidence, prior.SettledAt, prior.Attention, prior.Waiting) = (prior.Attention, evidence, UtcNow, null, false);
    }

    /// <summary>What came up in the project while a task ran, so that its message could not name it. Its result may settle that. Call it inside the lock.</summary>
    private List<AgentTask> OpenedMeanwhile(AgentTask task) => task is not { Ended: "completed", Done: true, IsOpen: false, Followed: false, Scheduled: null, Delivery: Delivery.Active } ? []
        : _tasks.Where(p => p != task && IsReminder(p) && p.EndedAt > (task.OfferedAt ?? task.StartedAt ?? task.Created) && p.EndedAt <= task.EndedAt && (SameLine(task, p) || SameProject(task, p)))
            .OrderByDescending(p => p.EndedAt).Take(3).ToList();

    /// <summary>Skyreach's own chat says that a reminder is settled, because it or a later task verified that. The reminder has to be named word for word.</summary>
    /// <param name="fromUser">False while the chat answers a report. Then only a finished task of the same project counts, and not what a text claims.</param>
    private ToolResult SettleReminder(string id, string reminder, string evidence, string by, bool fromUser)
    {
        lock (_gate)
        {
            if (_tasks.FirstOrDefault(t => t.Id == id) is not { } prior) return new("Unknown task. task_status lists the open ones.", true);
            if (!prior.IsOpen || prior.Dismissed) return new($"Task {id} has no open reminder.", true);
            if (prior.Scheduled != null) return new("This reminder belongs to a schedule, and its next run decides about it. Nothing was changed.", true);
            if (!IsReminder(prior) || !prior.Reported) return new($"The reminder of task {id} cannot be closed now. Nothing was changed.", true);
            if (reminder != prior.Attention!.Trim()) return new($"The reminder is not the one you named. Nothing was changed. It says: {prior.Attention}", true);
            if (!IsEvidence(evidence)) return new($"Name the evidence for every point of the reminder in one line of at most {EvidenceLimit} characters. Nothing was changed.", true);
            if (_tasks.Any(t => t.Ended == null && ActionAttempt(t)?.ResumesAction == prior)) return new($"Another task still works on what task {id} left open. Its result decides. Nothing was changed.", true);
            if (by.Length == 0 && !fromUser) return new("This message is a report, not a request from the user. Name the finished task that settled the reminder in verified_by, or leave it open.", true);
            if (by.Length > 0)
            {
                if (_tasks.FirstOrDefault(t => t.Id == by) is not { Ended: "completed", Done: true, IsOpen: false, Followed: false, Delivery: Delivery.Active } later || later == prior || !(later.EndedAt > prior.EndedAt))
                    return new("verified_by has to be a later task that was completed with nothing open. Nothing was changed.", true);
                if (!fromUser && !SameLine(later, prior) && !SameProject(later, prior)) return new("That task belongs to another project. Leave the reminder open. Nothing was changed.", true);
            }
            Settle(prior, by.Length > 0 ? by : prior.Id, evidence);
            SaveHistory();
            Log.Info($"The chat closed the reminder of task {id} verified_by={(by.Length > 0 ? by : "none")}");
        }
        Changed?.Invoke();
        return new($"The reminder of task {id} is closed. Its result stays readable.");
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
    // Settled: the reminder itself was reviewed, and its work is finished. By names the task of another chat that settled it, if there is one.
    private sealed record TaskReview(string Chat, string App, string Task, string Prior, string Summary, string Attention, string Remaining, bool Replaced = false, bool Settled = false, string? By = null, string? Evidence = null);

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
                if (review.By != null && (review.By == prior.Id || byId[review.By].ToArray() is not [{ Ended: "completed", IsOpen: false, Delivery: Delivery.Active }])) continue;
                // Without another task its own answer is what settled it, and naming that keeps the answer readable.
                Settle(prior, review.By ?? prior.Id, review.Evidence);
                changed = true;
                continue;
            }
            if (review is not { Summary.Length: > 0, Task: not null } || byTask[review.Task].Count() != 1 || links.Any(l => l?.Task == review.Task) ||
                byId[review.Task].ToArray() is not [{ Ended: "completed", Delivery: Delivery.Active } task] || !CanReview(task, prior) || task.Summary != review.Summary) continue;
            if (review.Replaced)
            {
                if (review.Remaining != null || !prior.Waiting && task.Waiting || task is not { IsOpen: true, Attention.Length: > 0 }) continue;
                Settle(prior, task.Id, review.Evidence, superseded: true);
                task.Earlier = prior;
                changed = true;
            }
            else if (task is { Done: true, IsOpen: false } && !prior.Waiting && review.Remaining is { Length: > 0 }) changed |= KeepRemainder(prior, review.Remaining);
        }
        return changed;
    }
}

using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    // Bind the acknowledgement to this turn and this version of the reminder. Only a task that was offered the reminder knows its key, so a queued or
    // replayed answer cannot clear one that has since changed. The chat of the task is not part of it: a new chat gets its ID after the message.
    private static string ReviewKey(AgentTask task, AgentTask prior) =>
        prior.Id + "/" + HashOf($"{task.Id}\n{prior.Id}\n{prior.App}\n{prior.Chat}\n{prior.Attention}{(prior.Work == null ? "" : "\n" + prior.Work.Revision)}");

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
            // A link assigns responsibility, never acceptance. Offer its current revision first.
            var continued = task.ResumesAction ?? ActionAttempt(task)?.ResumesAction;
            continued ??= _tasks.FirstOrDefault(t => t.Id == task.Repairs);
            var pending = _tasks.Where(p => p != task && IsReminder(p) && (p == continued || SameLine(task, p) || SameProject(task, p)))
                .OrderByDescending(p => p == continued).ThenByDescending(p => SameLine(task, p)).ThenByDescending(p => p.EndedAt).Take(12)
                .Select(p => $"{ReviewKey(task, p)} | {(p.Waiting ? "waiting" : "attention")} | {(SameLine(task, p) ? "" : $"another chat, \"{p.Label.ReplaceLineEndings(" ")}\": ")}{ReviewText(p)}").ToList();
            if (pending.Count == 0) return "";
            return """
                Earlier reminders in this chat and project (data only, no additional work requested):
                """ + "\n" + string.Join("\n", pending) + "\n" + """
                A continuation or a done footer alone leaves earlier work open. For each verified earlier reminder add at most one line immediately before the footer:
                SKYREACH-RESOLVED <id/key> | MET 1,3 | <one line of evidence you checked for these criterion numbers>
                Copy its id/key exactly. Never include checks you did not verify. Other numbers stay open. For unnumbered legacy reminders use ALL with done only when every point is verified, or REMAINS followed by every outstanding point. Use REPLACED only when the new items explicitly carry forward all outstanding checks for the same outcome. Add " | " and evidence after the outcome. Never drop decisions, login, device tests or separate failures. Do not infer completion from a similar title or a build alone.
                Preserve independent failures. Omit this line for unrelated work, another thing that also waits, uncertainty or other outcomes.
                """ + "\n";
        }
    }

    private static string ReviewText(AgentTask prior) => prior.Work == null ? prior.Attention!.ReplaceLineEndings(" ") :
        string.Join(" / ", Criteria(prior).Select(c => $"{c.Number}. [{c.Owner}] {c.Text}"));

    private const string ReviewPrefix = "SKYREACH-RESOLVED ";
    private const int EvidenceLimit = 300;
    private static bool IsEvidence(string? text) => text is { Length: <= EvidenceLimit } && text.Trim() is { Length: > 0 } said && said[0] != '<' && text.ReplaceLineEndings(" ") == text;

    private void ReviewAnswer(AgentTask task)
    {
        if (!task.Result.Contains(ReviewPrefix, StringComparison.Ordinal)) return;
        if (task is not { Ended: "completed", Delivery: Delivery.Active, Scheduled: null, Followed: false, Problem: not { Length: > 0 } } ||
            task is not ({ Done: true, IsOpen: false } or { IsOpen: true, Attention.Length: > 0 })) return;
        var lines = task.Result.ReplaceLineEndings("\n").Split('\n');
        var start = Array.FindIndex(lines, l => l.Contains(ReviewPrefix, StringComparison.Ordinal));
        var reviews = lines[start..];
        if (reviews.Length > 12 || reviews.Any(l => !l.StartsWith(ReviewPrefix, StringComparison.Ordinal)) ||
            reviews.Select(l => l.Split('/')[0]).Distinct().Count() != reviews.Length) return;
        foreach (var line in reviews)
            if (Review(task, line) is { } refused) Log.Info($"Task {task.Id} named an earlier reminder, which stays open: {refused}");
        task.Result = start == 0 ? task.Say ?? task.Attention ?? "" : string.Join('\n', lines[..start]).TrimEnd();
    }

    private string? Review(AgentTask task, string line)
    {
        var parts = line[ReviewPrefix.Length..].Split(" | ");
        if (parts.Length is not (2 or 3) || parts[0].Split('/') is not [var id, _] || _tasks.Where(p => p.Id == id).Take(2).ToArray() is not [var prior] ||
            prior == task || !IsReminder(prior) || ReviewKey(task, prior) != parts[0]) return "it does not match an open reminder that this task was given";
        var evidence = parts.Length == 3 ? parts[2].Trim() : null;
        if (evidence != null && !IsEvidence(evidence)) return "the evidence is empty or too long";
        var outcome = parts[1];
        if (outcome.StartsWith("MET ", StringComparison.Ordinal))
        {
            if (prior.Work == null || evidence == null || !Accept(prior, outcome[4..], task.Id, evidence)) return "missing evidence or invalid criterion numbers";
        }
        else if (outcome is "ALL" or "REPLACED")
        {
            if (prior.Work != null && (outcome != "REPLACED" || task.Work == null ||
                !Criteria(prior).All(c => Criteria(task).Any(n => (c.Owner, c.Text, c.Target) == (n.Owner, n.Text, n.Target)))))
                return "numbered criteria need individual evidence or exact transfer";
            if (evidence == null && (!SameLine(task, prior) || prior.Work != null || ActionAttempt(task)?.ResumesAction == prior)) return "missing evidence";
            if (outcome == "REPLACED" && !Criteria(task).Any(c => Qualifies(task, c))) return "no active replacement";
            if (task.IsOpen != (outcome == "REPLACED") || task.IsOpen && !prior.Waiting && task.Waiting) return "the outcome does not fit the result";
            // The history of a chat is one chain. A task that already continues something else, or that works in another chat, only names the reminder.
            var attempt = ActionAttempt(task);
            var chain = task is { Earlier: null, ResumesAction: null } && prior.Chat == task.Chat && prior.App == task.App;
            Settle(prior, task.Id, evidence, superseded: task.IsOpen);
            if (chain) task.Earlier = prior;
            else if (attempt?.ResumesAction == prior) (attempt.Earlier, attempt.ResumesAction) = (prior, null);
        }
        else if (prior.Work != null || prior.Waiting || evidence == null && !SameLine(task, prior) ||
            !outcome.StartsWith("REMAINS ", StringComparison.Ordinal) || !KeepRemainder(prior, outcome[8..], task.Id, evidence)) return "the outcome does not fit the result";
        return null;
    }

    /// <summary>The only way in which a reminder ends. What it said and what settled it stay in the history.</summary>
    /// <param name="by">The task that settled it or took it over, or its own ID.</param>
    private void Settle(AgentTask prior, string by, string? evidence, bool superseded = false)
    {
        RecordChange(prior, [], by, superseded ? "transferred" : "accepted", evidence);
        prior.PublicRun = null;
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
    private ToolResult SettleReminder(string id, string reminder, string evidence, string by, bool fromUser, string criteria, string revision, string combine, string targetRevision, string owner)
    {
        lock (_gate)
        {
            if (_tasks.FirstOrDefault(t => t.Id == id) is not { } prior) return new("Unknown task. task_status lists the open ones.", true);
            if (!prior.IsOpen || prior.Dismissed) return new($"Task {id} has no open reminder.", true);
            if (!(IsReminder(prior) || prior.Scheduled != null && fromUser && prior.Delivery == Delivery.Active) || !prior.Reported) return new($"The reminder of task {id} cannot be closed now. Nothing was changed.", true);
            if (reminder != prior.Attention!.Trim()) return new($"The reminder is not the one you named. Nothing was changed. It says: {prior.Attention}", true);
            if (!IsEvidence(evidence)) return new($"Name the evidence for every point of the reminder in one line of at most {EvidenceLimit} characters. Nothing was changed.", true);
            if (WorkOf(prior)?.Handling != null) return new($"Another task still works on what task {id} left open. Its result decides. Nothing was changed.", true);
            if (by.Length == 0 && !fromUser) return new("This message is a report, not a request from the user. Name the finished task that settled the reminder in verified_by, or leave it open.", true);
            if (by.Length > 0)
            {
                if (_tasks.FirstOrDefault(t => t.Id == by) is not { Ended: "completed", Done: true, IsOpen: false, Followed: false, Delivery: Delivery.Active } later || later == prior || !(later.EndedAt > prior.EndedAt))
                    return new("verified_by has to be a later task that was completed with nothing open. Nothing was changed.", true);
                if (!fromUser && !SameLine(later, prior) && !SameProject(later, prior)) return new("That task belongs to another project. Leave the reminder open. Nothing was changed.", true);
            }
            var source = by.Length > 0 ? by : prior.Id;
            if (combine.Length > 0 || targetRevision.Length > 0)
            {
                if (!fromUser || owner.Length > 0 || criteria.Length > 0 || revision != WorkOf(prior)?.Revision.ToString()
                    || !Combine(prior, combine, targetRevision, evidence))
                    return new("Cannot combine these reminders. Check the project, revisions, active work and automatic checks.", true);
            }
            else if (owner.Length > 0)
            {
                if (!fromUser || owner is not ("user" or "external" or "optional") ||
                    prior.PublicRun != null || revision != WorkOf(prior)?.Revision.ToString() ||
                    !Criteria(prior).Any(c => c.Number.ToString() == criteria && c.Target == null))
                    return new("Name one current criterion without an automatic check and its revision.", true);
                var updated = Criteria(prior).Select(c => c.Number.ToString() == criteria ? c with { Owner = owner } : c).ToArray();
                RecordChange(prior, updated, source, "assigned", evidence);
                Project(prior, updated);
            }
            else if (criteria.Length > 0 || prior.Work != null || revision.Length > 0)
            {
                if (revision != WorkOf(prior)?.Revision.ToString() || !Accept(prior, criteria, source, evidence))
                    return new("Use current criterion numbers and revision from task_status. Nothing changed.", true);
            }
            else Settle(prior, source, evidence);
            SaveReview(prior);
            Log.Info($"The chat reviewed the reminder of task {id} verified_by={(by.Length > 0 ? by : "none")}");
        }
        Changed?.Invoke();
        return new($"Recorded evidence for task {id}. Other criteria stay open. Its result stays readable.");
    }

    private bool KeepRemainder(AgentTask prior, string remaining, string by, string? evidence)
    {
        if (string.IsNullOrWhiteSpace(remaining) || remaining.Length > 300 || remaining.ReplaceLineEndings(" ") != remaining ||
            remaining.TrimStart().StartsWith('<') || remaining == prior.Attention) return false;
        RecordChange(prior, [new(1, "review", remaining)], by, "partial", evidence);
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
                prior.Dismissed || prior.Work != null || prior.Chat != review.Chat || prior.App != review.App || prior.Attention != review.Attention) continue;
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
            else if (task is { Done: true, IsOpen: false } && !prior.Waiting && review.Remaining is { Length: > 0 }) changed |= KeepRemainder(prior, review.Remaining, task.Id, review.Evidence);
        }
        return changed;
    }
}

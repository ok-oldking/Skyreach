namespace Skyreach.Core.Chat;

/// <summary>Numbers are stable within a source task. They are never renumbered on partial acceptance.</summary>
public sealed record WorkCriterion(int Number, string Owner, string Text, string? Target = null);
public sealed record WorkChange(DateTime At, string By, string Kind, WorkCriterion[] Before, string? Evidence);
public sealed record WorkLog(int Revision, WorkCriterion[] Open, WorkChange[] History);
public sealed record PendingWork(string Owner, int Revision, WorkCriterion[] Criteria, string? Handling);

public sealed partial class AgentTasks
{
    private const string ItemPrefix = "SKYREACH-ITEM ";

    // Older answers are opaque. Don't guess an owner, split on punctuation or infer success from a title.
    private static WorkCriterion[] Criteria(AgentTask task) => task.Work?.Open is { Length: > 0 } open ? open :
        [new(1, task.Waiting ? "external" : "review", task.Attention ?? "")];

    private PendingWork? WorkOf(AgentTask task)
    {
        if (!task.IsOpen || task.Dismissed) return null;
        var criteria = Criteria(task);
        var next = _tasks.FirstOrDefault(t => t.Ended == null && !t.IsDraft && !t.Dismissed &&
            (t.ResumesAction == task || t.Repairs == task.Id || Before(t).Any(p => p.ResumesAction == task || p.Repairs == task.Id)));
        // Assignment of a compound request is not a claim on every independent user action.
        // One that only waits has not taken anything over yet.
        var owner = next != null && Took(next) && (criteria.Length == 1 || criteria.All(c => c.Owner != "user")) ? "handling" :
            criteria.Any(c => c.Owner == "user") ? "user" :
            criteria.Any(c => c.Owner == "agent") ? "agent" :
            criteria.Any(c => c.Owner == "review") ? "review" :
            criteria.Any(c => c.Owner == "external") ? "external" : "optional";
        return new(owner, task.Work?.Revision ?? 0, criteria, next?.Id);
    }

    private static string DescribeWork(IEnumerable<WorkCriterion> items) =>
        string.Join("\n", items.Select(c => $"{c.Number}. {c.Text}"));

    private static void Project(AgentTask task, WorkCriterion[] items)
    {
        task.Attention = DescribeWork(items);
        task.Waiting = items.All(c => c.Owner == "external");
    }

    // Accept only a contiguous, bounded block next to a valid footer. Never scrape prose for work or URLs.
    private void ReadWork(AgentTask task)
    {
        if (task is not { Ended: "completed", Delivery: Delivery.Active, Followed: false, Problem: not { Length: > 0 } }
            || !task.Done.GetValueOrDefault() && !task.IsOpen || !task.Result.Contains(ItemPrefix, StringComparison.Ordinal)) return;
        var lines = task.Result.ReplaceLineEndings("\n").Split('\n').ToList();
        var end = lines.FindLastIndex(l => !l.StartsWith(ReviewPrefix, StringComparison.Ordinal)) + 1;
        var start = lines.FindIndex(l => l.StartsWith(ItemPrefix, StringComparison.Ordinal));
        if (start < 0 || end - start is < 1 or > 12) return;
        // A contradictory done must not erase an explicit unmet condition.
        if (task.Done == true && lines[start..end].Any(l => !l.StartsWith(ItemPrefix + "optional | ", StringComparison.Ordinal)))
            (task.Done, task.Say, task.Attention) = (false, null, task.Say ?? "");
        var items = new List<WorkCriterion>();
        foreach (var line in lines.GetRange(start, end - start))
        {
            if (!line.StartsWith(ItemPrefix, StringComparison.Ordinal)) return;
            var parts = line[ItemPrefix.Length..].Split(" | ");
            if (parts.Length is < 2 or > 4 || parts[0] is not ("user" or "agent" or "external" or "optional")
                || !IsEvidence(parts[1]) || task.Done == true && parts[0] != "optional") return;
            var target = parts.Length > 2 ? string.Join(" | ", parts.Skip(2)) : null;
            if (target != null && (parts[0] != "external" || !PublicTarget().IsMatch(target))) return;
            if (!items.Any(c => c.Owner == parts[0] && c.Text == parts[1] && c.Target == target))
                items.Add(new(items.Count + 1, parts[0], parts[1], target));
        }
        lines.RemoveRange(start, end - start);
        task.Result = lines.Count == 0 ? task.Say ?? task.Attention ?? "" : string.Join('\n', lines).TrimEnd();
        task.Work = new(1, [.. items], []);
        Project(task, task.Work.Open);
        if (items.Any(c => c.Target != null) && task.Scheduled == null) _ = CheckAfterBuildAsync(task);
    }

    private void RecordChange(AgentTask task, WorkCriterion[] remaining, string by, string kind, string? evidence)
    {
        var change = new WorkChange(UtcNow, by, kind, kind == "dismissed" ? [] : Criteria(task), evidence);
        task.Work = new((task.Work?.Revision ?? 0) + 1, remaining, [.. task.Work?.History ?? [], change]);
    }

    // A reviewed overlap is a transfer, not acceptance. Preserve the union, including unrelated decisions,
    // and only coalesce exactly matching checks. PublicRun describes a complete legacy wait and cannot
    // safely check a union, so leave such waits separate.
    private bool Combine(AgentTask prior, string into, string revision, string evidence)
    {
        if (_tasks.SingleOrDefault(t => t.Id == into) is not { Reported: true } target || target == prior ||
            !IsReminder(target) || !IsReminder(prior) || !(SameLine(target, prior) || SameProject(target, prior)) ||
            WorkOf(target) is not { Handling: null } current || revision != current.Revision.ToString() ||
            prior.PublicRun != null || target.PublicRun != null) return false;
        var union = current.Criteria.ToList();
        var number = union.Max(c => c.Number);
        List<WorkCriterion> judged = [];
        foreach (var item in Criteria(prior))
            if (!union.Any(c => (c.Owner, c.Text, c.Target) == (item.Owner, item.Text, item.Target)))
            {
                union.Add(item with { Number = ++number });
                if (IsJudged(prior, item)) judged.Add(union[^1]);
            }
        if (union.Count > 12) return false;
        if (judged.Count > 0)
        {
            Judged(target, judged);
            Remember();
        }
        RecordChange(target, [.. union], prior.Id, "combined", evidence);
        Project(target, target.Work!.Open);
        Settle(prior, target.Id, evidence, superseded: true);
        if (CanCheckItems(target)) _ = CheckAfterBuildAsync(target);
        return true;
    }

    private bool Accept(AgentTask prior, string numbers, string by, string evidence)
    {
        var selected = numbers.Split(',', StringSplitOptions.TrimEntries);
        var open = Criteria(prior);
        var rest = open.Where(c => !selected.Contains(c.Number.ToString())).ToArray();
        if (open.Length - rest.Length != selected.Length) return false;
        if (rest.Length == 0) Settle(prior, by, evidence);
        else
        {
            RecordChange(prior, rest, by, "partial", evidence);
            Project(prior, rest);
        }
        return true;
    }
}

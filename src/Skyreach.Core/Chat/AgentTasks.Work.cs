using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>Numbers are stable within a source task. They are never renumbered on partial acceptance.</summary>
public sealed record WorkCriterion(int Number, string Owner, string Text, string? Target = null);
public sealed record WorkChange(DateTime At, string By, string Kind, WorkCriterion[] Before, string? Evidence);
public sealed record WorkLog(int Revision, WorkCriterion[] Open, WorkChange[] History)
{
    // A public job can still be observed without creating a reminder or a queue hold.
    public WorkCriterion[]? Watching { get; init; }
}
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
            criteria.Any(c => c.Owner is "review" or "agent") ? "review" :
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

    // Keep the original points in the audit trail. Retirement is neither acceptance nor
    // dismissal. Never recycle the numbers of removed criteria.
    private const string Retired = "retired";
    private static bool HasRetired(WorkLog? work) => work?.History.Any(c => c.Kind == Retired) == true;

    // The owner describes who can act, never whether a follow-up is needed.
    // Old reports have free text rather than an error code. Look only at an
    // outstanding point or explicit check evidence, not the narrative of a result.
    private const RegexOptions ErrorOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"\b(fail(ed|s|ing|ure|ures)?|errors?|crash(ed|es|ing)?|broken|timed out|denied|refused|rejected|did not pass|does not work|cannot (build|start|connect))\b|失败|报错|错误|崩溃|异常退出|未通过|无法(启动|连接|构建)|被拒绝|超时", ErrorOptions)]
    private static partial Regex ErrorWords();

    [GeneratedRegex(@"\b(no|zero|0|without|if|unless|whether|resolved|fixed)\b[^.,;\n]{0,28}\b(fail\w*|errors?|crash\w*)\b|" +
        @"\b(errors?|failures?|crash(es)?) (were |are |is )?(resolved|fixed|handling|diagnosis|reporting|messages?|recovery|logs?)\b|" +
        @"(没有|无|若|如果|已修复|是否|0 个?)[^，。；\n]{0,10}(失败|报错|错误|崩溃)|(失败|报错|错误|崩溃)(处理|诊断|提示|已修复|已解决)", ErrorOptions)]
    private static partial Regex NotAnError();

    private static bool ReportsError(string? text) => !string.IsNullOrEmpty(text) &&
        !text.StartsWith("Verification outstanding for ", StringComparison.OrdinalIgnoreCase) &&
        !text.StartsWith("以下需求仍待验证：", StringComparison.Ordinal) &&
        ErrorWords().IsMatch(NotAnError().Replace(text, ""));

    private IEnumerable<AgentTask> BlockedBy(AgentTask task) => _tasks.Where(t =>
        t is { Ended: null, IsDraft: false, JoinedTo.Length: 0 } && t != task &&
        (t.After == task.Id || Needed(t) == task));

    private string[]? BlockedTasks(AgentTask task) =>
        task.Ended != null && BlockedBy(task).Select(t => $"{t.Label} ({t.Id})").ToArray() is { Length: > 0 } names ? names : null;

    private bool Qualifies(AgentTask task, WorkCriterion point) =>
        ReportsError(point.Text) || point.Owner != "optional" && task.Done != true && BlockedBy(task).Any();

    private void Retire(AgentTask task)
    {
        if (!task.IsOpen || task.Dismissed) return;
        var open = Criteria(task);
        var rest = open.Where(c => Qualifies(task, c)).ToArray();
        var retired = open.Except(rest).ToArray();
        if (retired.Length == 0) return;
        var work = task.Work ?? new WorkLog(0, [], []);
        var watches = retired.Where(c => c.Target != null && c.Owner == "external").ToArray();
        task.Work = new(work.Revision + 1, rest, [.. work.History, new(UtcNow, task.Id, Retired, retired, null)])
        {
            Watching = watches.Length == 0 ? work.Watching : [.. work.Watching ?? [], .. watches]
        };
        if (rest.Length == 0) (task.Attention, task.Waiting) = (null, false);
        else Project(task, rest);
    }

    // A failed acceptance check or a failure in the footer can be independent of the
    // listed items. Keep its evidence without re-opening a previously reviewed check.
    private void KeepFailure(AgentTask task, string? footer)
    {
        if (!task.IsOpen || task.Dismissed || task.Work?.History.Length > 0) return;
        var open = Criteria(task);
        var issues = task.Development?.Requests?.Where(r => r.Outcome == "open" && ReportsError(r.Evidence))
            .Select(r => r.Evidence).Distinct().ToList() ?? [];
        if (issues.Count == 0 && !open.Any(c => ReportsError(c.Text)))
        {
            if (ReportsError(footer)) issues.Add(footer!);
            else if (task.Done == false && open.All(c => c.Owner == "optional") && BlockedBy(task).Any() &&
                     task.Development?.Requests?.Any(r => r.Outcome != "pass") == true && !string.IsNullOrEmpty(footer))
                issues.Add(footer);
        }
        if (issues.Count == 0) return;
        var number = open.Max(c => c.Number);
        var added = issues.Where(text => !open.Any(c => c.Text == text))
            .Select(text => new WorkCriterion(++number, "review", text)).ToArray();
        if (added.Length == 0) return;
        task.Work = new(task.Work?.Revision ?? 1, [.. open, .. added], []);
        Project(task, task.Work.Open);
    }

    private const string Continued = "continued";
    private static bool HasContinuation(AgentTask task) => task.Work?.History.Any(h => h.Kind == Continued) == true;

    // A continuation can repeat a check with a different number. Use its full identity
    // within this chain only. A review of either copy must not leave another prompt.
    private void ReconcileChecks(AgentTask task)
    {
        if (task is not { Ended: "completed", Delivery: Delivery.Active, Work: not null, Dismissed: false } ||
            task.ResumesAction is not { Work: not null } prior || !SameLine(task, prior)) return;

        static IEnumerable<WorkCriterion> Verified(WorkLog work)
        {
            for (int i = 0; i < work.History.Length; i++)
            {
                var change = work.History[i];
                if (change.Kind is not ("partial" or "accepted") || change.Evidence == null) continue;
                var after = work.History.Skip(i + 1).FirstOrDefault(h => h.Kind != Retired && h.Kind != ArchivedKind)?.Before ?? work.Open;
                if (change.Kind == "partial" && after.Length == 0) continue;
                foreach (var check in change.Before.Except(after)) yield return check;
            }
        }
        static bool Same(WorkCriterion a, WorkCriterion b) => a.Owner == b.Owner && a.Text == b.Text && a.Target == b.Target;
        void Fold(AgentTask source, AgentTask into, IEnumerable<WorkCriterion> covered)
        {
            if (!source.IsOpen || source.Dismissed || NeededByQueue(source)) return;
            var rest = Criteria(source).Where(c => !covered.Any(n => Same(c, n))).ToArray();
            if (rest.Length == Criteria(source).Length) return;
            RecordChange(source, rest, into.Id, Continued, null);
            if (rest.Length == 0) (source.Attention, source.Waiting) = (null, false);
            else Project(source, rest);
        }
        var seen = new HashSet<AgentTask> { task };
        while (seen.Add(prior))
        {
            Fold(task, prior, Verified(prior.Work!));
            Fold(prior, task, task.Work.Open.Concat(Verified(task.Work)));
            if (prior.ResumesAction is not { Work: not null } earlier || !SameLine(prior, earlier)) break;
            prior = earlier;
        }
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
        task.Work = new((task.Work?.Revision ?? 0) + 1, remaining, [.. task.Work?.History ?? [], change]) { Watching = task.Work?.Watching };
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
        var number = union.Concat(target.Work?.History.SelectMany(h => h.Before) ?? []).Max(c => c.Number);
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

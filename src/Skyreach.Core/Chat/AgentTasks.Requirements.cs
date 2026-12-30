namespace Skyreach.Core.Chat;

/// <summary>Acceptance belongs to one request, even when several share a turn and a test run.</summary>
public sealed record TaskRequirement(string Id, string Summary, string Acceptance, string Reason = "", string Message = "",
    string Outcome = "", string Revision = "", string Configuration = "", string Evidence = "");

public sealed partial class AgentTasks
{
    private sealed record Grouping(string Into, string Reason, string Acceptance);

    private static TaskRequirement Requirement(AgentTask task, string acceptance, string reason = "") =>
        new(task.Id, task.Label, FirstText(acceptance, task.Label), reason, reason.Length == 0 ? "" : task.Message);

    // Under _gate, racing the same claim as the dispatcher. A stale or incompatible proposal
    // simply follows the normal send path, with its original confirmation and dependencies.
    private AgentTask? GroupTarget(AgentTask task, string key, string branch, Grouping group)
    {
        if (_tasks.FirstOrDefault(t => t.Id == group.Into) is not { Development: { Manual: false } entry } target
            || !Pending(target) || !IsEvidence(group.Reason) || group.Acceptance.Length == 0
            || !entry.Key.Equals(key, StringComparison.OrdinalIgnoreCase) || entry.Branch != branch
            || !task.Folder.Equals(target.Folder, StringComparison.OrdinalIgnoreCase)
            || target.App != task.App || target.Overrides != task.Overrides || target.Chat.Length > 0 || task.Chat.Length > 0
            || target.Pc || task.Pc || target.HoldMerge || task.HoldMerge || target.Scheduled != null || task.Scheduled != null
            || target.Earlier != null || target.ResumesAction != null || task.Earlier != null || task.ResumesAction != null
            || target.After != task.After || target.Shares != task.Shares || target.Awaited != task.Awaited
            || target.IsDraft != task.IsDraft || target.Countdown.HasValue != task.Countdown.HasValue
            || Line(entry).SkipWhile(t => t != target).Any(t => t.Development!.Manual)
            || target.Message.Length + (entry.Requests?.Sum(r => r.Message.Length) ?? 0) + task.Message.Length > AgentTools.MessageLimit)
            return null;
        return target;
    }

    private ToolResult AppendRequirement(AgentTask target, AgentTask task, Grouping group)
    {
        var entry = target.Development!;
        var countdown = (target.Countdown, target.DispatchAt, target.CountdownBegun);
        target.Development = entry with { Requests = [.. entry.Requests ?? [Requirement(target, "")], Requirement(task, group.Acceptance, group.Reason)] };
        if (target.Countdown != null) SetCountdown(target);
        if (!Save())
        {
            target.Development = entry;
            (target.Countdown, target.DispatchAt, target.CountdownBegun) = countdown;
            return new("Could not save the addition. Nothing was added.", true);
        }
        return new($"Added requirement {task.Id} to pending task {target.Id} in place. Tell the user what was added and why: {group.Reason}. " +
            "Its confirmation policy still applies. Do not send it again.\n" + Details(target));
    }

    private static string RequirementNote(AgentTask task)
    {
        if (task.Development?.Requests is not { Length: > 0 } requests) return "";
        return "Check these requirements individually. Reuse context and applicable checks only for the tested revision and configuration.\n" +
            string.Join("\n", requests.Select(r => $"{r.Id} {r.Summary} · Acceptance: {r.Acceptance}" +
                (r.Message.Length == 0 ? "" : $"\nAdditional request: {r.Message}"))) +
            "\nBefore any SKYREACH-ITEM, WAIT, RESOLVED lines and the footer, report one line per id, using pass or open. " +
            "Name the actual revision, configuration, check and result. For a non-code check describe the tested state. Never infer a pass.\n" +
            "SKYREACH-CHECK <id> | pass | <revision> | <configuration> | <evidence>\n\n";
    }

    private const string CheckPrefix = "SKYREACH-CHECK ";

    private static void ReadChecks(AgentTask task)
    {
        if (task is not { Ended: "completed", Delivery: Delivery.Active, Development.Requests: { Length: > 0 } requests }) return;
        var lines = task.Result.ReplaceLineEndings("\n").Split('\n').ToList();
        var end = lines.FindLastIndex(l => !l.StartsWith(ItemPrefix, StringComparison.Ordinal) && !l.StartsWith(WaitPrefix, StringComparison.Ordinal) && !l.StartsWith(ReviewPrefix, StringComparison.Ordinal)) + 1;
        var start = end;
        while (start > 0 && lines[start - 1].StartsWith(CheckPrefix, StringComparison.Ordinal)) start--;
        var records = lines[start..end].Select(l => l[CheckPrefix.Length..].Split(" | ")).ToLookup(fields => fields[0]);
        var checkedRequests = requests.Select(r => records[r.Id].ToArray() is [[_, "pass" or "open", var revision, var configuration, var evidence] fields]
            && IsEvidence(revision) && IsEvidence(configuration) && IsEvidence(evidence)
                ? r with { Outcome = fields[1], Revision = revision, Configuration = configuration, Evidence = evidence }
                : r).ToArray();
        task.Development = task.Development with { Requests = checkedRequests };
        lines.RemoveRange(start, end - start);
        if (end > start) task.Result = string.Join("\n", lines).TrimEnd();
        var missing = checkedRequests.Where(r => r.Outcome != "pass").ToList();
        if (missing.Count == 0 || task.IsOpen) return;
        // A generic done footer or an optional follow-up cannot stand in for the individual checks.
        task.Done = false;
        task.Say = null;
        var issues = missing.Select(r => Localization.Localizer.T("Verification outstanding for {0}", $"{r.Summary} ({r.Id})")).ToArray();
        task.Attention = string.Join("\n", issues);
        var items = issues.Select(issue => ItemPrefix + "agent | " + issue);
        lines.InsertRange(start, items);
        task.Result = string.Join("\n", lines);
    }
}

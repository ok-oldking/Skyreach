using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>A compatible queued task. A suggestion never changes either request.</summary>
public sealed record TaskFit(string Into, int Position, string Summary, string Reason);

public sealed partial class AgentTasks
{
    /// <param name="Basis">Both requests as they were then. The judgement does not count for other ones.</param>
    internal sealed record Recommendation(string Into, string Reason, string Basis);

    // Call these inside _gate.

    /// <summary>The approved tasks that could take in this draft without going before work whose position the user chose.</summary>
    private List<AgentTask> Hosts(AgentTask task)
    {
        if (task is not { IsDraft: true, Ended: null, Development: { Manual: false } entry }) return [];
        var line = Line(entry).Where(t => t != task).ToList();
        return line.Skip(line.FindLastIndex(t => t.Development!.Manual) + 1).Where(t => !t.IsDraft && CannotJoin(task, t, approved: true) == null).ToList();
    }

    private static string BasisOf(AgentTask task, AgentTask target) => HashOf(JsonSerializer.Serialize(new[] { RequestsOf(task), RequestsOf(target) }));

    // Re-evaluate against the current line, including after a start, finish or move to
    // another worktree. Never infer a shared goal from project identity alone.
    private AgentTask? FitOf(AgentTask task)
    {
        if (task.Recommended is { } fit)
            return Hosts(task).FirstOrDefault(t => t.Id == fit.Into && BasisOf(task, t) == fit.Basis);
        if (task.Development?.Files is not { Length: > 0 } files) return null;
        return Hosts(task).FirstOrDefault(t => t.Development?.Files is { } other &&
            files.Intersect(other, StringComparer.OrdinalIgnoreCase).Any(f =>
                !Path.GetFileName(f).Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase) && !f.Contains('*')));
    }

    private static string FitReason(AgentTask task) => task.Recommended?.Reason ??
        Localization.Localizer.T("Both tasks touch the same files. Consider testing them together.");

    private TaskFit? ShownFit(AgentTask task) => FitOf(task) is { } target
        ? new(target.Id, Line(target.Development!).ToList().IndexOf(target) + 1, target.Label, FitReason(task)) : null;

    private void Suggest(AgentTask task, Grouping group)
    {
        if (group.Into.Length == 0) return;
        if (Hosts(task).FirstOrDefault(t => t.Id == group.Into) is { } target && IsEvidence(group.Reason) && group.Acceptance.Length > 0)
            (task.Recommended, group.Refused) = (new(target.Id, group.Reason, BasisOf(task, target)), null);
        else if (task.IsDraft) group.Refused ??= $"Task {group.Into} cannot take it in.";
    }

    /// <summary>What the agent has to tell about the recommendation on the card, or "".</summary>
    private string FitNote(AgentTask task) => ShownFit(task) is not { } fit ? "" :
        $"Its card recommends to do it together with waiting task {fit.Into} ({fit.Summary}): {fit.Reason} Nothing is combined yet. Tell the user that in a few words. They can combine them or send it separately on the card. " +
        $"If they say it instead, use steer_task with dispatch \"{AgentTools.DispatchImmediate}\", and to combine them also with group_into and reason." +
        (task.Countdown != null ? " Without an answer it is sent separately when its countdown ends." : "") + "\n";

    /// <summary>The judgement of the agent for a draft. Null when this is about something else, which <see cref="Attach"/> decides.</summary>
    private ToolResult? Recommend(string id, string into, string reason, string acceptance)
    {
        AgentTask task;
        var refused = "";
        lock (_gate)
        {
            if (_closing || _denied || _tasks.FirstOrDefault(t => t.Id == id) is not { IsDraft: true, Ended: null } draft) return null;
            task = draft;
            var before = (task.Recommended, task.Development);
            if (into == AgentTools.NoGroup) task.Recommended = new("", "", "");
            else
            {
                var target = _tasks.FirstOrDefault(t => t.Id == into);
                // Two drafts become one draft, which still waits for the user.
                if (target is { IsDraft: true, Ended: null }) return null;
                refused = target == null ? "Skyreach does not know that task."
                    : !IsEvidence(reason) ? "Give a short reason for the user in one line."
                    : acceptance.Length > AgentTools.NotesLimit ? "Shorten the acceptance criteria."
                    : CannotJoin(task, target, approved: true) ?? (Hosts(task).Contains(target) ? "" : "It would go before work whose position the user chose.");
                if (refused.Length > 0) return new("Nothing was changed. " + refused, true);
                if (acceptance.Length > 0 && task.Development is { Requests: null } entry) task.Development = entry with { Requests = [Requirement(task, acceptance)] };
                task.Recommended = new(target!.Id, reason, BasisOf(task, target));
            }
            if (!Save())
            {
                (task.Recommended, task.Development) = before;
                refused = "The recommendation could not be saved.";
            }
            Log.Info($"Draft task {task.Id} was compared with the queue, recommended={task.Recommended?.Into ?? "none"}");
        }
        Changed?.Invoke();
        return Reviewed(DraftAnswer(task, DecisionOf(task).Why, _confirmationMode), new Grouping(into, "", "") { Sent = task, Refused = Optional(refused) });
    }

    /// <summary>The user took the recommendation on the card. Null when it is done, and otherwise why not, with both tasks as they were.</summary>
    public string? JoinRecommended(string id, string into) => Attach(id, into, "", "", approved: true, byUser: true, clicked: true, recommended: true) is { Error: true } refused ? refused.Text : null;
}

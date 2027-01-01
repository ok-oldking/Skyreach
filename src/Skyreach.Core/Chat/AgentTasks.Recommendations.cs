using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>The waiting task that a draft should join, as the agent of Skyreach's chat judged before the user saw the draft.</summary>
public sealed record TaskFit(string Into, int Position, string Summary, string Reason);

/// <summary>
/// Whether a new request belongs into a task that already waits is judged before its card is shown. Skyreach knows which ones could take it in, and only the
/// agent can tell whether that makes sense. Until then the draft is saved but hidden, so nothing is lost when no answer comes. A recommendation changes
/// neither task. Only the user combines them or sends the draft by itself.
/// </summary>
public sealed partial class AgentTasks
{
    /// <param name="Basis">Both requests as they were then. The judgement does not count for other ones.</param>
    internal sealed record Recommendation(string Into, string Reason, string Basis);

    /// <summary>The end of the reply shows a draft as well. This is for a reply that goes on without an answer, or whose end nobody tells.</summary>
    internal static readonly TimeSpan WeighLimit = TimeSpan.FromMinutes(1);
    private const int ShownRequest = 500;

    // Call these inside _gate.

    /// <summary>The approved tasks that could take in this draft without going before work whose position the user chose.</summary>
    private List<AgentTask> Hosts(AgentTask task)
    {
        if (task is not { IsDraft: true, Ended: null, Development: { Manual: false } entry }) return [];
        var line = Line(entry).Where(t => t != task).ToList();
        return line.Skip(line.FindLastIndex(t => t.Development!.Manual) + 1).Where(t => !t.IsDraft && CannotJoin(task, t, approved: true) == null).ToList();
    }

    private static string BasisOf(AgentTask task, AgentTask target) => HashOf(JsonSerializer.Serialize(new[] { RequestsOf(task), RequestsOf(target) }));

    /// <summary>The recommended task, as long as it still waits and neither request has changed.</summary>
    private AgentTask? FitOf(AgentTask task) => task is { Recommended: { } fit, WeighUntil: null } && Hosts(task).FirstOrDefault(t => t.Id == fit.Into) is { } target
        && BasisOf(task, target) == fit.Basis ? target : null;

    private TaskFit? ShownFit(AgentTask task) => FitOf(task) is { } target
        ? new(target.Id, Line(target.Development!).ToList().IndexOf(target) + 1, target.Label, task.Recommended!.Reason) : null;

    /// <summary>A new draft has just got its place. Its card waits for the judgement when there is something to judge.</summary>
    private void Weigh(AgentTask task, Grouping group)
    {
        if (Hosts(task) is not { Count: > 0 } hosts) return;
        if (hosts.FirstOrDefault(t => t.Id == group.Into) is { } target && IsEvidence(group.Reason) && group.Acceptance.Length > 0)
        {
            // The agent knew the queue already.
            (task.Recommended, group.Refused) = (new(target.Id, group.Reason, BasisOf(task, target)), null);
            return;
        }
        task.WeighUntil = UtcNow + WeighLimit;
        if (task.Countdown != null) SetCountdown(task);
    }

    private bool Reveal(AgentTask task)
    {
        if (task.WeighUntil == null) return false;
        task.WeighUntil = null;
        // The user gets all of it from the moment they can see it.
        if (task.Countdown != null) SetCountdown(task);
        return true;
    }

    /// <summary>The reply is over, so nobody judges any more. Each of these drafts gets a card of its own.</summary>
    public void ShowUndecided() => ShowUndecided(overdue: false);

    private void ShowUndecided(bool overdue)
    {
        List<AgentTask> shown;
        lock (_gate) shown = _tasks.Where(t => t is { Ended: null, WeighUntil: { } until } && (!overdue || until <= UtcNow) && Reveal(t)).ToList();
        if (shown.Count == 0) return;
        foreach (var task in shown) Log.Info($"Draft task {task.Id} is shown without an assessment of the queue");
        Changed?.Invoke();
    }

    private string WeighNote(AgentTask task, string first)
    {
        lock (_gate)
        {
            var line = Line(task.Development!).ToList();
            var rows = Hosts(task).Select(t => new
            {
                id = t.Id, position = line.IndexOf(t) + 1, summary = t.Label, files = t.Development!.Files,
                requests = RequestsOf(t).Select(r => new { request = r.Message.Length > ShownRequest ? r.Message[..ShownRequest] + "…" : r.Message, acceptance = r.Acceptance is { } a ? Short(a) : null })
            });
            return first + " The user does not see it yet, and nothing was sent. First judge whether it belongs into one of the waiting tasks below: would one agent do both better or with less effort in one turn, " +
                "because they share the goal, the same code or the same checks? The same project or a general file such as AGENTS.md is no reason by itself. " +
                $"Then call steer_task with this id and group_into: the best one with a reason for the user, or \"{AgentTools.NoGroup}\" when none fits or you are not sure. " +
                "That shows the card with your recommendation and combines nothing. Do it now, before you answer the user.\nWaiting: " + JsonSerializer.Serialize(rows, Compact) + "\n" + Details(task);
        }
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
            if (into == AgentTools.NoGroup) task.Recommended = null;
            else
            {
                var target = _tasks.FirstOrDefault(t => t.Id == into);
                // Two drafts become one draft, which still waits for the user.
                if (target is { IsDraft: true, Ended: null }) return null;
                refused = target == null ? "Skyreach does not know that task."
                    : !IsEvidence(reason) ? "Give a short reason for the user in one line."
                    : acceptance.Length > AgentTools.NotesLimit ? "Shorten the acceptance criteria."
                    : CannotJoin(task, target, approved: true) ?? (Hosts(task).Contains(target) ? "" : "It would go before work whose position the user chose.");
                if (refused.Length > 0)
                {
                    if (task.WeighUntil == null) return new("Nothing was changed. " + refused, true);
                    if (Hosts(task).Count > 0) return new(WeighNote(task, $"Nothing was recommended for task {task.Id}. {refused}"), true);
                }
                else
                {
                    if (acceptance.Length > 0 && task.Development is { Requests: null } entry) task.Development = entry with { Requests = [Requirement(task, acceptance)] };
                    task.Recommended = new(target!.Id, reason, BasisOf(task, target));
                }
            }
            Reveal(task);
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

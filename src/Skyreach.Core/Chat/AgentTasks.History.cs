using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>
/// What is over. The agent of Skyreach's chat only gets what is current by itself, and looks up the rest when it needs it. Optional checks that nobody took up leave the
/// open work after a week and stay in the history as what they are: never verified.
/// </summary>
public sealed partial class AgentTasks
{
    internal static readonly TimeSpan ArchiveAfter = TimeSpan.FromDays(7);
    private const string ArchivedKind = "archived";
    private const int ListPage = 10;

    private static WorkCriterion[] ArchivedChecks(WorkLog? work) => work?.History.Where(c => c.Kind == ArchivedKind).SelectMany(c => c.Before).ToArray() ?? [];

    /// <summary>Its optional checks were archived and nothing else has settled it since, so it stays in the history with its texts.</summary>
    private static bool HasArchive(AgentTask task) => task is { SettledAt: null, Dismissed: false } && ArchivedChecks(task.Work).Length > 0;

    /// <summary>
    /// Everything that is not optional stays open, whatever its age, and so does an optional check while a task works on it or the queue waits for it.
    /// Call it inside the lock.
    /// </summary>
    private void ArchiveChecks()
    {
        var archived = 0;
        foreach (var task in _tasks.Where(t => t is { IsOpen: true, Dismissed: false, Reported: true, Work: not null } && UtcNow - t.EndedAt >= ArchiveAfter).ToList())
        {
            var open = Criteria(task);
            var old = open.Where(c => c.Owner == "optional").ToArray();
            if (old.Length == 0 || WorkOf(task)?.Handling != null || NeededByQueue(task)) continue;
            WorkCriterion[] rest = [.. open.Except(old)];
            task.Work = new(task.Work!.Revision + 1, rest, [.. task.Work.History, new(UtcNow, task.Id, ArchivedKind, old, null)]);
            if (rest.Length > 0) Project(task, rest);
            else (task.Attention, task.Waiting) = (null, false);
            archived += old.Length;
        }
        if (archived == 0) return;
        Log.Info($"Archived {archived} optional checks of tasks that ended a week ago.");
        SaveHistory();
        Changed?.Invoke();
    }

    // What task_status tells

    /// <summary>Ended, but somebody has to decide how it goes on, or the agent has not heard of it yet.</summary>
    private bool NeedsDecision(AgentTask task)
    {
        if (task is not { Ended: not null, Dismissed: false } || Continuation(task) != null) return false;
        // A repair takes the card over, but not the user's decision. That is still settled here.
        if (!task.Reported || WorkOf(task)?.Owner == "user" || Paused(task) && Front(task.Id) is not { Ended: null }) return true;
        return !IsShownElsewhere(task) && (task.Ended is "failed" or Unverified || task is { Ended: not "completed", Delivery: Delivery.Unconfirmed });
    }

    private object? Rest()
    {
        var ended = _tasks.Where(t => t is { Ended: not null, Dismissed: false } && !NeedsDecision(t)).ToList();
        if (ended.Count == 0) return null;
        int? Owned(string owner) => ended.Count(t => WorkOf(t)?.Owner == owner) is > 0 and var number ? number : null;
        int? Some(int number) => number > 0 ? number : null;
        return new
        {
            follow_ups = ended.Any(t => t.IsOpen) ? new { handling = Owned("handling"), agent = Owned("agent"), review = Owned("review"), external = Owned("external"), optional = Owned("optional") } : null,
            ended = Some(ended.Count(t => !t.IsOpen)), archived = Some(ended.Count(HasArchive))
        };
    }

    /// <summary>One that is over, with what the agent needs to go on with it, settle it or ask for all of it.</summary>
    private object Short(AgentTask task)
    {
        var work = WorkOf(task);
        return new
        {
            id = task.Id, app = task.App, chat = ShortTitle(task.Title), chat_id = Optional(task.Chat), project = task.Folder, state = task.State, delivery = task.Followed || task.Delivery == Delivery.Active ? null : Name(task.Delivery),
            ended = task.EndedAt is { } at ? Ago(at) : null, summary = Short(task.Label), problem = task.Problem is { Length: > 0 } problem ? Short(problem) : null, branch = task.Place is { IsOwn: true } place ? place.Branch : null,
            paused = Paused(task) ? true : (bool?)null, continues = task.ResumesAction?.Id ?? task.Earlier?.Id, repairs = Optional(task.Repairs), taken_over_by = Front(task.Id)?.Id, not_reported = task is { Ended: not null, Reported: false } ? true : (bool?)null,
            owner = work == null ? null : work.Criteria.Select(c => c.Owner).Distinct().Count() < 2 || work.Handling != null ? work.Owner : string.Join(", ", work.Criteria.Select(c => $"{c.Number} {c.Owner}")),
            handling = work?.Handling, revision = work?.Revision.ToString(), attention = work == null ? null : task.Attention,
            archived = HasArchive(task) ? ArchivedChecks(task.Work).Select(c => c.Text) : null, dismissed = task.Dismissed ? true : (bool?)null, card_removed = task.Hidden ? true : (bool?)null
        };
    }

    /// <summary>A part of the history, the latest first, and with <paramref name="search"/> only what has all of its words.</summary>
    private ToolResult History(string list, string search, int skip)
    {
        var words = search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Func<AgentTask, bool>? wanted = list switch
        {
            "" => _ => true,
            AgentTools.FollowUps => t => t is { IsOpen: true, Dismissed: false },
            AgentTools.EndedTasks => t => t is { Ended: not null, IsOpen: false },
            AgentTools.ArchivedChecks => HasArchive,
            _ => null
        };
        if (wanted == null) return new($"Unknown list. Use {AgentTools.FollowUps}, {AgentTools.EndedTasks} or {AgentTools.ArchivedChecks}.", true);
        var found = _tasks.Where(t => wanted(t) && words.All(w => Texts(t).Any(text => text?.Contains(w, StringComparison.OrdinalIgnoreCase) == true)))
            // Work comes before what nobody has to do.
            .OrderBy(t => list == AgentTools.FollowUps ? Array.IndexOf(["user", "agent", "review", "handling", "external", "optional"], WorkOf(t)?.Owner) : 0)
            .ThenByDescending(t => t.Ended == null).ThenByDescending(t => t.EndedAt ?? t.Created).ToList();
        skip = Math.Clamp(skip, 0, found.Count);
        var left = found.Count - skip - ListPage;
        return Answer(new { total = found.Count, tasks = found.Skip(skip).Take(ListPage).Select(Short), next_skip = left > 0 ? skip + ListPage : (int?)null });

        static IEnumerable<string?> Texts(AgentTask task) =>
            [task.Id, task.Label, task.Title, task.Folder, task.App, task.Message, task.Attention, task.Reminder, task.Problem, task.Result, task.Written, .. task.Work?.History.SelectMany(c => c.Before).Select(c => c.Text) ?? []];
    }
}

using System.Text.Json;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>The editable fields of one request, identified independently of its position in the group.</summary>
public sealed record QueuedRequest(string Id, string Summary, string Message, string? Acceptance, bool Proposal = false);

/// <summary>What can still change about work that has not started: its text, its place, and which card it belongs to.</summary>
public sealed partial class AgentTasks
{
    /// <summary>Several requests share one message, and none of them is shortened for that.</summary>
    internal const int GroupLimit = 3 * AgentTools.MessageLimit;
    private const string YourChoice = "Your choice";

    /// <summary>Its message is not written yet, so a change still reaches the agent. Call it inside the lock.</summary>
    private static bool Unstarted(AgentTask task) => task.Scheduled == null && BeforeComposition(task);

    private static bool BeforeComposition(AgentTask task) =>
        task is { Ended: null, Followed: false, Here: null, Integrates: "", Composed: false, ResumeAt: null }
        && (task.IsDraft || task.After != null || task.Ticket != null || task.WaitingForResume || task is { Development.Sending: false });

    // A quota wait before delivery still has the original prompt. A retry of a
    // delivered turn resumes that turn instead and must never be edited as new work.
    private static bool EditableInQueue(AgentTask task) =>
        task is { IsDraft: false, Ended: null, ResumeDelivered: false, JoinedTo.Length: 0 } && !task.Stop.IsCancellationRequested &&
        (BeforeComposition(task) || task is { ResumeAt: not null, Delivery: Delivery.NotSent, Followed: false, Here: null, Integrates: "" });

    private static QueuedRequest[] RequestsOf(AgentTask task) => task.Development?.Requests is { Length: > 0 } requests
        ? [.. requests.Select((r, i) => new QueuedRequest(r.Id, r.Summary, i == 0 ? task.Message : r.Message, r.Acceptance, task.IsDraft))]
        : [new(task.Id, task.Label, task.Message, null, task.IsDraft)];

    public QueuedRequest[]? QueuedRequests(string id)
    {
        lock (_gate)
        {
            if (_tasks.FirstOrDefault(t => t.Id == id) is { } task) return EditableInQueue(task) || EditableDraft(task) ? RequestsOf(task) : null;
            return Schedules.FindRun(id) is { Run.State: ScheduleRunState.Queued } found ? [found.Run.Request(found.Schedule)] : null;
        }
    }

    /// <summary>Commit the whole edit against the snapshot that opened the card.
    /// A stale editor must never steer a running task or write through a regrouping.</summary>
    public string? SaveQueuedRequests(string id, QueuedRequest[] original, QueuedRequest[] edited)
    {
        lock (_gate)
        {
            if (!_closing && original is [var beforeRun] && edited is [var afterRun] && beforeRun.Id == id && afterRun.Id == id &&
                Schedules.FindRun(id) is { } found)
                return Valid(afterRun, beforeRun) ? Schedules.EditQueuedRun(found.Schedule.Id, beforeRun, afterRun)
                    : Localizer.T("Check for empty fields or text that is too long.");
            if (_closing || _tasks.FirstOrDefault(t => t.Id == id) is not { } task || !(EditableInQueue(task) || EditableDraft(task)))
                return Localizer.T("It has already started or ended.");
            if (!RequestsOf(task).SequenceEqual(original) || !original.Select(r => r.Id).SequenceEqual(edited.Select(r => r.Id)))
                return Localizer.T("The queue changed. Reopen the editor to see the current request.");
            if (original.SequenceEqual(edited)) { task.EditingRequest = false; return null; }
            if (edited.Zip(original).Any(pair => !Valid(pair.First, pair.Second)) || edited.Sum(r => r.Message.Length) > GroupLimit)
                return Localizer.T("Check for empty fields or text that is too long.");

            var before = (task.Pc, task.Prepared, task.Title, task.Message, task.Summary, task.Development, task.DraftNotes);
            if (task.IsDraft) HoldForReview(task);
            ReplaceMessage(task, edited[0].Message);
            if (edited[0].Summary != original[0].Summary) task.Summary = ClaudeSessions.Preview(edited[0].Summary);
            if (task.Development is { Requests: { Length: > 0 } requests } entry)
            {
                var parts = requests.Select((r, i) => r with
                {
                    Message = i == 0 ? r.Message : edited[i].Message,
                    Summary = edited[i].Summary == r.Summary ? r.Summary : ClaudeSessions.Preview(edited[i].Summary),
                    Acceptance = edited[i].Acceptance!
                }).ToArray();
                task.Development = entry with { Requests = parts };
            }
            if (!Save())
            {
                (task.Pc, task.Prepared, task.Title, task.Message, task.Summary, task.Development, task.DraftNotes) = before;
                return Localizer.T("Could not save this. The task stays in the queue.");
            }
            task.EditingRequest = false;
        }
        Changed?.Invoke();
        return null;

        static bool Valid(QueuedRequest row, QueuedRequest old) =>
            !string.IsNullOrWhiteSpace(row.Message) && row.Message.Length <= AgentTools.MessageLimit &&
            (row.Summary == old.Summary || !string.IsNullOrWhiteSpace(row.Summary) && row.Summary.Length <= AgentTools.TaskSummaryLimit) &&
            (row.Acceptance == old.Acceptance || old.Acceptance != null && !string.IsNullOrWhiteSpace(row.Acceptance) && row.Acceptance.Length <= AgentTools.NotesLimit);
    }

    private static void ReplaceMessage(AgentTask task, string message)
    {
        if (task.Message == message) return;
        if (task.InvestigationId is { } source) task.DraftNotes = Localizer.T("Investigation report {0}", source);
        if (task.Chat.Length == 0 && (task.Title.Length == 0 || task.Title == ClaudeSessions.Preview(task.Message)))
            task.Title = ClaudeSessions.Preview(message);
        // A prepared access grant belongs to the precise request it was issued for.
        (task.Message, task.Pc, task.Prepared) = (message, false, null);
    }

    private static bool NeedsConfirmation(AgentTask task) => task is { IsDraft: true, Countdown: null };
    private const string StillCounts = "It still counts down, and that one is already sent. They can be combined once both wait in the queue.";

    /// <summary>Why two requests cannot share one turn, whatever their order and confirmation, or null.</summary>
    private static string? Mismatch(AgentTask source, string key, string branch, AgentTask target)
    {
        if (source.EditingRequest || target.EditingRequest) return "Save or cancel the draft edit first.";
        if (target.Development is not { } entry || !Pending(target) || !Unstarted(target)) return $"Task {target.Id} has already started or ended, so nothing can be added to it.";
        if (!entry.Key.Equals(key, StringComparison.OrdinalIgnoreCase) || !source.Folder.Equals(target.Folder, StringComparison.OrdinalIgnoreCase)) return "They belong to different projects or folders.";
        if (entry.Branch != branch) return "They are for different branches.";
        // An agent that Skyreach picked by quota is no wish of the user.
        if (source.App.Length > 0 && source.App != target.App && IsNamed(source)) return "They are for different agents.";
        if (source.Overrides != target.Overrides) return "They ask for different models or thinking levels.";
        if (source.NewSession || target.NewSession) return "The user requested a new session for this follow-up.";
        if (source.PickedAgent && IsClaude(source.App) && !target.PickedAgent) return "Keep the account chosen on the draft.";
        if (source.Chat.Length > 0 || target.Chat.Length > 0) return "One of them belongs to an existing chat.";
        if (source.Pc || target.Pc) return "Desktop verification needs a task of its own.";
        if (source.HoldMerge || target.HoldMerge || entry.Isolated || source.Development?.Isolated == true) return "One of them needs a separate worktree.";
        if (source.Scheduled != null || target.Scheduled != null) return "One of them belongs to a schedule.";
        if (source.Earlier != null || source.ResumesAction != null || target.Earlier != null || target.ResumesAction != null || source.Repairs != target.Repairs) return "One of them continues or repairs earlier work.";
        if (source.After != target.After || source.Shares != target.Shares || source.Awaited != target.Awaited) return "They have different prerequisites.";
        return Length(target) + Length(source) > GroupLimit ? "Together their messages are too long." : null;

        static int Length(AgentTask task) => task.Message.Length + (task.Development?.Requests?.Sum(r => r.Message.Length) ?? 0);
    }

    /// <summary>Why one waiting task cannot become a part of another one, or null. Call it inside the lock.</summary>
    /// <param name="approved">The user has confirmed the one that is added.</param>
    private string? CannotJoin(AgentTask source, AgentTask target, bool approved)
    {
        if (source == target) return "A task cannot be combined with itself.";
        if (source.Development is not { } from || !Pending(source) || !Unstarted(source)) return $"Task {source.Id} has already started or ended, so it stays as it is.";
        if (target.After == source.Id || target.Shares == source.Id) return $"Task {target.Id} needs the result of task {source.Id} first.";
        if (Mismatch(source, from.Key, from.Branch, target) is { } mismatch) return mismatch;
        if (!source.IsDraft && target.IsDraft) return $"Task {target.Id} still has to start or be confirmed, and task {source.Id} already waits in the queue. Attach task {target.Id} to task {source.Id} instead.";
        if (source.Countdown != null && !target.IsDraft && !approved) return StillCounts;
        if (NeedsConfirmation(source) && !NeedsConfirmation(target) && !approved) return $"Task {source.Id} still needs the user's confirmation. Ask for it, then attach with dispatch \"{AgentTools.DispatchImmediate}\".";
        // What waits for the added work then waits for the card that has it.
        var line = Line(from).Where(Pending).ToList();
        return _tasks.FirstOrDefault(t => t is { Ended: null, Development: not null } && (t.After == source.Id || t.Shares == source.Id) && line.IndexOf(t) < line.IndexOf(target)) is { } early
            ? $"Task {early.Id} needs task {source.Id} and is placed before task {target.Id}. Move it behind that one first." : null;
    }

    /// <summary>Adds a waiting task to another one in place. The target keeps its ID and its place, and the source goes only when all of this is saved.</summary>
    /// <param name="recommended">Only if the agent's recommendation on the card still counts, whose reason this takes.</param>
    /// <param name="clicked">The user did it in the task list. The agent needs a new message of theirs for what is not sent yet.</param>
    private ToolResult Attach(string id, string into, string reason, string acceptance, bool approved, bool byUser, bool clicked = false, bool recommended = false)
    {
        AgentTask target;
        lock (_gate)
        {
            if (_closing) return new("Skyreach is closing.", true);
            if (_denied) return new(NotAllowed, true);
            if (_tasks.FirstOrDefault(t => t.Id == id) is not { } source || _tasks.FirstOrDefault(t => t.Id == into) is not { } found)
                return new("Unknown task. Nothing was changed. Use ids from task_status.", true);
            target = found;
            if (recommended)
            {
                if (FitOf(source) != target) return new("Nothing was changed. One of the two tasks has changed or started since the recommendation.", true);
                reason = source.Recommended!.Reason;
            }
            if (CannotJoin(source, target, approved && (clicked || MaySendDraft(source))) is { } problem) return new("Nothing was changed. " + problem, true);
            if (source.Development!.Manual && !byUser) return new($"Nothing was changed. The user chose the position of task {source.Id}. Attach it with manual only when the user asks for that.", true);
            if (!IsEvidence(reason)) return new("Nothing was changed. Give a short reason for the user in one line.", true);
            if (acceptance.Length > AgentTools.NotesLimit) return new("Shorten the acceptance criteria.", true);

            var (from, entry) = (source.Development!, target.Development!);
            var own = from.Requests ?? [Requirement(source, acceptance)];
            var line = Line(entry).Where(Pending).ToList();
            var orders = line.Select(t => t.Development).ToArray();
            var countdown = (target.Countdown, target.DispatchAt, target.CountdownBegun, target.Buffer, target.Assessment, target.AssessedTurn, target.Stale);
            var notes = target.DraftNotes;
            var before = (source.IsDraft, source.Countdown, source.DispatchAt, source.CountdownBegun, source.Problem, source.Delivery, source.EndedAt, source.Reported, source.Dismissed);
            var follow = _tasks.Where(t => t.Ended == null && (t.After == source.Id || t.Shares == source.Id)).Select(t => (Task: t, t.After, t.Shares)).ToList();

            target.Development = entry with { Demand = Math.Max(entry.Demand, from.Demand),
                Requests = [.. entry.Requests ?? [Requirement(target, "")], own[0] with { Reason = reason, Message = source.Message }, .. own.Skip(1)], Files = entry.Files == null && from.Files == null ? null : [.. (entry.Files ?? []).Union(from.Files ?? [])] };
            TakeOverCare(target, source);
            if (target.IsDraft && source.DraftNotes.Length > 0 && notes.Length + source.DraftNotes.Length < AgentTools.NotesLimit) target.DraftNotes = (notes + "\n" + source.DraftNotes).Trim();
            foreach (var next in follow)
            {
                if (next.After == source.Id) next.Task.After = target.Id;
                if (next.Shares == source.Id) next.Task.Shares = target.Id;
            }
            // A worker that still waits for the turn of the source finds this in the same step, so it can never send it.
            source.JoinedTo = target.Id;
            EndCountdown(source);
            (source.IsDraft, source.Problem, source.Delivery, source.EndedAt, source.Reported, source.Dismissed) = (false, "Combined with task " + target.Id, Delivery.NotSent, UtcNow, true, true);
            source.Ended = "stopped";
            Number(line.Where(t => t != source).ToList());
            if (!Save())
            {
                source.Ended = null;
                source.JoinedTo = "";
                (source.IsDraft, source.Countdown, source.DispatchAt, source.CountdownBegun, source.Problem, source.Delivery, source.EndedAt, source.Reported, source.Dismissed) = before;
                foreach (var next in follow) (next.Task.After, next.Task.Shares) = (next.After, next.Shares);
                for (var i = 0; i < line.Count; i++) line[i].Development = orders[i];
                (target.Countdown, target.DispatchAt, target.CountdownBegun, target.Buffer, target.Assessment, target.AssessedTurn, target.Stale) = countdown;
                target.DraftNotes = notes;
                return new("Could not save this. Both tasks are unchanged.", true);
            }
            Log.Info($"Task {source.Id} is a part of waiting task {target.Id} now");
        }
        Changed?.Invoke();
        return new($"Task {id} is now a part of task {into}, which kept its id, place and provider. Both requests and their acceptance criteria are complete, and nothing was started by this. " +
            (target.IsDraft ? "The card still waits for its own confirmation or countdown. " : "It starts by itself when its turn comes. ") + $"Tell the user what was combined and why: {reason}.\n" + Details(target));
    }

    /// <summary>The user combined two cards, which also confirms them. Null when it is done, and otherwise why not.</summary>
    public string? JoinTasks(string id, string into) => Attach(id, into, Localizer.T("You combined them"), "", approved: true, byUser: true, clicked: true) is { Error: true } refused ? refused.Text : null;

    // The user's click on it is the confirmation.
    private IReadOnlyList<(string, int, string)> JoinsOf(AgentTask task)
    {
        if (_denied || !Pending(task) || !Unstarted(task)) return [];
        var line = Line(task.Development!).ToList();
        return line.Where(t => t != task && t.WeighUntil == null && CannotJoin(task, t, approved: true) == null).Select(t => (t.Id, line.IndexOf(t) + 1, t.Label)).ToList();
    }

    // The branch that Skyreach takes by itself, for each repository.
    private readonly Dictionary<string, string> _usualBranches = new(StringComparer.OrdinalIgnoreCase);

    private static string BranchOf(AgentTask task) => task.Development is not { } entry ? "" : FirstText(entry.Target, entry.Branch, task.Place?.Branch ?? "");

    private bool IsUsual(AgentTask task) => task.Development is { } entry && BranchOf(task) is { Length: > 0 } branch
        && (_usualBranches.TryGetValue(entry.Key, out var usual) ? branch == usual : entry.Branch.Length == 0 && branch == entry.Target);

    /// <summary>Only the task list needs it, so nothing waits for it.</summary>
    private async Task LearnBranchAsync(string key, string folder)
    {
        try
        {
            if (await RepoWorktrees.FindAsync(folder, _shutdown.Token) is not { } repo) return;
            var usual = await RepoWorktrees.UsualBranchAsync(repo.Top, _shutdown.Token);
            lock (_gate)
            {
                if (_usualBranches.GetValueOrDefault(key) == usual) return;
                _usualBranches[key] = usual;
            }
            Changed?.Invoke();
        }
        catch (Exception error) when (error is AgentError or OperationCanceledException or ObjectDisposedException or IOException or System.ComponentModel.Win32Exception) { Log.Warning($"Could not tell the usual branch of a project ({error.GetType().Name})."); }
    }

    /// <summary>The card that a combined request belongs to now, also after a restart. Call it inside the lock.</summary>
    private AgentTask? Holder(string id) => id.Length == 0 || _tasks.Any(t => t.Id == id && t.JoinedTo.Length == 0) ? null
        : _tasks.LastOrDefault(t => t.Id != id && t.Development?.Requests?.Any(r => r.Id == id) == true);

    private string Current(string id) { lock (_gate) return Holder(id)?.Id ?? id; }

    /// <summary>Changes a task that has not started. It keeps its ID and place. Null when it has started, so that its running turn gets the message instead.</summary>
    /// <param name="requirement">One request of a combined card, or "" for the first one.</param>
    /// <param name="byReview">Only adds what follows from other work, within the same request, so what is known about it still counts.</param>
    private async Task<ToolResult?> TryAmendAsync(AgentTask task, string message, string summary, string notes, string dispatch, string app, ModelChoice overrides, string acceptance, string requirement, string files, CancellationToken token, DispatchAssessment? assessment = null, bool byReview = false)
    {
        if (dispatch is not ("" or AgentTools.DispatchImmediate or AgentTools.DispatchConfirm or AgentTools.DispatchBuffered))
            return new($"dispatch has to be \"{AgentTools.DispatchImmediate}\", \"{AgentTools.DispatchConfirm}\" or \"{AgentTools.DispatchBuffered}\".", true);
        if (message.Length > AgentTools.MessageLimit) return new($"Write a message of at most {AgentTools.MessageLimit} characters.", true);
        if (notes.Length > AgentTools.NotesLimit) return new($"Write notes of at most {AgentTools.NotesLimit} characters.", true);
        if (acceptance.Length > AgentTools.NotesLimit) return new("Shorten the acceptance criteria.", true);
        var edits = message.Length > 0 || summary.Length > 0 || notes.Length > 0 || app.Length > 0 || !overrides.IsDefault || acceptance.Length > 0 || files.Length > 0 || assessment != null;
        if (!edits && dispatch.Length == 0) return new("Provide updated message, summary, notes, acceptance, or dispatch for this task.", true);

        bool launch = false, starts = false, buffered, queued, weighs;
        string why, fit;
        lock (_gate)
        {
            if (_closing) return new("Skyreach is closing.", true);
            if (!Unstarted(task)) return null;
            if (task.EditingRequest) return new("Save or cancel the draft edit first.", true);
            queued = !task.IsDraft;
            if (queued && dispatch.Length > 0 && (!edits || dispatch != AgentTools.DispatchImmediate))
                return new($"Task {task.Id} is approved already and starts by itself when its turn comes. Nothing was changed. Edit it, move it with order_task or cancel it with stop_task.\n" + Details(task), dispatch != AgentTools.DispatchImmediate);
            if (dispatch == AgentTools.DispatchImmediate && _denied) return new(NotAllowed, true);
            if (dispatch == AgentTools.DispatchImmediate && !MaySendDraft(task)) return new(OnlyUserSends, true);
            var part = requirement.Length == 0 ? 0 : Array.FindIndex(task.Development?.Requests ?? [], r => r.Id == requirement);
            if (part < 0 && requirement != task.Id) return new($"Task {task.Id} has no requirement {requirement}. Nothing was changed.", true);
            part = Math.Max(0, part);

            var before = (task.Pc, task.Prepared, task.Title, task.Message, task.Summary, task.DraftNotes, task.Overrides, task.App, task.ClientId, task.Selection, task.Development, task.IsDraft,
                task.Countdown, task.DispatchAt, task.CountdownBegun, task.Delivery, task.StartedAt, task.Answering);
            var recommended = FitOf(task) != null;
            var care = (task.Buffer, task.Assessment, task.AssessedTurn, task.Stale, task.Held, task.HeldTurn);
            if (app.Length > 0 && ChangeAgent(task, app) is { } error) return error;
            task.Overrides = Merge(task.Overrides, overrides);
            if (part == 0)
            {
                if (message.Length > 0) ReplaceMessage(task, message);
                if (summary.Length > 0) task.Summary = ClaudeSessions.Preview(summary);
            }
            if (notes.Length > 0) task.DraftNotes = notes;
            if (task.Development is { } entry && (entry.Requests is { Length: > 0 } || acceptance.Length > 0))
            {
                var requests = entry.Requests?.ToArray() ?? [Requirement(task, acceptance)];
                requests[part] = requests[part] with
                {
                    Summary = part == 0 ? task.Label : summary.Length > 0 ? ClaudeSessions.Preview(summary) : requests[part].Summary,
                    Message = part > 0 && message.Length > 0 ? message : requests[part].Message, Acceptance = FirstText(acceptance, requests[part].Acceptance)
                };
                task.Development = entry with { Requests = requests };
            }
            if (task.Development is { } expected && Expected(files) is { } list) task.Development = expected with { Files = list };
            if (!queued)
            {
                launch = dispatch == AgentTools.DispatchImmediate;
                // Amending a draft resets the countdown without spawning a sub-agent.
                if (launch) starts = Launch(task, answering: true);
                else Reconsider(task, dispatch, message.Length > 0 && !byReview, assessment);
            }
            buffered = task.Countdown != null;
            weighs = task.WeighUntil != null;
            fit = FitNote(task) is { Length: > 0 } note ? note : recommended && !launch
                ? "The recommendation to combine it was taken back, because the request changed. If it still fits, give group_into and reason again in a call of its own.\n" : "";
            why = _confirmationMode == TaskConfirmation.Smart ? $", because {DecisionOf(task).Why}" : "";
            if (!Save())
            {
                (task.Pc, task.Prepared, task.Title, task.Message, task.Summary, task.DraftNotes, task.Overrides, task.App, task.ClientId, task.Selection, task.Development, task.IsDraft,
                    task.Countdown, task.DispatchAt, task.CountdownBegun, task.Delivery, task.StartedAt, task.Answering) = before;
                (task.Buffer, task.Assessment, task.AssessedTurn, task.Stale, task.Held, task.HeldTurn) = care;
                return new("Could not save the change. The task is as it was.", true);
            }
        }
        Changed?.Invoke();

        if (launch)
        {
            Log.Info($"Draft task {task.Id} dispatched via steer_task app={task.App}");
            if (!starts) return new($"Task {task.Id} is sent and waits for the task before it. Skyreach starts it by itself when that one is completed. Tell the user in one sentence.\n" + Details(task));
            var other = _others.FirstOrDefault(o => o.App == task.App);
            return await LaunchAndSettleAsync(task, side: IsOwn(task.Folder), other, token);
        }
        Log.Info($"Waiting task {task.Id} updated in place buffered={buffered}");
        if (queued) return new($"Updated task {task.Id} in place. It has not started, kept its position and starts by itself when its turn comes. Tell the user in one sentence.\n" + Details(task));
        if (weighs) return new(WeighNote(task, $"Updated draft {task.Id}."));
        if (buffered)
            return new($"Updated pending draft {task.Id}. Countdown reset to {task.Buffer.TotalSeconds:0}s{why}. {CountdownRule}Skyreach will launch it automatically unless cancelled or updated again.\n" + fit + Details(task));
        return new($"Updated draft {task.Id}. It is awaiting the user's confirmation{why}. They can click Send on the task card or confirm in chat.\n" + fit + Details(task));
    }

    /// <summary>The draft goes on its way. The caller starts it after this is saved. Call it inside the lock.</summary>
    /// <returns>False when it still waits for the task before it, whose end starts it.</returns>
    private bool Launch(AgentTask task, bool answering = false)
    {
        (task.IsDraft, task.WeighUntil) = (false, null);
        EndCountdown(task);
        if (task.After != null)
        {
            task.Delivery = Delivery.Queued;
            return false;
        }
        task.Delivery = Delivery.Sending;
        task.StartedAt = UtcNow;
        if (answering) task.Answering = true;
        return true;
    }

    /// <summary>With every added task, the agent of Skyreach's chat looks at all that has not started in that project.</summary>
    private ToolResult Reviewed(ToolResult result, Grouping group)
    {
        if (result.Error || group.Sent is not { } task) return result;
        string text;
        lock (_gate)
        {
            if (task.Development is not { } entry || task.WeighUntil != null) return result;
            var line = Line(entry).ToList();
            var joins = Pending(task) && Unstarted(task);
            var rows = line.Where(t => t != task && Unstarted(t)).Select(t =>
            {
                var no = joins ? CannotJoin(task, t, approved: task.Countdown == null) : null;
                return new
                {
                    id = t.Id, position = line.IndexOf(t) + 1, summary = t.Label, state = t.IsDraft ? t.State : "queued", user_position = t.Development!.Manual ? true : (bool?)null, after = t.After,
                    acceptance = t.Development.Requests?.Select(r => $"{r.Id}: {Short(r.Acceptance)}"), can_combine = joins && no == null ? true : (bool?)null, why_not = no
                };
            }).ToList();
            text = group.Refused is { } refused ? $"It was not added to task {group.Into}. {refused} It has its own card. Tell the user why in a few words.\n" : FitNote(task);
            if (rows.Count > 0)
                text += "Review every unstarted task of this project now, also against each other: can any be combined (steer_task with group_into), reordered (order_task with optimize) or otherwise save work? " +
                    "Stay within what the user asked for, and leave running work and user_position alone. Then tell the user your conclusion in one short sentence, also when nothing changes.\nUnstarted: " + JsonSerializer.Serialize(rows, Compact) + "\n";
            text += BlockersFor(task);
        }
        if (text.Length == 0) return result;
        // The details stay the last line.
        var last = result.Text.LastIndexOf('\n') + 1;
        return new(result.Text[..last] + text + result.Text[last..], false);
    }
}

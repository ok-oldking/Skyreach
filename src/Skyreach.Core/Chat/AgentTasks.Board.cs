using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>What the user sees about a task. Each value is only used when Skyreach knows it.</summary>
public enum AgentTaskStage
{
    /// <summary>Awaiting the user's confirmation before launching the sub-agent.</summary>
    Draft,
    /// <summary>Counting down, or waiting to, before auto-launching unless cancelled or amended.</summary>
    PendingDispatch,
    /// <summary>It can start when another task finishes.</summary>
    WaitsForTask,
    /// <summary>It hit a usage limit and will resume automatically after the limit resets.</summary>
    WaitsForReset,
    /// <summary>Skyreach was restarted and looks for its turn again.</summary>
    Reconnecting,
    Sending, Queued, Working,
    /// <summary>Nothing shows whether a long command runs or the user is needed.</summary>
    Quiet,
    NeedsUser,
    /// <summary>A scheduled task is late, and the user decides whether it still runs.</summary>
    Missed,
    Unconfirmed, Completed,
    /// <summary>It ended with an answer, but its agent said that something is still open.</summary>
    Unresolved,
    /// <summary>It ended without a final answer and without an error, so nobody knows whether the work is finished.</summary>
    Unverified,
    Failed, Stopped, NoLongerFollowed, Unfinished
}

/// <summary>A message that was added to a task while it ran, such as a correction.</summary>
public sealed record AgentTaskChange(string Text, Delivery State);

/// <summary>How long a running task has worked. It stands still while the task waits for the user.</summary>
/// <param name="Before">What is over, with the interrupted tasks before it.</param>
/// <param name="Since">Since when it goes on, in UTC. Null while it stands still.</param>
public sealed record AgentTaskClock(TimeSpan Before, DateTime? Since)
{
    public TimeSpan At(DateTime now) => Before + (Since is { } since && now > since ? now - since : TimeSpan.Zero);
}

/// <summary>One task as the overlay lists it.</summary>
public sealed record AgentTaskView(string Id, string App, string AppName, string ChatId, string Title, string Project, string Summary, AgentTaskStage Stage,
    string Note, string Problem, string WaitsFor, DateTime Since, DateTime? Ended, bool Followed, bool CanStop, bool CanRetry, IReadOnlyList<AgentTaskChange> Changes)
{
    public ModelChoice Overrides { get; init; } = new();
    public ModelChoice Effective { get; init; } = new();
    public bool ProposedModel { get; init; }
    public bool ProposedEffort { get; init; }
    public string ModelNote { get; init; } = "";
    /// <summary>What is still open, or what a running task asks for, in the words of its agent. "" when it did not say what. Only for <see cref="AgentTaskStage.Unresolved"/> and <see cref="AgentTaskStage.NeedsUser"/>.</summary>
    public string Attention { get; init; } = "";
    /// <summary>What is open is only something outside that still runs, such as a build server. The user is not needed for it now.</summary>
    public bool Waiting { get; init; }
    public PendingWork? Work { get; init; }
    public IReadOnlyList<TaskRequirement> Requirements { get; init; } = [];
    public int Position { get; init; }
    public bool Movable { get; init; }
    public bool CanEditQueue { get; init; }
    public bool CanSwitchAtLimit { get; init; }
    public string? InvestigationId { get; init; }
    public bool RequiresAttention { get; init; }
    /// <summary>Display names can coincide. The overlay groups by the actual project.</summary>
    public string ProjectKey { get; init; } = "";
    internal string ProjectFolder { get; init; } = "";
    public bool BlockedByPause { get; init; }
    public bool PausedProject { get; init; }
    public bool LookingUp { get; init; }
    public bool CanContinue { get; init; }
    public bool ApprovalTimedOut => Stage == AgentTaskStage.Stopped && Problem == CodexAppServerBackend.ApprovalTimeout;
    public string Question { get; init; } = "";
    internal IReadOnlyList<(string Type, string Id)> PendingActions { get; init; } = [];
    public DateTime Submitted { get; init; }
    public bool CanResumeProject { get; init; }
    /// <summary>Resuming lets a merge have the folder that a paused task still holds.</summary>
    public bool FreesFolder { get; init; }
    public bool CanDetach { get; init; }
    /// <summary>Where it works, or "" while nobody knows yet.</summary>
    public string Branch { get; init; } = "";
    /// <summary>That is the branch which Skyreach takes for this project by itself, so it tells nothing new.</summary>
    public bool IsUsualBranch { get; init; }
    /// <summary>Skyreach chooses the branch when the task starts.</summary>
    public bool ChoosesBranch { get; init; }
    /// <summary>Whether a waiting task should run beside the others. Null when nothing is in its way.</summary>
    public ParallelAdvice? Parallel { get; init; }
    /// <summary>Waiting tasks that can take this one in, with their positions.</summary>
    public IReadOnlyList<(string Id, int Position, string Summary)> Joins { get; init; } = [];
    /// <summary>The one of them that the agent recommends for this draft. Null without one.</summary>
    public TaskFit? Fit { get; init; }
    public string Blocked { get; init; } = "";
    /// <summary>It ended without being settled and keeps queued work from starting. Null for everything else.</summary>
    public WorkBlocker? Blocker { get; init; }
    public string Selection { get; init; } = "";
    /// <summary>The interrupted tasks that this one continues. They have no line of their own any more.</summary>
    public IReadOnlyList<string> Continues { get; init; } = [];
    /// <summary>What it replaces or repairs, or "". Its card stands for that once it has started.</summary>
    public string Repairs { get; init; } = "";
    /// <summary>What was open in that when this one started, or "". It is asked for again when this one ends without settling it.</summary>
    public string StillOpen { get; init; } = "";
    /// <summary>What the work has used so far, with the interrupted tasks before it. Null when no agent told.</summary>
    public TokenUse? Tokens { get; init; }
    public ApiUsage? Usage { get; init; }
    /// <summary>The same without the interrupted tasks.</summary>
    public TokenUse? OwnTokens { get; init; }
    /// <summary>How long the agents worked on it, with the interrupted tasks before it and without any wait in a queue. Null while it runs, and when a part of it is not known.</summary>
    public TimeSpan? Ran { get; init; }
    /// <summary>The same while it runs. Null when its agent has not begun, or when nobody knows since when.</summary>
    public AgentTaskClock? Clock { get; init; }
    /// <summary>How long it waited in queues before its agent began. Null when that is not known.</summary>
    public TimeSpan? InQueue { get; init; }
    /// <summary>The message never reached an agent, so nothing was used.</summary>
    public bool NeverSent { get; init; }
    /// <summary>The schedule that started it, or "".</summary>
    public string Schedule { get; init; } = "";
    /// <summary>Skyreach's own chat does it, so its tokens are part of that conversation.</summary>
    public bool Here { get; init; }
    /// <summary>It was completed with something to read, and the user has not opened that yet.</summary>
    public bool Unread { get; init; }
    /// <summary>The unread body has details worth opening from the overlay.</summary>
    internal bool HasDetailedResult { get; init; }
    /// <summary>When Skyreach will automatically resume this task after a usage limit reset, in UTC.</summary>
    public DateTime? ResumeAt { get; init; }
    public MergeAction[] MergeActions { get; init; } = [];
    public string[] QuotaBlocks { get; init; } = [];
    /// <summary>Number of post-reset retries when waiting again after a limit hit.</summary>
    public int ResumeRetry { get; init; }
    /// <summary>The agents and accounts that had enough quota when it hit its limit, the best one first. Empty once the user has decided to wait.</summary>
    public IReadOnlyList<DraftTarget> SwitchOffers { get; init; } = [];
    /// <summary>What it does while it works. Null when nothing tells.</summary>
    public AgentStep? Step { get; init; }
    /// <summary>Concise user-language summary / key points for a draft or countdown task.</summary>
    public string Notes { get; init; } = "";
    /// <summary>When a buffered draft launches automatically, in UTC. Null otherwise, also while its countdown is held.</summary>
    public DateTime? DispatchAt { get; init; }
    /// <summary>What is left of a countdown that does not run now. Null while it runs.</summary>
    public TimeSpan? CountdownLeft { get; init; }
    /// <summary>A held countdown was paused by the user. Otherwise it waits for the end of the reply.</summary>
    public bool CountdownPaused { get; init; }
    /// <summary>True when the user can click Send / Send now to dispatch this draft directly.</summary>
    public bool CanSend { get; init; }
}

/// <summary>What was asked and done before an interruption.</summary>
/// <param name="Text">Markdown, as far as the chat got.</param>
public sealed record AgentTaskAttempt(string Request, string Text, string Problem)
{
    /// <inheritdoc cref="AgentTaskContent.Formatted"/>
    public ChatMessage Formatted() => CodexReply.Format(new ChatMessage("assistant", Text), Folder);
    public string Folder { get; init; } = "";
}

/// <summary>What a task is about in full.</summary>
/// <param name="Request">The message that the other chat got. Empty after a restart until Skyreach has read it again.</param>
/// <param name="Text">Markdown: the result, or what the other chat has written so far when there is no result.</param>
public sealed record AgentTaskContent(string Request, string Text, bool Ended, bool IsResult)
{
    /// <summary>The same work before it was interrupted, oldest first.</summary>
    public IReadOnlyList<AgentTaskAttempt> Earlier { get; init; } = [];

    /// <summary>The text for the overlay, with the same formatting as a reply.</summary>
    public ChatMessage Formatted() => CodexReply.Format(new ChatMessage("assistant", Text), Folder);
    public string Folder { get; init; } = "";
    /// <summary>What was decided about its commands, then what its agent did last and does now, each oldest first. Never a part of the text. A task that ended keeps only the decisions, and a merge all.</summary>
    public IReadOnlyList<AgentTaskStep> Steps { get; init; } = [];
    /// <summary>When the check of a merge last printed something. Null while none runs.</summary>
    public AgentTaskOutput? Output { get; init; }
}

/// <summary>What the overlay shows of the tasks and what the user can do with them, and the tasks that wait for another one.</summary>
public sealed partial class AgentTasks
{
    private const int ShownEnded = 10;
    /// <summary>A task can write for hours, and only the end of that tells how far it is. A result is never cut.</summary>
    internal const int ProgressLimit = 20000;
    internal const string FirstUnknown = "Skyreach no longer knows the task this one waited for, so it was not sent.",
        FirstNotCompleted = "It was not sent, because the task before it was not completed.",
        NotAllowed = "It was not sent, because giving work to other chats is turned off in Settings.";

    /// <summary>Something in <see cref="Snapshot"/> may be different. Can come from any thread.</summary>
    public event Action? Changed;

    /// <summary>What still runs first, then what ended last. A task that a busy chat did not take is left out: the agent sent it another way.
    /// So is a task that another one has taken over: the user sees one line for the same work. One with something open stays, however many ended later and also after a restart.</summary>
    public IReadOnlyList<AgentTaskView> Snapshot() => Snapshot(out _);

    public IReadOnlyList<AgentTaskView> Snapshot(out IReadOnlyDictionary<string, string> manualPauses)
    {
        lock (_gate)
        {
            manualPauses = _manualPauses.AsReadOnly();
            var scheduled = Waiting();
            var blockers = Blockers();
            var shown = _tasks.Where(t => !t.Dismissed && !t.Hidden && t.SupersededBy == null &&
                // A bare legacy reminder is history only. Keep real unresolved results
                // available to the paired board and prerequisites without reporting them again.
                (!t.Past || t.IsOpen && !string.IsNullOrWhiteSpace(t.Written) || NeededByQueue(t) || Carries(t) ||
                    t.Problem != ClosedEarly && (InterruptedForContinuation(t) || t.Delivery == Delivery.Unconfirmed) ||
                    IsUnread(t) || t is { Ended: "completed", Done: true, SettledAt: null, Delivery: Delivery.Active } && !HasArchive(t)) && t.Problem != BecameBusy &&
                (!(t.Unfinished || t.Represented) || t.IsOpen || NeededByQueue(t) || Carries(t)) &&
                (t is { IsDraft: true, Ended: null } || !IsShownElsewhere(t))).ToList();
            var live = shown.Where(t => t.Ended == null).Reverse()
                .OrderBy(t => t.Development is { Claimed: false } d ? d.Order : int.MaxValue);
            // The history limit applies to finished rows. An open reminder must neither
            // displace a finished card nor push an older decision out of view.
            var finished = 0;
            var ended = shown.Where(t => t.Ended != null).OrderByDescending(t => t.EndedAt)
                .Where(t => t.IsOpen || NeededByQueue(t) || blockers.ContainsKey(t.Id) || HasProposal(t) || Carries(t) || InterruptedForContinuation(t) || t.Delivery == Delivery.Unconfirmed || finished++ < ShownEnded || IsUnread(t) && finished <= KeptDone);
            return scheduled.Concat(MergeRows()).Concat(live.Concat(ended).Select(t => View(t) with { Blocker = blockers.GetValueOrDefault(t.Id) })).ToList();
        }
    }

    // The text of an old result can be gone.
    private static bool IsUnread(AgentTask task) => task is { Unread: true, Ended: "completed", Result.Length: > 0 };

    internal bool TryMarkResultRead(string id)
    {
        lock (_gate)
        {
            if (_closing || _denied || _tasks.FirstOrDefault(t => t.Id == id) is not { Ended: "completed", Result.Length: > 0 } task) return false;
            MarkRead(task);
            return true;
        }
    }

    /// <summary>The user has opened the result of this task. The task and the result stay as they are.</summary>
    public void MarkRead(string id)
    {
        lock (_gate) MarkRead(_tasks.FirstOrDefault(t => t.Id == id));
    }

    private void MarkRead(AgentTask? task)
    {
        if (task is not { Unread: true }) return;
        task.Unread = false;
        // The user has seen it, also when this cannot be saved.
        Save();
    }

    private static string WithNotes(string result, IEnumerable<string> texts)
    {
        var notes = texts.Where(s => s.Length > 0 && !result.Contains(s, StringComparison.Ordinal)).Distinct().ToArray();
        return notes.Length == 0 ? result : result + "\n\n" + Localization.Localizer.T("Completion notes") + "\n" + string.Join("\n", notes);
    }

    public ApiUsage? UsageOf(string id)
    {
        lock (_gate) return _tasks.FirstOrDefault(t => t.Id == id)?.Usage;
    }

    // A report in conversation history predates any later review.
    public TaskReport ReviewedReport(TaskReport report)
    {
        if (report is not { State: "completed", IsUnresolved: true }) return report;
        lock (_gate)
        {
            var task = _tasks.FirstOrDefault(t => t.Id == report.Id);
            if (task == null) return report;
            if (task is { Unfinished: true, IsOpen: false })
                return report with { State = "incomplete", Attention = null, Waiting = false, Work = null };
            if (task is { Done: true, IsOpen: false, ResolvedBy: null, SupersededBy: null } && HasRetired(task.Work))
                return report with { Attention = null, Waiting = false, Work = null, Disposition = "archived" };
            if (task is { Represented: true })
                return report with { Attention = null, Waiting = false, Work = null, Disposition = "transferred",
                    ReviewedBy = task.Work!.History.Last(h => h.Kind == Continued).By };
            return task is { ResolvedBy: not null } or { SupersededBy: not null } or { Dismissed: true }
                ? report with
                {
                    Attention = null, Waiting = false, Work = null,
                    Disposition = task.Dismissed ? "dismissed" : task.SupersededBy != null ? "transferred" : "accepted",
                    ReviewedBy = task.ResolvedBy ?? task.SupersededBy
                }
                : task is { IsOpen: false } && HasArchive(task) ? report with { Attention = null, Waiting = false, Work = null, Disposition = ArchivedKind }
                : task is { IsOpen: true } ? report with { Attention = task.Attention, Waiting = task.Waiting, Work = WorkOf(task) } : report;
        }
    }

    /// <summary>The request and the result or progress of one task. Null when Skyreach no longer has it.</summary>
    public AgentTaskContent? Read(string id)
    {
        AgentTask? task;
        string request, result;
        string? ended;
        List<AgentTask> before;
        List<AgentTaskStep> decided;
        lock (_gate)
        {
            task = _tasks.FirstOrDefault(t => t.Id == id);
            if (task == null) return ReadWaiting(id) ?? ReadMerge(id);
            (request, result, ended) = (task.Message, task.Result, task.Ended);
            if (HasRetired(task.Work))
            {
                var notes = task.Work!.History.Where(h => h.Kind == Retired).SelectMany(h => h.Before).Select(c => c.Text);
                result = WithNotes(result, notes.Concat(task.Work.History.Where(h => h.Kind == "observed").Select(h => h.Evidence!)));
            }
            before = Before(task).Where(t => t.Delivery != Delivery.NotSent).Reverse().ToList();
            decided = DecisionsOf(task);
        }
        IReadOnlyList<AgentTaskAttempt> earlier = [];
        if (before.Count > 0) earlier = before.Select(t => new AgentTaskAttempt(t.Message, Written(t.Written ?? "", t.Result), t.Problem ?? "") { Folder = FolderOf(t) }).ToList();
        // What still fails behind this card belongs to it.
        if (OwnedDetails(task) is { Length: > 0 } behind) result = result.Length == 0 ? behind : result + "\n\n" + behind;
        if (ended == "completed" && result.Length > 0) return new(request, result, true, true) { Earlier = earlier, Folder = FolderOf(task), Steps = Behind(decided, OwnedProgress(task)?.Steps ?? []), Output = OwnedProgress(task)?.Output };
        // Outside the lock, because a relay reports to this class while it holds its own.
        var written = task.Written ?? task.Here?.Written() ?? task.WrittenSoFar;
        return new(request, ended == null ? Latest(written) : Written(written, result), ended != null, false) { Earlier = earlier, Folder = FolderOf(task), Steps = Behind(decided, ended == null ? StepsOf(task) : []) };
    }

    /// <summary>What a failed task answered can hold more than its messages, such as what was refused.</summary>
    private static string Written(string written, string result) =>
        Latest(written.Contains(result, StringComparison.Ordinal) ? written : written.Length == 0 ? result : written + "\n\n" + result);

    private static string Latest(string text)
    {
        if (text.Length <= ProgressLimit) return text;
        var from = text.Length - ProgressLimit;
        var paragraph = text.IndexOf("\n\n", from, StringComparison.Ordinal);
        if (paragraph >= 0 && paragraph < text.Length - ProgressLimit / 2) from = paragraph + 2;
        else if (char.IsLowSurrogate(text[from])) from++;
        return "…\n\n" + text[from..];
    }

    // Read the blocker once so the stage and the name agree even if the queue advances.
    private AgentTaskView View(AgentTask task)
    {
        // Nothing tells when it goes on after a question that was answered in its app.
        CountWait(task);
        return Carry(task, View(task, task.After is { } first ? _tasks.FirstOrDefault(t => t.Id == first)?.Label ?? first :
            task is { Ended: null, Integrates.Length: > 0 } ? task.Ticket?.Blocker?.Label : null, Blocker(task)));
    }

    private AgentTaskView View(AgentTask task, string? waitsFor, AgentTask? blocker) => new(task.Id, task.PendingApp ?? task.App, ShownApp(task), task.PendingApp == null ? task.Chat : "", task.Title, IsOwn(task.Folder) ? Localization.Localizer.T("Side chat") : Path.GetFileName(task.Folder), task.Label,
        Stage(task, waitsFor), task.Note, task.Problem ?? "", waitsFor ?? "",
        task.StartedAt ?? task.Created, task.EndedAt, task.Followed, task.CanStop, CanRetry(task),
        task.Added.Select(a => new AgentTaskChange(FirstText(a.Summary, ClaudeSessions.Preview(a.Text)), a.State)).ToList())
    {
        Submitted = task.Created,
        Requirements = task.Development?.Requests ?? [],
        InvestigationId = task.InvestigationId,
        Position = task.Development is { } d ? Line(d).ToList().IndexOf(task) + 1 : 0,
        ProjectKey = task.ProjectKey, ProjectFolder = IsOwn(task.Folder) ? "" : task.Place?.Repo ?? task.Folder,
        BlockedByPause = blocker != null && Paused(blocker) && Front(blocker.Id) is not { Ended: null },
        CanDetach = Needed(task) != null || CanDetach(task),
        CanSwitchAtLimit = !_closing && !_denied && CanHandOff(task) && LockedTarget(task) == null,
        Movable = Pending(task), CanEditQueue = EditableInQueue(task), PausedProject = Paused(task), CanResumeProject = Needed(task) != null || CanDetach(task) || (Paused(task) ? task : HiddenPause(task)) is { } pause && pause.Delivery != Delivery.Unconfirmed,
        Branch = BranchOf(task), IsUsualBranch = IsUsual(task), ChoosesBranch = task is { Ended: null, Development.Git: true } && BranchOf(task).Length == 0,
        Joins = JoinsOf(task), Fit = ShownFit(task), Parallel = AdviceOf(task),
        Blocked = task.Checkout?.Reason ?? (blocker == task && Memory.Needs.TryGetValue(task.Id, out var lost) ? Localization.Localizer.T("Waiting for {0}", lost)
            : task.After is { } id ? Localization.Localizer.T("Waiting for {0}", _tasks.FirstOrDefault(t => t.Id == id)?.Label ?? id) : BlockedTasks(task) is { } names ? Localization.Localizer.T("Blocks queued work: {0}", string.Join(", ", names))
            : blocker is { } first
            ? Paused(first) && Front(first.Id) is not { Ended: null } ? Localization.Localizer.T("Queue paused by {0} · {1}", (Front(first.Id) ?? first).Label, PauseReason(first))
                : Localization.Localizer.T("Waiting for {0}", (Front(first.Id) ?? first).Label)
            : task.Ticket?.Blocker is { } owner ? Localization.Localizer.T("Waiting for {0}", owner.Label)
            : Paused(task) && Memory.Left.GetValueOrDefault(task.Id) is { Length: > 0 } left ? Localization.Localizer.T("Unfinished changes: {0}", BranchMerges.List(left)) : ""),
        Usage = task.Usage, Tokens = Tokens(task), OwnTokens = task.Used, NeverSent = task.Delivery == Delivery.NotSent, Ran = Ran(task), Clock = ClockOf(task), InQueue = InQueue(task),
        Schedule = task.Scheduled?.Schedule ?? "", Here = task.Here != null, Unread = IsUnread(task), Step = StepOf(task), LookingUp = task.Lookup?.Active == true,
        // A pending proposal refers the user to its investigation, even when the findings are brief.
        HasDetailedResult = IsUnread(task) && (HasProposal(task) || TaskOutcome.HasDetails(task.Result, task.Say)),
        MergeActions = task.Ended == null ? [] : _merges.All.Where(m => m.NeedsUser && !m.Dismissed && IsAuto(m)
            && MergeOwner(m) == task).Select(ActionFor).ToArray(),
        QuotaBlocks = task.ResumeAt == null ? [] : _tasks.Where(t => t != task && t is { Ended: null, IsDraft: false, JoinedTo.Length: 0 }
            && (t.After == task.Id || Blocker(t) == task)).Select(t => t.Label).ToArray(),
        SwitchOffers = [.. OffersOf(task).Select(app => new DraftTarget(app, AppName(app), ""))], ResumeAt = task.ResumeAt, ResumeRetry = task.IsPostResetRetry ? task.ImmediateLimitRetries : 0,
        Overrides = task.Overrides, Effective = DisplayChoice(task), ModelNote = task.ModelNote,
        ProposedModel = task.Actual?.Model is not { Length: > 0 },
        ProposedEffort = task.Actual?.Effort is not { Length: > 0 },
        Work = WorkOf(task), RequiresAttention = task.IsOpen,
        CanContinue = CanContinueFailed(task), Question = CanAnswer(task) ? task.Asked! : "",
        PendingActions = PendingActionsOf(task),
        Attention = task.PendingCommand?.Report.CommandReview ?? task.AccessRequest?.Report.Say ?? (task.IsOpen ? task.Attention! : AsksNow(task) ? task.Asked! : ""), Waiting = task.IsOpen && task.Waiting,
        Selection = ShownSelection(task), Notes = task.DraftNotes, DispatchAt = task.DispatchAt, CountdownLeft = task.DispatchAt == null ? task.Countdown : null, CountdownPaused = task.CountdownBegun || _countdownHold == CountdownHold.Speech, CanSend = !_denied && task is { Ended: null, IsDraft: true }
    };

    /// <summary>What a task does now. It is asked often, because nothing tells about each step.</summary>
    public AgentStep? StepOf(string id)
    {
        if (id.StartsWith(MergePrefix, StringComparison.Ordinal)) return _merges.Find(id[MergePrefix.Length..]) is { } merge ? StepOf(merge) : null;
        lock (_gate) return _tasks.FirstOrDefault(t => t.Id == id) is { } task ? StepOf(task) ?? OwnedProgress(task)?.Step : null;
    }

    private static AgentStep? StepOf(AgentTask task) => task switch
    {
        { Ended: null, Recovery: { } pause } => pause,
        { Ended: null, IntegrationStep: { } step } => step with { Text = Localization.Localizer.T(step.Text) },
        { Works: true, Note: "" } => task.Relay?.Step,
        _ => null
    };

    private static IReadOnlyList<AgentTaskStep> Behind(List<AgentTaskStep> decided, IReadOnlyList<AgentTaskStep> steps) => decided.Count == 0 ? steps : [.. decided, .. steps];

    private static IReadOnlyList<AgentTaskStep> StepsOf(AgentTask task)
    {
        var steps = task.Relay?.Steps ?? [];
        // Its turn is over, whatever the agent told last.
        if (!task.Works && steps.Any(s => s.Runs)) steps = steps.Select(s => s with { Runs = false }).ToList();
        return (task.IntegrationStep ?? task.Recovery) is { } own ? [.. steps, new("skyreach", Localization.Localizer.T(own.Text), own.Progress, null, true)] : steps;
    }

    private static TokenUse? Tokens(AgentTask task)
    {
        var parts = Before(task).Where(t => t.Delivery != Delivery.NotSent).Append(task).Select(t => t.Used).ToList();
        var known = parts.OfType<TokenUse>().ToList();
        if (known.Count == 0) return null;
        var sum = known.Aggregate((a, b) => a + b);
        return known.Count < parts.Count ? sum with { AtLeast = true } : sum;
    }

    private static TimeSpan? Ran(AgentTask task)
    {
        if (task.Ended == null) return null;
        var parts = Before(task).Append(task).Where(t => t.Delivery != Delivery.NotSent).ToList();
        return parts.Count == 0 ? null : TimeOf(parts);
    }

    private static TimeSpan? TimeOf(IEnumerable<AgentTask> ended)
    {
        var parts = ended.Select(OwnTime).ToList();
        // The clock of the PC may have been set back meanwhile.
        return parts.Any(p => p is not { } time || time < TimeSpan.Zero) ? null : parts.Aggregate(TimeSpan.Zero, (a, b) => a + b!.Value);
    }

    /// <summary>How long its agent worked on it without the time that it waited for the user. Null while it runs. One that ended while Skyreach was closed has an unknown end.</summary>
    private static TimeSpan? OwnTime(AgentTask task) => task.Worked ?? (task is { SentBefore: true, SeenAtWork: false } ? null : task.EndedAt - task.Began - task.Waited);

    private static AgentTaskClock? ClockOf(AgentTask task) => task is not { Ended: null, Began: { } began } || TimeOf(Before(task).Where(t => t.Delivery != Delivery.NotSent)) is not { } before ? null
        : task.WaitsSince is { } stopped ? new(before + (stopped - began - task.Waited), null) : new(before, began + task.Waited);

    private static TimeSpan? InQueue(AgentTask task) =>
        Before(task).Append(task).Select(t => t.InQueue).OfType<TimeSpan>().ToList() is { Count: > 0 } parts && parts.Aggregate((a, b) => a + b) is var time && time >= TimeSpan.Zero ? time : null;

    /// <summary>A task that waits for the user does no work, so its clock stands still. Call it when that may have changed, inside the lock.</summary>
    private void CountWait(AgentTask task, bool ended = false)
    {
        if (task.Works) task.SeenAtWork = true;
        var waits = !ended && task is { Ended: null, Began: not null }
            && (task.PendingCommand != null || task.Note is { Length: > 0 } and not CodexAppServerBackend.NoProgress || AsksNow(task));
        if (waits == (task.WaitsSince != null)) return;
        if (waits) task.WaitsSince = UtcNow;
        else (task.Waited, task.WaitsSince) = (task.Waited + (UtcNow - task.WaitsSince!.Value), null);
        // A restart goes on counting from here.
        if (!ended) Save();
    }

    // Only identities, never an approval key or command. Keep simultaneous requests separate.
    private IReadOnlyList<(string Type, string Id)> PendingActionsOf(AgentTask task)
    {
        if (_closing || _denied || task.Ended != null || task.Stop.IsCancellationRequested ||
            task.Commands.Count == 0 && task.AccessRequest == null && task.Asked == null) return [];
        List<(string, string)> actions = [];
        if (!task.Followed)
            foreach (var command in task.Commands)
                if (!command.Request.Answer.IsCompleted && (command.Admin || command.Request.Thread == task.Chat))
                    actions.Add(("approval", command.Report.Id));
        if (task.AccessRequest is { Stop.IsCancellationRequested: false, Answer.Task.IsCompleted: false } access)
            actions.Add(("access", access.Report.Id));
        if (AsksNow(task) && task.QuestionId is { } question) actions.Add(("question", question));
        return actions;
    }

    /// <summary>It asked for something and has done nothing else since. A new step tells that it goes on, also when nobody answered in Skyreach.</summary>
    private static bool AsksNow(AgentTask task) => task is { Ended: null, Asked: not null } && (task.Relay?.Step?.Text ?? "") == task.AskedAfter;

    private static AgentTaskStage Stage(AgentTask task, string? waitsFor) => task switch
    {
        { IsOpen: true } => AgentTaskStage.Unresolved,
        { Unfinished: true } or { Represented: true } => AgentTaskStage.Unfinished,
        { Ended: "completed" } => AgentTaskStage.Completed,
        { Ended: "stopped" } => AgentTaskStage.Stopped,
        { Ended: Unverified } => AgentTaskStage.Unverified,
        { Ended: "no longer followed" } => AgentTaskStage.NoLongerFollowed,
        { Ended: not null, Delivery: Delivery.Unconfirmed } => AgentTaskStage.Unconfirmed,
        { Ended: not null } => AgentTaskStage.Failed,
        { IsDraft: true, Countdown: not null } => AgentTaskStage.PendingDispatch,
        { IsDraft: true } => AgentTaskStage.Draft,
        { ResumeAt: not null } => AgentTaskStage.WaitsForReset,
        _ when waitsFor != null => AgentTaskStage.WaitsForTask,
        { PendingCommand: not null } or { AccessRequest: not null } => AgentTaskStage.NeedsUser,
        { Note: CodexAppServerBackend.NoProgress } => AgentTaskStage.Quiet,
        { Note.Length: > 0 } => AgentTaskStage.NeedsUser,
        _ when AsksNow(task) => AgentTaskStage.NeedsUser,
        { Delivery: Delivery.Unconfirmed } => AgentTaskStage.Unconfirmed,
        { Works: true } or { Delivery: Delivery.Active } => AgentTaskStage.Working,
        { Rejoined: true } => AgentTaskStage.Reconnecting,
        { Followed: true } => AgentTaskStage.Working,
        { Delivery: Delivery.Queued } or { Development.Claimed: false } => AgentTaskStage.Queued,
        _ => AgentTaskStage.Sending
    };

    /// <summary>Only what certainly never arrived can be sent again, or the other agent would get it twice.</summary>
    private bool CanAnswer(AgentTask task) => !_closing && !_denied && task.CanSteer && AsksNow(task)
        && task is { AccessRequest: null, PendingCommand: null, Followed: false };

    public async Task<bool> AnswerTaskAsync(string id, string question, string answer)
    {
        AgentTask? task;
        string? prompt;
        lock (_gate)
        {
            task = _tasks.FirstOrDefault(t => t.Id == id);
            if (task == null || !CanAnswer(task) || task.Asked != question || string.IsNullOrWhiteSpace(answer)) return false;
            // Claim this exact question. A late answer must never start another task.
            prompt = task.PromptAnswer;
            task.Asked = null;
        }
        var result = await SteerAsync(id, answer, "", "", "", "", new(), _shutdown.Token);
        if (result.Error)
        {
            lock (_gate)
            {
                // A missing receipt is not a refusal. Never invite a duplicate or revive a superseded question.
                if (task is { Ended: null, Asked: null } && task.PromptAnswer == prompt
                    && !task.Added.Any(a => a.Text == answer && a.State != Delivery.NotSent))
                    task.Asked = question;
            }
        }
        Changed?.Invoke();
        return !result.Error;
    }

    private readonly HashSet<string> _continuing = [];
    private static bool InterruptedForContinuation(AgentTask task) => task.Ended is "failed" or Unverified ||
        task is { Ended: "stopped", Problem: CodexAppServerBackend.ApprovalTimeout };

    private bool CanContinueFailed(AgentTask task) => !_closing && !_denied && InterruptedForContinuation(task) && task is
        { Delivery: Delivery.Active, Chat.Length: > 0, Followed: false, Scheduled: null, Pc: false }
        && !_continuing.Contains(task.Id) && Continuation(task) == null && Front(task.Id) == null;

    public async Task<bool> ContinueFailedAsync(string id)
    {
        AgentTask? task;
        lock (_gate)
        {
            task = _tasks.FirstOrDefault(t => t.Id == id);
            if (task == null || !CanContinueFailed(task)) return false;
            _continuing.Add(id);
        }
        try
        {
            var result = await SendAsync("", task.Chat, "",
                "Continue the interrupted task. Check what already happened first. Never repeat completed actions or bypass a refusal.",
                AgentTools.Now, task.Summary, "", task.Id, _shutdown.Token, bypassDraft: true, overrides: task.Overrides,
                work: task.Read ? AgentTools.WorkRead : "", holdMerge: task.HoldMerge);
            return !result.Error;
        }
        finally
        {
            lock (_gate) _continuing.Remove(id);
            Changed?.Invoke();
        }
    }

    private bool CanRetry(AgentTask task) => !_denied && task is { Ended: "failed", Delivery: Delivery.NotSent, Followed: false, Message.Length: > 0 };

    /// <summary>The user clicked Stop. False when Skyreach could not stop it.</summary>
    public async Task<bool> StopTaskAsync(string id, CancellationToken token = default)
    {
        if (Schedules.FindRun(id) is { Run.State: ScheduleRunState.Queued } waiting) return Schedules.Skip(waiting.Schedule.Id) == null;
        lock (_gate) if (_tasks.FirstOrDefault(t => t.Id == id) is { } task) task.StoppedInList = true;
        var stopped = !(await StopAsync(id, token)).Error;
        Changed?.Invoke();
        return stopped;
    }

    /// <summary>The user clicked Retry on a task that never arrived. False when it still could not be sent.</summary>
    public async Task<bool> RetryAsync(string id, CancellationToken token = default)
    {
        AgentTask? task;
        string continues;
        lock (_gate)
        {
            task = _tasks.FirstOrDefault(t => t.Id == id && !t.Dismissed);
            if (task == null || !CanRetry(task)) return false;
            continues = task.Earlier == null && !NeededByQueue(task) ? "" : task.Id;
            // A second click finds nothing to send.
            task.Dismissed = true;
        }
        if (task.Scheduled is { } scheduled)
        {
            // A run of its own, with the instructions as they are now.
            if (RunSchedule(scheduled.Schedule) == null) return true;
            lock (_gate) task.Dismissed = false;
            Changed?.Invoke();
            return false;
        }
        var isNew = task.Chat.Length == 0;
        ToolResult? result = null;
        try
        {
            result = await SendAsync(isNew && !IsOwn(task.Folder) ? task.App : "", task.Chat, !isNew ? "" : IsOwn(task.Folder) ? AgentTools.Side : task.Folder,
                task.Message, task.Pc || isNew || task.Now ? AgentTools.Now : AgentTools.Queue, task.Summary, "", continues, token, bypassDraft: true, overrides: task.Overrides,
                branch: task.Development?.Branch ?? "", work: task.Read ? AgentTools.WorkRead : "", sameWork: !isNew ? "" : task.Place != null ? task.Id : task.Shares, holdMerge: task.HoldMerge,
                // Skyreach chose the agent, so the same request may have gone to another one since.
                asked: IsNamed(task) ? null : "");
        }
        catch (Exception error) when (error is CodexAppServerException or OperationCanceledException or IOException or AgentError or ClaudeError)
        {
            Log.Warning($"Task {id} could not be sent again ({error.GetType().Name}).");
        }
        finally
        {
            // Without another line for it, the old one stays.
            lock (_gate)
                if (result is not { Error: false } && !_tasks.Any(t => t != task && t.Message == task.Message && t.Created > task.EndedAt && t.Problem != BecameBusy)) task.Dismissed = false;
            Changed?.Invoke();
        }
        return result is { Error: false };
    }

    /// <summary>Take a task that has ended off the list. Its result still comes. One that pauses the queue only loses its card: the queue stays paused, and nothing that is open counts as settled.</summary>
    public void Dismiss(string id)
    {
        if (id.StartsWith(MergePrefix, StringComparison.Ordinal)) _merges.Update(id[MergePrefix.Length..], m => m with { Dismissed = true });
        lock (_gate)
            if (_tasks.FirstOrDefault(t => t.Id == id && t.Ended != null) is { } task)
            {
                if (task.Dismissed || task.Hidden) return;
                if (PausedBy(task) != null)
                {
                    task.Hidden = true;
                    if (!Save()) task.Hidden = false;
                    Log.Info($"The card of task {id} was taken off the list. The queue stays paused");
                    Changed?.Invoke();
                    return;
                }
                var (tasks, merges) = Owned(task);
                if (!task.IsOpen && merges.Any(IsUnderWay)) return;
                // The card stands for these as well.
                foreach (var merge in merges.Where(m => m.NeedsUser)) _merges.Update(merge.Id, m => m with { Dismissed = true });
                var open = tasks.Prepend(task).Where(t => t is { IsOpen: true, Dismissed: false }).ToList();
                task.Dismissed = true;
                if (!task.Reported) task.Hidden = true;
                foreach (var one in open)
                {
                    one.Dismissed = true;
                }
                Save();
            }
        Changed?.Invoke();
    }

    // Tasks that wait for another one

    /// <summary>
    /// The user asked for these together with the task that has just ended, so no report decides about them. Call it inside the lock. The returned
    /// tasks have to be started after this is saved, or a restart would send them again.
    /// </summary>
    private List<AgentTask> SettleFollowUps(AgentTask first)
    {
        var waiting = _tasks.Where(t => t.Ended == null && t.After == first.Id).ToList();
        if (waiting.Count == 0) return [];
        if (!Verified(first) && !_denied)
        {
            first.Next = "Following work was not sent and waits for verification: " + Names(waiting);
            return [];
        }
        if (first.Ended == "completed" && !_denied)
        {
            // What is not sent yet keeps its own countdown or confirmation. It only has nothing to wait for after that.
            var drafts = waiting.Where(t => t.IsDraft).ToList();
            foreach (var task in drafts) task.After = null;
            waiting = [.. waiting.Except(drafts)];
            foreach (var task in waiting) (task.After, task.Delivery, task.QueuedAt, task.StartedAt) = (null, Delivery.Sending, task.StartedAt ?? task.Created, UtcNow);
            first.Next = string.Join(" ", new[] { waiting.Count == 0 ? "" : "Skyreach now sends what the user had asked for to follow this task. Do not send it again: " + Names(waiting) + ".",
                drafts.Count == 0 ? "" : "What was to follow this task is still a draft and was not sent: " + Names(drafts) + "." }.Where(t => t.Length > 0));
            return waiting;
        }
        var problem = first.Ended == "completed" ? NotAllowed : FirstNotCompleted;
        foreach (var task in waiting) DropFollowUp(task, problem, report: false);
        first.Next = "What was to follow this task was not sent" + (first.Ended == "completed" ? ", because giving work to other chats is turned off in Settings: " : ": ") + Names(waiting);
        return [];

        static string Names(List<AgentTask> tasks) => string.Join("; ", tasks.Select(t => $"{t.Label} (task {t.Id})"));
    }

    private void StartFollowUps(List<AgentTask> tasks)
    {
        foreach (var task in tasks)
        {
            Log.Info($"Task {task.Id} starts, because the task before it is completed");
            _ = RunAsync(task, stop => DeliverAsync(task, stop));
        }
    }

    /// <summary>A task that waits for another one will not be sent, and neither will what waits for it.</summary>
    private void DropFollowUp(AgentTask task, string problem, bool report, string ending = "failed")
    {
        lock (_gate)
        {
            if (task.Ended != null) return;
            EndCountdown(task);
            task.IsDraft = false;
            (task.After, task.Problem, task.Delivery, task.EndedAt, task.Reported) = (null, problem, Delivery.NotSent, DateTime.UtcNow, !report);
            task.Ended = ending;
            SettleFollowUps(task);
        }
    }

    private bool CancelFollowUp(AgentTask task)
    {
        lock (_gate)
        {
            if (task is not { After: not null, Ended: null }) return false;
            DropFollowUp(task, "Stopped", report: false, "stopped");
        }
        Save();
        Changed?.Invoke();
        return true;
    }
}

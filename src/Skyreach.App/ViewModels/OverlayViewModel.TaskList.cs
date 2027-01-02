using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

public enum TaskMark
{
    Info, Completed, Stopped, Settled, Failed, Attention, Draft, Queued, Running, Checking, Blocked, Recovering
}

public enum QuotaLevel { Unknown, Plenty, Low, Critical, UsedUp }

/// <summary>An account that a task can be given to, with what it has left. It is updated in place, so that its button stays.</summary>
public sealed partial class AgentOption(Choice account) : ObservableObject
{
    public Choice Account { get; } = account;
    /// <summary>The account's own usage rows, for the hover tooltip.</summary>
    public UsageAgent Usage { get; } = new(account.Value, account.Label);
    [ObservableProperty] private bool _selected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPlenty), nameof(IsLow), nameof(IsCritical))] private QuotaLevel _level;
    /// <summary>Remaining percentage or exhausted notice; empty when unknown.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasQuota))] private string _quota = "";
    [ObservableProperty] private string _tip = account.Label;
    public bool HasQuota => Quota.Length > 0;
    public bool IsPlenty => Level == QuotaLevel.Plenty;
    public bool IsLow => Level == QuotaLevel.Low;
    public bool IsCritical => Level is QuotaLevel.Critical or QuotaLevel.UsedUp;

    internal void Show(AgentTasks.AccountQuota quota, DateTime now)
    {
        Level = quota.Left is not { } left ? QuotaLevel.Unknown : quota.IsUsedUp ? QuotaLevel.UsedUp
            : UsageAgent.Critical(100 - left) ? QuotaLevel.Critical : UsageAgent.High(100 - left) ? QuotaLevel.Low : QuotaLevel.Plenty;
        Quota = Level switch
        {
            QuotaLevel.Unknown => "",
            QuotaLevel.UsedUp => T("Quota used up"),
            _ => $"{OverlayViewModel.Percent(quota.Left!.Value)}%"
        };
        Usage.Announced = quota.Announced;
        OverlayViewModel.ShowUsage(Usage, quota.Limits ?? new(Account.Value, [], default), now);
        var lines = new List<string> { Account.Label };
        if (Usage.Rows.Count > 0)
            foreach (var row in Usage.Rows)
                lines.Add(string.Join(" · ", new[] { row.Group, row.Window, row.Text, row.Resets }.Where(t => t.Length > 0)));
        else if (Usage.Note.Length > 0)
            lines.Add(Usage.Note);
        else
            lines.Add(Level switch
            {
                QuotaLevel.Unknown => T("Quota unknown"),
                QuotaLevel.UsedUp => T("Quota used up"),
                _ => T("{0}% left", OverlayViewModel.Percent(quota.Left!.Value))
            });
        Tip = string.Join("\n", lines);
    }
}

/// <summary>One line of the task list. It is updated in place, so a button does not change under the mouse.</summary>
public sealed partial class TaskItem(string id) : ObservableObject
{
    /// <summary>It changes when another task continues this one. The line stays the same.</summary>
    public string Id { get; internal set; } = id;
    public bool IsSearch => Id == "main-search";
    [ObservableProperty] private bool _canChooseAgent;
    [ObservableProperty] private string _agentNotice = "";
    /// <summary>The best one first, by the order in which Skyreach itself chooses. One that has nothing left is only there while it has the task.</summary>
    public ObservableCollection<AgentOption> AgentChoices { get; } = [];
    /// <summary>The one that has the task, or that is chosen in its open editor.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedAgent), nameof(InlineMetadata), nameof(InlineFields), nameof(InlineTime), nameof(CardNote))]
    private AgentOption? _assigned;
    public Choice? SelectedAgent => Assigned?.Account;
    [ObservableProperty] private string _assignmentTip = "";
    [ObservableProperty] private string _modelSummary = "";
    /// <summary>All accounts whose quota the card depends on, also those that it does not show now.</summary>
    internal string[] QuotaApps = [];

    internal AgentTaskView? Editable;
    private AgentTaskView? _original;
    /// <summary>Who can take over a task that waits for its usage limit. Nothing happens without a click.</summary>
    public ObservableCollection<AgentOption> SwitchChoices { get; } = [];
    [ObservableProperty] private bool _offersSwitch;

    internal void ShowSwitchOffers(AgentTasks agents, IReadOnlyList<DraftTarget> offers, DateTime now)
    {
        List<AgentOption> shown = [];
        if (offers.Count > 0)
            foreach (var quota in agents.RankAccounts(Id, offers.Select(o => o.App)).Where(q => !q.IsUsedUp))
            {
                var account = new Choice(quota.App, offers.First(o => o.App == quota.App).Name);
                var option = SwitchChoices.FirstOrDefault(c => c.Account == account) ?? new(account);
                option.Show(quota, agents.UsageLimits?.Now() ?? now);
                shown.Add(option);
            }
        OverlayViewModel.Arrange(SwitchChoices, shown);
        OffersSwitch = shown.Count > 0;
    }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowChoices))]
    private bool _editingAssignment;
    /// <summary>The user has opened the accounts of this draft. Until then, its card only shows the one that it has.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowChoices))]
    private bool _choosingAgent;
    public bool ShowChoices => EditingAssignment || ChoosingAgent && CanSend;
    partial void OnCanSendChanged(bool value) { if (!value) ChoosingAgent = false; }

    /// <param name="own">The accounts that stay, whatever they have left: nobody but the user takes a task from the one it has.</param>
    private void Options(AgentTasks agents, DraftTargets? targets, string app, Choice[] own, DateTime now)
    {
        var quotaNow = agents.UsageLimits?.Now() ?? now;
        var choices = targets?.Choices ?? [];
        var accounts = choices.Where(a => a.Reason.Length == 0).Select(a => new Choice(a.App, a.Name)).ToList();
        accounts.AddRange(own.Where(o => o.Value.Length > 0 && o.Label.Length > 0 && accounts.All(a => a.Value != o.Value)));
        QuotaApps = targets == null ? [] : [.. accounts.Select(a => a.Value)];
        var ranked = agents.RankAccounts(Id, accounts.Select(a => a.Value));
        var (shown, hidden) = (new List<AgentOption>(), new List<string>());
        foreach (var quota in ranked)
        {
            var account = accounts.First(a => a.Value == quota.App);
            if (quota.IsUsedUp && own.All(o => o.Value != quota.App))
            {
                hidden.Add(account.Label + (quota.Window?.Resets is { } at ? $" ({OverlayViewModel.ResetsIn(at - quotaNow)})" : ""));
                continue;
            }
            var option = AgentChoices.FirstOrDefault(c => c.Account == account) ?? new(account);
            option.Show(quota, quotaNow);
            option.Selected = quota.App == app;
            shown.Add(option);
        }
        OverlayViewModel.Arrange(AgentChoices, shown);
        Assigned = AgentChoices.FirstOrDefault(c => c.Selected);
        CanChooseAgent = choices.Any(c => c.Reason.Length == 0) && shown.Any(c => !c.Selected);
        AgentNotice = string.Join("\n", choices.Where(a => a.Reason.Length > 0).Select(a => $"{a.Name} · {a.Reason}")
            .Prepend(hidden.Count > 0 ? T("Quota used up: {0}", string.Join(", ", hidden)) : "").Prepend(targets?.Note ?? "").Where(s => s.Length > 0));
    }

    // A phone reads the same ranked choices without opening or changing the PC editor.
    internal static IEnumerable<AgentOption> HandoffChoices(AgentTasks agents, AgentTaskView task)
    {
        if (task is not { Stage: AgentTaskStage.WaitsForReset, CanSwitchAtLimit: true, ResumeAt: not null }) return [];
        var picker = new TaskItem(task.Id);
        picker.ShowEditor(agents, task, DateTime.UtcNow);
        return picker.AgentChoices.Where(c => !c.Selected);
    }

    internal void BeginAssignment(AgentTasks agents)
    {
        if (!CanEdit || Editable == null) return;
        _original = Editable;
        EditingAssignment = true;
        ShowEditor(agents, _original, DateTime.UtcNow);
    }

    private void ShowEditor(AgentTasks agents, AgentTaskView original, DateTime now)
    {
        Options(agents, agents.Targets(Id, queued: true), original.App, [new(original.App, agents.AppName(original.App))], now);
        if (original.Schedule.Length > 0) AgentNotice = T("The schedule sets the agent for this run.");
    }

    internal string? ApplyAssignment(AgentTasks agents, string app)
    {
        if (_original is not { } original) return null;
        if (app == original.App)
        {
            CloseAssignment();
            return null;
        }
        if (!AgentChoices.Any(c => c.Account.Value == app)) return null;
        // The model that the task asked for belongs to the account that it had.
        var error = agents.SaveAssignment(original, app, new(), picked: true);
        if (error == null || original.CanSwitchAtLimit) CloseAssignment();
        return error;
    }

    internal void CloseAssignment()
    {
        _original = null;
        EditingAssignment = false;
        AgentChoices.Clear();
        (Assigned, CanChooseAgent, AgentNotice, QuotaApps) = (null, false, "", []);
    }

    internal void UpdateAssignment(AgentTasks agents, AgentTaskView task, DateTime now)
    {
        Editable = task.CanEditQueue || task.CanSwitchAtLimit ? task : null;
        if (_original != null)
        {
            if (Editable?.Id == _original.Id && !task.CanSend)
            {
                ShowEditor(agents, _original, now);
                return;
            }
            CloseAssignment();
        }
        if (task.CanSend) Options(agents, agents.TargetsForDraft(task.Id), task.App, [new(task.App, task.AppName)], now);
        else if (AgentChoices.Count > 0) CloseAssignment();
        AssignmentTip = Assigned == null ? "" : string.Join("\n", new[] { Assigned.Tip, task.Selection, CanChooseAgent ? T("Change the agent") : AgentNotice }.Where(t => t.Length > 0));
    }
    internal Action<string>? ChooseAgent;
    [RelayCommand]
    private void PickAgent(string app)
    {
        // To choose the one that it has already is an answer as well.
        if (app == SelectedAgent?.Value)
        {
            if (EditingAssignment) CloseAssignment();
            else ChoosingAgent = false;
        }
        else if (CanChooseAgent && AgentChoices.Any(c => c.Account.Value == app))
            ChooseAgent?.Invoke(app);
    }
    internal string App = "", AppName = "", ChatId = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Tip))] private string _summary = "";
    /// <summary>The two parts of <see cref="State"/>: how it goes, which stands out, and the rest.</summary>
    [ObservableProperty] private string _stage = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Line))] private string _place = "";
    /// <summary>The state, how long it takes, and the app and project.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FullState), nameof(Tip))] private string _state = "";
    /// <summary>What it has used, such as "184k · $0.42". <see cref="NoTokens"/> when its agent did not tell, and empty while nothing can be said.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FullState))] private string _tokens = "";
    /// <summary>The same for the tip of the ring. The entry itself does not show the number.</summary>
    [ObservableProperty] private UsageFacts? _facts;
    internal UsageFacts? BaseFacts;
    internal ApiUsage? Reading;
    internal const string NoTokens = "–";
    /// <summary>The branch, for the details only. The entry shows just an unusual one.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FullState))] private string _branchDetail = "";
    /// <summary>How long it waited before its agent began, which is no part of the time in the list.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FullState))] private string _queueTime = "";
    /// <summary>For the details, which have no other place for the branch, the time in the queue and the tokens.</summary>
    public string FullState => string.Join(" · ", new[] { State, BranchDetail, QueueTime, FinishedAt, Tokens == NoTokens ? "" : Tokens }.Where(t => t.Length > 0));
    /// <summary>The waiting tasks that can take this one in.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanJoin))] private IReadOnlyList<Choice> _joinChoices = [];
    public bool CanJoin => JoinChoices.Count > 0;
    /// <summary>It can start now in a worktree of its own.</summary>
    [ObservableProperty] private bool _canRunParallel;
    [ObservableProperty] private string _parallelTip = "";
    /// <summary>The waiting task that the agent recommends for this draft, or "".</summary>
    internal string FitInto = "";
    /// <summary>That task and why, or "".</summary>
    [ObservableProperty] private string _fit = "";
    [ObservableProperty] private string _fitLabel = "";
    internal Action<string>? JoinInto;
    [RelayCommand] private void Join(string id) => JoinInto?.Invoke(id);
    /// <summary>The account of its agent, for the ring. Null when it has no limits that Skyreach can read.</summary>
    [ObservableProperty] private UsageAgent? _usage;
    /// <summary>What the user should know or do. Empty when all is well.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Tip), nameof(ShowDetail), nameof(Remark))] private string _detail = "";
    /// <summary>What its agent does now, such as "Bash: dotnet test". Empty when nothing tells.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Line), nameof(Tip))] private string _step = "";
    /// <summary>How long nothing has come from its agent, once that is long.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CardAlert), nameof(Tip))] private string _stalled = "";
    /// <summary>The same as a part of the second line.</summary>
    public string CardAlert => Stalled.Length == 0 ? "" : " · " + Stalled;
    /// <summary>The user has to act or decide: it asks, waits to be sent, or ended without being settled. Everything else is routine and takes little room.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Line), nameof(ShowDetail), nameof(Remark))] private bool _isAttention;
    /// <summary>The small view only has room for what waits for the user now.</summary>
    [ObservableProperty] private bool _isShown = true;
    /// <summary>It waits for something that only the user can do, so it is above the results and the other work.</summary>
    internal bool IsPinned { get; set; }
    internal bool HasLocalReview { get; set; }
    /// <summary>Its work is over but not settled, and queued tasks wait for that. The card stays at the very top until it is settled.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowBlockerWarning), nameof(ShowBlockerProgress))] private bool _isBlocker;
    /// <summary>Somebody settles it now, and nobody else is needed for that.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowBlockerWarning), nameof(ShowBlockerProgress))] private bool _blockerHandled;
    public bool ShowBlockerWarning => IsBlocker && !BlockerHandled;
    public bool ShowBlockerProgress => IsBlocker && BlockerHandled;
    [ObservableProperty] private TaskMark _mark;

    internal static TaskMark ReportMark(TaskReport? report) => report switch
    {
        null or { Disposition: "dismissed" or "transferred" or "archived" } => TaskMark.Info,
        { IsDone: true } => TaskMark.Completed,
        { HasFailed: true } => TaskMark.Failed,
        { IsStopped: true } => TaskMark.Stopped,
        { IsHere: true } => TaskMark.Queued,
        { IsUnresolved: true, IsWaiting: false } when report.Work?.Owner is null or "user" => TaskMark.Attention,
        { IsUnverified: true } or { IsIncomplete: true } => TaskMark.Attention,
        _ => TaskMark.Info
    };
    /// <summary>The open points can be checked again in the same chat.</summary>
    [ObservableProperty] private bool _canVerify;
    internal string ProjectKey = "", Project = "";
    internal bool Paused, HasQueue;
    internal DateTime Submitted;
    internal int Position;
    [ObservableProperty] private bool _queuedOnDesktop;
    [ObservableProperty] private string _accessibleName = "";
    internal TaskTab? Tab;
    [ObservableProperty] private MergeAction[] _mergeActions = [];
    [ObservableProperty] private string _mergeError = "";
    [ObservableProperty] private TaskReport? _finished;
    /// <summary>It is done, and the user has not opened its result yet.</summary>
    [ObservableProperty] private bool _unread;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(InlineMetadata), nameof(InlineFields), nameof(InlineTime), nameof(CardNote))]
    private string _metadata = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(InlineMetadata), nameof(InlineFields), nameof(InlineTime), nameof(CardNote))]
    private string _metadataWithoutAgent = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(InlineTime), nameof(CardNote))]
    private string _cardTime = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CardNote))]
    private string _cardReason = "";
    /// <summary>The reason is something for the user, so it is no quiet part of the line.</summary>
    [ObservableProperty] private bool _reasonStands;
    // Keep the complete caption. Only the visible row shares its account label with the picker.
    public string Caption => string.Join(" · ", new[] { Metadata, CardTime, Stalled, CardReason }.Where(s => s.Length > 0));
    [ObservableProperty, NotifyPropertyChangedFor(nameof(InlineFields))]
    private string _runningProject = "";
    public string InlineFields => RunningProject.Length > 0 && InlineMetadata.StartsWith(RunningProject + " · ", StringComparison.Ordinal)
        ? InlineMetadata[RunningProject.Length..] : InlineMetadata;
    public string InlineMetadata => SelectedAgent == null ? Metadata : MetadataWithoutAgent;
    public string InlineTime => CardTime.Length == 0 || InlineMetadata.Length == 0 ? CardTime : " · " + CardTime;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CardNote))] private string _extraReason = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CardNote))] private bool _hideDependency;
    public string CardNote => ExtraReason.Length > 0 || HideDependency ? "" :
        CardReason.Length == 0 || InlineMetadata.Length + CardTime.Length == 0 ? CardReason : " · " + CardReason;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FullState))] private string _finishedAt = "";
    [ObservableProperty] private bool _showCombine;
    /// <summary>The place without the model and the project, which the step takes the room of.</summary>
    internal string ShortPlace = "";
    /// <summary>What follows the stage in the entry.</summary>
    public string Line => Step.Length > 0 && !IsAttention ? $"{ShortPlace} · {Step}" : Place;
    /// <summary>It is over and left something open.</summary>
    public bool Tracked { get; set; }
    public bool ShowInMini => IsAttention && !IsEnded && !IsDraft && !IsPendingDispatch;
    public bool ShowDetail => IsAttention && Detail.Length > 0;
    /// <summary>The same in one quiet line, for an entry that needs nothing. The stage of one that waits for its limit says it already.</summary>
    public string Remark => IsAttention || IsWaitingForReset ? "" : Detail.ReplaceLineEndings(" · ");
    /// <summary>All of it, because the entry can be cut.</summary>
    public string Tip => string.Join("\n", new[] { Summary, State, Step, Stalled, Detail }.Where(t => t.Length > 0));
    [ObservableProperty] private bool _isRunning;
    /// <summary>The agent works on it right now. A running task can also still be on its way, or be looked for after a restart.</summary>
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private bool _isEnded;
    /// <summary>It has not started, or stands still until something else is over. Nothing is needed from the user.</summary>
    [ObservableProperty] private bool _isWaiting;
    [ObservableProperty] private bool _needsUser;
    /// <summary>It is over, and only something outside still runs. The user is not needed.</summary>
    [ObservableProperty] private bool _waitsForOutside;
    [ObservableProperty] private bool _isDone;
    [ObservableProperty] private bool _hasFailed;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StopsNow), nameof(OffersStop))] private bool _canStop;
    /// <summary>Its agent has begun, so stopping it loses work and the card asks once more.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StopsNow), nameof(OffersStop))] private bool _hasBegun;
    /// <summary>The card asks whether to stop it.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(OffersStop))] private bool _askingStop;
    public bool StopsNow => CanStop && !HasBegun;
    public bool OffersStop => CanStop && HasBegun && !AskingStop;
    partial void OnCanStopChanged(bool value) { if (!value) AskingStop = false; }
    partial void OnHasBegunChanged(bool value) { if (!value) AskingStop = false; }
    [ObservableProperty] private bool _canRetry;
    [ObservableProperty] private bool _canContinue;
    [ObservableProperty] private bool _continueAfterTimeout;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowAnswer))] private string _question = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowAnswer))] private string _answer = "";
    public bool ShowAnswer => Question.Length > 0 || Answer.Length > 0;
    /// <summary>The question that the words in the box belong to.</summary>
    internal string AnswerTo = "";
    [ObservableProperty] private bool _movable;
    [ObservableProperty] private bool _canResumeProject;
    [ObservableProperty] private string _resumeLabel = "";
    [ObservableProperty] private string? _resumeTip;
    /// <summary>It is over, and its project or a merge waits until the user decides about it.</summary>
    public bool HoldsOthers { get; set; }
    internal string Requirements = "";
    [ObservableProperty] private bool _canDismiss;
    [ObservableProperty] private string _dismissTip = "";
    /// <summary>Skyreach started it by a schedule.</summary>
    [ObservableProperty] private bool _isScheduled;
    /// <summary>It is late, and the user decides whether it runs.</summary>
    [ObservableProperty] private bool _canRun;
    /// <summary>It hit a usage limit and waits to auto-resume after reset.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Remark))] private bool _isWaitingForReset;
    /// <summary>Awaiting user confirmation before launching the sub-agent.</summary>
    [ObservableProperty] private bool _isDraft;
    /// <summary>Counting down before auto-launching unless cancelled or amended.</summary>
    [ObservableProperty] private bool _isPendingDispatch;
    /// <summary>The countdown does not run now, because the user speaks or the reply is not over.</summary>
    [ObservableProperty] private bool _isCountdownHeld;
    /// <summary>User can click Send / Send now to dispatch directly in C#.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowChoices))] private bool _canSend;
    [ObservableProperty] private bool _canEdit;
    [ObservableProperty] private TaskItem? _investigation;
    [ObservableProperty] private string _sendLabel = "";
    /// <summary>What a draft is about, in the user's language and with its key points first. The card shows the beginning.</summary>
    [ObservableProperty] private string _notes = "";
    [ObservableProperty] private string _stopLabel = "";
}

/// <summary>The work that other chats do for the user. It stays visible until it is done, whatever the open chat shows.</summary>
public sealed partial class OverlayViewModel
{
    [ObservableProperty] private DateTime _cardNow = DateTime.UtcNow;
    private const int TaskRefreshSeconds = 15;

    public ObservableCollection<TaskItem> Tasks { get; } = [];
    public ObservableCollection<TaskItem> ActiveTasks { get; } = [];
    public ObservableCollection<TaskItem> EndedTasks { get; } = [];
    private IEnumerable<TaskItem> FinishedTasks => EndedTasks.Where(t => !t.Tracked);
    /// <summary>The tasks that need the user now. A card in the conversation about another one is only history.</summary>
    [ObservableProperty] private IReadOnlyList<string> _tasksWithNeeds = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTasks))] private bool _taskNeedsUser;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTasks))] private bool _hasPendingDispatch;
    public bool HasTasks => ActiveTasks.Count > 0;
    // Attention and the pet-to-panel grace period can keep the small view visible
    // after an exit. Task updates alone must never open its list.
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTasks))] private bool _overSmallView;
    public bool ShowTasks => HasPinnedPrompt || (IsExpanded ? (!HasOpenTask || HasPendingDispatch) && (HasTasks || _manualPauses.Count > 0) : OverSmallView && ActiveTasks.Any(t => t.ShowInMini));
    private int _taskTicks;

    partial void OnIsExpandedChanged(bool value)
    {
        // The details stay open for the next time.
        if (value)
        {
            RefreshOpenTask();
        }
        OnPropertyChanged(nameof(ShowTasks));
        OnPropertyChanged(nameof(ShowChatNotice));
        UpdateVisibleTasks();
    }

    private void TickTasks()
    {
        UpdateSearch(DateTime.UtcNow);
        ExpireTaskNotice(DateTime.UtcNow);
        UpdateCountdownHold(DateTime.UtcNow);
        _host.Agents.CheckPendingDispatches();
        if (++_taskTicks % TaskRefreshSeconds == 0) CardNow = DateTime.UtcNow;
        if (Tasks.Count > 0 && (HasPendingDispatch || _taskTicks % TaskRefreshSeconds == 0)) RefreshTasks();
        // What a task writes raises no event, so that a fast one does not keep the overlay busy.
        else if (IsExpanded)
        {
            foreach (var task in ActiveTasks)
                if (task.IsRunning)
                {
                    FillStep(task, _host.Agents.StepOf(task.Id), DateTime.UtcNow);
                    if (task.BaseFacts is { } facts && _host.Agents.UsageOf(task.Id) is { } reading && reading != task.Reading)
                    {
                        task.Reading = reading;
                        task.Facts = WithUsage(facts, reading);
                    }
                }
            RefreshOpenTask();
        }
    }

    private static void FillStep(TaskItem item, AgentStep? step, DateTime now) =>
        (item.Step, item.Stalled) = (step?.Text ?? "", step?.Stalled(now) is { } quiet ? T("no progress for {0}", Elapsed(quiet)) : "");

    internal void RefreshTasks()
    {
        var (tasks, now) = (_host.Agents.Snapshot(out _manualPauses), DateTime.UtcNow);
        // What has not started yet is no work, and what this conversation does itself is counted with it.
        _log.Tasks(ChatKey, tasks.Where(t => !t.Here && t.Stage != AgentTaskStage.WaitsForReset && !(t.NeverSent && t.Ended == null)).ToList(), now);
        RefreshPermissions();
        ShowTaskList(tasks, now);
        if (_taskOnItsWay.Length == 0) return;
        _taskOnItsWay = "";
        RefreshSending();
    }

    private string _workVersion = "";
    public Func<TaskReport, TaskReport> ReviewReport => report => _host.Agents.ReviewedReport(report);

    // Keep the inputs to the current cards together. A second agent snapshot can already
    // belong to another continuation or a different set of pending actions.
    private IReadOnlyList<AgentTaskView> _taskSnapshot = [];

    internal void ShowTaskList(IReadOnlyList<AgentTaskView> tasks, DateTime now)
    {
        _taskSnapshot = tasks;
        CardNow = now;
        var version = string.Join(' ', tasks.Where(t => t.Work != null).Select(t => $"{t.Id}:{t.Work!.Revision}:{t.Work.Handling}"));
        if (version != _workVersion)
        {
            _workVersion = version;
            OnPropertyChanged(nameof(ReviewReport));
        }
        // Snapshot already applies dismissal, takeover and archive rules.
        var shown = tasks;
        if (IsReplyPending && tasks.Any(t => t.Ended == null && t.Project == T("Side chat") && !Tasks.Any(old => old.Id == t.Id)))
        {
            _delegatedSearch = true;
            _searchCard = null;
            OnPropertyChanged(nameof(Activity));
        }
        for (var i = 0; i < shown.Count; i++)
        {
            var at = i;
            while (at < Tasks.Count && Tasks[at].Id != shown[i].Id && !shown[i].Continues.Contains(Tasks[at].Id)) at++;
            if (at == Tasks.Count) Tasks.Insert(i, new TaskItem(shown[i].Id));
            else if (at != i) Tasks.Move(at, i);
            if (Tasks[i].Id != shown[i].Id)
            {
                if (OpenTask == Tasks[i]) _reported = null;
                Tasks[i].Id = shown[i].Id;
                Tasks[i].Answer = Tasks[i].AnswerTo = "";
            }
            Fill(Tasks[i], shown[i], now);
        }
        while (Tasks.Count > shown.Count) Tasks.RemoveAt(Tasks.Count - 1);
        for (var i = 0; i < shown.Count; i++)
            Tasks[i].Investigation = shown[i].InvestigationId is { } id && Tasks[i].IsDraft
                ? Tasks.FirstOrDefault(t => t.Id == id) : null;
        Arrange();
        if (OpenTask != null && !OpenTask.IsEnded && _reported == null && !Tasks.Contains(OpenTask)) OpenTask = null;
        RefreshOpenTask();
        ReadQuotas();
        ExpireTaskNotice(now);
        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(ShowChatNotice));
    }

    // Submission order supplies each project's slots. Scheduler order fills only those slots.
    private void Arrange()
    {
        var active = Tasks.Where(t => t.Unread || !t.IsEnded || t.IsBlocker || t.ContinueAfterTimeout || t.MergeActions.Length > 0 || t.HoldsOthers || t == OpenTask && _reported == null && t != _justRead)
            // What holds up other work comes first. Then what waits for the user, and of that the drafts, because a countdown ends by itself.
            .OrderBy(t => t.IsBlocker ? -1 : t.IsPinned ? t.CanSend ? 0 : 1 : t.Unread ? 2 : 3).ThenByDescending(t => t.Unread && !t.IsBlocker ? t.Finished?.Ended : null)
            .ThenBy(t => !t.IsPinned && t.QueuedOnDesktop).ThenBy(t => t.Submitted).ToList();
        if (_searchCard != null) active.Insert(active.TakeWhile(t => t.IsPinned || !t.QueuedOnDesktop).Count(), _searchCard);
        // Each part of the list has the order of the queue for itself. Nothing else about the queue changes.
        foreach (var pinned in new[] { true, false })
        {
            var lines = active.Where(t => t.QueuedOnDesktop && t.Movable && t.IsPinned == pinned)
                .GroupBy(t => t.ProjectKey, ProjectComparer)
                .ToDictionary(g => g.Key, g => new Queue<TaskItem>(g.OrderBy(t => t.Position)), ProjectComparer);
            for (var i = 0; i < active.Count; ++i)
                if (active[i] is { QueuedOnDesktop: true, Movable: true } row && row.IsPinned == pinned)
                    active[i] = lines[row.ProjectKey].Dequeue();
        }
        Arrange(ActiveTasks, active);
        Desk?.TasksChanged();
        Arrange(EndedTasks, Tasks.Where(t => t.Tab == TaskTab.Completed).ToList());
        TaskNeedsUser = Tasks.Any(t => t is { IsAttention: true, IsEnded: false, IsPendingDispatch: false });
        HasPendingDispatch = Tasks.Any(t => t.IsPendingDispatch);
        var needs = Tasks.Where(t => t.IsAttention && t.NeedsUser).Select(t => t.Id).ToList();
        if (!needs.SequenceEqual(TasksWithNeeds)) TasksWithNeeds = needs;
        UpdateProjects();
        OnPropertyChanged(nameof(ShowTasks));
    }

    /// <summary>In place and with as few moves as possible. An entry that stays keeps its buttons, its focus and its open menus.</summary>
    internal static void Arrange<T>(ObservableCollection<T> list, IReadOnlyList<T> wanted) where T : class
    {
        var places = new Dictionary<T, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < wanted.Count; i++) places.Add(wanted[i], i);
        for (var i = list.Count - 1; i >= 0; i--)
            if (!places.ContainsKey(list[i])) list.RemoveAt(i);
        if (list.Zip(list.Skip(1)).Any(p => places[p.First] > places[p.Second]))
        {
            // The longest part that is in order already stays where it is.
            var (length, before) = (new int[list.Count], new int[list.Count]);
            var last = 0;
            for (var i = 0; i < list.Count; i++)
            {
                (length[i], before[i]) = (1, -1);
                for (var j = 0; j < i; j++)
                    if (places[list[j]] < places[list[i]] && length[j] >= length[i]) (length[i], before[i]) = (length[j] + 1, j);
                if (length[i] > length[last]) last = i;
            }
            var stays = new HashSet<T>(ReferenceEqualityComparer.Instance);
            for (var i = last; i >= 0; i = before[i]) stays.Add(list[i]);
            var (here, next) = (list.ToHashSet<T>(ReferenceEqualityComparer.Instance), 0);
            foreach (var entry in wanted)
            {
                if (!here.Contains(entry)) continue;
                var at = list.IndexOf(entry);
                if (!stays.Contains(entry))
                {
                    var to = at < next ? next - 1 : next;
                    if (to != at) list.Move(at, to);
                    at = to;
                }
                next = at + 1;
            }
        }
        for (var i = 0; i < wanted.Count; i++)
            if (i == list.Count || !ReferenceEquals(list[i], wanted[i])) list.Insert(i, wanted[i]);
    }

    private readonly Dictionary<string, DateTime> _quotaAsked = [];

    /// <summary>Keeps what the cards tell about the accounts recent. Without such a card nothing is asked.</summary>
    private void ReadQuotas()
    {
        if (!IsExpanded || _usageIsMadeUp || _host.Agents.UsageLimits is not { } limits) return;
        foreach (var app in ActiveTasks.SelectMany(t => t.QuotaApps).Distinct())
        {
            // A reading that never gets newer must not be asked for again and again.
            if (limits.Now() - _quotaAsked.GetValueOrDefault(app) < TimeSpan.FromMinutes(1)) continue;
            var reading = limits.ReadAsync(app);
            if (reading.IsCompleted) continue;
            _quotaAsked[app] = limits.Now();
            _ = ShowAsync(reading);
        }

        async Task ShowAsync(Task reading)
        {
            await reading;
            RefreshTasks();
        }
    }

    /// <summary>The hover tooltip of an account choice opens. Refresh its limits unless recent.</summary>
    internal void LookAtOptionUsage(AgentOption option)
    {
        if (_usageIsMadeUp || _host.Agents.UsageLimits is not { } limits) return;
        _ = ReadOptionUsageAsync(option, limits);
    }

    private async Task ReadOptionUsageAsync(AgentOption option, UsageLimits limits)
    {
        var app = option.Account.Value;
        var before = option.Usage.Limits;
        var reading = limits.RefreshAsync(app);
        if (!reading.IsCompleted)
        {
            if (limits.Known(app) is { } known) ShowUsage(option.Usage, known, limits.Now());
            option.Usage.Note = T("Reading…");
        }
        var fresh = await reading;
        if (fresh != before || option.Usage.Note == T("Reading…"))
            RefreshTasks();
    }

    private void Fill(TaskItem item, AgentTaskView task, DateTime now)
    {
        (item.App, item.AppName, item.ChatId, item.Summary) = (task.App, task.AppName, task.ChatId, task.Summary);
        if (!item.MergeActions.SequenceEqual(task.MergeActions))
        {
            item.MergeActions = task.MergeActions;
            item.MergeError = "";
        }
        var isDraftStage = task.Stage is AgentTaskStage.Draft or AgentTaskStage.PendingDispatch;
        var state = task.Stage switch
        {
            AgentTaskStage.Draft => T("Awaiting confirmation"),
            AgentTaskStage.PendingDispatch when task.CountdownLeft is { } left =>
                T(task.CountdownPaused ? "Paused · {0}s left" : "{0}s countdown starts after the reply", Math.Max(1, (int)Math.Ceiling(left.TotalSeconds))),
            AgentTaskStage.PendingDispatch => task.DispatchAt is { } sendAt && sendAt > now
                ? T("Sending in {0}s", Math.Max(1, (int)Math.Ceiling((sendAt - now).TotalSeconds)))
                : T("Sending now"),
            AgentTaskStage.WaitsForTask => T("Starts when “{0}” is done", Shorten(task.WaitsFor)),
            AgentTaskStage.WaitsForReset => task.ResumeAt is { } resumeAt && resumeAt > now
                ? T("Waiting for limit reset · resumes in {0}", Countdown(resumeAt - now))
                : T("Resuming shortly"),
            AgentTaskStage.Reconnecting => T("Reconnecting"),
            AgentTaskStage.Sending => T("Being delivered"),
            AgentTaskStage.Queued => T("Queued, not in effect yet"),
            AgentTaskStage.Working => T("In progress"),
            AgentTaskStage.Quiet => T("In progress, but nothing new for a while"),
            AgentTaskStage.NeedsUser => T("Needs you"),
            AgentTaskStage.Missed => T("Missed"),
            AgentTaskStage.Unconfirmed => T("Delivery not certain"),
            AgentTaskStage.Completed => T("Done"),
            AgentTaskStage.Unfinished => T("Ended, something is open"),
            AgentTaskStage.Unverified => T("Not confirmed"),
            AgentTaskStage.Unresolved => WorkLabel(task.Work, task.Waiting),
            AgentTaskStage.Stopped => T("Stopped"),
            AgentTaskStage.NoLongerFollowed => T("No longer followed"),
            _ => task.CanRetry ? T("Not delivered") : T("Failed")
        };
        item.Submitted = task.Submitted == default ? task.Since : task.Submitted;
        item.Position = task.Position;
        item.Movable = task.Movable;
        item.CanResumeProject = task.CanResumeProject;
        item.ResumeLabel = T(task.FreesFolder ? "Free the folder" : task.CanDetach ? "Remove prerequisite" : "Resume queue");
        item.ResumeTip = task.FreesFolder ? T("The paused task gives up the folder, so that this merge can go on and queued tasks can start. Its unfinished files stay as they are. A merge that changes the same files still waits.") : null;
        item.HoldsOthers = task.PausedProject && task.Ended != null;
        if (task.PausedProject) state = T("Queue paused") + " · " + state;
        if (task.Position > 0) state = $"#{task.Position} · " + state;
        if (task.Schedule.Length > 0) state = T("Scheduled") + " · " + state;
        if (task.Continues.Count > 0) state += " · " + T("continued");
        item.UpdateAssignment(_host.Agents, task, now);
        item.ShowSwitchOffers(_host.Agents, task.SwitchOffers, now);
        var waits = task.Stage is AgentTaskStage.WaitsForTask or AgentTaskStage.WaitsForReset or AgentTaskStage.Queued;
        // Effective can fall back to the requested settings independently for each field.
        // After dispatch, only show what the agent has confirmed.
        var planned = isDraftStage || waits;
        var model = planned || !task.ProposedModel ? task.Effective.Model : "";
        var effort = planned || !task.ProposedEffort ? AgentModelPicker.Level(task.Effective.Effort) : "";
        var name = AgentModels.Tier(model) is { } tier ? AgentModelPicker.TierName(tier) : model;
        item.ModelSummary = isDraftStage
            ? $"{(model.Length > 0 ? model : T("Default"))} · {(effort.Length > 0 ? effort : T("Default"))}"
            : string.Join(" · ", new[] { name, effort }.Where(t => t.Length > 0));
        var chosen = isDraftStage || task.Here ? "" : item.ModelSummary;
        var branch = task.IsUsualBranch ? "" : task.Branch;
        var where = string.Join(" · ", new[] { task.Project, task.AppName, chosen, branch, isDraftStage && task.ChatId.Length > 0 && task.Title.Length > 0 ? Shorten(task.Title) : "" }.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.CurrentCultureIgnoreCase));
        item.BranchDetail = branch.Length > 0 ? "" : task.ChoosesBranch ? T("Auto-select at start") : task.Branch;
        // Once it is over, only the work counts, and no time is better than a wrong one. How long it has waited tells nothing.
        // Neither the queue nor the wait for an approval is work.
        var time = isDraftStage || waits ? null : task.Ended == null && task.Clock is { } clock ? clock.At(now) : task.Ran;
        item.QueueTime = !waits && task.InQueue is { TotalMinutes: >= 1 } queued ? T("Waited {0} in the queue", Elapsed(queued)) : "";
        // For one that waits for its limit, when it goes on says more than how long ago it was sent.
        var when = task is { Stage: AgentTaskStage.WaitsForReset, ResumeAt: { } goesOn } && goesOn > now ? $" · {When(new DateTimeOffset(goesOn, TimeSpan.Zero), now)}" : time is { } spent ? $" · {Elapsed(spent)}" : "";
        item.ShortPlace = string.IsNullOrWhiteSpace(task.AppName) ? when : $"{when} · {task.AppName}";
        (item.Stage, item.Place) = (state, where.Length == 0 ? when : $"{when} · {where}");
        item.State = item.Stage + item.Place;
        var joins = task.Joins.Select(j => new Choice(j.Id, $"#{j.Position} · {Shorten(j.Summary)}")).ToList();
        if (!item.JoinChoices.SequenceEqual(joins)) item.JoinChoices = joins;
        item.JoinInto ??= into =>
        {
            if (_host.Agents.JoinTasks(item.Id, into) != null) ShowError("These tasks can no longer be combined, because one of them has started or changed. Both are kept.");
            RefreshTasks();
        };
        var fit = task.CanSend ? task.Fit : null;
        item.FitInto = fit?.Into ?? "";
        item.FitLabel = fit == null ? "" : T("Combine with #{0}", fit.Position);
        item.Fit = fit == null ? "" : T("Recommended: combine with #{0} · {1}", fit.Position, fit.Summary) + "\n" + fit.Reason;
        item.ChooseAgent ??= app =>
        {
            if (item.EditingAssignment)
            {
                if (item.ApplyAssignment(_host.Agents, app) is { } saveError) ShowError(saveError);
                RefreshTasks();
                return;
            }
            if (_host.Agents.SelectDraftAgent(item.Id, app) is { } error) ShowError(error);
            else item.ChoosingAgent = false;
            RefreshTasks();
        };
        var selection = task.Selection;
        item.Requirements = string.Join("\n", task.Requirements.Select(r => string.Join("\n",
            new[] { $"{r.Id} · {r.Summary}", r.Message, T("Acceptance · {0}", r.Acceptance), r.Reason,
                r.Evidence.Length > 0 ? $"{(r.Outcome == "pass" ? "✓" : "…")} {r.Revision} · {r.Configuration} · {r.Evidence}" : "" }.Where(s => s.Length > 0))));
        var additions = task.Requirements.Skip(1).Select(r => $"+ {r.Summary} · {r.Reason}");
        item.Notes = string.Join("\n", additions.Prepend(isDraftStage ? task.Notes : "").Append(selection).Where(s => s.Length > 0));
        FillStep(item, task.Stage == AgentTaskStage.Working ? task.Step : null, now);
        item.Tokens = task.Tokens is { } use ? TokensAndCost(use, task.Ended != null) : task.Ended == null || task.NeverSent || task.Here ? "" : TaskItem.NoTokens;
        var facts = task.NeverSent ? null : TaskFacts(task.Tokens, task.Here ? T(CountsHere) : task.Ended == null ? T("Nothing is counted yet.") : T("{0} did not tell how many tokens this task used.", task.AppName), task.Ended != null);
        var heading = TaskHeading(task.AppName, name, effort);
        if (facts != null) facts = facts with { Title = heading };
        else if (heading.Length > 0) facts = new(heading, [], "");
        (item.BaseFacts, item.Reading) = (facts, task.Usage);
        if (facts != null) facts = WithUsage(facts, task.Usage);
        if (facts?.Text != item.Facts?.Text) item.Facts = facts;
        item.Usage = UsageOf(task.App);
        List<string> details = [];
        var quotaBlock = task.Stage == AgentTaskStage.WaitsForReset && task.QuotaBlocks.Length > 0;
        var blocked = quotaBlock ? T("Blocks queued work: {0}", string.Join(", ", task.QuotaBlocks)) : "";
        if (quotaBlock) details.Add(blocked);
        if (task.Blocker is { } holds) details.Add(Affected(holds));
        // The list above has these names already.
        if (task.Blocked.Length > 0 && (task.Blocker == null || task.Ended == null)) details.Add(task.Blocked);
        if (task.Repairs.Length > 0) details.Add(T("Takes over: {0}", task.Repairs));
        if (task.StillOpen.Length > 0) details.Add(T("Open there until this is done:") + "\n" + task.StillOpen);
        if (task.Parallel is { } advice) details.Add(T(advice.Recommended ? "Parallel: recommended. {0}" : advice.Possible ? "Parallel: better wait. {0}" : "Parallel: not possible. {0}", advice.Reason));
        item.CanRunParallel = task.Parallel is { Possible: true };
        item.ParallelTip = T("Start it now in a worktree of its own. Eligible commits merge automatically.") + (task.Parallel is { } why ? "\n" + why.Reason : "");
        if (task is { CanResumeProject: true, PausedProject: true }) details.Add(T("Resolve this task or resume the queue to continue independent work."));
        if (task.Requirements.Count > 0 && task.Ended != null)
            details.Add(T("{0} of {1} requirements verified", task.Requirements.Count(r => r.Outcome == "pass"), task.Requirements.Count));
        if (task.ModelNote.Length > 0) details.Add(task.ModelNote);
        if (task.Stage == AgentTaskStage.Missed) details.Add(T("It was due {0} and did not run. Run it now, or skip it?", When(new DateTimeOffset(task.Since, TimeSpan.Zero), now)));
        if (task.Stage == AgentTaskStage.WaitsForReset && task.ResumeAt is { } resetAt)
            details.Add(T(task.ResumeRetry > 0
                ? "{0} is still at its usage limit. Will retry automatically at {1} unless you cancel."
                : "{0} reached its usage limit. Will resume automatically at {1} unless you cancel.",
                task.AppName, When(new DateTimeOffset(resetAt, TimeSpan.Zero), now)));
        if (task.Ended == null && task.Note.Length > 0) details.Add(UserErrors.Explain(task.Note, task.AppName));
        if (task.ApprovalTimedOut) details.Add(T(task.Problem));
        if (task.Stage is AgentTaskStage.Failed or AgentTaskStage.Unconfirmed or AgentTaskStage.Unverified && task.Problem.Length > 0) details.Add(UserErrors.Explain(task.Problem, task.AppName));
        if (task.Work is { } work) details.Add(WorkDetails(work));
        else if (task.Attention.Length > 0) details.Add(T("The agent reports: {0}", task.Attention));
        // Once the work is over, the report tells what became of a change.
        if (task.Ended == null)
            foreach (var change in task.Changes)
                details.Add(change.State switch
                {
                    Delivery.NotSent => T("Correction not in effect: {0}", change.Text) + "\n" + (task.CanStop ? T("You can stop this task and send it again.") : T("Only you can stop it, in {0}.", task.AppName)),
                    Delivery.Active => T("Correction received: {0}", change.Text),
                    Delivery.NewTurn => T("Correction sent as a new message: {0}", change.Text),
                    Delivery.Unconfirmed => T("Not certain whether the correction arrived: {0}", change.Text),
                    _ => T("Correction waits to be read: {0}", change.Text)
                });
        item.Detail = string.Join("\n", details);
        item.HasLocalReview = task.PendingActions.Any(a => a.Type == "approval");
        item.Tracked = task.Stage == AgentTaskStage.Unresolved;
        var uncertainChange = task.Ended == null && task.Changes.Any(c => c.State is Delivery.NotSent or Delivery.Unconfirmed);
        var asks = item.Tracked && (task.RequiresAttention || !task.Waiting && task.Work?.Owner is null or "user");
        item.NeedsUser = quotaBlock || task.CanRetry || task.Stage is AgentTaskStage.NeedsUser or AgentTaskStage.Missed or AgentTaskStage.Draft or AgentTaskStage.Quiet or AgentTaskStage.Unconfirmed or AgentTaskStage.Unverified || asks || uncertainChange;
        item.ContinueAfterTimeout = task.ApprovalTimedOut && task.CanContinue;
        item.NeedsUser |= task.MergeActions.Length > 0 || item.ContinueAfterTimeout;
        item.IsAttention = item.ContinueAfterTimeout || task.MergeActions.Length > 0 || quotaBlock || task.PausedProject || task.Stage is AgentTaskStage.NeedsUser or AgentTaskStage.Missed or AgentTaskStage.Draft or AgentTaskStage.PendingDispatch or AgentTaskStage.Failed or AgentTaskStage.Unverified
            || task is { Stage: AgentTaskStage.Unconfirmed, Ended: not null } || asks || uncertainChange;
        // A long command that is only quiet asks for nothing.
        var needsHelp = item.NeedsUser && task.Stage != AgentTaskStage.Quiet;
        (item.IsBlocker, item.CanVerify) = (task.Blocker != null, task.Blocker?.CanVerify == true);
        // One that runs and asks for something needs the user again.
        item.BlockerHandled = task.Blocker?.Handled == true && !(task.Ended == null && needsHelp) && task.MergeActions.Length == 0;
        if (item.IsBlocker && task.Ended != null) item.NeedsUser = item.IsAttention = item.ShowBlockerWarning;
        item.IsWaiting = task.Stage is AgentTaskStage.WaitsForTask or AgentTaskStage.WaitsForReset or AgentTaskStage.Queued;
        item.WaitsForOutside = item.Tracked && task.Waiting && task.Work?.Handling == null;
        item.HasFailed = task.Stage == AgentTaskStage.Failed;
        item.IsDone = task.Stage == AgentTaskStage.Completed;
        item.IsEnded = task.Ended != null || task.Stage is AgentTaskStage.Completed or AgentTaskStage.Stopped or AgentTaskStage.NoLongerFollowed;
        item.Tab = isDraftStage || item.IsAttention || item.NeedsUser ? TaskTab.NeedsYou :
            item.Tracked || item.IsBlocker && item.IsEnded ? null : item.IsEnded ? TaskTab.Completed :
            item.IsWaiting || item.Movable ? TaskTab.Queue : TaskTab.Running;
        // A usage limit ends by itself, and a task that is only quiet asks for nothing.
        item.IsPinned = item.Tab == TaskTab.NeedsYou && !quotaBlock && (item.IsAttention || task.CanRetry) || item.OffersSwitch || item.IsBlocker;
        // What still needs the user keeps its place and its buttons.
        item.Unread = task.Unread && task.HasDetailedResult && task.Stage == AgentTaskStage.Completed && item.Tab == TaskTab.Completed;
        item.ProjectKey = task.ProjectKey.Length > 0 ? task.ProjectKey :
            task.ProjectFolder.Length > 0 ? task.ProjectFolder : task.Project;
        item.Project = task.Project.Length > 0 ? task.Project : T("No project");
        item.HasQueue = task.ProjectKey.Length > 0;
        var held = !item.IsEnded && !task.Here && _manualPauses.ContainsKey(item.ProjectKey);
        item.Paused = held || task.PausedProject || task.BlockedByPause || task.CanResumeProject;
        item.ShowCombine = item.CanJoin && item.Tab != TaskTab.Queue && !(item.FitInto.Length > 0 && item.JoinChoices.Count == 1);
        item.FinishedAt = task.Ended?.ToLocalTime().ToString("G", CultureInfo.CurrentCulture) ?? "";
        item.CardTime = item.Tab == TaskTab.Completed ? CompletionTime(task.Ended, now) :
            time is { } runtime ? Elapsed(runtime) : "";
        var reason = item.Tab switch
        {
            _ when task.LookingUp => T("Looking up information…"),
            TaskTab.Queue => task.Blocked.Length > 0 ? task.Blocked : task.Stage == AgentTaskStage.Queued ? "" : state,
            TaskTab.NeedsYou when quotaBlock => state + " · " + blocked,
            TaskTab.NeedsYou when !isDraftStage => WhatIsNeeded(task, state, now),
            TaskTab.NeedsYou => state,
            // Nothing else tells that it is on its way.
            TaskTab.Running when task.Stage == AgentTaskStage.Sending => state,
            TaskTab.Completed when task.Stage == AgentTaskStage.Unfinished => T("Something is still open"),
            TaskTab.Completed when item.Unread => T("New result"),
            _ => ""
        };
        if (quotaBlock && task.ResumeAt is { } reset)
        {
            state = T("Usage limit · {0} · resumes at {1}", task.App, When(new DateTimeOffset(reset, TimeSpan.Zero), now));
            reason = blocked;
            item.State = state + " · " + task.Project;
        }
        if (task.Blocker is { } blocking && !quotaBlock)
            reason = string.Join(" · ", new[] { item.BlockerHandled ? T("Resolving") : task.Ended == null || task.MergeActions.Length > 0 ? reason : WhyItBlocks(task),
                blocking.Affected.Count == 1 ? T("blocks 1 task") : T("blocks {0} tasks", blocking.Affected.Count) }.Where(r => r.Length > 0));
        if ((item.Tab == TaskTab.Queue || quotaBlock) && held && !task.BlockedByPause)
            reason = T("Queue paused") + " · " + reason;
        item.Finished = item.Tab != TaskTab.Completed ? null : new TaskReport(task.Id, task.Stage switch
        {
            AgentTaskStage.Completed => "completed", AgentTaskStage.Unfinished => "incomplete",
            AgentTaskStage.Stopped => "stopped", _ => "no longer followed"
        }, task.Summary, task.AppName, task.Project, "", "", task.Problem, false)
        { Ended = task.Ended, Model = name, Effort = task.ProposedEffort ? "" : task.Effective.Effort };
        // What the user should do needs the room more than the model, which the ring and the details tell.
        var asksUser = item.Tab == TaskTab.NeedsYou && !isDraftStage && !quotaBlock;
        item.ReasonStands = asksUser || isDraftStage || item.ShowBlockerWarning;
        string Metadata(string account) => quotaBlock ? state : item.Finished != null ? task.Project : string.Join(" · ", new[]
        {
            task.Project,
            // The reason and the number of tasks need the room.
            task.Ended != null && item.IsBlocker ? "" : isDraftStage || item.Tab == TaskTab.Queue || asksUser || item.Tab == TaskTab.Running && !task.Here ? account : "",
            asksUser || item.IsBlocker ? "" : name, asksUser || item.IsBlocker ? "" : effort
        }
            .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.CurrentCultureIgnoreCase));
        item.Metadata = Metadata(task.AppName);
        item.RunningProject = item.Tab == TaskTab.Running && !task.Here && !string.IsNullOrWhiteSpace(task.Project)
            && !string.IsNullOrWhiteSpace(task.AppName) && !StringComparer.CurrentCultureIgnoreCase.Equals(task.AppName, task.Project)
            ? task.Project : "";
        item.MetadataWithoutAgent = isDraftStage || item.Tab == TaskTab.Queue ? Metadata("") : item.Metadata;
        item.CardReason = reason.ReplaceLineEndings(" ");
        // Keep dependencies in the full caption and accessible name. Only the timeout warning needs its own explanation.
        item.HideDependency = item.Tab == TaskTab.Queue && (task.Stage == AgentTaskStage.WaitsForTask || task.Blocked.Length > 0);
        item.ExtraReason = task.ApprovalTimedOut ? item.CardReason : "";
        item.IsWaitingForReset = task.Stage == AgentTaskStage.WaitsForReset;
        item.IsDraft = task.Stage == AgentTaskStage.Draft;
        item.IsPendingDispatch = task.Stage == AgentTaskStage.PendingDispatch;
        item.IsCountdownHeld = task.CountdownLeft != null;
        item.CanSend = task.CanSend;
        item.CanEdit = task.CanSwitchAtLimit || (item.Tab == TaskTab.Queue || quotaBlock) && task.CanEditQueue;
        item.SendLabel = fit != null ? T("Send separately") : task.Stage == AgentTaskStage.PendingDispatch ? T("Send now") : T("Send");
        item.QueuedOnDesktop = isDraftStage || item.IsWaiting || item.Movable || task.Stage == AgentTaskStage.Missed;
        item.AccessibleName = string.Join(" · ", new[] { item.IsBlocker && item.IsEnded ? "" : T(item.Unread ? "Completed" : item.QueuedOnDesktop ? "Queued" : "Running"), item.Project, item.Summary, reason }.Where(s => s.Length > 0));
        item.IsRunning = !item.IsEnded && !item.QueuedOnDesktop;
        item.IsWorking = item.IsRunning && task.Stage == AgentTaskStage.Working;
        item.Mark = item switch
        {
            { ShowBlockerWarning: true } => TaskMark.Blocked,
            { ShowBlockerProgress: true } => TaskMark.Recovering,
            _ when isDraftStage => TaskMark.Draft,
            { HasFailed: true } => TaskMark.Failed,
            { IsAttention: true } or { OffersSwitch: true } => TaskMark.Attention,
            { IsDone: true } => TaskMark.Completed,
            { QueuedOnDesktop: true } => TaskMark.Queued,
            { IsRunning: true } when task.LookingUp => TaskMark.Checking,
            { IsRunning: true } => TaskMark.Running,
            _ when task.Stage == AgentTaskStage.Stopped => TaskMark.Stopped,
            _ => TaskMark.Info
        };
        // Following is Skyreach's own part, so it can always end.
        item.CanStop = task.Ended == null && (task.CanStop || task.Followed);
        item.CanRetry = task.CanRetry;
        item.CanContinue = task.CanContinue;
        // Sending claims the question until the relay reports delivery. Keep the draft across that gap.
        if (task.Question.Length > 0 && item.AnswerTo != task.Question)
            (item.Answer, item.AnswerTo) = ("", task.Question);
        item.Question = task.Question;
        (item.IsScheduled, item.CanRun) = (task.Schedule.Length > 0, task.Stage == AgentTaskStage.Missed);
        item.CanDismiss = task.Ended != null;
        item.DismissTip = task.PausedProject ? T("Remove from the list. The queue stays paused.") : T("Remove from the list");
        item.HasBegun = !task.Followed && !isDraftStage && !waits;
        item.StopLabel = task.Followed ? T("Stop following") : item.HasBegun ? T("Stop") : T("Cancel");
    }

    /// <summary>In a few words, because the second line also names the number of tasks. The details have the rest.</summary>
    private static string WhyItBlocks(AgentTaskView task) => task.Stage switch
    {
        AgentTaskStage.Failed => T(task.CanRetry ? "Not delivered" : "Failed"),
        AgentTaskStage.Stopped => T("Stopped"),
        AgentTaskStage.Unconfirmed => T("Delivery not certain"),
        _ when task.Work?.Owner == "user" => T("Your action"),
        _ when task.Requirements.Any(r => r.Outcome != "pass") => T("Unverified"),
        _ when task.Waiting => T("Waiting outside"),
        AgentTaskStage.Unresolved or AgentTaskStage.Unfinished => T("Something is still open"),
        _ => T("Not confirmed")
    };

    private static string Affected(WorkBlocker blocker) => T("Affected tasks: {0}", blocker.Affected.Count) + "\n" + string.Join("\n",
        blocker.Affected.Select(a => "• " + (a.Direct ? $"{a.Summary} ({a.Id})" : T("{0} (indirectly)", $"{a.Summary} ({a.Id})"))));

    /// <summary>What the user can do about a task or why it stands still, in its own words when it has any. Otherwise how it goes.</summary>
    private static string WhatIsNeeded(AgentTaskView task, string state, DateTime now)
    {
        string With(string text) => text.Length == 0 ? state : state + " · " + text;
        string Alone(string text) => text.Length == 0 ? state : task.PausedProject ? T("Queue paused") + " · " + text : text;
        if (task.MergeActions.Length > 0) return Alone(T("A merge needs your decision"));
        if (task.ApprovalTimedOut) return With(T(task.Problem));
        if (task.Work is { Criteria.Length: > 0 } work)
        {
            var open = work.Criteria.Where(c => c.Text.Length > 0).OrderBy(c => c.Owner != "user").ToList();
            return open.Count == 0 ? state : Alone(open.Count > 1 ? T("{0} (+{1} more)", open[0].Text, open.Count - 1) : open[0].Text);
        }
        switch (task.Stage)
        {
            case AgentTaskStage.NeedsUser or AgentTaskStage.Unresolved when task.Attention.Length > 0:
                return Alone(task.Attention);
            case AgentTaskStage.NeedsUser when task.Note.Length > 0:
                return Alone(UserErrors.Explain(task.Note, task.AppName));
            case AgentTaskStage.Missed:
                return With(T("was due {0}", When(new DateTimeOffset(task.Since, TimeSpan.Zero), now)));
            case AgentTaskStage.Failed or AgentTaskStage.Unconfirmed or AgentTaskStage.Unverified when task.Problem.Length > 0:
                return With(UserErrors.Explain(task.Problem, task.AppName));
        }
        return task.Ended != null ? state : task.Changes.LastOrDefault(c => c.State is Delivery.NotSent or Delivery.Unconfirmed) switch
        {
            { State: Delivery.NotSent, Text: var text } => T("Correction not in effect: {0}", text),
            { Text: var text } => T("Not certain whether the correction arrived: {0}", text),
            _ => state
        };
    }

    /// <summary>In one text, such as "184k · $0.42".</summary>
    private static string TokensAndCost(TokenUse use, bool ended) => Tokens(use, ended).Text + (Cost(use) is { Length: > 0 } cost ? " · " + cost : "");

    /// <summary>What the tokens would cost at API prices, or "" when no price is known. The note beside it says that it is an estimate, and whether a part has no price.</summary>
    internal static string Cost(TokenUse use) => use.Cost is { } cost ? Dollars(cost) : "";

    private static string Dollars(decimal cost) => "$" + Math.Max(cost, 0.01m).ToString(cost < 99.995m ? "0.00" : "#,0", CultureInfo.InvariantCulture);

    /// <summary>The number and its tip.</summary>
    internal static (string Text, string Tip) Tokens(TokenUse use, bool ended)
    {
        // While it runs, every count is only what there is so far.
        var tip = !ended ? T("Tokens so far") : use.AtLeast ? T("At least this many tokens. Some of the work, such as a subagent or what was cut off, could not be counted.") : T("Tokens of this task");
        return ((ended && use.AtLeast ? "≥" : "") + Short(use.Total), tip + "\n" + Parts(use));
    }

    /// <summary>A number of tokens in a few characters.</summary>
    internal static string Short(long number) => number switch
    {
        < 1000 => number.ToString(CultureInfo.InvariantCulture),
        < 9_950 => (number / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        < 999_500 => (number / 1000.0).ToString("0", CultureInfo.InvariantCulture) + "k",
        _ => (number / 1_000_000.0).ToString(number < 9_950_000 ? "0.0" : "0", CultureInfo.InvariantCulture) + "M"
    };

    private static string Elapsed(TimeSpan time) => time switch
    {
        { TotalMinutes: < 1 } => T("under 1 min"),
        { TotalHours: < 1 } => T("{0} min", (int)time.TotalMinutes),
        { TotalDays: < 1 } => T("{0} h {1} min", (int)time.TotalHours, time.Minutes),
        _ => T("{0} days", (int)time.TotalDays)
    };

    /// <summary>A task waits for the user. It stays in the list until that is over, so no error line is needed as well.</summary>
    private void OnTaskNeedsUser()
    {
        RefreshTasks();
        // A long command looks the same as a question. That is no reason to interrupt.
        if (!TaskNeedsUser) return;
        _announceUntil = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        RevealRequested?.Invoke();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SendDraftAsync(TaskItem task)
    {
        if (!task.CanSend) return;
        task.CanSend = task.CanEdit = false;
        if (!await _host.Agents.SendDraftAsync(task.Id)) ShowError("This draft could not be sent.");
        RefreshTasks();
    }

    [RelayCommand]
    private void JoinRecommended(TaskItem task)
    {
        if (task.FitInto.Length == 0) return;
        if (_host.Agents.JoinRecommended(task.Id, task.FitInto) != null) ShowError("These tasks can no longer be combined, because one of them has started or changed. Both are kept.");
        RefreshTasks();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RunParallelAsync(TaskItem task)
    {
        task.CanRunParallel = false;
        if (await _host.Agents.StartParallelAsync(task.Id) is { } problem) ShowError(problem);
        RefreshTasks();
    }

    /// <summary>The first click on Stop. Only the confirmation beside it runs <see cref="StopTaskCommand"/>.</summary>
    [RelayCommand]
    private void AskStop(TaskItem task)
    {
        if (task == _searchCard) task.AskingStop = true;
        foreach (var other in Tasks) other.AskingStop = other == task && task is { CanStop: true, HasBegun: true };
    }

    [RelayCommand]
    private void KeepRunning(TaskItem task) => task.AskingStop = false;

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task StopTaskAsync(TaskItem task)
    {
        if (task.IsSearch) { if (task == _searchCard && task.AskingStop) Stop(); return; }
        task.CanStop = false;
        if (!await _host.Agents.StopTaskAsync(task.Id)) ShowError("Could not stop this task. Stop it in its app.");
        else ClearTaskNotice(task.Id);
        RefreshTasks();
    }

    /// <summary>The user chose who goes on with a task that waits for its usage limit.</summary>
    internal async Task SwitchAtLimitAsync(TaskItem task, string app)
    {
        var id = task.Id;
        if (await _host.Agents.SwitchAtLimitAsync(id, app) is { } error) ShowError(error);
        else ClearTaskNotice(id);
        RefreshTasks();
    }

    [RelayCommand]
    private void KeepWaiting(TaskItem task)
    {
        _host.Agents.KeepWaiting(task.Id);
        ClearTaskNotice(task.Id);
        RefreshTasks();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RetryTaskAsync(TaskItem task)
    {
        task.CanRetry = false;
        if (!await _host.Agents.RetryAsync(task.Id)) ShowError("The task still could not be delivered. Its line shows why.");
        RefreshTasks();
    }

    [RelayCommand]
    private async Task ContinueTaskAsync(TaskItem task)
    {
        task.CanContinue = false;
        if (!await _host.Agents.ContinueFailedAsync(task.Id)) ShowError("Check the task status before resuming.");
        RefreshTasks();
    }

    /// <summary>Checks what a blocking card left open once more, in the same chat and without changing files.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task VerifyTaskAsync(TaskItem task)
    {
        if (!task.CanVerify) return;
        task.CanVerify = false;
        if (!await _host.Agents.VerifyBlockerAsync(task.Id)) ShowError("The check could not be started. Look at the task status and try again.");
        RefreshTasks();
    }

    [RelayCommand]
    private async Task AnswerTaskAsync(TaskItem task)
    {
        var (id, question, answer) = (task.Id, task.Question, task.Answer);
        if (question.Length == 0 || string.IsNullOrWhiteSpace(answer)) return;
        if (!await _host.Agents.AnswerTaskAsync(id, question, answer))
            ShowError("Check the task status before resuming.");
        else if (task.Id == id && task.AnswerTo == question && task.Answer == answer)
            task.Answer = "";
        RefreshTasks();
    }

    internal void MoveTask(string id, string relative, bool after)
    {
        if (!_host.Agents.MoveTask(id, relative, after))
            ShowError("Move pending tasks within one project and keep prerequisites first.");
        RefreshTasks();
    }

    [RelayCommand]
    private void ResumeProject(TaskItem task)
    {
        if (!_host.Agents.ResumeProject(task.Id)) ShowError("Check the task status before resuming.");
        RefreshTasks();
    }

    [RelayCommand]
    private void RunLateTask(TaskItem task) => AnswerLate(task, start: true);
    [RelayCommand]
    private void SkipLateTask(TaskItem task) => AnswerLate(task, start: false);

    private void AnswerLate(TaskItem task, bool start)
    {
        task.CanRun = false;
        if (_host.Agents.AnswerLate(task.Id, start) is { } problem) ShowError(problem, explain: false);
        RefreshTasks();
    }

    [RelayCommand]
    private async Task RetryMergeAsync(MergeAction action) => await DecideMergeAsync(action, false);

    [RelayCommand]
    private async Task HoldMergeAsync(MergeAction action) => await DecideMergeAsync(action, true);

    private async Task DecideMergeAsync(MergeAction action, bool hold)
    {
        var row = Tasks.FirstOrDefault(t => t.MergeActions.Contains(action));
        if (row == null) return;
        string? error;
        try
        {
            error = hold ? _host.Agents.HoldMerge(action.Id) : await _host.Agents.ReleaseMergeAsync(action.Id, looked: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { error = ex.Message; }
        RefreshTasks();
        if (!string.IsNullOrWhiteSpace(error))
        {
            row.MergeError = T(error);
            ShowError(row.MergeError, explain: false);
        }
    }

    [RelayCommand]
    private void DismissTask(TaskItem task)
    {
        _host.Agents.Dismiss(task.Id);
        RefreshTasks();
    }

    /// <summary>Clearing history must leave pending follow-ups open.</summary>
    [RelayCommand]
    private void ClearTasks() => DismissAll(FinishedTasks);

    internal static string ReviewedLabel(TaskReport report) => report.Disposition switch
    {
        "dismissed" => T("Reminder dismissed"),
        "archived" => T("Optional check archived"),
        "transferred" => T("Tracked in {0}", report.ReviewedBy ?? ""),
        _ => T("Done")
    };

    internal static string OwnerLabel(string owner) => owner switch
    {
        "user" => T("Your action"),
        "handling" => T("Agent assigned"),
        "external" => T("Waiting outside"),
        "optional" => T("Optional check"),
        _ => T("Needs review")
    };

    private static string WorkLabel(PendingWork? work, bool waiting) => work != null ? OwnerLabel(work.Owner) :
        waiting ? T("Waiting outside") : T("Ended, something is open");

    private static string WorkDetails(PendingWork work) => (work.Handling == null ? "" : T("Assigned to {0}", work.Handling) + "\n")
        + string.Join("\n", work.Criteria.Select((c, index) => $"{index + 1}. {OwnerLabel(c.Owner)} · {c.Text}"));

    private void DismissAll(IEnumerable<TaskItem> tasks)
    {
        foreach (var task in tasks.ToList()) _host.Agents.Dismiss(task.Id);
        RefreshTasks();
    }
}

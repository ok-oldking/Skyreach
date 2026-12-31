using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>One line of the task list. It is updated in place, so a button does not change under the mouse.</summary>
public sealed partial class TaskItem(string id) : ObservableObject
{
    /// <summary>It changes when another task continues this one. The line stays the same.</summary>
    public string Id { get; internal set; } = id;
    [ObservableProperty] private bool _canChooseAgent;
    [ObservableProperty] private IReadOnlyList<Choice> _agentChoices = [];
    [ObservableProperty] private AgentModelPicker? _draftPicker;
    [ObservableProperty] private string _modelSummary = "";
    private (string Id, string App, ModelChoice Overrides, ModelChoice Effective)? _pickerKey;

    internal void UpdatePicker(AgentTasks agents, AgentTaskView task)
    {
        var options = UsageLimits.Agents.Select(a => new Choice(a.App, (a.App == task.App ? "✓ " : "") + a.Name)).ToList();
        if (!AgentChoices.SequenceEqual(options)) AgentChoices = options;
        if (!task.CanSend)
        {
            _pickerKey = null;
            DraftPicker = null;
            return;
        }
        var key = (task.Id, task.App, task.Overrides, task.Effective);
        if (_pickerKey == key) return;
        _pickerKey = key;
        var current = task.Effective;
        DraftPicker = new(task.App, task.AppName, agents, () => current, choice =>
        {
            if (_pickerKey != key) return;
            static string Patch(string before, string after) => before == after ? "" : after.Length == 0 ? "default" : after;
            var patch = new ModelChoice(Patch(current.Model, choice.Model), Patch(current.Effort, choice.Effort));
            if (agents.ChangeDraftModel(task.Id, task.App, patch)) current = choice;
        }, draft: true);
        _ = DraftPicker.LoadAsync();
    }
    internal Action<string>? ChooseAgent;
    [RelayCommand] private void PickAgent(string app) => ChooseAgent?.Invoke(app);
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
    internal const string NoTokens = "–";
    /// <summary>The branch, for the details only. The entry shows just an unusual one.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FullState))] private string _branchDetail = "";
    /// <summary>How long it waited before its agent began, which is no part of the time in the list.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FullState))] private string _queueTime = "";
    /// <summary>For the details, which have no other place for the branch, the time in the queue and the tokens.</summary>
    public string FullState => string.Join(" · ", new[] { State, BranchDetail, QueueTime, Tokens == NoTokens ? "" : Tokens }.Where(t => t.Length > 0));
    /// <summary>The waiting tasks that can take this one in.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanJoin))] private IReadOnlyList<Choice> _joinChoices = [];
    public bool CanJoin => JoinChoices.Count > 0;
    /// <summary>It can start now in a worktree of its own.</summary>
    [ObservableProperty] private bool _canRunParallel;
    [ObservableProperty] private string _parallelTip = "";
    internal Action<string>? JoinInto;
    [RelayCommand] private void Join(string id) => JoinInto?.Invoke(id);
    /// <summary>The account of its agent, for the ring. Null when it has no limits that Skyreach can read.</summary>
    [ObservableProperty] private UsageAgent? _usage;
    /// <summary>What the user should know or do. Empty when all is well.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Tip), nameof(ShowDetail), nameof(Remark))] private string _detail = "";
    /// <summary>What its agent does now, such as "Bash: dotnet test". Empty when nothing tells.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Line), nameof(Tip))] private string _step = "";
    /// <summary>How long nothing has come from its agent, once that is long.</summary>
    [ObservableProperty] private string _stalled = "";
    /// <summary>The user has to act or decide: it asks, waits to be sent, or ended without being settled. Everything else is routine and takes little room.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Line), nameof(ShowDetail), nameof(Remark))] private bool _isAttention;
    /// <summary>The small view only has room for what waits for the user now.</summary>
    [ObservableProperty] private bool _isShown = true;
    /// <summary>How many there are in its group. Only the first entry of a group with several has it.</summary>
    [ObservableProperty] private string _groupHeader = "";
    /// <summary>The button beside it, which shows the rest of a long group or hides it again.</summary>
    [ObservableProperty] private string _groupMore = "";
    [ObservableProperty] private bool _groupCanClear;
    /// <summary>The place without the model and the project, which the step takes the room of.</summary>
    internal string ShortPlace = "";
    /// <summary>What follows the stage in the entry.</summary>
    public string Line => Step.Length > 0 && !IsAttention ? $"{ShortPlace} · {Step}" : Place;
    /// <summary>It is over and left something open.</summary>
    public bool Tracked { get; set; }
    public bool ShowDetail => IsAttention && Detail.Length > 0;
    /// <summary>The same in one quiet line, for an entry that needs nothing. The stage of one that waits for its limit says it already.</summary>
    public string Remark => IsAttention || IsWaitingForReset ? "" : Detail.ReplaceLineEndings(" · ");
    /// <summary>All of it, because the entry can be cut.</summary>
    public string Tip => string.Join("\n", new[] { Summary, State, Step, Detail }.Where(t => t.Length > 0));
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
    [ObservableProperty] private bool _canStop;
    [ObservableProperty] private bool _canRetry;
    [ObservableProperty] private bool _movable;
    [ObservableProperty] private bool _canResumeProject;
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
    [ObservableProperty] private bool _canSend;
    [ObservableProperty] private string _sendLabel = "";
    /// <summary>Concise user-language summary / key points for a draft or buffered task.</summary>
    [ObservableProperty] private string _notes = "";
    [ObservableProperty] private string _stopLabel = "";
}

/// <summary>The work that other chats do for the user. It stays visible until it is done, whatever the open chat shows.</summary>
public sealed partial class OverlayViewModel
{
    /// <summary>What went well needs no attention for long. What failed or left something open stays until the user takes it away.</summary>
    private static readonly TimeSpan DoneLifetime = TimeSpan.FromHours(1);
    /// <summary>These stay until the user takes them away, so they could fill the view. The others are one click away.</summary>
    private const int MostProblems = 3;
    private const int TaskRefreshSeconds = 15;

    public ObservableCollection<TaskItem> Tasks { get; } = [];
    /// <summary>What needs the user, then what goes on, then what waits. It is always in the full view, except while the details of a task are open, and nothing can fold it.
    /// What ended without being settled is here as well, because nothing else tells the user about it for good.</summary>
    public ObservableCollection<TaskItem> ActiveTasks { get; } = [];
    /// <summary>What is over and settled. Only these can be folded. One that left something open which needs no decision is in neither list: the agent of the chat
    /// decides what the user hears of it, and its details and the history have all of it.</summary>
    public ObservableCollection<TaskItem> EndedTasks { get; } = [];
    [ObservableProperty] private bool _endedOpen;
    [ObservableProperty] private bool _allProblemsOpen;
    /// <summary>The tasks that need the user now. A card in the conversation about another one is only history.</summary>
    [ObservableProperty] private IReadOnlyList<string> _tasksWithNeeds = [];
    [ObservableProperty] private string _endedSummary = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTasks))] private bool _taskNeedsUser;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTasks))] private bool _hasPendingDispatch;
    [ObservableProperty] private bool _canClearTasks;
    [ObservableProperty] private bool _tasksDone;
    internal const double EndedTasksLimit = 168;
    [ObservableProperty] private double _endedTasksMaxHeight = EndedTasksLimit;
    /// <summary>What the finished tasks would take, as measured by the window.</summary>
    internal double EndedTasksHeight { get; set; }
    /// <summary>How high all active entries are, as the window measured them, and how much of that the screen has room for.</summary>
    internal double ActiveTasksHeight { get; set; }
    [ObservableProperty] private double _activeTasksMaxHeight = double.PositiveInfinity;
    internal double ActiveTasksRoom => ActiveTasks.Count == 0 || HasOpenTask ? 0 : Math.Min(ActiveTasksHeight, ActiveTasksMaxHeight) + 10;
    /// <summary>The line between the tasks and the conversation, with its margins.</summary>
    internal const double DividerRoom = 7;
    /// <summary>What the conversation has to leave free for the lists above and below it.</summary>
    internal double ListRoom => (HasTasks && !HasOpenTask ? DividerRoom : 0) + ActiveTasksRoom + (EndedTasks.Count == 0 || HasOpenTask ? 0 : EndedOpen ? Math.Min(EndedTasksHeight, EndedTasksMaxHeight) + 40 : 32);
    /// <summary>Something is in the list. A task that only has follow-ups for the agent is not.</summary>
    public bool HasTasks => ActiveTasks.Count + EndedTasks.Count > 0;
    // Attention and the pet-to-panel grace period can keep the small view visible
    // after an exit. Task updates alone must never open its list.
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTasks))] private bool _overSmallView;
    public bool ShowTasks => ActiveTasks.Count > 0 && (IsExpanded ? !HasOpenTask : OverSmallView && (TaskNeedsUser || HasPendingDispatch));
    public bool ShowEndedTasks => EndedTasks.Count > 0 && IsExpanded && !HasOpenTask;
    private int _taskTicks;

    partial void OnIsExpandedChanged(bool value)
    {
        // The details stay open for the next time.
        if (value)
        {
            _ = _host.Agents.CheckOutsideWaitsAsync();
            RefreshOpenTask();
        }
        OnPropertyChanged(nameof(ShowTasks));
        OnPropertyChanged(nameof(ShowEndedTasks));
        OnPropertyChanged(nameof(ShowChatNotice));
        Group();
    }

    private void TickTasks()
    {
        ExpireTaskNotice(DateTime.UtcNow);
        UpdateCountdownHold(DateTime.UtcNow);
        _host.Agents.CheckPendingDispatches();
        if (Tasks.Count > 0 && (HasPendingDispatch || ++_taskTicks % TaskRefreshSeconds == 0)) RefreshTasks();
        // What a task writes raises no event, so that a fast one does not keep the overlay busy.
        else if (IsExpanded)
        {
            foreach (var task in ActiveTasks)
                if (task.IsRunning) FillStep(task, _host.Agents.StepOf(task.Id), DateTime.UtcNow);
            RefreshOpenTask();
        }
    }

    private static void FillStep(TaskItem item, AgentStep? step, DateTime now) =>
        (item.Step, item.Stalled) = (step?.Text ?? "", step?.Stalled(now) is { } quiet ? T("no progress for {0}", Elapsed(quiet)) : "");

    internal void RefreshTasks()
    {
        var (tasks, now) = (_host.Agents.Snapshot(), DateTime.UtcNow);
        // What has not started yet is no work, and what this conversation does itself is counted with it.
        _log.Tasks(ChatKey, tasks.Where(t => !t.Here && t.Stage != AgentTaskStage.WaitsForReset && !(t.NeverSent && t.Ended == null)).ToList(), now);
        ShowTaskList(tasks, now);
    }

    private string _workVersion = "";
    public Func<TaskReport, TaskReport> ReviewReport => report => _host.Agents.ReviewedReport(report);

    internal void ShowTaskList(IReadOnlyList<AgentTaskView> tasks, DateTime now)
    {
        var version = string.Join(' ', tasks.Where(t => t.Work != null).Select(t => $"{t.Id}:{t.Work!.Revision}:{t.Work.Handling}"));
        if (version != _workVersion)
        {
            _workVersion = version;
            OnPropertyChanged(nameof(ReviewReport));
        }
        var shown = tasks.Where(t => t.Ended is not { } ended || now - ended < DoneLifetime || t.Id == (OpenTask?.Id ?? _reopening) || t.Stage is AgentTaskStage.Failed or AgentTaskStage.Unconfirmed or AgentTaskStage.Unverified or AgentTaskStage.Unresolved).ToList();
        for (var i = 0; i < shown.Count; i++)
        {
            var at = i;
            while (at < Tasks.Count && Tasks[at].Id != shown[i].Id && !shown[i].Continues.Contains(Tasks[at].Id)) at++;
            if (at == Tasks.Count) Tasks.Insert(i, new TaskItem(shown[i].Id));
            else if (at != i) Tasks.Move(at, i);
            if (OpenTask == Tasks[i] && Tasks[i].Id != shown[i].Id) _reported = null;
            Tasks[i].Id = shown[i].Id;
            Fill(Tasks[i], shown[i], now);
        }
        while (Tasks.Count > shown.Count) Tasks.RemoveAt(Tasks.Count - 1);
        Arrange();
        if (EndedTasks.Count == 0) EndedOpen = false;
        if (OpenTask != null && _reported == null && !Tasks.Contains(OpenTask)) OpenTask = null;
        RefreshOpenTask();
        ExpireTaskNotice(now);
        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(ShowEndedTasks));
        OnPropertyChanged(nameof(ShowChatNotice));
    }

    /// <summary>Puts every task into its group. Only what a task is decides that, so an entry moves on by itself when it is settled, goes on or ends.</summary>
    private void Arrange()
    {
        var problems = Tasks.Where(t => t is { IsAttention: true, IsEnded: true }).OrderByDescending(t => t.NeedsUser).ToList();
        if (problems.Count <= MostProblems) AllProblemsOpen = false;
        var asks = Tasks.Where(t => t is { IsAttention: true, IsEnded: false, Movable: false });
        Arrange(ActiveTasks, [.. asks, .. AllProblemsOpen ? problems : problems.Take(MostProblems),
            .. Tasks.Where(t => t is { IsAttention: false, IsEnded: false, Movable: false }).OrderBy(t => t.IsWaiting),
            .. Tasks.Where(t => t.Movable)]);
        Arrange(EndedTasks, Tasks.Where(t => t is { IsAttention: false, IsEnded: true, Tracked: false }).ToList());
        TaskNeedsUser = Tasks.Any(t => t is { IsAttention: true, IsEnded: false, IsPendingDispatch: false });
        HasPendingDispatch = Tasks.Any(t => t.IsPendingDispatch);
        EndedSummary = EndedTasks.Count > 0 ? T("{0} finished", EndedTasks.Count) : "";
        TasksDone = EndedTasks.Count > 0 && EndedTasks.All(t => t.IsDone);
        CanClearTasks = EndedTasks.Count > 1;
        var needs = Tasks.Where(t => t.IsAttention && t.NeedsUser).Select(t => t.Id).ToList();
        if (!needs.SequenceEqual(TasksWithNeeds)) TasksWithNeeds = needs;
        Group();
        OnPropertyChanged(nameof(ShowTasks));
    }

    /// <summary>Tells how many there are above each group with several. A single entry says everything itself.</summary>
    private void Group()
    {
        foreach (var task in EndedTasks) (task.IsShown, task.GroupHeader, task.GroupMore, task.GroupCanClear) = (true, "", "", false);
        var firstNeed = ActiveTasks.FirstOrDefault(t => t.IsAttention && !t.Movable);
        var firstRoutine = ActiveTasks.FirstOrDefault(t => !t.IsAttention && !t.Movable);
        var pending = ActiveTasks.Where(t => t.Movable).ToList();
        foreach (var task in ActiveTasks)
        {
            task.IsShown = IsExpanded || task is { IsAttention: true, IsEnded: false };
            if (task.Movable)
            {
                task.GroupHeader = IsExpanded && pending.Count > 1 && task == pending[0] ? T("Project queues · {0} pending", pending.Count) : "";
                (task.GroupMore, task.GroupCanClear) = ("", false);
                continue;
            }
            var group = !IsExpanded || task != firstNeed && task != firstRoutine ? [] : Tasks.Where(t => !t.Movable && (t.IsAttention ? task.IsAttention : !task.IsAttention && !t.IsEnded)).ToList();
            var problems = task.IsAttention ? group.Count(t => t.IsEnded) : 0;
            task.GroupHeader = group.Count < 2 ? "" : string.Join(" · ", new (int Number, string One)[]
            {
                (group.Count(t => t is { IsAttention: true, NeedsUser: true, IsPendingDispatch: false }), "{0} need you"),
                (group.Count(t => t is { IsAttention: true, NeedsUser: false, IsPendingDispatch: false }), "{0} issues"),
                (group.Count(t => t.IsPendingDispatch), "{0} sending soon"),
                (group.Count(t => t is { IsAttention: false, IsWaiting: false }), "{0} running"),
                (group.Count(t => t is { IsAttention: false, IsWaiting: true }), "{0} waiting")
            }.Where(p => p.Number > 0).Select(p => T(p.One, p.Number)));
            task.GroupMore = problems <= MostProblems ? "" : AllProblemsOpen ? T("Show less") : T("Show {0} more", problems - MostProblems);
            // Only when all of them are in view, so nothing is removed unseen.
            task.GroupCanClear = problems > 1 && (problems <= MostProblems || AllProblemsOpen);
        }
    }

    partial void OnAllProblemsOpenChanged(bool value)
    {
        if (Tasks.Count(t => t is { IsAttention: true, IsEnded: true }) > MostProblems) Arrange();
    }

    [RelayCommand]
    private void ToggleProblems() => AllProblemsOpen = !AllProblemsOpen;

    /// <summary>In place, so that the entries that stay are not built again.</summary>
    private static void Arrange(ObservableCollection<TaskItem> list, List<TaskItem> wanted)
    {
        for (var i = list.Count - 1; i >= 0; i--)
            if (!wanted.Contains(list[i])) list.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            var at = list.IndexOf(wanted[i]);
            if (at < 0) list.Insert(i, wanted[i]);
            else if (at != i) list.Move(at, i);
        }
    }

    private void Fill(TaskItem item, AgentTaskView task, DateTime now)
    {
        (item.App, item.AppName, item.ChatId, item.Summary) = (task.App, task.AppName, task.ChatId, task.Summary);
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
            AgentTaskStage.Unverified => T("Not confirmed"),
            AgentTaskStage.Unresolved => WorkLabel(task.Work, task.Waiting),
            AgentTaskStage.Stopped => T("Stopped"),
            AgentTaskStage.NoLongerFollowed => T("No longer followed"),
            _ => task.CanRetry ? T("Not delivered") : T("Failed")
        };
        item.Movable = task.Movable;
        item.CanResumeProject = task.CanResumeProject;
        if (task.PausedProject) state = T("Queue paused") + " · " + state;
        if (task.Position > 0) state = $"#{task.Position} · " + state;
        if (task.Schedule.Length > 0) state = T("Scheduled") + " · " + state;
        if (task.Continues.Count > 0) state += " · " + T("continued");
        item.UpdatePicker(_host.Agents, task);
        var model = task.Effective.Model.Length > 0 ? task.Effective.Model : T("Default");
        var effort = task.Effective.Effort.Length > 0 ? AgentModelPicker.Level(task.Effective.Effort) : T("Default");
        item.ModelSummary = $"{model} · {effort}";
        var waits = task.Stage is AgentTaskStage.WaitsForTask or AgentTaskStage.WaitsForReset or AgentTaskStage.Queued;
        // One that waits only tells what was chosen for it.
        var chosen = isDraftStage || task.Here ? "" : !waits ? item.ModelSummary : string.Join(" · ", new[]
        {
            AgentModels.Tier(task.Effective.Model) is { } tier ? AgentModelPicker.TierName(tier) : task.Effective.Model, task.Effective.Effort.Length > 0 ? effort : ""
        }.Where(t => t.Length > 0));
        var branch = task.IsUsualBranch ? "" : task.Branch;
        var where = string.Join(" · ", new[] { task.AppName, chosen, task.Project, branch, isDraftStage && task.ChatId.Length > 0 && task.Title.Length > 0 ? Shorten(task.Title) : "" }.Where(t => t.Length > 0));
        item.BranchDetail = branch.Length > 0 ? "" : task.ChoosesBranch ? T("Auto-select at start") : task.Branch;
        // Once it is over, only the work counts, and no time is better than a wrong one. How long it has waited tells nothing.
        // Neither the queue nor the wait for an approval is work.
        var time = isDraftStage || waits ? null : task.Ended == null && task.Clock is { } clock ? clock.At(now) : task.Ran;
        item.QueueTime = !waits && task.InQueue is { TotalMinutes: >= 1 } queued ? T("Waited {0} in the queue", Elapsed(queued)) : "";
        // For one that waits for its limit, when it goes on says more than how long ago it was sent.
        var when = task is { Stage: AgentTaskStage.WaitsForReset, ResumeAt: { } goesOn } && goesOn > now ? $" · {When(new DateTimeOffset(goesOn, TimeSpan.Zero), now)}" : time is { } spent ? $" · {Elapsed(spent)}" : "";
        item.ShortPlace = $"{when} · {task.AppName}";
        (item.Stage, item.Place) = (state, $"{when} · {where}");
        item.State = item.Stage + item.Place;
        var joins = task.Joins.Select(j => new Choice(j.Id, $"#{j.Position} · {Shorten(j.Summary)}")).ToList();
        if (!item.JoinChoices.SequenceEqual(joins)) item.JoinChoices = joins;
        item.JoinInto ??= into =>
        {
            if (_host.Agents.JoinTasks(item.Id, into) != null) ShowError("These tasks can no longer be combined, because one of them has started or changed. Both are kept.");
            RefreshTasks();
        };
        item.CanChooseAgent = isDraftStage && task.CanSend && task.ChatId.Length == 0 && task.Project.Length > 0;
        item.ChooseAgent ??= app =>
        {
            if (!_host.Agents.ChangeDraftAgent(item.Id, app)) ShowError("This agent is unavailable or the draft has already been sent.");
        };
        var selection = task.Selection.Length == 0 ? "" :
            (isDraftStage ? T("Proposed agent: {0}", task.AppName) : T("Selected agent: {0}", task.AppName)) + " · " + task.Selection;
        item.Requirements = string.Join("\n", task.Requirements.Select(r => string.Join("\n",
            new[] { $"{r.Id} · {r.Summary}", r.Message, T("Acceptance · {0}", r.Acceptance), r.Reason,
                r.Evidence.Length > 0 ? $"{(r.Outcome == "pass" ? "✓" : "…")} {r.Revision} · {r.Configuration} · {r.Evidence}" : "" }.Where(s => s.Length > 0))));
        var additions = task.Requirements.Skip(1).Select(r => $"+ {r.Summary} · {r.Reason}");
        item.Notes = string.Join("\n", additions.Concat([selection, isDraftStage ? task.Notes : ""]).Where(s => s.Length > 0));
        FillStep(item, task.Stage == AgentTaskStage.Working ? task.Step : null, now);
        item.Tokens = task.Tokens is { } use ? TokensAndCost(use, task.Ended != null) : task.Ended == null || task.NeverSent || task.Here ? "" : TaskItem.NoTokens;
        var facts = task.NeverSent ? null : TaskFacts(task.Tokens, task.Here ? T(CountsHere) : task.Ended == null ? T("Nothing is counted yet.") : T("{0} did not tell how many tokens this task used.", task.AppName), task.Ended != null);
        if (facts?.Text != item.Facts?.Text) item.Facts = facts;
        item.Usage = UsageOf(task.App);
        List<string> details = [];
        if (task.Blocked.Length > 0) details.Add(task.Blocked);
        if (task.Repairs.Length > 0) details.Add(T("Takes over: {0}", task.Repairs));
        if (task.StillOpen.Length > 0) details.Add(T("Open there until this is done:") + "\n" + task.StillOpen);
        if (task.Parallel is { } advice) details.Add(T(advice.Recommended ? "Parallel: recommended. {0}" : advice.Possible ? "Parallel: better wait. {0}" : "Parallel: not possible. {0}", advice.Reason));
        item.CanRunParallel = task.Parallel is { Possible: true };
        item.ParallelTip = T("Start it now in a worktree of its own. Its checked commits are merged by themselves.") + (task.Parallel is { } why ? "\n" + why.Reason : "");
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
        item.Tracked = task.Stage == AgentTaskStage.Unresolved;
        var asks = item.Tracked && !task.Waiting && task.Work?.Owner is null or "user";
        item.NeedsUser = task.CanRetry || task.Stage is AgentTaskStage.NeedsUser or AgentTaskStage.Missed or AgentTaskStage.Draft or AgentTaskStage.Quiet or AgentTaskStage.Unconfirmed or AgentTaskStage.Unverified || asks || task.Ended == null && task.Changes.Any(c => c.State == Delivery.NotSent);
        item.IsAttention = task.PausedProject || task.Stage is AgentTaskStage.NeedsUser or AgentTaskStage.Missed or AgentTaskStage.Draft or AgentTaskStage.PendingDispatch or AgentTaskStage.Failed or AgentTaskStage.Unverified
            || task is { Stage: AgentTaskStage.Unconfirmed, Ended: not null } || asks || task.Ended == null && task.Changes.Any(c => c.State == Delivery.NotSent);
        item.IsWaiting = task.Stage is AgentTaskStage.WaitsForTask or AgentTaskStage.WaitsForReset or AgentTaskStage.Queued;
        item.WaitsForOutside = item.Tracked && task.Waiting && task.Work?.Handling == null;
        item.HasFailed = task.Stage == AgentTaskStage.Failed;
        item.IsDone = task.Stage == AgentTaskStage.Completed;
        item.IsEnded = task.Ended != null;
        item.IsWaitingForReset = task.Stage == AgentTaskStage.WaitsForReset;
        item.IsDraft = task.Stage == AgentTaskStage.Draft;
        item.IsPendingDispatch = task.Stage == AgentTaskStage.PendingDispatch;
        item.IsCountdownHeld = task.CountdownLeft != null;
        item.CanSend = task.CanSend;
        item.SendLabel = task.Stage == AgentTaskStage.PendingDispatch ? T("Send now") : T("Send");
        item.IsRunning = task.Ended == null && !item.NeedsUser && task.Stage is not (AgentTaskStage.Draft or AgentTaskStage.PendingDispatch or AgentTaskStage.WaitsForTask or AgentTaskStage.WaitsForReset or AgentTaskStage.Queued);
        item.IsWorking = item.IsRunning && task.Stage == AgentTaskStage.Working;
        // Following is Skyreach's own part, so it can always end.
        item.CanStop = task.Ended == null && (task.CanStop || task.Followed);
        item.CanRetry = task.CanRetry;
        (item.IsScheduled, item.CanRun) = (task.Schedule.Length > 0, task.Stage == AgentTaskStage.Missed);
        item.CanDismiss = task.Ended != null;
        item.DismissTip = task.PausedProject ? T("Remove from the list. The queue stays paused.") : T("Remove from the list");
        item.StopLabel = task.Followed ? T("Stop following") : task.Stage is AgentTaskStage.Draft or AgentTaskStage.PendingDispatch or AgentTaskStage.WaitsForTask or AgentTaskStage.WaitsForReset ? T("Cancel") : T("Stop");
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
        task.CanSend = false;
        if (!await _host.Agents.SendDraftAsync(task.Id)) ShowError("This draft could not be sent.");
        RefreshTasks();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RunParallelAsync(TaskItem task)
    {
        task.CanRunParallel = false;
        if (await _host.Agents.StartParallelAsync(task.Id) is { } problem) ShowError(problem);
        RefreshTasks();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task StopTaskAsync(TaskItem task)
    {
        task.CanStop = false;
        if (!await _host.Agents.StopTaskAsync(task.Id)) ShowError("Could not stop this task. Stop it in its app.");
        else ClearTaskNotice(task.Id);
        RefreshTasks();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RetryTaskAsync(TaskItem task)
    {
        task.CanRetry = false;
        if (!await _host.Agents.RetryAsync(task.Id)) ShowError("The task still could not be delivered. Its line shows why.");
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
    private void DismissTask(TaskItem task)
    {
        _host.Agents.Dismiss(task.Id);
        RefreshTasks();
    }

    /// <summary>What still needs the user is no history, and stays.</summary>
    [RelayCommand]
    private void ClearTasks() => DismissAll(EndedTasks);

    /// <summary>The user has looked at what ended without being settled. What goes on is not touched.</summary>
    [RelayCommand]
    private void ClearProblems() => DismissAll(ActiveTasks.Where(t => t is { IsAttention: true, CanDismiss: true }));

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
        "agent" => T("Agent follow-up"),
        "external" => T("Waiting outside"),
        "optional" => T("Optional check"),
        _ => T("Needs review")
    };

    private static string WorkLabel(PendingWork? work, bool waiting) => work != null ? OwnerLabel(work.Owner) :
        waiting ? T("Waiting outside") : T("Ended, something is open");

    private static string WorkDetails(PendingWork work) => (work.Handling == null ? "" : T("Assigned to {0}", work.Handling) + "\n")
        + string.Join("\n", work.Criteria.Select(c => $"{c.Number}. {OwnerLabel(c.Owner)} · {c.Text}"));

    private void DismissAll(IEnumerable<TaskItem> tasks)
    {
        foreach (var task in tasks.ToList()) _host.Agents.Dismiss(task.Id);
        RefreshTasks();
    }
}

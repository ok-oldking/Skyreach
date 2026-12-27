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
    [ObservableProperty] private string _summary = "";
    /// <summary>The two parts of <see cref="State"/>: how it goes, which stands out, and the rest.</summary>
    [ObservableProperty] private string _stage = "";
    [ObservableProperty] private string _place = "";
    /// <summary>The state, how long it takes, and the app and project.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FullState))] private string _state = "";
    /// <summary>What it has used, such as "184k · $0.42". <see cref="NoTokens"/> when its agent did not tell, and empty while nothing can be said.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FullState))] private string _tokens = "";
    /// <summary>The same for the tip of the ring. The entry itself does not show the number.</summary>
    [ObservableProperty] private UsageFacts? _facts;
    internal const string NoTokens = "–";
    /// <summary>For the details, which have no other place for the tokens.</summary>
    public string FullState => Tokens.Length == 0 || Tokens == NoTokens ? State : $"{State} · {Tokens}";
    /// <summary>The account of its agent, for the ring. Null when it has no limits that Skyreach can read.</summary>
    [ObservableProperty] private UsageAgent? _usage;
    /// <summary>What the user should know or do. Empty when all is well.</summary>
    [ObservableProperty] private string _detail = "";
    /// <summary>What its agent does now, such as "Bash: dotnet test". Empty when nothing tells.</summary>
    [ObservableProperty] private string _step = "";
    /// <summary>How long nothing has come from its agent, once that is long.</summary>
    [ObservableProperty] private string _stalled = "";
    [ObservableProperty] private bool _isRunning;
    /// <summary>The agent works on it right now. A running task can also still be on its way, or be looked for after a restart.</summary>
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private bool _isEnded;
    [ObservableProperty] private bool _needsUser;
    /// <summary>It is over, and only something outside still runs. The user is not needed.</summary>
    [ObservableProperty] private bool _waitsForOutside;
    [ObservableProperty] private bool _isDone;
    [ObservableProperty] private bool _hasFailed;
    [ObservableProperty] private bool _canStop;
    [ObservableProperty] private bool _canRetry;
    [ObservableProperty] private bool _canDismiss;
    /// <summary>Skyreach started it by a schedule.</summary>
    [ObservableProperty] private bool _isScheduled;
    /// <summary>It is late, and the user decides whether it runs.</summary>
    [ObservableProperty] private bool _canRun;
    /// <summary>It hit a usage limit and waits to auto-resume after reset.</summary>
    [ObservableProperty] private bool _isWaitingForReset;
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
    private const int TaskRefreshSeconds = 15;

    public ObservableCollection<TaskItem> Tasks { get; } = [];
    /// <summary>What still goes on or waits, with what needs the user first. It is always in the full view, and nothing can fold it.</summary>
    public ObservableCollection<TaskItem> ActiveTasks { get; } = [];
    /// <summary>What is over, however it ended. Only these can be folded.</summary>
    public ObservableCollection<TaskItem> EndedTasks { get; } = [];
    [ObservableProperty] private bool _endedOpen;
    /// <summary>How <see cref="EndedOpen"/> was before the details of a task took the room.</summary>
    private bool _endedWasOpen;
    /// <summary>How many there are of each kind. A single entry tells that itself.</summary>
    [ObservableProperty] private string _taskSummary = "";
    [ObservableProperty] private string _endedSummary = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTasks))] private bool _taskNeedsUser;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTasks))] private bool _hasPendingDispatch;
    [ObservableProperty] private bool _canClearTasks;
    [ObservableProperty] private bool _taskFailed;
    [ObservableProperty] private bool _tasksDone;
    internal const double EndedTasksLimit = 168;
    [ObservableProperty] private double _endedTasksMaxHeight = EndedTasksLimit;
    /// <summary>What the finished tasks would take, as measured by the window.</summary>
    internal double EndedTasksHeight { get; set; }
    /// <summary>How high all active entries are, as the window measured them, and how much of that the screen has room for.</summary>
    internal double ActiveTasksHeight { get; set; }
    [ObservableProperty] private double _activeTasksMaxHeight = double.PositiveInfinity;
    internal double ActiveTasksRoom => ActiveTasks.Count == 0 ? 0 : Math.Min(ActiveTasksHeight, ActiveTasksMaxHeight) + (ShowTaskSummary ? 30 : 10);
    /// <summary>What the conversation has to leave free for the lists above and below it.</summary>
    internal double ListRoom => ActiveTasksRoom + (EndedTasks.Count == 0 ? 0 : EndedOpen ? Math.Min(EndedTasksHeight, EndedTasksMaxHeight) + 40 : 32);
    public bool HasTasks => Tasks.Count > 0;
    // Attention and the pet-to-panel grace period can keep the small view visible
    // after an exit. Task updates alone must never open its list.
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTasks))] private bool _overSmallView;
    public bool ShowTasks => ActiveTasks.Count > 0 && (IsExpanded || OverSmallView && (TaskNeedsUser || HasPendingDispatch));
    public bool ShowTaskSummary => ActiveTasks.Count > 1;
    public bool ShowEndedTasks => EndedTasks.Count > 0 && IsExpanded;
    private int _taskTicks;

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTasks));
        OnPropertyChanged(nameof(ShowEndedTasks));
    }

    private void TickTasks()
    {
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

    internal void ShowTaskList(IReadOnlyList<AgentTaskView> tasks, DateTime now)
    {
        var shown = tasks.Where(t => t.Ended is not { } ended || now - ended < DoneLifetime || t.Id == OpenTask?.Id || t.Stage is AgentTaskStage.Failed or AgentTaskStage.Unconfirmed or AgentTaskStage.Unverified or AgentTaskStage.Unresolved).ToList();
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
        var lines = shown.Zip(Tasks).ToList();
        Arrange(ActiveTasks, lines.Where(l => l.First.Ended == null).OrderBy(l => l.First.Stage switch
        {
            AgentTaskStage.NeedsUser or AgentTaskStage.Missed or AgentTaskStage.Draft or AgentTaskStage.PendingDispatch => 0,
            AgentTaskStage.WaitsForTask or AgentTaskStage.WaitsForReset or AgentTaskStage.Queued => 2,
            _ => 1
        }).Select(l => l.Second).ToList());
        Arrange(EndedTasks, lines.Where(l => l.First.Ended != null).Select(l => l.Second).ToList());

        int Count(Func<AgentTaskView, bool> which) => shown.Count(which);
        var needs = Count(t => t.Stage is AgentTaskStage.NeedsUser or AgentTaskStage.Missed or AgentTaskStage.Draft);
        var pending = Count(t => t.Stage == AgentTaskStage.PendingDispatch);
        var parts = new (int Number, string One)[]
        {
            (needs, "{0} need you"),
            (pending, "{0} sending soon"),
            (Count(t => t.Ended == null && t.Stage is not (AgentTaskStage.NeedsUser or AgentTaskStage.Missed or AgentTaskStage.Draft or AgentTaskStage.PendingDispatch or AgentTaskStage.WaitsForTask or AgentTaskStage.WaitsForReset or AgentTaskStage.Queued)), "{0} running"),
            (Count(t => t.Stage is AgentTaskStage.WaitsForTask or AgentTaskStage.WaitsForReset or AgentTaskStage.Queued), "{0} waiting")
        }.Where(p => p.Number > 0).Select(p => T(p.One, p.Number)).ToList();
        TaskSummary = T("Tasks") + " · " + string.Join(" · ", parts);
        var failed = Count(t => t.Stage == AgentTaskStage.Failed || t is { Stage: AgentTaskStage.Unconfirmed, Ended: not null });
        var unverified = Count(t => t.Stage == AgentTaskStage.Unverified);
        var unresolved = Count(t => t.Stage == AgentTaskStage.Unresolved);
        EndedSummary = T("{0} finished", EndedTasks.Count) + (failed > 0 ? " · " + T("{0} failed", failed) : "") + (unverified > 0 ? " · " + T("{0} not confirmed", unverified) : "") + (unresolved > 0 ? " · " + T("{0} with something open", unresolved) : "");
        TaskNeedsUser = needs > 0;
        HasPendingDispatch = pending > 0;
        TaskFailed = failed > 0;
        TasksDone = EndedTasks.Count > 0 && EndedTasks.All(t => t.IsDone);
        CanClearTasks = EndedTasks.Count > 1;
        if (EndedTasks.Count == 0) EndedOpen = false;
        if (OpenTask != null && _reported == null && !Tasks.Contains(OpenTask)) OpenTask = null;
        RefreshOpenTask();
        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(ShowTasks));
        OnPropertyChanged(nameof(ShowTaskSummary));
        OnPropertyChanged(nameof(ShowEndedTasks));
    }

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
            AgentTaskStage.Unresolved => T("Ended, something is open"),
            AgentTaskStage.Stopped => T("Stopped"),
            AgentTaskStage.NoLongerFollowed => T("No longer followed"),
            _ => task.CanRetry ? T("Not delivered") : T("Failed")
        };
        if (task.Schedule.Length > 0) state = T("Scheduled") + " · " + state;
        if (task.Continues.Count > 0) state += " · " + T("continued");
        item.UpdatePicker(_host.Agents, task);
        var model = task.Effective.Model.Length > 0 ? task.Effective.Model : T("Default");
        var effort = task.Effective.Effort.Length > 0 ? AgentModelPicker.Level(task.Effective.Effort) : T("Default");
        item.ModelSummary = $"{model} · {effort}";
        var where = task.AppName;
        if (!isDraftStage && !task.Here) where += $" · {item.ModelSummary}";
        if (task.Project.Length > 0) where += $" · {task.Project}";
        if (isDraftStage && task.ChatId.Length > 0 && task.Title.Length > 0) where += $" · {Shorten(task.Title)}";
        // Once it is over, only the work counts, and no time is better than a wrong one.
        var time = isDraftStage ? null : task.Ended == null ? now - task.Since : task.Ran;
        (item.Stage, item.Place) = (state, time is { } spent ? $" · {Elapsed(spent)} · {where}" : $" · {where}");
        item.State = item.Stage + item.Place;
        item.CanChooseAgent = isDraftStage && task.CanSend && task.ChatId.Length == 0 && task.Project.Length > 0;
        item.ChooseAgent ??= app =>
        {
            if (!_host.Agents.ChangeDraftAgent(item.Id, app)) ShowError("This agent is unavailable or the draft has already been sent.");
        };
        var selection = task.Selection.Length == 0 ? "" :
            (isDraftStage ? T("Proposed agent: {0}", task.AppName) : T("Selected agent: {0}", task.AppName)) + " · " + task.Selection;
        item.Notes = string.Join("\n", new[] { selection, isDraftStage ? task.Notes : "" }.Where(s => s.Length > 0));
        FillStep(item, task.Stage == AgentTaskStage.Working ? task.Step : null, now);
        item.Tokens = task.Tokens is { } use ? TokensAndCost(use, task.Ended != null) : task.Ended == null || task.NeverSent || task.Here ? "" : TaskItem.NoTokens;
        var facts = task.NeverSent ? null : TaskFacts(task.Tokens, task.Here ? T(CountsHere) : task.Ended == null ? T("Nothing is counted yet.") : T("{0} did not tell how many tokens this task used.", task.AppName), task.Ended != null);
        if (facts?.Text != item.Facts?.Text) item.Facts = facts;
        item.Usage = UsageOf(task.App);
        List<string> details = [];
        if (task.ModelNote.Length > 0) details.Add(task.ModelNote);
        if (task.Stage == AgentTaskStage.Missed) details.Add(T("It was due {0} and did not run. Run it now, or skip it?", When(new DateTimeOffset(task.Since, TimeSpan.Zero), now)));
        if (task.Stage == AgentTaskStage.WaitsForReset && task.ResumeAt is { } resetAt)
            details.Add(T(task.ResumeRetry > 0
                ? "{0} is still at its usage limit. Will retry automatically at {1} unless you cancel."
                : "{0} reached its usage limit. Will resume automatically at {1} unless you cancel.",
                task.AppName, When(new DateTimeOffset(resetAt, TimeSpan.Zero), now)));
        if (task.Ended == null && task.Note.Length > 0) details.Add(UserErrors.Explain(task.Note, task.AppName));
        if (task.Stage is AgentTaskStage.Failed or AgentTaskStage.Unconfirmed or AgentTaskStage.Unverified && task.Problem.Length > 0) details.Add(UserErrors.Explain(task.Problem, task.AppName));
        if (task.Attention.Length > 0) details.Add(T("The agent reports: {0}", task.Attention));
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
        item.NeedsUser = task.Stage is AgentTaskStage.NeedsUser or AgentTaskStage.Missed or AgentTaskStage.Draft or AgentTaskStage.Quiet or AgentTaskStage.Unconfirmed or AgentTaskStage.Unverified || task is { Stage: AgentTaskStage.Unresolved, Waiting: false } || task.Ended == null && task.Changes.Any(c => c.State == Delivery.NotSent);
        item.WaitsForOutside = task is { Stage: AgentTaskStage.Unresolved, Waiting: true };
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

    [RelayCommand]
    private void ClearTasks()
    {
        foreach (var task in Tasks.Where(t => t.CanDismiss).ToList()) _host.Agents.Dismiss(task.Id);
        RefreshTasks();
    }
}

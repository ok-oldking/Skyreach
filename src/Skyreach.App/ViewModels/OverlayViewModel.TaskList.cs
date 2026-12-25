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
    internal string App = "", AppName = "", ChatId = "";
    [ObservableProperty] private string _summary = "";
    /// <summary>The state, the app and project, and how long it takes.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FullState))] private string _state = "";
    /// <summary>What it has used, such as "184k". <see cref="NoTokens"/> when its agent did not tell, and empty while nothing can be said.</summary>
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
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _needsUser;
    [ObservableProperty] private bool _isDone;
    [ObservableProperty] private bool _hasFailed;
    [ObservableProperty] private bool _canStop;
    [ObservableProperty] private bool _canRetry;
    [ObservableProperty] private bool _canDismiss;
    /// <summary>Skyreach started it by a schedule.</summary>
    [ObservableProperty] private bool _isScheduled;
    /// <summary>It is late, and the user decides whether it runs.</summary>
    [ObservableProperty] private bool _canRun;
    [ObservableProperty] private string _stopLabel = "";
}

/// <summary>The work that other chats do for the user. It stays visible until it is done, whatever the open chat shows.</summary>
public sealed partial class OverlayViewModel
{
    /// <summary>What went well needs no attention for long. What failed stays until the user takes it away.</summary>
    private static readonly TimeSpan DoneLifetime = TimeSpan.FromHours(1);
    private const int TaskRefreshSeconds = 15;

    public ObservableCollection<TaskItem> Tasks { get; } = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowChatUsage))] private bool _tasksOpen;
    [ObservableProperty] private string _taskSummary = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTasks))] private bool _taskNeedsUser;
    [ObservableProperty] private bool _canClearTasks;
    [ObservableProperty] private bool _taskFailed;
    [ObservableProperty] private bool _tasksDone;
    public const double TaskListHeight = 210;
    public const double CompanionHeight = 260;
    /// <summary>What the conversation has to leave free for the lists above and below it.</summary>
    internal double ListRoom => (!HasTasks ? 0 : TasksOpen ? TaskListHeight + 36 : 32) + (CompanionOpen ? CompanionHeight + 8 : 0) + (UsageOpen ? UsageMaxHeight + 8 : 0);
    public bool HasTasks => Tasks.Count > 0;
    /// <summary>The small view only tells about tasks when the user has to do something.</summary>
    public bool ShowTasks => HasTasks && (IsExpanded || TaskNeedsUser);
    private int _taskTicks;

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ShowTasks));

    private void TickTasks()
    {
        if (Tasks.Count > 0 && ++_taskTicks % TaskRefreshSeconds == 0) RefreshTasks();
        // What a task writes raises no event, so that a fast one does not keep the overlay busy.
        else if (IsExpanded) RefreshOpenTask();
    }

    internal void RefreshTasks()
    {
        var (tasks, now) = (_host.Agents.Snapshot(), DateTime.UtcNow);
        // What has not started yet is no work, and what this conversation does itself is counted with it.
        _log.Tasks(ChatKey, tasks.Where(t => !t.Here && !(t.NeverSent && t.Ended == null)).ToList(), now);
        ShowTaskList(tasks, now);
    }

    internal void ShowTaskList(IReadOnlyList<AgentTaskView> tasks, DateTime now)
    {
        var shown = tasks.Where(t => t.Ended is not { } ended || now - ended < DoneLifetime || t.Id == OpenTask?.Id || t.Stage is AgentTaskStage.Failed or AgentTaskStage.Unconfirmed).ToList();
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

        int Count(Func<AgentTaskView, bool> which) => shown.Count(which);
        var needs = Count(t => t.Stage is AgentTaskStage.NeedsUser or AgentTaskStage.Missed);
        var parts = new (int Number, string One)[]
        {
            (needs, "{0} need you"),
            (Count(t => t.Ended == null && t.Stage is not (AgentTaskStage.NeedsUser or AgentTaskStage.Missed or AgentTaskStage.WaitsForTask or AgentTaskStage.Queued)), "{0} running"),
            (Count(t => t.Stage is AgentTaskStage.WaitsForTask or AgentTaskStage.Queued), "{0} waiting"),
            (Count(t => t.Stage == AgentTaskStage.Failed || t is { Stage: AgentTaskStage.Unconfirmed, Ended: not null }), "{0} failed")
        }.Where(p => p.Number > 0).Select(p => T(p.One, p.Number)).ToList();
        TaskSummary = T("Tasks") + " · " + string.Join(" · ", parts.Count > 0 ? parts : [T("{0} finished", shown.Count)]);
        TaskNeedsUser = needs > 0;
        TaskFailed = Count(t => t.Stage == AgentTaskStage.Failed) > 0;
        TasksDone = shown.Count > 0 && shown.All(t => t.Stage == AgentTaskStage.Completed);
        CanClearTasks = Count(t => t.Ended != null) > 1;
        if (shown.Count == 0) TasksOpen = false;
        if (OpenTask != null && _reported == null && !Tasks.Contains(OpenTask)) OpenTask = null;
        RefreshOpenTask();
        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(ShowChatUsage));
        OnPropertyChanged(nameof(ShowTasks));
    }

    private void Fill(TaskItem item, AgentTaskView task, DateTime now)
    {
        (item.App, item.AppName, item.ChatId, item.Summary) = (task.App, task.AppName, task.ChatId, task.Summary);
        var state = task.Stage switch
        {
            AgentTaskStage.WaitsForTask => T("Starts when “{0}” is done", Shorten(task.WaitsFor)),
            AgentTaskStage.Reconnecting => T("Reconnecting"),
            AgentTaskStage.Sending => T("Being delivered"),
            AgentTaskStage.Queued => T("Queued, not in effect yet"),
            AgentTaskStage.Working => T("In progress"),
            AgentTaskStage.Quiet => T("In progress, but nothing new for a while"),
            AgentTaskStage.NeedsUser => T("Needs you"),
            AgentTaskStage.Missed => T("Missed"),
            AgentTaskStage.Unconfirmed => T("Delivery not certain"),
            AgentTaskStage.Completed => T("Done"),
            AgentTaskStage.Stopped => T("Stopped"),
            AgentTaskStage.NoLongerFollowed => T("No longer followed"),
            _ => task.CanRetry ? T("Not delivered") : T("Failed")
        };
        if (task.Schedule.Length > 0) state = T("Scheduled") + " · " + state;
        if (task.Continues.Count > 0) state += " · " + T("continued");
        var where = task.Project.Length > 0 ? $"{task.AppName} · {task.Project}" : task.AppName;
        item.State = $"{state} · {where} · {Elapsed((task.Ended ?? now) - task.Since)}";
        item.Tokens = task.Tokens is { } use ? Tokens(use, task.Ended != null).Text : task.Ended == null || task.NeverSent || task.Here ? "" : TaskItem.NoTokens;
        var facts = task.NeverSent ? null : TaskFacts(task.Tokens, task.Here ? T(CountsHere) : task.Ended == null ? T("Nothing is counted yet.") : T("{0} did not tell how many tokens this task used.", task.AppName), task.Ended != null);
        if (facts?.Text != item.Facts?.Text) item.Facts = facts;
        item.Usage = UsageOf(task.App);
        List<string> details = [];
        if (task.Stage == AgentTaskStage.Missed) details.Add(T("It was due {0} and did not run. Run it now, or skip it?", When(new DateTimeOffset(task.Since, TimeSpan.Zero), now)));
        if (task.Ended == null && task.Note.Length > 0) details.Add(UserErrors.Explain(task.Note, task.AppName));
        if (task.Stage is AgentTaskStage.Failed or AgentTaskStage.Unconfirmed && task.Problem.Length > 0) details.Add(UserErrors.Explain(task.Problem, task.AppName));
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
        item.NeedsUser = task.Stage is AgentTaskStage.NeedsUser or AgentTaskStage.Missed or AgentTaskStage.Quiet or AgentTaskStage.Unconfirmed || task.Ended == null && task.Changes.Any(c => c.State == Delivery.NotSent);
        item.HasFailed = task.Stage == AgentTaskStage.Failed;
        item.IsDone = task.Stage == AgentTaskStage.Completed;
        item.IsRunning = task.Ended == null && !item.NeedsUser && task.Stage is not (AgentTaskStage.WaitsForTask or AgentTaskStage.Queued);
        // Following is Skyreach's own part, so it can always end.
        item.CanStop = task.Ended == null && (task.CanStop || task.Followed);
        item.CanRetry = task.CanRetry;
        (item.IsScheduled, item.CanRun) = (task.Schedule.Length > 0, task.Stage == AgentTaskStage.Missed);
        item.CanDismiss = task.Ended != null;
        item.StopLabel = task.Followed ? T("Stop following") : task.Stage == AgentTaskStage.WaitsForTask ? T("Cancel") : T("Stop");
    }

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
        TasksOpen = true;
        _announceUntil = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        RevealRequested?.Invoke();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task StopTaskAsync(TaskItem task)
    {
        task.CanStop = false;
        if (!await _host.Agents.StopTaskAsync(task.Id)) ShowError("Could not stop this task. Stop it in its app.");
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

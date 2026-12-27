using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>What was asked and done before a task was interrupted.</summary>
public sealed record EarlierAttempt(string Title, string Request, string Problem, string TextLabel, string Text, string Html);

/// <summary>One task in full: what was asked, what it has written so far, and its result. It is shown in place of the conversation.</summary>
public sealed partial class OverlayViewModel
{
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasOpenTask), nameof(ConversationMinHeight))] private TaskItem? _openTask;
    public bool HasOpenTask => OpenTask != null;
    partial void OnOpenTaskChanged(TaskItem? oldValue, TaskItem? newValue)
    {
        if (oldValue != null) oldValue.IsOpen = false;
        if (newValue != null) newValue.IsOpen = IsExpanded;
    }
    /// <summary>The overlay does not become small for a task that has written little, and then grow with it.</summary>
    public double ConversationMinHeight => HasOpenTask ? 200 : 0;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasTaskRequest), nameof(ShowTaskRequest))] private string _taskRequest = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTaskRequest), nameof(TaskRequestTip))] private bool _taskRequestOpen;
    /// <summary>After a restart Skyreach may not have read it again yet.</summary>
    public bool HasTaskRequest => TaskRequest.Length > 0;
    public bool ShowTaskRequest => HasTaskRequest && TaskRequestOpen;
    public string TaskRequestTip => TaskRequestOpen ? T("Hide what was asked") : T("Show what was asked");
    /// <summary>The result below keeps more than half of the room.</summary>
    public double TaskRequestMaxHeight => Math.Clamp(ReplyMaxHeight * 0.4, 60, 240);
    /// <summary>What the text below it is, or why there is none.</summary>
    [ObservableProperty] private string _taskTextLabel = "";
    [ObservableProperty] private string _taskMarkdown = "";
    [ObservableProperty] private string _taskPlainText = "";
    [ObservableProperty] private string _taskHtml = "";
    [ObservableProperty] private IReadOnlyList<EarlierAttempt> _taskEarlier = [];
    private IReadOnlyList<AgentTaskAttempt> _earlier = [];
    public bool TaskIsRunning { get; private set; }
    /// <summary>True when this is another text, such as the result after the progress, and false when the same one goes on.</summary>
    public event Action<bool>? TaskTextChanged;

    /// <summary>Tests and snapshots replace it.</summary>
    internal Func<string, AgentTaskContent?>? ReadTask { get; set; }

    /// <summary>Leaves the room to the text. The button below still opens the finished tasks, to go to another one. Active work stays where it is.</summary>
    private void FoldEnded()
    {
        if (OpenTask == null) _endedWasOpen = EndedOpen;
        EndedOpen = false;
    }

    [RelayCommand]
    private void ShowTask(TaskItem task)
    {
        ClosePanels();
        _reported = null;
        FoldEnded();
        OpenTask = task;
        RefreshOpenTask(opened: true);
    }

    // What a report in the conversation says, for a task that Skyreach no longer has.
    private AgentTaskContent? _reported;

    /// <summary>Opens the result that a report in the conversation is about.</summary>
    [RelayCommand]
    private void ShowReport(TaskReport report)
    {
        var item = Tasks.FirstOrDefault(t => t.Id == report.Id) ?? new TaskItem(report.Id)
        {
            AppName = report.App, Summary = report.Title, IsDone = report.IsDone, HasFailed = report.HasFailed, NeedsUser = report.IsUnverified || report is { IsUnresolved: true, IsWaiting: false, IsPrompt: false }, WaitsForOutside = report.IsWaiting, IsScheduled = report.IsScheduled,
            State = string.Join(" · ", new[] { report.IsScheduled ? T("Scheduled") : "", report.IsHere ? T("Done in this conversation") : report.IsDone ? T("Done") : report.IsStopped ? T("Stopped") : report.IsUnverified ? T("Not confirmed") : report.IsPrompt ? T("No longer waiting for you") : report.IsUnresolved ? T("Ended, something is open") : T("Failed"), report.App, report.Project }.Where(p => p.Length > 0)),
            Detail = report.Problem.Length > 0 ? UserErrors.Explain(report.Problem, report.App) : report is { IsUnresolved: true, Attention.Length: > 0 } ? T("The agent reports: {0}", report.Attention) : ""
        };
        if (item.Tokens.Length == 0 && _log.TokensOf(report.Id) is { } use) item.Tokens = TokensAndCost(use, ended: true);
        ClosePanels();
        _reported = new(report.Request, report.Cut ? report.Result + "\n\n…" : report.Result, true, (report.IsDone || report.IsUnresolved) && report.Result.Length > 0) { Folder = report.Folder };
        FoldEnded();
        OpenTask = item;
        RefreshOpenTask(opened: true);
    }

    [RelayCommand]
    private void ToggleTaskRequest()
    {
        if (HasTaskRequest) TaskRequestOpen = !TaskRequestOpen;
    }

    [RelayCommand]
    private void CloseTask()
    {
        EndedOpen = _endedWasOpen && EndedTasks.Count > 0;
        OpenTask = null;
        _reported = null;
    }

    internal void RefreshOpenTask(bool opened = false)
    {
        if (OpenTask is not { } task || ((ReadTask ?? _host.Agents.Read)(task.Id) ?? _reported) is not { } content) return;
        TaskRequest = content.Request;
        if (!content.Earlier.SequenceEqual(_earlier))
        {
            _earlier = content.Earlier;
            TaskEarlier = _earlier.Select((attempt, i) =>
            {
                var (_, text, html) = attempt.Formatted();
                return new EarlierAttempt(_earlier.Count == 1 ? T("Before the interruption") : T("Before interruption {0}", i + 1), attempt.Request, UserErrors.Explain(attempt.Problem, task.AppName),
                    text.Length > 0 ? T("Progress before it ended") : T("It ended without writing anything."), text, html);
            }).ToList();
        }
        // Folded each time a task is opened, except for drafts where the prompt is the main content to review.
        if (opened) TaskRequestOpen = task.IsDraft || task.IsPendingDispatch;
        TaskTextLabel = content switch
        {
            { Text.Length: 0, Ended: false } when task.IsDraft => T("Awaiting your confirmation. Click Send in the task list to launch."),
            { Text.Length: 0, Ended: false } when task.IsCountdownHeld => T("The countdown is held while you speak, and until the reply has ended and was read aloud. Click Send now or Cancel in the task list."),
            { Text.Length: 0, Ended: false } when task.IsPendingDispatch => T("Counting down before launch. Click Send now or Cancel in the task list."),
            { Text.Length: 0, Ended: false } when task.CanRun => T("It has not started. Run it now, or skip it, in the task list."),
            { Text.Length: 0, Ended: false } when task.IsWaitingForReset => T("Waiting for the usage limit to reset. It will resume automatically."),
            { Text.Length: 0, Ended: false } => T("Nothing written yet. New progress appears here."),
            { Text.Length: 0 } => T("It ended without writing anything."),
            { IsResult: true } => T("Result"),
            { Ended: false } when task.IsWaitingForReset => T("Progress before the usage limit"),
            { Ended: true } => T("Progress before it ended"),
            _ => T("Progress so far")
        };
        var isNew = opened || TaskIsRunning == content.Ended;
        TaskIsRunning = !content.Ended;
        if (!isNew && content.Text == TaskMarkdown) return;
        TaskMarkdown = content.Text;
        var shown = content.Formatted();
        (TaskPlainText, TaskHtml) = (shown.Text, shown.Html);
        TaskTextChanged?.Invoke(isNew);
    }
}

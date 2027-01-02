using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>What was asked and done before a task was interrupted.</summary>
public sealed record EarlierAttempt(string Title, string Request, string Problem, string TextLabel, string Text, string Html);

/// <summary>One of the latest steps of a running task.</summary>
public sealed partial class TaskStepRow(string id) : ObservableObject
{
    public string Id { get; } = id;
    /// <summary>When it began, or ended when only that is known. "" when nothing told.</summary>
    [ObservableProperty] private string _time = "";
    [ObservableProperty] private string _text = "";
    /// <summary>How long it took, or that it runs and for how long.</summary>
    [ObservableProperty] private string _state = "";
    [ObservableProperty] private bool _isRunning;
}

/// <summary>One task in full: what was asked, what it has written so far, and its result. It is shown in place of the conversation and the task list.</summary>
public sealed partial class OverlayViewModel
{
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasOpenTask), nameof(ShowTasks))] private TaskItem? _openTask;
    public bool HasOpenTask => OpenTask != null;
    /// <summary>How high the conversation is in a view with a fixed height.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(TaskRequestMaxHeight))] private double _fixedReplyHeight = 200;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasTaskRequest), nameof(ShowTaskRequest))] private string _taskRequest = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowTaskRequest), nameof(TaskRequestTip))] private bool _taskRequestOpen;
    /// <summary>After a restart Skyreach may not have read it again yet.</summary>
    public bool HasTaskRequest => TaskRequest.Length > 0;
    public bool ShowTaskRequest => HasTaskRequest && TaskRequestOpen;
    public string TaskRequestTip => TaskRequestOpen ? T("Hide what was asked") : T("Show what was asked");
    /// <summary>The result below keeps more than half of the room.</summary>
    public double TaskRequestMaxHeight => Math.Clamp(FixedReplyHeight * 0.4, 20, 240);
    /// <summary>What the text below it is, or why there is none.</summary>
    [ObservableProperty] private string _taskTextLabel = "";
    [ObservableProperty] private string _taskMarkdown = "";
    [ObservableProperty] private string _taskPlainText = "";
    [ObservableProperty] private string _taskHtml = "";
    [ObservableProperty] private IReadOnlyList<EarlierAttempt> _taskEarlier = [];
    private IReadOnlyList<AgentTaskAttempt> _earlier = [];
    /// <summary>What the agent does while the task runs, oldest first. It tells something also when the agent writes nothing.</summary>
    public ObservableCollection<TaskStepRow> TaskSteps { get; } = [];
    /// <summary>How long the check of a merge has printed nothing, once that is worth a line.</summary>
    [ObservableProperty] private string _taskQuiet = "";
    private static readonly TimeSpan QuietAfter = TimeSpan.FromSeconds(5);
    public bool TaskIsRunning { get; private set; }
    private bool TaskIsResult { get; set; }
    /// <summary>True when this is another text, such as the result after the progress, and false when the same one goes on.</summary>
    public event Action<bool>? TaskTextChanged;

    /// <summary>Tests and snapshots replace it.</summary>
    internal Func<string, AgentTaskContent?>? ReadTask { get; set; }

    [RelayCommand]
    private void ShowTask(TaskItem task)
    {
        if (task == _searchCard) return;
        // Without its text there is nothing to read, so the card stays.
        if (task.Unread && (ReadTask ?? _host.Agents.Read)(task.Id) is not { Text.Length: > 0 })
        {
            ShowError("The result could not be opened. Its card stays in the list.");
            return;
        }
        ClosePanels();
        _reported = null;
        _lastOpened = (task, null);
        OpenTask = task;
        if (RefreshOpenTask(opened: true)) MarkRead(task);
    }

    /// <summary>The result that was unread until its details opened. Its card does not wait for them to close.</summary>
    private TaskItem? _justRead;

    // Only after the result is there to read.
    private void MarkRead(TaskItem task)
    {
        if (!TaskIsResult) return;
        _host.Agents.MarkRead(task.Id);
        Desk?.TasksChanged();
        if (!task.Unread) return;
        task.Unread = false;
        _justRead = task;
        Arrange();
    }

    // What a report in the conversation says, for a task that Skyreach no longer has.
    private AgentTaskContent? _reported;

    /// <summary>Opens the result that a report in the conversation is about.</summary>
    [RelayCommand]
    private void ShowReport(TaskReport report)
    {
        report = _host.Agents.ReviewedReport(report);
        var item = Tasks.FirstOrDefault(t => t.Id == report.Id) ?? new TaskItem(report.Id)
        {
            Mark = TaskItem.ReportMark(report),
            AppName = report.App, Summary = report.Title, IsDone = report.IsDone, HasFailed = report.HasFailed, NeedsUser = report.IsUnverified || report is { IsUnresolved: true, IsWaiting: false, IsPrompt: false } && report.Work?.Owner is null or "user", WaitsForOutside = report.IsWaiting, IsScheduled = report.IsScheduled,
            State = string.Join(" · ", new[] { report.IsScheduled ? T("Scheduled") : "", report.IsHere ? T("Done in this conversation") : report.IsDone ? ReviewedLabel(report) : report.IsStopped ? T("Stopped") : report.IsIncomplete ? T("Ended with open points") : report.IsUnverified ? T("Ended, result not confirmed") : report.IsPrompt ? T("No longer waiting for you") : report.IsUnresolved ? WorkLabel(report.Work, report.Waiting) : T("Failed"), OnlyAccountName == report.App ? "" : report.App, report.Project }.Where(p => p.Length > 0)),
            Detail = report.Problem.Length > 0 ? Explain(report.Problem, report.App) : report.Work is { } work ? WorkDetails(work) : report is { IsUnresolved: true, Attention.Length: > 0 } ? T("The agent reports: {0}", report.Attention) : ""
        };
        if (item.Tokens.Length == 0 && _log.TokensOf(report.Id) is { } use) item.Tokens = TokensAndCost(use, ended: true);
        ClosePanels();
        _lastOpened = (item, report);
        _reported = new(report.Request, report.Cut ? report.Result + "\n\n…" : report.Result, true, (report.IsDone || report.IsIncomplete || report.IsUnresolved) && report.Result.Length > 0) { Folder = report.Folder };
        OpenTask = item;
        if (RefreshOpenTask(opened: true)) MarkRead(item);
    }

    [RelayCommand]
    private void ToggleTaskRequest()
    {
        if (HasTaskRequest) TaskRequestOpen = !TaskRequestOpen;
    }

    [RelayCommand]
    private void CloseTask()
    {
        OpenTask = null;
        _reported = null;
        Arrange();
    }

    /// <summary>The details that were open last, and the report that they came from. The entry takes the ID of whatever goes on with its task.</summary>
    private (TaskItem Task, TaskReport? Report)? _lastOpened;
    /// <summary>A finished task may have left the list since. It comes back into it while its details open again.</summary>
    private string? _reopening;

    /// <summary>Opens the details that were open last again, as they are now. False when there are none, or when nothing knows that task any more.</summary>
    internal bool ReopenTask()
    {
        if (HasOpenTask || _lastOpened is not { } last) return false;
        if (last.Report is { } report)
        {
            ShowReport(report);
            return true;
        }
        TaskItem? Listed() => Tasks.FirstOrDefault(t => t == last.Task) ?? Tasks.FirstOrDefault(t => t.Id == last.Task.Id);
        var item = Listed();
        if (item == null)
        {
            _reopening = last.Task.Id;
            try
            {
                RefreshTasks();
                item = Listed();
            }
            finally { _reopening = null; }
        }
        if (item == null || (ReadTask ?? _host.Agents.Read)(item.Id) == null)
        {
            _lastOpened = null;
            return false;
        }
        ShowTask(item);
        return true;
    }

    /// <summary>Changes the rows in place, because the time of a running step changes each second. True when there is another step.</summary>
    internal bool FillTaskSteps(IReadOnlyList<AgentTaskStep> steps, DateTime now)
    {
        var changed = !steps.Select(s => s.Id).SequenceEqual(TaskSteps.Select(r => r.Id));
        for (var i = 0; i < steps.Count; i++)
        {
            while (i < TaskSteps.Count && TaskSteps[i].Id != steps[i].Id && !steps.Skip(i).Any(s => s.Id == TaskSteps[i].Id)) TaskSteps.RemoveAt(i);
            if (i == TaskSteps.Count || TaskSteps[i].Id != steps[i].Id) TaskSteps.Insert(i, new(steps[i].Id));
            var (row, step) = (TaskSteps[i], steps[i]);
            var took = step.Took(now) is { } time ? StepTime(time) : "";
            row.Time = (step.Started ?? step.Ended)?.ToLocalTime().ToString("T", CultureInfo.CurrentCulture) ?? "";
            row.State = !step.Runs ? took : took.Length > 0 ? T("running for {0}", took) : T("running");
            (row.Text, row.IsRunning) = (step.Text, step.Runs);
        }
        while (TaskSteps.Count > steps.Count) TaskSteps.RemoveAt(TaskSteps.Count - 1);
        return changed;
    }

    internal static string QuietFor(AgentTaskOutput? output, DateTime now) => output is { } last && now - last.At is var quiet && quiet >= QuietAfter
        ? T(last.Any ? "Last output {0} ago" : "No output for {0} yet", StepTime(quiet)) : "";

    private static string StepTime(TimeSpan time) => time switch
    {
        { TotalSeconds: < 1 } => T("under 1 s"),
        { TotalMinutes: < 1 } => T("{0} s", (int)time.TotalSeconds),
        { TotalHours: < 1 } => T("{0} min {1} s", (int)time.TotalMinutes, time.Seconds),
        _ => Elapsed(time)
    };

    /// <summary>False when there is nothing to show.</summary>
    internal bool RefreshOpenTask(bool opened = false)
    {
        if (OpenTask is not { } task || ((ReadTask ?? _host.Agents.Read)(task.Id) ?? _reported) is not { } content) return false;
        TaskIsResult = content is { Ended: true, Text.Length: > 0 };
        TaskRequest = task.Requirements.Length == 0 ? content.Request : (content.Request + "\n\n" + task.Requirements).Trim();
        if (!content.Earlier.SequenceEqual(_earlier))
        {
            _earlier = content.Earlier;
            TaskEarlier = _earlier.Select((attempt, i) =>
            {
                var (_, text, html) = attempt.Formatted();
                return new EarlierAttempt(_earlier.Count == 1 ? T("Before the interruption") : T("Before interruption {0}", i + 1), attempt.Request, Explain(attempt.Problem, task.AppName),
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
            { Text.Length: 0, Ended: false, Steps.Count: > 0 } => T("No text yet. The latest steps are below."),
            { Text.Length: 0, Ended: false } => T("Nothing written yet. New progress appears here."),
            { Text.Length: 0 } => T("It ended without writing anything."),
            { IsResult: true } => T("Result"),
            { Ended: false } when task.IsWaitingForReset => T("Progress before the usage limit"),
            { Ended: true } => T("Progress before it ended"),
            _ => T("Progress so far")
        };
        var isNew = opened || TaskIsRunning == content.Ended;
        TaskIsRunning = !content.Ended;
        var now = DateTime.UtcNow;
        var stepped = FillTaskSteps(content.Steps, now);
        TaskQuiet = QuietFor(content.Output, now);
        if (!isNew && content.Text == TaskMarkdown)
        {
            if (stepped) TaskTextChanged?.Invoke(false);
            return true;
        }
        TaskMarkdown = content.Text;
        var shown = content.Formatted();
        (TaskPlainText, TaskHtml) = (shown.Text, shown.Html);
        TaskTextChanged?.Invoke(isNew);
        return true;
    }
}

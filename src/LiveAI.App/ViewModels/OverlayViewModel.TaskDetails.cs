using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveAI.Core.Chat;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

/// <summary>One task in full: what was asked, what it has written so far, and its result. It is shown in place of the conversation.</summary>
public sealed partial class OverlayViewModel
{
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasOpenTask), nameof(ConversationMinHeight))] private TaskItem? _openTask;
    public bool HasOpenTask => OpenTask != null;
    /// <summary>The overlay does not become small for a task that has written little, and then grow with it.</summary>
    public double ConversationMinHeight => HasOpenTask ? 200 : 0;
    [ObservableProperty] private string _taskRequest = "";
    [ObservableProperty] private bool _taskRequestOpen;
    /// <summary>What the text below it is, or why there is none.</summary>
    [ObservableProperty] private string _taskTextLabel = "";
    [ObservableProperty] private string _taskMarkdown = "";
    [ObservableProperty] private string _taskPlainText = "";
    [ObservableProperty] private string _taskHtml = "";
    public bool TaskIsRunning { get; private set; }
    /// <summary>True when this is another text, such as the result after the progress, and false when the same one goes on.</summary>
    public event Action<bool>? TaskTextChanged;

    /// <summary>Tests and snapshots replace it.</summary>
    internal Func<string, AgentTaskContent?>? ReadTask { get; set; }

    [RelayCommand]
    private void ShowTask(TaskItem task)
    {
        CompanionOpen = false;
        OpenTask = task;
        // Leaves the room to the text. The button below still opens the list, to go to another task.
        TasksOpen = false;
        RefreshOpenTask(opened: true);
    }

    [RelayCommand]
    private void CloseTask()
    {
        OpenTask = null;
        TasksOpen = HasTasks;
    }

    internal void RefreshOpenTask(bool opened = false)
    {
        if (OpenTask is not { } task || (ReadTask ?? _host.Agents.Read)(task.Id) is not { } content) return;
        TaskRequest = content.Request;
        // Until the first text there is nothing else to read. Then a long request would push that text out of view.
        if (opened) TaskRequestOpen = content.Text.Length == 0;
        else if (TaskMarkdown.Length == 0 && content.Text.Length > 0) TaskRequestOpen = false;
        TaskTextLabel = content switch
        {
            { Text.Length: 0, Ended: false } => T("Nothing written yet. New progress appears here."),
            { Text.Length: 0 } => T("It ended without writing anything."),
            { IsResult: true } => T("Result"),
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

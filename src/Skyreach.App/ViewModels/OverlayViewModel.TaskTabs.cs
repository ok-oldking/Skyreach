using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

public enum TaskTab { Running, NeedsYou, Queue, Completed }

public sealed record QueueProject(string Key, string Label, bool Selected, bool Held, bool CanPause);

public sealed partial class OverlayViewModel
{
    public ObservableCollection<TaskItem> VisibleTasks { get; } = [];
    [ObservableProperty] private int _runningCount;
    [ObservableProperty] private int _needsCount;
    [ObservableProperty] private int _queueCount;
    [ObservableProperty] private int _completedCount;
    [ObservableProperty] private string _runningTitle = T("Running") + " 0";
    [ObservableProperty] private string _needsTitle = T("Needs you") + " 0";
    [ObservableProperty] private string _queueTitle = T("Queue") + " 0";
    [ObservableProperty] private string _completedTitle = T("Completed") + " 0";
    [ObservableProperty] private IReadOnlyList<QueueProject> _queueProjects = [];
    [ObservableProperty] private bool _emptyTab;
    public event Action? FirstDraftShown;
    public bool EditingDraft { get; set; }

    private static readonly StringComparer ProjectComparer = StringComparer.OrdinalIgnoreCase;
    private IReadOnlyDictionary<string, string> _manualPauses = new Dictionary<string, string>();
    private string? _selectedProject;
    private bool _hadDraft, _revealDraft;
    private void SetQueuePaused(string key, bool paused)
    {
        if (!_host.Agents.SetQueuePaused(key, paused)) ShowError("Could not change the project queue.");
        RefreshTasks();
    }

    [ObservableProperty] private IReadOnlyList<QueueProject> _pausedProjects = [];

    [RelayCommand]
    private void ResumeQueue(string project) => SetQueuePaused(project, false);

    internal void PauseQueue(string project) => SetQueuePaused(project, true);

    private void UpdateProjects()
    {
        var queued = Tasks.Where(t => t.Tab == TaskTab.Queue).ToList();
        var names = new Dictionary<string, string>(ProjectComparer);
        foreach (var item in queued) names.TryAdd(item.ProjectKey, item.Project);
        // A paused project stays here without tasks, or nothing could resume it.
        foreach (var (key, name) in _manualPauses) names.TryAdd(key, name);
        if (_selectedProject == null || !names.ContainsKey(_selectedProject)) _selectedProject = names.Keys.FirstOrDefault();
        var duplicates = names.Values.GroupBy(n => n, ProjectComparer).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(ProjectComparer);
        var paused = ActiveTasks.Where(t => t.Paused).Select(t => t.ProjectKey).ToHashSet(ProjectComparer);
        var available = queued.Where(t => t.HasQueue).Select(t => t.ProjectKey).ToHashSet(ProjectComparer);
        var projects = names.Select((p, index) =>
        {
            var name = duplicates.Contains(p.Value) ? $"{index + 1} · {p.Value}" : p.Value;
            var held = _manualPauses.ContainsKey(p.Key);
            return new QueueProject(p.Key, (held || paused.Contains(p.Key) ? PausedMark : "") + name,
                ProjectComparer.Equals(p.Key, _selectedProject), held, held || available.Contains(p.Key));
        }).ToList();
        if (!QueueProjects.SequenceEqual(projects)) QueueProjects = projects;
        RunningCount = ActiveTasks.Count(t => t.Tab == TaskTab.Running);
        NeedsCount = ActiveTasks.Count(t => t.Tab == TaskTab.NeedsYou);
        QueueCount = queued.Count;
        CompletedCount = EndedTasks.Count;
        RunningTitle = $"{T("Running")} {RunningCount}";
        NeedsTitle = $"{T("Needs you")} {NeedsCount}";
        QueueTitle = $"{T("Queue")} {QueueCount}";
        CompletedTitle = $"{T("Completed")} {CompletedCount}";

        var draft = ActiveTasks.Any(t => t.IsDraft);
        if (!draft || !_hadDraft) _revealDraft = draft;
        _hadDraft = draft;
        RevealDraftWhenReady();
        UpdateVisibleTasks();
    }

    internal void RevealDraftWhenReady()
    {
        if (!_revealDraft || EditingDraft || HasOpenTask || !BoxIsEmpty || HasAttachments || IsDictating || HasRecording || IsTakingSpeech) return;
        _revealDraft = false;
        FirstDraftShown?.Invoke();
    }

    private void PlaceDrafts() => DraftsFillChat = ShowTasks && IsExpanded && !HasConversation && VisibleTasks.Any(t => t.CanSend);

    private void UpdateVisibleTasks()
    {
        var paused = QueueProjects.Where(p => p.Held).Select(p => p with { Label = T("Resume the queue of {0}", QueueName(p)) }).ToList();
        if (!paused.SequenceEqual(PausedProjects)) PausedProjects = paused;
        foreach (var item in ActiveTasks.Concat(EndedTasks))
        {
            item.IsShown = IsExpanded || item.ShowInMini;
            // Nobody confirms a question from the last time by accident.
            if (!item.IsShown) item.AskingStop = false;
        }
        // A draft takes the place of the list before its card is added there. At its end the list is complete before it is shown again.
        if (ActiveTasks.Any(t => t.CanSend && (t.IsDraft || IsExpanded))) SelectPrompt();
        Arrange(VisibleTasks, ActiveTasks.Where(t => t.IsShown).ToList());
        EmptyTab = IsExpanded && VisibleTasks.Count == 0;
        SelectPrompt();
        OnPropertyChanged(nameof(ShowTaskRows));
        OnPropertyChanged(nameof(ShowResumes));
        PlaceDrafts();
    }

    private static string QueueName(QueueProject project) => project.Label.StartsWith(PausedMark, StringComparison.Ordinal) ? project.Label[PausedMark.Length..] : project.Label;
    private const string PausedMark = "Ⅱ ";

    /// <summary>Drafts that wait for the user take the room of a conversation that has not begun.</summary>
    [ObservableProperty] private bool _draftsFillChat;

    internal static string CompletionTime(DateTime? ended, DateTime now)
    {
        if (ended is not { } finish) return "";
        var local = finish.ToLocalTime();
        var days = (now.ToLocalTime().Date - local.Date).Days;
        if (days == 1) return T("Yesterday");
        if (days > 1) return T("{0} days ago", days);
        var elapsed = now - finish;
        if (elapsed.TotalMinutes < 1) return T("Just now");
        return elapsed.TotalHours < 1 ? T("{0} min ago", (int)elapsed.TotalMinutes) : T("{0} hr ago", (int)elapsed.TotalHours);
    }
}

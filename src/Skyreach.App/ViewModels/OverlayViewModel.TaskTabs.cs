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
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunningTab), nameof(IsNeedsYouTab), nameof(IsQueueTab), nameof(IsCompletedTab))]
    private TaskTab _selectedTab;
    public bool IsRunningTab => SelectedTab == TaskTab.Running;
    public bool IsNeedsYouTab => SelectedTab == TaskTab.NeedsYou;
    public bool IsQueueTab => SelectedTab == TaskTab.Queue;
    public bool IsCompletedTab => SelectedTab == TaskTab.Completed;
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
    [ObservableProperty] private bool _showTaskTabs;
    [ObservableProperty] private bool _hasQueueTab;
    [ObservableProperty] private bool _showProjects;
    public event Action? FirstDraftShown;
    public bool EditingDraft { get; set; }

    private static readonly StringComparer ProjectComparer = StringComparer.OrdinalIgnoreCase;
    private IReadOnlyDictionary<string, string> _manualPauses = new Dictionary<string, string>();
    private string? _selectedProject;
    private bool _hadDraft, _revealDraft;
    /// <summary>What the button beside the projects does. With several projects it names the selected one.</summary>
    [ObservableProperty] private string _queueAction = "";
    /// <summary>The same with the project in any case, for the tip and for screen readers.</summary>
    [ObservableProperty] private string _queueActionTip = "";
    [ObservableProperty] private bool _queueHeld;
    [ObservableProperty] private bool _showQueueAction;

    [RelayCommand]
    private void ToggleQueue()
    {
        if (QueueProjects.FirstOrDefault(p => p.Selected && p.CanPause) is not { } project) return;
        SetQueuePaused(project.Key, !project.Held);
    }

    private void SetQueuePaused(string key, bool paused)
    {
        if (!_host.Agents.SetQueuePaused(key, paused)) ShowError("Could not change the project queue.");
        RefreshTasks();
    }

    private void UpdateTabs()
    {
        var queued = ActiveTasks.Where(t => t.Tab == TaskTab.Queue).ToList();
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
        HasQueueTab = projects.Count > 0;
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
        SelectedTab = TaskTab.NeedsYou;
        FirstDraftShown?.Invoke();
    }

    [RelayCommand]
    private void SelectTab(TaskTab tab)
    {
        if (!HasRows(tab)) return;
        _revealDraft = false;
        SelectedTab = tab;
    }

    partial void OnSelectedTabChanged(TaskTab value) => UpdateVisibleTasks();

    public event Action? ProjectSelected;

    [RelayCommand]
    private void SelectProject(string key)
    {
        if (!QueueProjects.Any(p => ProjectComparer.Equals(p.Key, key))) return;
        _selectedProject = key;
        QueueProjects = QueueProjects.Select(p => p with { Selected = ProjectComparer.Equals(p.Key, key) }).ToList();
        UpdateVisibleTasks();
        ProjectSelected?.Invoke();
    }

    [RelayCommand]
    private void StepProject(string direction)
    {
        var index = QueueProjects.ToList().FindIndex(p => p.Selected);
        if (index < 0) return;
        SelectProject(QueueProjects[(index + (direction == "next" ? 1 : -1) + QueueProjects.Count) % QueueProjects.Count].Key);
    }

    private bool HasRows(TaskTab tab) => tab switch
    {
        TaskTab.Running => RunningCount > 0,
        TaskTab.NeedsYou => NeedsCount > 0,
        TaskTab.Queue => HasQueueTab,
        _ => CompletedCount > 0
    };

    private void PlaceDrafts() => DraftsFillChat = ShowTasks && IsExpanded && !HasConversation && VisibleTasks.Any(t => t.CanSend);

    private void UpdateVisibleTasks()
    {
        if ((HasTasks || HasQueueTab) && !HasRows(SelectedTab))
        {
            SelectedTab = Enum.GetValues<TaskTab>().First(HasRows);
            return;
        }
        var selection = QueueProjects.FirstOrDefault(p => p.Selected);
        ShowTaskTabs = IsExpanded && (HasTasks || HasQueueTab);
        ShowProjects = IsExpanded && IsQueueTab && selection != null;
        ShowQueueAction = ShowProjects && selection?.CanPause == true;
        QueueHeld = selection?.Held == true;
        var name = selection == null ? "" : QueueName(selection);
        // Short enough to be read whole beside the projects. The tip names the project.
        QueueAction = T(QueueHeld ? "Resume queue" : "Pause queue");
        QueueActionTip = T(QueueHeld ? "Resume the queue of {0}" : "Pause the queue of {0}", name);
        foreach (var item in ActiveTasks.Concat(EndedTasks))
        {
            item.IsShown = IsExpanded ? item.Tab == SelectedTab && (SelectedTab != TaskTab.Queue || ProjectComparer.Equals(item.ProjectKey, _selectedProject))
                : item.ShowInMini;
            // Nobody confirms a question from the last time by accident.
            if (!item.IsShown) item.AskingStop = false;
        }
        Arrange(VisibleTasks, ActiveTasks.Concat(EndedTasks).Where(t => t.IsShown).ToList());
        EmptyTab = IsExpanded && VisibleTasks.Count == 0;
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

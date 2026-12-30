using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>The commits of one task that are not in the main branch yet, or were just merged.</summary>
public sealed record MergeItem(string Id, string Project, string Title, string State, string Reason, bool CanMerge, bool CanHold);

/// <summary>The check of one Git project in the settings. It is updated in place, so what the user types stays.</summary>
public sealed partial class MergeProjectItem(string top) : ObservableObject
{
    public string Top { get; } = top;
    public string Name { get; } = Path.GetFileName(top);
    /// <summary>What is in the box. It counts only once it is saved.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanConfirm))] private string _command = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanConfirm), nameof(Status))] private string _confirmed = "";
    [ObservableProperty] private string _error = "";
    public bool CanConfirm => (Command ?? "").Trim() != Confirmed;
    public string Status => Confirmed.Length > 0 ? T("Runs before each merge: {0}", Confirmed) : T("Skyreach chooses the check.");
    internal void Translate() => OnPropertyChanged(nameof(Status));
}

public sealed partial class SettingsViewModel
{
    public ObservableCollection<MergeProjectItem> MergeProjects { get; } = [];
    [ObservableProperty] private IReadOnlyList<MergeItem> _merges = [];
    [ObservableProperty] private bool _hasMergeProjects;
    /// <summary>One switch for all projects.</summary>
    [ObservableProperty] private bool _autoMerge;
    [ObservableProperty] private string _autoMergeError = "";
    private bool _fillingMerges;
    [ObservableProperty] private bool _mergesFailed;
    private bool _mergesShown;

    // Tasks change often, and only an open page shows this.
    private void OnMergesChanged()
    {
        if (_mergesShown) Dispatcher.UIThread.Post(() => { if (!_detached && _mergesShown) ShowMerges(); });
    }

    internal void ShowMerges()
    {
        var projects = _host.Agents.MergeProjects();
        _fillingMerges = true;
        AutoMerge = _host.Agents.AutoMerge;
        _fillingMerges = false;
        var rows = _host.Agents.MergeList().Select(m => new MergeItem(m.Id, Path.GetFileName(m.ProjectTop), m.Summary, StateName(m), m.Reason, m.CanMerge, m.CanHold)).ToList();
        if (!rows.SequenceEqual(Merges)) Merges = rows;
        for (var i = 0; i < projects.Count; i++)
        {
            var project = projects[i];
            var item = MergeProjects.FirstOrDefault(p => p.Top.Equals(project.Top, StringComparison.OrdinalIgnoreCase));
            if (item == null) MergeProjects.Add(item = new(project.Top));
            // What the user is writing is theirs.
            if ((item.Command ?? "").Trim() == item.Confirmed) item.Command = project.Command;
            item.Confirmed = project.Command;
            item.Translate();
        }
        foreach (var gone in MergeProjects.Where(p => projects.All(o => !o.Top.Equals(p.Top, StringComparison.OrdinalIgnoreCase))).ToList()) MergeProjects.Remove(gone);
        HasMergeProjects = MergeProjects.Count > 0;
        MergesFailed = _host.Agents.MergesFailed;
    }

    private static string StateName(MergeView merge) => merge.State switch
    {
        MergeState.Merged => T("Merged into {0}", merge.Target),
        MergeState.Checking => T("Being checked"),
        MergeState.Landing => T("Being merged"),
        MergeState.Blocked => merge.Need == MergeNeed.Hold ? T("Held") : T("Needs you"),
        MergeState.Waiting when merge.Need != MergeNeed.None => T("Needs you"),
        _ => T("Waiting to be merged")
    };

    partial void OnAutoMergeChanged(bool value)
    {
        if (_fillingMerges) return;
        AutoMergeError = _host.Agents.SetAutoMerge(value) is { } problem ? T(problem) : "";
        // After the switch has taken its new value, so that it can go back when nothing was saved.
        Dispatcher.UIThread.Post(() => { if (!_detached) ShowMerges(); });
    }

    [RelayCommand]
    private void ConfirmMergeCommand(MergeProjectItem item)
    {
        item.Error = _host.Agents.ConfirmMergeCommand(item.Top, item.Command ?? "") is { } problem ? T(problem) : "";
        if (item.Error.Length == 0) item.Confirmed = item.Command = item.Command!.Trim();
        ShowMerges();
    }

    [RelayCommand]
    private async Task ReleaseMerge(MergeItem item)
    {
        await _host.Agents.ReleaseMergeAsync(item.Id, looked: true);
        if (!_detached) ShowMerges();
    }

    [RelayCommand]
    private void HoldMerge(MergeItem item)
    {
        _host.Agents.HoldMerge(item.Id);
        ShowMerges();
    }
}

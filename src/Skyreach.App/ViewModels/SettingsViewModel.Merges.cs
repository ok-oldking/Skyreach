using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>The commits of one task that are not in the main branch yet, or were just merged.</summary>
public sealed record MergeItem(string Id, string Title, string State, string Reason, bool CanMerge, bool CanHold);

/// <summary>One Git project in the settings. It is updated in place, so what the user types stays.</summary>
public sealed partial class MergeProjectItem(string top) : ObservableObject
{
    public string Top { get; } = top;
    public string Name { get; } = Path.GetFileName(top);
    internal Action<MergeProjectItem, bool>? Switched;
    internal bool Filling;
    [ObservableProperty] private bool _auto;
    /// <summary>What is in the box. It counts only once it is confirmed.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanConfirm))] private string _command = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanConfirm), nameof(Status))] private string _confirmed = "";
    /// <summary>A task changed what the command runs, so the same command can be confirmed again.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanConfirm))] private bool _asksAgain;
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private IReadOnlyList<MergeItem> _merges = [];
    public bool CanConfirm => (Command ?? "").Trim() is { Length: > 0 } text && (text != Confirmed || AsksAgain);
    public string Status => Confirmed.Length > 0 ? T("Confirmed: {0}", Confirmed) : T("No command is confirmed, so nothing is merged yet.");
    partial void OnAutoChanged(bool value)
    {
        if (!Filling) Switched?.Invoke(this, value);
    }
    internal void Translate() => OnPropertyChanged(nameof(Status));
}

public sealed partial class SettingsViewModel
{
    public ObservableCollection<MergeProjectItem> MergeProjects { get; } = [];
    [ObservableProperty] private bool _hasMergeProjects;
    [ObservableProperty] private bool _mergesFailed;
    private bool _mergesShown;

    // Tasks change often, and only an open page shows this.
    private void OnMergesChanged()
    {
        if (_mergesShown) Dispatcher.UIThread.Post(() => { if (!_detached && _mergesShown) ShowMerges(); });
    }

    internal void ShowMerges()
    {
        var (projects, merges) = (_host.Agents.MergeProjects(), _host.Agents.MergeList());
        for (var i = 0; i < projects.Count; i++)
        {
            var project = projects[i];
            var item = MergeProjects.FirstOrDefault(p => p.Top.Equals(project.Top, StringComparison.OrdinalIgnoreCase));
            if (item == null) MergeProjects.Add(item = new(project.Top) { Switched = SwitchMerges });
            item.Filling = true;
            item.Auto = project.Auto;
            item.Filling = false;
            // What the user is writing is theirs.
            if ((item.Command ?? "").Trim() == item.Confirmed) item.Command = project.Command;
            item.Confirmed = project.Command;
            var own = merges.Where(m => m.ProjectTop.Equals(project.Top, StringComparison.OrdinalIgnoreCase)).ToList();
            item.AsksAgain = own.Any(m => m.Need == MergeNeed.Script);
            var rows = own.Select(m => new MergeItem(m.Id, m.Summary, StateName(m), m.Reason, m.CanMerge, m.CanHold)).ToList();
            if (!rows.SequenceEqual(item.Merges)) item.Merges = rows;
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

    private void SwitchMerges(MergeProjectItem item, bool auto)
    {
        item.Error = _host.Agents.SetAutoMerge(item.Top, auto) is { } problem ? T(problem) : "";
        ShowMerges();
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
        await _host.Agents.ReleaseMergeAsync(item.Id);
        if (!_detached) ShowMerges();
    }

    [RelayCommand]
    private void HoldMerge(MergeItem item)
    {
        _host.Agents.HoldMerge(item.Id);
        ShowMerges();
    }
}

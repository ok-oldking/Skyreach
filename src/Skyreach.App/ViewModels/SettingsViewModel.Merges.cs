using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

public sealed partial class SettingsViewModel
{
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
        _fillingMerges = true;
        AutoMerge = _host.Agents.AutoMerge;
        _fillingMerges = false;
        MergesFailed = _host.Agents.MergesFailed;
    }

    partial void OnAutoMergeChanged(bool value)
    {
        if (_fillingMerges) return;
        AutoMergeError = _host.Agents.SetAutoMerge(value) is { } problem ? T(problem) : "";
        // After the switch has taken its new value, so that it can go back when nothing was saved.
        Dispatcher.UIThread.Post(() => { if (!_detached) ShowMerges(); });
    }
}

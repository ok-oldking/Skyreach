using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using Skyreach.Core.Updates;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>
/// The Update card on the About page. The work is <see cref="AppUpdates"/>'s; this keeps the
/// user told: which version, what changed, how big the download is, and what went wrong when it does.
/// </summary>
public sealed partial class SettingsViewModel
{
    private AppUpdate? _update;

    [ObservableProperty] private bool _checkUpdates;
    [ObservableProperty] private string _mirrorCdk = "";

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CheckUpdateCommand), nameof(InstallUpdateCommand))]
    private bool _isUpdateBusy;

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand), nameof(OpenReleasePageCommand))]
    private bool _updateAvailable;

    [ObservableProperty] private string _updateStatus = "";
    [ObservableProperty] private bool _updateFailed;
    [ObservableProperty] private string _updateNotes = "";
    [ObservableProperty] private double _updatePercent;
    [ObservableProperty] private bool _updateInProgress;
    /// <summary>True once the files are in place and only a restart is left.</summary>
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CheckUpdateCommand), nameof(InstallUpdateCommand))]
    private bool _updateReady;

    private AppUpdates Updates => _host.Updates;

    private void LoadUpdates()
    {
        CheckUpdates = S.CheckUpdates;
        MirrorCdk = S.MirrorCdk;
        Updates.Changed += ShowUpdates;
        // Skyreach's chat may have begun one. A window that opens must not disturb it.
        if (Updates.IsBusy || Updates.Ready) { ShowUpdates(); return; }
        Updates.Forget(T("Skyreach {0} is installed.", Version));
        // A check costs one request; do it unasked only when the user left that on.
        if (S.CheckUpdates && !_forSetup) _ = CheckUpdateAsync();
    }

    private void ShowUpdates()
    {
        _update = Updates.Update;
        IsUpdateBusy = Updates.IsBusy;
        UpdateAvailable = _update != null;
        UpdateNotes = _update?.Notes ?? "";
        UpdateFailed = Updates.Failed;
        UpdateReady = Updates.Ready;
        UpdateInProgress = Updates.IsInstalling;
        UpdatePercent = Updates.Percent;
        UpdateStatus = Updates.Status;
        RestartForUpdateCommand.NotifyCanExecuteChanged();
        OpenReleasePageCommand.NotifyCanExecuteChanged();
    }

    partial void OnCheckUpdatesChanged(bool value) => Save(s => s.CheckUpdates = value);

    partial void OnMirrorCdkChanged(string value)
    {
        Save(s => s.MirrorCdk = value.Trim());
        if (_loading) return;
        // The next check uses the new CDK; the old answer is about the old source.
        Updates.Forget(value.Trim().Length == 0
            ? T("Updates come from GitHub.")
            : T("Updates come from Mirror酱, and from GitHub when it cannot be reached."));
    }

    private bool CanCheckUpdate() => !IsUpdateBusy && !UpdateReady;

    [RelayCommand(CanExecute = nameof(CanCheckUpdate))]
    private Task CheckUpdateAsync() => Updates.CheckAsync();

    private bool CanInstallUpdate() => !IsUpdateBusy && UpdateAvailable && !UpdateReady && _update is { CanApply: true };

    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private Task InstallUpdateAsync() => Updates.InstallAsync();

    private bool CanRestart() => UpdateReady;
    private bool _restartWarned;

    [RelayCommand(CanExecute = nameof(CanRestart))]
    private void RestartForUpdate()
    {
        if (!_restartWarned && _host.OwnsRunningTask)
        {
            _restartWarned = true;
            UpdateStatus = T("{0} is still working, and restarting stops its task. Click again to restart anyway.", AgentName);
            return;
        }
        _host.Store.SaveNow();
        AppRestart.Restart();
    }

    private bool CanOpenReleasePage() => _update?.ReleaseUrl is { Length: > 0 };

    [RelayCommand(CanExecute = nameof(CanOpenReleasePage))]
    private void OpenReleasePage()
    {
        if (_update?.ReleaseUrl is { Length: > 0 } url) _host.Platform.Desktop.OpenUrl(url);
    }
}

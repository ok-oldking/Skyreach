using Skyreach.Core.Diagnostics;
using Skyreach.Core.Updates;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Services;

/// <summary>
/// The state of Skyreach's own update, for the settings window and for Skyreach's own chat. The work is <see cref="AppUpdateService"/>'s.
/// Called on the UI thread, and <see cref="Changed"/> comes there.
/// </summary>
public sealed class AppUpdates(Func<string?> mirrorCdk)
{
    private AppUpdateService? _service;
    private AppUpdateService Service => _service ??= new AppUpdateService(mirrorCdk);

    // Replaced in tests, which contact no service.
    internal Func<Task<AppUpdate?>>? Check;
    internal Func<AppUpdate, IProgress<UpdateProgress>, Task>? Install;

    public event Action? Changed;
    public AppUpdate? Update { get; private set; }
    /// <summary>A check has ended without an error since the source last changed.</summary>
    public bool Checked { get; private set; }
    public bool IsBusy { get; private set; }
    public bool IsInstalling { get; private set; }
    public bool Failed { get; private set; }
    /// <summary>The files are in place and only a restart is left.</summary>
    public bool Ready { get; private set; }
    public double Percent { get; private set; }
    /// <summary>In the user's language.</summary>
    public string Status { get; private set; } = "";
    public bool CanInstall => !IsBusy && !Ready && Update is { CanApply: true };

    private static string Version => typeof(AppUpdates).Assembly.GetName().Version?.ToString(3) ?? "";

    /// <summary>Show a text and forget the last answer, which was about another source.</summary>
    public void Forget(string status)
    {
        if (Ready) return;
        (Update, Checked, Failed, Status) = (null, false, false, status);
        Changed?.Invoke();
    }

    public async Task CheckAsync()
    {
        if (IsBusy || Ready) return;
        (IsBusy, Failed, Status) = (true, false, T("Looking for a newer Skyreach…"));
        Changed?.Invoke();
        try
        {
            Update = await (Check?.Invoke() ?? Service.CheckAsync());
            Checked = true;
            if (Update is null)
            {
                Status = T("Skyreach {0} is the latest version.", Version);
                return;
            }
            Status = !Update.CanApply
                ? T("Skyreach {0} is available, but only as an installer. Open the release page to download it.", Update.Version)
                : Update.SizeIsUpperBound
                    // The update reads only the changed files out of the package, and how much that is
                    // is known only once its index and the installed files have been compared.
                    ? T("Skyreach {0} is available from {1}. Only the files that changed are downloaded.", Update.Version, Update.Source)
                    : T("Skyreach {0} is available from {1} ({2:F1} MB).", Update.Version, Update.Source, Update.DownloadSize / 1048576d);
            Log.Info($"Update {Update.Version} found on {Update.Source}");
        }
        // This check takes no caller cancellation token. An HTTP timeout also invalidates the offer.
        catch (Exception error)
        {
            Update = null;
            Failed = true;
            Status = T("Could not check for updates: {0}", error.Message);
            Log.Warning($"The update check failed: {error.Message}");
        }
        finally
        {
            IsBusy = false;
            Changed?.Invoke();
        }
    }

    /// <summary>Downloads what changed and puts it in place. A restart then starts the new version.</summary>
    public async Task InstallAsync()
    {
        if (!CanInstall || Update is not { } update) return;
        (IsBusy, IsInstalling, Failed, Percent) = (true, true, false, 0);
        Changed?.Invoke();
        try
        {
            var progress = new Progress<UpdateProgress>(report =>
            {
                // A late report must not cover the result.
                if (!IsInstalling) return;
                Percent = report.Percent;
                Status = report.Detail is { Length: > 0 } detail ? $"{report.Stage} · {detail}" : report.Stage;
                Changed?.Invoke();
            });
            await (Install?.Invoke(update, progress) ?? DownloadAndApplyAsync(update, progress));
            (Percent, Ready, Status) = (100, true, T("Skyreach {0} is installed. Restart to use it.", update.Version));
            Log.Info($"Updated to {update.Version} from {update.Source}");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Failed = true;
            Status = T("The update failed: {0}", error.Message);
            Log.Error("The update failed", error);
        }
        finally
        {
            IsBusy = IsInstalling = false;
            Changed?.Invoke();
        }
    }

    private async Task DownloadAndApplyAsync(AppUpdate update, IProgress<UpdateProgress> progress)
    {
        var target = AppContext.BaseDirectory;
        var payload = await Service.DownloadAsync(update, target, progress);
        (Status, Percent) = (T("Replacing the program files…"), 97);
        Changed?.Invoke();
        await Task.Run(() => AppUpdateService.Apply(payload, target));
    }
}

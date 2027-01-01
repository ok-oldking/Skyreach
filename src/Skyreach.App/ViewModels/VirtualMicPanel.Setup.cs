using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Platform;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

public sealed partial class VirtualMicPanel
{
    internal Func<CableState> Probe { get; set; }
    internal Func<CancellationToken, Task<CableState>> Install { get; set; }
    [ObservableProperty] private string _cableStatus = "";
    [ObservableProperty] private bool _canInstall;
    [ObservableProperty] private bool _installing;

    private bool _cableReady, _probing, _verifyLater;
    /// <summary>False until VB-CABLE was looked for.</summary>
    internal bool CableKnown { get; private set; }
    private void ShowCable(CableState state)
    {
        CableKnown = true;
        _cableReady = state == CableState.Ready;
        CanInstall = state == CableState.Missing;
        CableStatus = state switch
        {
            CableState.Ready => T("CABLE Input and CABLE Output are available."),
            CableState.Missing => T("VB-CABLE is missing. Skyreach uses only the bundled installer. Review readme.txt in the ZIP before choosing Install Driver. Respond to any Windows prompts, keep Skyreach open until setup finishes, then restart Windows."),
            CableState.Cancelled => T("Setup cancelled. Check again to retry."),
            CableState.Unavailable => T("VB-CABLE was detected but cannot be opened. Check both endpoints in Windows Sound. If recently installed, restart Windows manually and check again."),
            CableState.Restart => T("The installer requested a Windows restart. Restart manually and check again."),
            _ => T("Setup closed without usable endpoints. Check again before retrying.")
        };
    }

    private void SetupError(Exception ex)
    {
        CableKnown = true;
        _cableReady = false;
        CanInstall = false;
        CableStatus = ex switch
        {
            FileNotFoundException or DirectoryNotFoundException => T("The bundled VB-CABLE installer is missing. Repair or reinstall Skyreach from a complete local package."),
            InvalidDataException => T("VB-CABLE package verification failed. Repair or reinstall Skyreach from a complete local package."),
            System.Security.Cryptography.CryptographicException => T("Windows could not verify the VB-CABLE signatures. Check your connection and try again. {0}", ex.Message),
            _ => T("VB-CABLE setup failed. Check Windows sound defaults and retry. {0}", ex.Message)
        };
    }

    internal event Action? SetupRequested;
    internal bool CheckSharing(Services.PhoneSpeech phone)
    {
        if (CableReady()) return true;
        phone.VirtualError = CableStatus;
        phone.NotifyAudio();
        SetupRequested?.Invoke();
        return false;
    }

    /// <summary>Look for VB-CABLE again. It opens both ends of the cable, which takes half a second.</summary>
    internal async Task ProbeCableAsync()
    {
        if (_probing || Installing || Active) return;
        _probing = true;
        try
        {
            var state = await Task.Run(Probe);
            if (!Installing && !_host.IsClosing) ShowCable(state);
        }
        catch (Exception ex) { if (!Installing) SetupError(ex); }
        finally { _probing = false; }
    }

    /// <summary>Why the phone cannot be shared, from what is known of VB-CABLE.</summary>
    internal string? SetupReason(Services.PhoneSpeech phone)
    {
        if (!phone.SupportsVirtualMic) return T("Update Skyreach Client on the phone.");
        if (Installing) return T("Setting up VB-CABLE…");
        if (Active || _cableReady || !CableKnown) return null;
        return CanInstall ? T("Driver not installed") : T("VB-CABLE is unavailable");
    }

    private bool CableReady()
    {
        if (Installing) return false;
        if (CableKnown && _cableReady) return _verifyLater = true;
        try
        {
            var state = Probe();
            ShowCable(state);
            if (state == CableState.Ready) return true;
        }
        catch (Exception ex) { SetupError(ex); }
        _notice = T("Check VB-CABLE in Recording settings.");
        return false;
    }

    [RelayCommand]
    internal async Task CheckCableAsync()
    {
        if (Installing || CheckCableCommand.IsRunning) return;
        CanInstall = false;
        CableStatus = T("Checking VB-CABLE…");
        try { ShowCable(await Task.Run(Probe)); }
        catch (Exception ex) { SetupError(ex); }
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task InstallCableAsync(CancellationToken cancel)
    {
        // Only a separate, explicit click after a missing-device result can elevate.
        if (!CanInstall || Installing || Active || _host.IsClosing || View.HasPendingCapture) return;
        Installing = true;
        CanInstall = false;
        CableStatus = T("Verifying VB-CABLE and opening setup. To cancel after setup opens, close it there.");
        try { ShowCable(await Task.Run(() => Install(cancel), cancel)); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { ShowCable(CableState.Cancelled); }
        catch (Exception ex) { SetupError(ex); }
        finally { Installing = false; }
    }
}

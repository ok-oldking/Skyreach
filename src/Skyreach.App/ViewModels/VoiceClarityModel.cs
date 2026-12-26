using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>
/// Suggests Windows' Voice Clarity while the chosen microphone supports it and it is off. The settings and the setup wizard show the same.
/// It only reads the choice. The user makes it in Windows.
/// </summary>
public sealed partial class VoiceClarityModel : ObservableObject
{
    private readonly AppHost _host;
    // Windows reports no change of the default microphone or of its port here, so it is asked again and again while the page is open.
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _checking, _again;
    // The selection that Info is about, or null before the first answer.
    private string? _selection;

    public VoiceClarityModel(AppHost host)
    {
        _host = host;
        _timer.Tick += (_, _) => Refresh();
    }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsOff), nameof(Text))] private VoiceClarityInfo _info = VoiceClarityInfo.Unknown;
    /// <summary>Only then there is something to turn on. An unsupported microphone and an older Windows show nothing.</summary>
    public bool IsOff => Info is { Status: VoiceClarityStatus.Off, SettingsPage.Length: > 0 };
    public string Text => T("Windows can reduce echo from your speakers, background noise and reverb in the sound of {0}. To use this, open its settings in Windows and choose Voice Clarity under audio enhancements.", Info.Device?.Name ?? "");

    /// <summary>The same selection now leads to another microphone, or to the same one at another port.</summary>
    public event Action? DeviceChanged;

    public void SetActive(bool active)
    {
        _timer.IsEnabled = active;
        if (active) Refresh();
        else (_selection, Info) = (null, VoiceClarityInfo.Unknown);
    }

    /// <summary>Ask again now, for example when the user returns from the settings of Windows.</summary>
    public async void Refresh()
    {
        if (!_timer.IsEnabled) return;
        _again = true;
        if (_checking) return;
        _checking = true;
        while (_again && _timer.IsEnabled)
        {
            _again = false;
            var selection = _host.Settings.SttInputDevice;
            // The hint must not name the microphone from before.
            if (_selection != null && _selection != selection) (_selection, Info) = (null, VoiceClarityInfo.Unknown);
            VoiceClarityInfo info;
            try { info = await Task.Run(() => _host.Platform.Microphone.VoiceClarity(selection)); }
            catch (Exception error)
            {
                Log.Warning($"Could not read Voice Clarity ({error.GetType().Name}: {error.Message})");
                info = VoiceClarityInfo.Unknown;
            }
            if (!_timer.IsEnabled) break;
            if (selection != _host.Settings.SttInputDevice) { _again = true; continue; }
            var moved = _selection != null && info.Device?.Id != Info.Device?.Id;
            if (_selection == null || info != Info) Log.Info($"Voice Clarity {info.Status} device={info.Device?.Name ?? "none"}");
            (_selection, Info) = (selection, info);
            if (moved) DeviceChanged?.Invoke();
        }
        _checking = false;
    }

    [RelayCommand]
    private void OpenWindowsSettings()
    {
        try { _host.Platform.Desktop.OpenUrl(Info.SettingsPage); }
        catch (Exception error) { Log.Error("Could not open the microphone settings of Windows", error); }
    }
}

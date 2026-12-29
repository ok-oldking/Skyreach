using Avalonia.Threading;
using Skyreach.App.Services;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;

namespace Skyreach.App.ViewModels;

/// <summary>Track changes of endpoint while the recording page is open.</summary>
public sealed class MicrophoneWatcher
{
    private readonly AppHost _host;
    // Windows reports no change of the default microphone or of its port here, so it is asked again and again while the page is open.
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _checking, _again;
    // The selection that Info is about, or null before the first answer.
    private string? _selection;

    public MicrophoneWatcher(AppHost host)
    {
        _host = host;
        _timer.Tick += (_, _) => Refresh();
    }

    public VoiceClarityInfo Info { get; private set; } = VoiceClarityInfo.Unknown;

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
}

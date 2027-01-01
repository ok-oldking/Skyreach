using Avalonia.Threading;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>The button that turns reading aloud on or off.</summary>
public sealed partial class OverlayViewModel
{
    /// <summary>Mute the desktop without changing the selected synthesizer.</summary>
    public bool ReadAloud
    {
        get => _host.PlayingBackend != "none";
        set
        {
            if (!PcAudio || value == ReadAloud) return;
            // Silent at once. The reply goes on as text.
            if (!value) StopPlayback(announce: false);
            _host.Store.Update(s => s.AutomaticReading = value);
            _host.ApplyReader();
            Log.Info($"Reading aloud: {_host.PlayingBackend}");
            if (value && !ReadAloud)
            {
                // Such as a Windows voice that is gone.
                _host.Store.Update(s => s.AutomaticReading = false);
                ShowError(T("No voice can read the replies. Choose one in Settings, Reading aloud."), explain: false);
            }
            // Later, because the button takes no other value while it sets this one.
            Dispatcher.UIThread.Post(ShowReadAloud);
        }
    }

    public string ReadAloudTip => !PcAudio ? T("Reading is controlled on the phone.") : ReadAloud
        ? T("Replies are read aloud. Click to mute, and they only show as text.")
        : T("Muted: replies only show as text. Click to have them read aloud.");

    private void ShowReadAloud()
    {
        RefreshDevices();
        OnPropertyChanged(nameof(ReadAloud));
        OnPropertyChanged(nameof(ReadAloudTip));
    }
}

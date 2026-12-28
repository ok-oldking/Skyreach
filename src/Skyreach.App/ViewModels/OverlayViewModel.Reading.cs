using Avalonia.Threading;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>The button that turns reading aloud on or off.</summary>
public sealed partial class OverlayViewModel
{
    /// <summary>Someone reads the replies. Off is the same choice as "No automatic reading" in the settings.</summary>
    public bool ReadAloud
    {
        get => _host.PlayingBackend != "none";
        set
        {
            if (!PcAudio || value == ReadAloud) return;
            // Silent at once. The reply goes on as text.
            if (!value) StopPlayback(announce: false);
            _host.Store.Update(s => s.PlayingBackend = value ? s.PreviousReader : "none");
            _host.ApplyReader();
            Log.Info($"Reading aloud: {_host.PlayingBackend}");
            if (value && !ReadAloud)
            {
                // Such as a Windows voice that is gone.
                _host.Store.Update(s => s.PlayingBackend = "none");
                ShowError(T("No voice can read the replies. Choose one in Settings, Reading aloud."), explain: false);
            }
            // Later, because the button takes no other value while it sets this one.
            Dispatcher.UIThread.Post(ShowReadAloud);
        }
    }

    public string ReadAloudTip => ReadAloud
        ? T("Replies are read aloud. Click to mute, and they only show as text.")
        : T("Muted: replies only show as text. Click to have them read aloud.");

    private void ShowReadAloud()
    {
        OnPropertyChanged(nameof(ReadAloud));
        OnPropertyChanged(nameof(ReadAloudTip));
    }
}

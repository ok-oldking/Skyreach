using Skyreach.App.Services;

namespace Skyreach.App.ViewModels;

/// <summary>What Skyreach's own chat can do with the overlay, through <see cref="AppControl"/>.</summary>
public sealed partial class OverlayViewModel
{
    internal AppControl Control { get; }

    /// <summary>The chat asked for it. The window hides without a question.</summary>
    public event Action? HideRequested;
    /// <summary>The chat asked for it, and the user agreed there. No dialog follows.</summary>
    public event Action? ExitRequested;
    /// <inheritdoc cref="ExitRequested"/>
    public event Action? RestartRequested;

    internal void Show() => RevealRequested?.Invoke();
    internal void Hide() => HideRequested?.Invoke();
    internal void RequestExit() => ExitRequested?.Invoke();
    internal void RequestRestart() => RestartRequested?.Invoke();
    internal void StopReading() => StopPlayback(announce: false);

    internal bool IsStopping => _stopping;
    /// <summary>Nothing said is still being heard or checked.</summary>
    internal bool UserIsQuiet => !UserIsTalking && _freeTurns.Count == 0 && AudioOwner?.HasPendingCapture != true;
    /// <summary>No reply is written, read or about to start, so the chat, the voice or Skyreach itself can be changed.</summary>
    internal bool IsSettled => !IsBusy && !_stopping && !AwaitingSend && !AwaitingVoice && UserIsQuiet && FollowUp == null
        && _afterReply.Count == 0 && _sendingReport == null && !_moving;
    /// <summary>The user has written or recorded something that is not sent.</summary>
    internal bool HasDraft => HasRecording || HasAttachments || !string.IsNullOrWhiteSpace(ComposerText);

    internal void SetFreeMic(bool on)
    {
        if (AudioOwner is { SyncChoices: true } owner && !SwitchingAudio && !MicPanel.Active)
        {
            RememberFreeMic(on);
            owner.SetFreeMic(on);
            return;
        }
        if (on != FreeMicSelected) ToggleFreeMic();
        // It stays closed without a speech model, and the choice is still the user's.
        if (Settings.AudioChoices.Free != on || Settings.FreeMic != on) RememberFreeMic(on);
    }
}

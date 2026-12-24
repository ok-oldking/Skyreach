using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>What the setup wizard needs from the main chat. Its test message is an ordinary spoken message.</summary>
public sealed partial class OverlayViewModel
{
    /// <summary>The agent has taken a message, so its reply follows here.</summary>
    internal event Action<ChatRequest>? MessageAccepted;

    /// <summary>
    /// The setup wizard is open. Free mic stays closed until its microphone page, because the user may be about to turn it off.
    /// The saved choice applies when the wizard closes.
    /// </summary>
    internal bool InSetup
    {
        get => _inSetup;
        set
        {
            if (_inSetup == value) return;
            _inSetup = value;
            if (value) StopFreeMic();
            else
            {
                InSetupTest = false;
                // It may listen already, and goes on without a gap.
                if (FreeMicOn) SyncFreeMic();
                else if (HasStarted) StartSavedFreeMic();
            }
        }
    }
    private bool _inSetup;

    /// <summary>The wizard shows its microphone page. What was said there and not taken is said again, so it does not become a draft.</summary>
    internal bool InSetupTest { get; private set; }

    /// <summary>The microphone page opens. With free mic it listens at once, although the overlay is still hidden.</summary>
    internal void BeginSetupTest()
    {
        InSetupTest = true;
        ListenInSetup();
    }

    /// <summary>Free mic starts, or opens the microphone that was chosen now.</summary>
    internal void ListenInSetup()
    {
        if (!InSetupTest || !Settings.FreeMic || MissingSpeechModel) return;
        if (FreeMicOn) { SyncFreeMic(); return; }
        _freeMicStarting = false;
        SetStatus("");
        StartFreeMic();
    }

    /// <summary>The user went back to an earlier page.</summary>
    internal void EndSetupTest()
    {
        InSetupTest = false;
        StopFreeMic();
    }

    /// <summary>Free mic has the microphone.</summary>
    internal bool FreeMicOpen => _freeOptions != null;

    /// <summary>Like pressing the talk key.</summary>
    internal void StartTalking() => StartDictation(sendOnFinish: true, initialHeld: TimeSpan.FromSeconds(1));
    /// <summary>Like releasing it: the recording is sent.</summary>
    internal void FinishTalking() => FinishDictation();
    /// <summary>Drop the recording that is going on.</summary>
    internal void CancelTalking()
    {
        // As long as the key counts as held, another recording follows.
        _dictationHeld = false;
        if (Dictation is DictationPhase.Starting or DictationPhase.Listening) CancelDictation(T("Dictation cancelled"));
    }
}

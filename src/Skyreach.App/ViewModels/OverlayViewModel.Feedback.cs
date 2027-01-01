using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>
/// Where the overlay tells what goes on. Nothing has a lasting row above the message box: the microphone and the send button show their own
/// state, and the conversation shows what the reply does. Only errors, a missing connection and short news get a row while they matter.
/// </summary>
public sealed partial class OverlayViewModel
{
    /// <summary>The user turned animations off in Windows.</summary>
    [ObservableProperty] private bool _reducedMotion;

    // ------------------------------------------------------------------
    // The row above the message box

    /// <summary>News is read once. Errors stay until the user closes them or something else happens.</summary>
    internal static TimeSpan StatusTime(string message) => TimeSpan.FromSeconds(Math.Clamp(message.Length / 12.0, 8, 30));
    private IDisposable? _statusEnd;

    private void EndStatusLater()
    {
        _statusEnd?.Dispose();
        _statusEnd = null;
        if (Status.Length == 0 || StatusIsError) return;
        var shown = Status;
        _statusEnd = DispatcherTimer.RunOnce(() => EndStatus(shown), StatusTime(shown));
    }

    /// <summary>Takes news away, but nothing that came after it, and not the connection, which has an end of its own.</summary>
    internal void EndStatus(string shown)
    {
        if (!StatusIsError && Status == shown && shown != ConnectionStatus) SetStatus("");
    }

    /// <summary>A missing connection is shown until it is back, also after other news.</summary>
    public string StatusText => Status.Length > 0 || IsConnected ? Status : ConnectionStatus;
    public bool ShowStatus => StatusText.Length > 0 && !NotesRecording && !(IsConnected && !StatusIsError && Status == ConnectionStatus) && !RepeatsMicButton;
    // The mode that was just chosen. The button and the label of the small view show it, except that it is off.
    private string? _micModeNote;
    private bool RepeatsMicButton => !StatusIsError && Status.Length > 0 && Status == _micModeNote && (IsExpanded || FreeMicOn);

    [RelayCommand]
    private void DismissStatus()
    {
        if (StatusIsError) SetStatus("");
    }

    /// <summary>Why free mic cannot listen, for as long as no error says so already.</summary>
    public string FreeMicNotice => PhoneMicProblem is { Length: > 0 } phone ? StatusIsError && Status == phone ? "" : phone
        : !FreeMicOn ? ""
        : !_host.HasSpeechDetector ? T("Free mic · downloading the speech detector…")
        : _freeMicMissing != null && !(StatusIsError && Status == _freeMicMissingNotice) ? T("Free mic · disconnected, waiting for {0}", _freeMicMissing)
        : "";

    /// <summary>Free mic is on, but the phone sends nothing of what the user says. Only the user can open its microphone again.</summary>
    internal string PhoneMicProblem => AudioOwner is not { FreeMicOn: true } phone ? "" : phone.InputProblem switch
    {
        PhoneSpeech.Denied => T("Allow microphone access in iPhone Settings."),
        PhoneSpeech.Closed => T("Free mic is on, but the {0} microphone is closed. Open Skyreach Client on the phone.", phone.Kind),
        PhoneSpeech.NoAudio => T("Free mic is on, but no sound arrives from the {0}. Open Skyreach Client on the phone.", phone.Kind),
        _ => ""
    };
    private string? _phoneMicNotice;

    internal void ShowPhoneMicProblem()
    {
        var problem = PhoneMicProblem;
        if (problem.Length > 0)
        {
            ShowError(problem, 8_000, explain: false);
            _phoneMicNotice = Status;
        }
        // Take back only this message.
        else if (_phoneMicNotice != null)
        {
            if (StatusIsError && Status == _phoneMicNotice) SetStatus("");
            _phoneMicNotice = null;
        }
        OnPropertyChanged(nameof(FreeMicNotice));
    }

    // Why the last press of the talk key was not heard, and whether opening the app on the phone settles it.
    private (string Text, bool OpenApp)? _pressNotice;

    /// <summary>The phone recorded nothing for the talk key. This stays until the next press, or until the user has done what it says.</summary>
    internal void ShowPressProblem(PhoneSpeech phone, string problem)
    {
        ShowError(problem switch
        {
            PhoneSpeech.Denied => T("Allow microphone access in iPhone Settings."),
            PhoneSpeech.Closed => T("The {0} cannot open its microphone in the background. Open Skyreach Client on the phone, then hold to talk again.", phone.Kind),
            PhoneSpeech.Failed => T("The {0} could not open its microphone. Check Skyreach Client on the phone, then hold to talk again.", phone.Kind),
            _ => T("No sound arrived from the {0}. Open Skyreach Client on the phone, then hold to talk again.", phone.Kind)
        }, 8_000, explain: false);
        _pressNotice = (Status, problem is PhoneSpeech.Closed or PhoneSpeech.NoAudio);
    }

    /// <param name="opened">The app on the phone is in front now. Otherwise the next press begins.</param>
    internal void EndPressProblem(bool opened = false)
    {
        if (_pressNotice is not { } notice || opened && !notice.OpenApp) return;
        _pressNotice = null;
        // Take back only this message.
        if (StatusIsError && Status == notice.Text) SetStatus("");
    }

    /// <summary>What the chat is told: whether what the user says arrives.</summary>
    internal bool HearsUser => AudioOwner is { } phone ? phone.Hears : SpeakFreely && (OverlayShown || MinimizedToTaskbar) && !WaitingForInput;

    /// <summary>Why free mic dropped what it heard. It lies over the gap above the message box for a moment, so that nothing moves.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowMicNote), nameof(ShowRecordingRow))] private string _micNote = "";
    public bool ShowMicNote => MicNote.Length > 0 && IsExpanded && !IsDictating && !ShowRecordingNote;

    // ------------------------------------------------------------------
    // What the reply does

    private string? _taskActivity;
    /// <summary>In the conversation, where the answer will be. The send button tells that a message is on its way, and a task has its card.</summary>
    public string ConversationActivity => Activity.Length == 0 || IsReplyPending && ReplyActivity == T("Sending…") ? ""
        : IsReplyPending && ReplyActivity == _taskActivity ? T("Waiting for the reply…") : Activity;
    /// <summary>Above the message box only while the conversation is not there: in the small view and beside the details of a task.</summary>
    public string RowActivity => !IsExpanded ? Activity : HasOpenTask ? ConversationActivity : "";

    // ------------------------------------------------------------------
    // The send button

    /// <summary>A message is on its way to the agent, or a task that has no card yet.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SendTip))] private bool _isSending;
    private string _taskOnItsWay = "";

    private void RefreshSending()
    {
        IsSending = AwaitingSend || _sendsDraft || FollowUp != null || _taskOnItsWay.Length > 0 || _freeTurns.Any(t => t.Said != null)
            || IsReplyPending && ReplyActivity == T("Sending…");
        OnPropertyChanged(nameof(SendTip));
    }

    // The button was pressed, and what goes along is still being read.
    private bool _sendsDraft;

    internal void OnTaskSending(string id, string title)
    {
        var text = T("Sending a task to {0}…", Shorten(title));
        if (!_stopping && !_ignored && IsReplyPending) ReplyActivity = _taskActivity = text;
        RefreshTasks();
        // Its card tells more. Without one, the next look at the tasks ends this.
        _taskOnItsWay = Tasks.Any(t => t.Id == id) ? "" : text;
        RefreshSending();
    }

    // ------------------------------------------------------------------
    // The microphone

    /// <summary>Free mic can hear the user now.</summary>
    public bool FreeMicLive => StopVisible && ListeningState is "listening" or "hearing" or "transcribing";
    /// <summary>The label of the small view: that the user is being recorded, or what the microphone button of the full view says.</summary>
    public string SmallMicLabel => IsTakingSpeech ? RecordingLabel : MicLabel;
    /// <summary>It is on, but cannot hear the user. Both views show that in the same color.</summary>
    public bool MicWaits => !IsTakingSpeech && (FreeMicWaiting || OfflineIPhone || PhoneMicProblem.Length > 0);
    /// <summary>Also for the microphone of a phone, whose states do not pass through <see cref="FreeMicOn"/> and dictation.</summary>
    public bool ShowFreeMicStatus => (FreeMicOn || AudioOwner?.FreeMicOn == true || IsTakingSpeech || FreeMicSelected && OfflineIPhone) && !IsDictating;

    /// <summary>Without words, a label or news, the small view still says what it is for.</summary>
    public bool ShowSmallHint => !HasConversation || !ShowFreeMicStatus && !HasReplyText && SubtitlePrompt.Length == 0;

    partial void OnIsTakingSpeechChanged(bool value)
    {
        ShowMicMode();
        PauseCountdowns();
        UpdatePet();
    }

    private void WireFeedback()
    {
        ReducedMotion = _host.Platform.Desktop.ReducedMotion;
        PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(HasConversation):
                    OnPropertyChanged(nameof(ShowSmallHint));
                    PlaceDrafts();
                    break;
                case nameof(ShowFreeMicStatus) or nameof(HasReplyText) or nameof(SubtitlePrompt): OnPropertyChanged(nameof(ShowSmallHint)); break;
                case nameof(Activity) or nameof(HasOpenTask):
                    OnPropertyChanged(nameof(ConversationActivity));
                    OnPropertyChanged(nameof(RowActivity));
                    break;
                case nameof(IsExpanded):
                    OnPropertyChanged(nameof(RowActivity));
                    OnPropertyChanged(nameof(ShowMicNote));
                    break;
                case nameof(ShowStatus):
                    OnPropertyChanged(nameof(StatusText));
                    OnPropertyChanged(nameof(FreeMicNotice));
                    break;
                case nameof(ShowRecordingNote) or nameof(Dictation): OnPropertyChanged(nameof(ShowMicNote)); break;
                case nameof(ReplyActivity) or nameof(IsReplyPending) or nameof(FollowUp): RefreshSending(); break;
            }
        };
    }
}

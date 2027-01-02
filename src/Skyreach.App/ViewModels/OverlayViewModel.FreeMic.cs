using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>
/// Free mic: the microphone stays open and each utterance is sent, with what the user pasted. Automatic screenshots keep pictures aside.
/// Sound that turns out not to be speech for Skyreach must cost nothing, so a reply is only interrupted step by step:
/// possible speech pauses the voice until the user is quiet, and an accepted utterance joins the task Codex works on.
/// </summary>
public sealed partial class OverlayViewModel
{
    private const int MostWaitingTurns = 5;
    private static readonly TimeSpan OwnSpeechMemory = TimeSpan.FromSeconds(15);
    internal TimeSpan FreeMicIdleLimit = TimeSpan.FromMinutes(10);

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FreeMicTip), nameof(FreeMicSelected), nameof(SpeakFreely), nameof(ComposerHint), nameof(ShowFreeMicStatus), nameof(ShowStatus), nameof(FreeMicLive))] private bool _freeMicOn;
    partial void OnFreeMicOnChanged(bool value)
    {
        _host.Platform.Hotkeys.SetTalkBlocked(value);
        // A held key must neither send the old recording nor restart it after cancellation.
        if (value) { _holding = false; CancelTalking(); }
    }


    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FreeMicTip), nameof(MicTip))] private string _freeMicStatus = "";
    /// <summary>Free mic is on, but does not listen at the moment.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SpeakFreely), nameof(ComposerHint), nameof(FreeMicLive), nameof(MicWaits))] private bool _freeMicWaiting;
    /// <summary>The user can talk without holding a key.</summary>
    public bool SpeakFreely => FreeMicOn && !FreeMicWaiting;
    /// <summary>What free mic does right now, or how to start it.</summary>
    public string FreeMicTip => WaitingForInput ? (MicPanel.Requested ? MicPanel.Status : AudioStatus) : FreeMicOn ? FreeMicStatus : TipWithKey(T("Free mic: just speak, no key to hold"), Settings.HotkeyFreeMic);
    /// <summary>Someone may be talking to Skyreach right now.</summary>
    [ObservableProperty] private bool _freeMicHearing;

    /// <summary>An utterance from its first sound until it is sent or dropped.</summary>
    private sealed record FreeTurn(int Id, string Session)
    {
        public Utterance? Said { get; set; }
        public DateTimeOffset Submitted { get; set; }
        public ApprovalSpeech Approval { get; init; }
        public string? Heard { get; init; }
        /// <summary>The automatic screenshots of this speech.</summary>
        public int? Snapshots { get; init; }
    }
    private readonly List<FreeTurn> _freeTurns = [];
    // The utterance that FreeMicHearing is about. One before it can still be checked while the user speaks again.
    private int _hearingId;
    // What the microphone is open with, or null while it is closed.
    private FreeMicOptions? _freeOptions;
    // Events are posted, so some arrive after a stop. The number tells them apart.
    private volatile int _freeRun;
    private bool _sendingFreeTurns;
    private DateTime _lastFreeTurn;
    // Nobody has used the computer or spoken for a while.
    private bool _freeMicAway;
    // Started with the app and not listening yet. A PC without a microphone must not show an error at every start.
    private bool _freeMicStarting;
    private readonly DispatcherTimer _freeMicTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private sealed record Spoken(string Text, DateTime Time);
    // Read on the free mic's worker thread.
    private volatile Spoken? _ownSpeech;
    // Codex must have received a message before the next one may interrupt it, or it would be lost.
    private bool AwaitingSend { get; set { field = value; RefreshSending(); } }
    // Codex decided that the current message was not meant for it.
    private bool _ignored;

    private bool UserIsTalking => IsDictating || FreeMicHearing || PhoneHearsUser;
    /// <summary>Words that come from the microphone of a phone. Noise that is not speech does not count.</summary>
    private bool PhoneHearsUser => AudioOwner?.TakingSpeech == true;

    /// <summary>No reply is read while the user speaks. It continues from the same place, and a new one waits.</summary>
    private IDisposable? _openingPause;

    internal void HoldPlayback()
    {
        if (!PcAudio) return;
        var hold = UserIsTalking || _openingPause != null || MicPanel.HoldsReading;
        if (_host.Platform.Audio.Paused == hold) return;
        _host.Platform.Audio.Paused = hold;
        Log.Info(!hold ? "Reading may continue" : UserIsTalking ? "Reading paused while the user speaks" :
            _openingPause != null ? "Reading paused while opening free mic" : "Reading waits for the iPhone to play it");
    }

    private void WireFreeMic()
    {
        var mic = _host.FreeMic;
        void Post(Action action)
        {
            var run = _freeRun;
            Dispatcher.UIThread.Post(() => { if (run == _freeRun && _freeOptions != null) action(); });
        }
        mic.OwnSpeech = () => _ownSpeech is { } spoken && DateTime.UtcNow - spoken.Time < OwnSpeechMemory ? spoken.Text : "";
        mic.Listening += _ => Post(() => { _freeMicStarting = false; EndFreeMicDisconnection(); ShowFreeMicState(); });
        mic.Disconnected += device => Post(() => OnFreeMicDisconnected(device));
        mic.Possible += id => Post(() => OnPossibleSpeech(id));
        mic.Confirmed += _ => Post(OnConfirmedSpeech);
        mic.Ended += id => Post(() =>
        {
            EndSnapshots(_freeTurns.FirstOrDefault(t => t.Id == id)?.Snapshots);
            FreeMicHearing = false;
            ShowFreeMicState();
        });
        mic.Accepted += said => Post(() => OnUtteranceAccepted(said));
        mic.Rejected += (id, reason) => Post(() => OnUtteranceRejected(id, reason));
        mic.Failed += message => Post(() => StopFreeMic(message));
        _host.DetectorDownload.Changed += () => Dispatcher.UIThread.Post(OnDetectorDownloadChanged);
        _freeMicTimer.Tick += async (_, _) =>
        {
            CheckFreeMicAway();
            await FollowDefaultInputAsync();
        };
    }

    // WASAPI keeps an open stream pinned to the old endpoint. Reopen between turns only.
    private bool _checkingDefault;
    internal async Task FollowDefaultInputAsync()
    {
        if (_checkingDefault || _freeOptions?.Device != "" || HasPendingCapture ||
            _host.FreeMic.LastInput is not { } last) return;
        _checkingDefault = true;
        var run = _freeRun;
        try
        {
            var current = await Task.Run(() => _host.Platform.Microphone.DefaultInput);
            if (current == null || current.Id == last.Id || run != _freeRun || HasPendingCapture) return;
            _host.FreeMic.Forget();
            SyncFreeMic(restart: true);
        }
        finally { _checkingDefault = false; }
    }

    // The microphone that free mic waits for, and the message about it.
    private string? _freeMicMissing;
    private string? _freeMicMissingNotice;

    private void OnFreeMicDisconnected(string device)
    {
        // The event also comes after each restart of the wait.
        var first = _freeMicMissing == null;
        _freeMicMissing = device;
        ShowFreeMicState();
        if (!first) return;
        ShowError(T("The microphone was disconnected. Free mic continues when {0} is back.", device), 8_000);
        _freeMicMissingNotice = Status;
        OnPropertyChanged(nameof(FreeMicNotice));
    }

    /// <summary>Take back only the message about the microphone. Another error that came later stays.</summary>
    private void EndFreeMicDisconnection()
    {
        if (_freeMicMissing == null) return;
        _freeMicMissing = null;
        if (StatusIsError && Status == _freeMicMissingNotice) SetStatus("");
        _freeMicMissingNotice = null;
    }

    /// <summary>Close the microphone while nobody is there, and open it again when the user is back.</summary>
    internal void CheckFreeMicAway()
    {
        var away = !FreeMicHearing && _freeTurns.Count == 0 && IdleTime() >= FreeMicIdleLimit && DateTime.UtcNow - _lastFreeTurn >= FreeMicIdleLimit;
        if (away == _freeMicAway) return;
        _freeMicAway = away;
        Log.Info(away ? "Free mic paused: no input" : "Free mic resumed");
        SyncFreeMic();
    }

    /// <summary>The overlay is on the screen. The microphone must not stay open with nothing to show it.</summary>
    public bool OverlayShown
    {
        get => _overlayShown;
        set
        {
            if (_overlayShown == value) return;
            _overlayShown = value;
            SyncFreeMic();
        }
    }
    private bool _overlayShown = true;
    internal bool MinimizedToTaskbar { get; set; }

    /// <summary>Continue with the user's last choice when the app starts.</summary>
    internal void StartSavedFreeMic()
    {
        if (Settings.AudioChoices is { Owner: "phone" } or { Virtual: true } or { FreeOnVirtual: true }) return;
        if (_suspendSavedMic || !PcAudio || InSetup || !Settings.FreeMic || FreeMicOn || MissingSpeechModel) return;
        _freeMicStarting = true;
        StartFreeMic();
    }

    internal bool MissingSpeechModel => !_host.UsesDirectAudio && !SpeechModels.IsInstalled(SpeechModels.Get(Settings.SttModel));

    [RelayCommand]
    private void ToggleFreeMic()
    {
        if (InSetup) return;
        if (AudioOwner is { SyncChoices: true } owner && !SwitchingAudio && !MicPanel.Active)
        {
            var enable = !owner.FreeMicOn;
            RememberFreeMic(enable);
            if (owner.SetFreeMic(enable) is { } problem) RefuseMicMode(problem);
            return;
        }
        if (!PcAudio) { RefuseMicMode(); return; }
        if (WaitingForInput)
        {
            var enable = !FreeMicSelected;
            RememberFreeMic(enable);
            if (!enable) StopFreeMic();
            Log.Info($"Free mic chosen on={enable} while the microphone is not ready");
            AnnounceProactive(enable ? T("Free mic starts when the {0} microphone is ready", OfflinePhone && !OfflineIPhone ? T("Phone") : "iPhone") : T("Free mic is off"));
            return;
        }
        if (MicPanel.Pending) { RefuseMicMode("starting"); return; }
        _suspendSavedMic = false;
        if (FreeMicOn)
        {
            StopFreeMic();
            RememberFreeMic(false);
            AnnounceMicMode(T("Free mic is off"));
            return;
        }
        if (MissingSpeechModel)
        {
            RememberFreeMic(true);
            ShowError("Download the speech model in Settings, Recording first");
            return;
        }
        _freeMicStarting = false;
        RememberFreeMic(true);
        StartFreeMic();
        AnnounceMicMode(T("Free mic is on. {0} turns it off.", Settings.HotkeyFreeMic.Length > 0 ? HotkeyLabel.Of(Settings.HotkeyFreeMic) : T("The microphone button")));
    }

    private void AnnounceMicMode(string message)
    {
        _micModeNote = message;
        AnnounceProactive(message);
    }

    private void StartFreeMic()
    {
        if (!PcAudio || MicPanel.Waiting) return;
        // Cover device startup and VAD attack. Once speech starts its own lifetime takes over.
        if (_host.Voice.IsPlaying)
        {
            _openingPause = DispatcherTimer.RunOnce(() =>
            {
                _openingPause = null;
                HoldPlayback();
            }, TimeSpan.FromSeconds(2.5));
            HoldPlayback();
        }
        FreeMicOn = true;
        _freeMicAway = false;
        _lastFreeTurn = DateTime.UtcNow;
        _freeMicTimer.Start();
        Log.Info("Free mic on");
        if (!_host.HasSpeechDetector) _host.DownloadSpeechDetector();
        SyncFreeMic();
    }

    /// <summary>
    /// Close the microphone and drop what was not sent yet. A reply in progress continues.
    /// The saved choice stays, so after an error free mic is on again at the next start.
    /// </summary>
    internal void StopFreeMic(string? error = null)
    {
        if (!FreeMicOn) return;
        _openingPause?.Dispose();
        _openingPause = null;
        HoldPlayback();
        FreeMicOn = false;
        _freeMicTimer.Stop();
        EndFreeMicDisconnection();
        SyncFreeMic();
        _host.FreeMic.Forget();
        foreach (var turn in _freeTurns) EndSnapshots(turn.Snapshots);
        _freeTurns.Clear();
        Log.Info("Free mic off");
        if (error == null) return;
        if (_freeMicStarting) AnnounceProactive(UserErrors.Explain(error));
        else ShowError(error, 8_000);
    }

    /// <summary>The user agreed to lose what free mic hears now, to get away from this microphone. The mode stays.</summary>
    private void CancelPendingSpeech()
    {
        if (AudioOwner is { FreeMicOn: true, HasPendingCapture: true } owner)
        {
            owner.SetFreeMic(false);
            owner.SetFreeMic(true);
        }
        if (!FreeMicOn || UserIsQuiet) return;
        foreach (var turn in _freeTurns) EndSnapshots(turn.Snapshots);
        _freeTurns.Clear();
        SyncFreeMic(restart: true);
    }

    /// <summary>Open or close the microphone to match the mode, the chat, the settings and hold-to-talk.</summary>
    private void SyncFreeMic(bool restart = false)
    {
        var options = !PcAudio || !FreeMicOn || !(OverlayShown || MinimizedToTaskbar || InSetupTest) || _freeMicAway || Session == null || IsDictating || !_host.HasSpeechDetector ? null : _host.FreeMicOptions();
        if (options != _freeOptions || (restart && options != null))
        {
            // Stop first. The microphone raises no event after it, so old events carry the old number.
            _host.FreeMic.Stop();
            _freeRun++;
            // What was said completely before hold-to-talk is still sent.
            foreach (var turn in _freeTurns.Where(t => t.Said == null)) EndSnapshots(turn.Snapshots);
            _freeTurns.RemoveAll(t => t.Said == null);
            _freeOptions = options;
            FreeMicHearing = false;
            if (options != null) _host.FreeMic.Start(options);
        }
        ShowFreeMicState();
    }

    partial void OnSessionChanged(ChatSession? oldValue, ChatSession? newValue)
    {
        if (oldValue?.Id == newValue?.Id) return;
        if (_keepsSpeech && newValue != null)
        {
            // The user may be speaking just now, and still sees the same conversation.
            for (var i = 0; i < _freeTurns.Count; i++) _freeTurns[i] = _freeTurns[i] with { Session = newValue.Id };
            return;
        }
        _freeTurns.Clear();
        _host.Voice.ForgetHeard();
        SyncFreeMic(restart: true);
    }

    private void OnDetectorDownloadChanged()
    {
        if (!FreeMicOn || _host.DetectorDownload.IsRunning) return;
        if (_host.HasSpeechDetector) SyncFreeMic();
        else StopFreeMic(T("Could not download the speech detector: {0}", T(_host.DetectorDownload.Error)));
    }

    partial void OnFreeMicHearingChanged(bool value)
    {
        if (value) { _openingPause?.Dispose(); _openingPause = null; }
        SyncRecording();
        HoldPlayback();
        PauseCountdowns();
        UpdatePet();
    }

    private void ShowFreeMicState()
    {
        FreeMicWaiting = FreeMicOn && (_freeOptions == null || _freeMicMissing != null);
        FreeMicStatus = FreeMicStatusText();
        OnPropertyChanged(nameof(FreeMicNotice));
        RefreshScene();
        RefreshSending();
    }

    private string FreeMicStatusText() => !FreeMicOn ? ""
        : !_host.HasSpeechDetector ? T("Free mic · downloading the speech detector…")
        : _freeMicAway ? T("Free mic · waiting for you to come back")
        : IsDictating || _freeOptions == null ? T("Free mic · waiting")
        : _freeMicMissing != null ? T("Free mic · disconnected, waiting for {0}", _freeMicMissing)
        : FreeMicHearing ? T("Free mic · hearing you…")
        : _freeTurns.Count > 0 ? T("Free mic · sending…")
        : T("Free mic · listening");

    private string? HeardNow() => _host.Voice.Heard?.Describe(DateTime.UtcNow);

    private void OnPossibleSpeech(int id)
    {
        if (Session is not { } session) return;
        // Taken now, as more may be read before this is sent.
        var heard = HeardNow();
        _freeTurns.Add(new FreeTurn(id, session.Id)
        {
            Approval = BeginApprovalSpeech(),
            Heard = heard,
            // The pictures show what the user sees while asking, not after the pause that ends the question.
            Snapshots = BeginSnapshots()
        });
        _hearingId = id;
        FreeMicHearing = true;
        SyncRecording();
        PauseObservation();
        ShowFreeMicState();
    }

    private void OnConfirmedSpeech()
    {
        // A hint is about a moment that has passed. A reply only pauses.
        if (_speakingAlert) ClearAlert();
    }

    internal void OnUtteranceRejected(int id, string reason)
    {
        foreach (var turn in _freeTurns.Where(t => t.Id == id && t.Snapshots != null)) Snapshots.Discard(turn.Snapshots!.Value);
        _freeTurns.RemoveAll(t => t.Id == id);
        if (id == _hearingId) FreeMicHearing = false;
        ShowFreeMicState();
        if (reason.Length == 0) return;
        var shown = FreeMicStatus = MicNote = T("Free mic · ignored: {0}", T(reason));
        DispatcherTimer.RunOnce(() =>
        {
            if (MicNote == shown) MicNote = "";
            if (FreeMicStatus == shown) ShowFreeMicState();
        }, TimeSpan.FromSeconds(4));
    }

    internal void OnUtteranceAccepted(Utterance said)
    {
        if (_freeTurns.FirstOrDefault(t => t.Id == said.Id) is not { Said: null } turn) return;
        if (said.CutOff)
        {
            // Half a question is not sent, but it is not thrown away either.
            StopFreeMic("Free mic stopped after three minutes of speech. Check the message, then send it.");
            KeepSpeech(said.Text, said.OggOpus);
            return;
        }
        if (said.Unchecked && said.OggOpus != null)
        {
            _freeTurns.Remove(turn);
            _ = KeepRecordingAsync(said.OggOpus);
            ShowError("Skyreach could not check whether this was its own voice. Check the recording, then send it.", 8_000);
            _ = SendFreeTurnsAsync();
            return;
        }
        if (!said.Unchecked && TrySpokenDecision(turn.Approval, said.OggOpus == null ? said.Text : said.Transcript))
        {
            _freeTurns.Remove(turn);
            if (turn.Snapshots is { } snapshots) Snapshots.Discard(snapshots);
            _ = SendFreeTurnsAsync();
            return;
        }
        turn.Said = said;
        turn.Submitted = DateTimeOffset.Now;
        RefreshSending();
        _lastFreeTurn = DateTime.UtcNow;
        if (_freeTurns.Count(t => t.Said != null) > MostWaitingTurns)
        {
            StopFreeMic(T("Free mic stopped because {0} cannot keep up", _host.ChatName));
            return;
        }
        _ = SendFreeTurnsAsync();
    }

    // This result belongs to the interrupted chat, even if the cable has restarted by now.
    // Never pass partial words to Accepted, spoken approvals or the send queue.
    private async Task KeepInterruptedSpeechAsync()
    {
        var session = Session?.Id;
        var cancel = CaptionToken;
        try
        {
            var audio = await _host.FreeMic.StopForDraftAsync();
            if (audio == null || cancel.IsCancellationRequested || Session?.Id != session) return;
            ShowError("Recording interrupted. This message was not sent.", 8_000);
            var text = await InputTranscriptAsync(audio);
            if (cancel.IsCancellationRequested || Session?.Id != session) return;
            if (!string.IsNullOrWhiteSpace(text)) KeepSpeech(text.Trim(), null);
            else if (_host.UsesDirectAudio) await KeepRecordingAsync(audio);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log.Warning($"Could not keep interrupted speech ({error.GetType().Name})");
        }
    }

    /// <summary>Speech that was not sent becomes part of the draft.</summary>
    private void KeepSpeech(string text, byte[]? audio)
    {
        if (audio != null) _ = KeepRecordingAsync(audio);
        else
        {
            ComposerText = (ComposerText + " " + text).Trim();
            _spokenDraft = true;
        }
    }

    /// <summary>Add speech to the draft, after a recording that already waits there.</summary>
    private async Task KeepRecordingAsync(byte[] audio)
    {
        var session = Session?.Id;
        while (PendingAudio is { } waiting)
        {
            var both = await Task.Run(() => VoiceCaption.Join(waiting, audio));
            if (Session?.Id != session) return;
            if (PendingAudio != waiting) continue; // Sent or removed meanwhile.
            if (both == null) ShowError("Could not keep the last three minutes of speech, because another recording is waiting to be sent.", 8_000);
            else PendingAudio = both;
            return;
        }
        PendingAudio = audio;
    }

    /// <summary>Send finished utterances in order, each one after Codex has the message before it.</summary>
    private async Task SendFreeTurnsAsync()
    {
        if (_sendingFreeTurns) return;
        _sendingFreeTurns = true;
        try
        {
            while (_freeTurns.FirstOrDefault() is { Said: { } said } turn)
            {
                // The utterance waits here for a file that is still being read. A stop or a chat change can still drop it.
                if (!_attaching.IsCompleted)
                {
                    await _attaching;
                    continue;
                }
                // This runs again when the earlier message or hold-to-talk is done.
                if (FollowUp != null || _stopping || AwaitingSend || IsDictating || _afterReply.Count > 0) return;
                _freeTurns.Remove(turn);
                if (turn.Session == Session?.Id) await SendKeepingDraftAsync(said.Text, said.OggOpus, freeMic: true, turn.Heard, SnapshotNote(turn.Snapshots), said.Transcript, turn.Submitted);
            }
        }
        finally
        {
            _sendingFreeTurns = false;
            ShowFreeMicState();
        }
    }

    internal void OnUtteranceIgnored()
    {
        if (!IsReplyPending || _stopping) return;
        Log.Info($"{_host.ChatName} ignored a free mic message.");
        if (_steeredFrom is { } before)
        {
            _questionCaption?.Cancel();
            DropJoinedNote();
            // Codex carries on with its task. Show that again.
            ReturnAttachments(PromptAttachments);
            _steeredFrom = before.Before;
            _freeMicQuestion = before.FreeMic;
            _humanWords = before.HumanWords;
            _droppedLast = true;
            var archived = History.Count > before.HistoryCount ? History[before.HistoryCount] : null;
            Desk?.RestoreExchange(archived, History.ElementAtOrDefault(before.HistoryCount + 1));
            while (History.Count > before.HistoryCount) History.RemoveAt(History.Count - 1);
            LocalCaption = null;
            // The previous bubble may have received its transcript while this one was on screen.
            var changed = archived is { IsUser: true } && archived.Text != (before.Caption ?? before.Prompt);
            Prompt = changed ? archived!.Text : before.Prompt;
            OriginalPrompt = archived?.OriginalText;
            _restoredCorrection = archived?.WasCorrected == true;
            _voiceId = before.VoiceId;
            PromptIsReport = before.IsReport;
            PromptIsVoice = archived?.IsVoice ?? before.IsVoice;
            if (!changed) LocalCaption = before.Caption;
            _typedWithAudio = before.TypedWithAudio;
            PromptAttachments = before.Attachments;
            PromptTask = before.Task;
            ReplyText = before.Text;
            ReplyHtml = before.Html;
            RestoreInterim(before.Interim);
            OnPropertyChanged(nameof(ShowPromptBubble));
            if (FreeMicOn) OnUtteranceRejected(0, "not for Skyreach or unclear");
            return;
        }
        if (!_freeMicQuestion) return; // A typed question stays, whatever Codex says.
        _questionCaption?.Cancel();
        _ignored = true;
        DropReply();
        HideIgnored();
        ReplyActivity = "";
    }

    private void HideIgnored()
    {
        // The user pasted them for a real question.
        ReturnAttachments(PromptAttachments);
        LocalCaption = null;
        Prompt = ReplyText = ReplyHtml = SpokenText = "";
        NoteReply(early: false);
        PromptIsReport = false;
        PromptAttachments = [];
        PromptTask = null;
        Links.Clear();
        OnPropertyChanged(nameof(HasConversation));
        OnPropertyChanged(nameof(ShowPromptBubble));
    }

    /// <summary>The backend also deletes it from the Codex chat where it can.</summary>
    private void FinishIgnored()
    {
        _ignored = false;
        HideIgnored();
        SetStatus("");
        if (FreeMicOn) OnUtteranceRejected(0, "not for Skyreach or unclear");
        AutoHideRequested?.Invoke(4_000);
    }
}

using System.Globalization;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveAI.App.Services;
using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Localization;
using LiveAI.Core.Platform;
using LiveAI.Core.Voice;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

public enum DictationPhase { Idle, Starting, Listening, Finishing, Cancelling }

/// <summary>
/// The overlay's state and the voice → screenshot → send → reply flow, ported from the
/// Python controller. Chat and voice events arrive on worker threads and are posted here.
/// </summary>
public sealed partial class OverlayViewModel : ObservableObject
{
    private const int MinVoiceSendCharacters = 2;
    private static readonly TimeSpan AddedScreenshotLifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ShortHold = TimeSpan.FromMilliseconds(500);

    private readonly AppHost _host;
    private readonly DispatcherTimer _addedScreenshotTimer;
    private readonly DispatcherTimer _desktopTimer;

    // Dictation
    private string? _dictationTabId;
    private bool _dictationHeld;
    private bool _directAudio;
    private ChatRequest? _sendingVoice;
    // A model-generated transcript can update the bubble, but cannot authorize a preference.
    private string? _typedWithAudio;
    private string PreferenceEvidence => _isReport ? "" : _typedWithAudio ?? Prompt;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyPropertyChangedFor(nameof(HasRecording), nameof(ShowStop))]
    private byte[]? _pendingAudio;
    public bool HasRecording => PendingAudio != null;

    [RelayCommand]
    private void RemoveRecording() => PendingAudio = null;

    private bool _sendOnFinish;
    private DateTime _pressedAt;
    private bool _startingMicrophone;
    private bool _readLocalReply;
    private bool _readEarly;
    private bool _readCodexReply;
    // The status shown when this reply could not be read aloud.
    private string? _playbackError;
    // Backends serialize turns. Ignore the interrupted turn's remaining events until
    // its send fails or its response finishes, then submit the replacement.
    private bool _stopping;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private ChatRequest? _followUp;

    // Screenshots the user added with the add-screenshot shortcut.
    private string? _addedScreenshotTabId;
    private readonly List<byte[]> _addedPictures = [];

    // Elevation warning
    private nint _elevatedWindow;
    private DateTime _elevatedSince;
    private readonly HashSet<nint> _elevationWarned = new();
    // The warning text while it is on screen, so it can be taken away when its window leaves the front.
    private string? _elevationMessage;

    public OverlayViewModel(AppHost host)
    {
        _host = host;
        IdleTime = host.Platform.Desktop.IdleTime;
        Snapshots = new SpeechSnapshots(new AutoCamera(this));
        if (host.Chat is IToolChat tools) tools.Snapshots = Snapshots;
        _addedScreenshotTimer = new DispatcherTimer { Interval = AddedScreenshotLifetime };
        _addedScreenshotTimer.Tick += (_, _) => ExpireAddedScreenshots();
        _desktopTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _desktopTimer.Tick += (_, _) =>
        {
            CheckElevatedForeground();
            TickTasks();
        };
        _isLocked = host.Settings.WindowLocked;
        _autoHide = host.Settings.AutoHide;
        ConversationTitle = T("New conversation");
        ModelLabel = T("Model");
        WireChat(host.Chat);
        WireVoice();
        WireFreeMic();
        host.Closing += () =>
        {
            CancelCaptions();
            StopWatching();
            EndSnapshots(_dictationUtterance);
            StopFreeMic();
            ResetDictation();
            PendingAudio = null;
        };
        host.Platform.Hotkeys.Pressed += action => Dispatcher.UIThread.Post(() => OnHotkeyPressed(action));
        host.Platform.Hotkeys.Released += action => Dispatcher.UIThread.Post(() => OnHotkeyReleased(action));
        Instance.LanguageChanged += () => Dispatcher.UIThread.Post(RefreshLocalizedText);
        host.Store.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (!_host.UsesDirectAudio) PendingAudio = null;
            SyncFreeMic();
            OnPropertyChanged(nameof(ProactiveNotes));
            OnPropertyChanged(nameof(ProactiveTip));
            OnPropertyChanged(nameof(FreeMicTip));
            UpdateProactiveState();
            OnPropertyChanged(nameof(PetPath));
            OnPropertyChanged(nameof(PetIdleMode));
            OnPropertyChanged(nameof(PetIdleSeconds));
            OnPropertyChanged(nameof(ComposerHint));
            OnPropertyChanged(nameof(AutoScreenshots));
            OnPropertyChanged(nameof(AutoScreenshotsTip));
            if (IsLocked != Settings.WindowLocked) IsLocked = Settings.WindowLocked;
            if (AutoHide != Settings.AutoHide) AutoHide = Settings.AutoHide;
        });
    }

    public bool HasModelPicker => _host.Chat is IModelPicker && Session != null;
    public bool CanNavigate => !IsDictating && !IsReplyPending;
    private AppSettings Settings => _host.Settings;

    // ------------------------------------------------------------------
    // Bindable state

    public ObservableCollection<ReplyLink> Links { get; } = [];
    /// <summary>Earlier messages of the open conversation, above the latest prompt and reply.</summary>
    public ObservableCollection<ChatMessage> History { get; } = [];

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SendCommand))] private ChatSession? _session;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyPropertyChangedFor(nameof(ShowStop))]
    private string _composerText = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _statusIsError;
    /// <summary>The error in the words of the app that sent it.</summary>
    [ObservableProperty] private string? _statusDetails;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ConnectionLabel))] private bool _isConnected;
    [ObservableProperty] private string _connectionStatus = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasConversation), nameof(ShowPromptBubble), nameof(ShowPromptReport), nameof(DisplayPrompt), nameof(SubtitlePrompt))]
    private string _prompt = "";
    /// <summary>LiveAI wrote the question on the screen itself, to bring back the result of a task.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowPromptBubble), nameof(ShowPromptReport), nameof(SubtitlePrompt))]
    private bool _promptIsReport;
    // Local captions are presentation only. Preference learning and MCP approvals still use the submitted prompt.
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(DisplayPrompt), nameof(SubtitlePrompt))] private string? _localCaption;
    /// <summary>One line for what the reply does now. The message box already tells about a recording, so nothing is said twice.</summary>
    public string Activity => IsDictating || !IsReplyPending ? "" : IsReading && ReplyActivity == T("Waiting for the reply…") ? T("Reading aloud. The rest is still being written…") : ReplyActivity;
    public string DisplayPrompt => LocalCaption ?? Prompt;
    /// <summary>The small view has no room for the card of a report, so its text says who wrote it.</summary>
    public string SubtitlePrompt => PromptIsReport ? T("LiveAI task notification") + "\n" + Prompt : DisplayPrompt;
    partial void OnPromptChanged(string value) => LocalCaption = null;
    private CancellationTokenSource? _captions;
    /// <summary>The screenshots sent with <see cref="Prompt"/>, as data URLs.</summary>
    [ObservableProperty] private IReadOnlyList<string> _promptPictures = [];
    /// <summary>The screenshots added with the shortcut and not sent yet, as data URLs.</summary>
    [ObservableProperty] private IReadOnlyList<string> _pendingPictures = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Caption), nameof(HasReplyText))] private string _replyText = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Caption), nameof(HasReplyText))] private string _spokenText = "";
    [ObservableProperty] private string _chatNotice = "";
    /// <summary>
    /// The small view's text. While a voice reads, only the words heard so far. They stay until the next reply,
    /// so the text does not change under the reader when the voice ends.
    /// </summary>
    public string Caption =>
        AwaitingVoice ? ""
        : (!IsReading && !KeepSpokenText) || SpokenText.Length == 0 ? ReplyText
        : IsReading && SpokenCharacters is { } heard ? SpokenPart(SpokenText, heard)
        : SpokenText;

    /// <summary>How much of <see cref="SpokenText"/> was heard, or null when the voice does not report it.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Caption), nameof(HasReplyText))] private int? _spokenCharacters;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Caption), nameof(HasReplyText))] private bool _keepSpokenText;
    /// <summary>
    /// Text arrives a moment before its voice. Hold it back briefly, or it would appear, vanish and then be
    /// revealed word by word. A slow or missing voice must not hide the reply for long.
    /// </summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Caption), nameof(HasReplyText))] private bool _awaitingVoice;
    internal static TimeSpan VoiceWait = TimeSpan.FromSeconds(3);
    private bool _awaitedVoice;

    private void AwaitVoice()
    {
        if (_awaitedVoice || IsReading || (!_readCodexReply && !_readLocalReply)) return;
        _awaitedVoice = AwaitingVoice = true;
        var reply = _replyNumber;
        DispatcherTimer.RunOnce(() => { if (reply == _replyNumber) AwaitingVoice = false; }, VoiceWait);
    }
    private int _replyNumber;

    /// <summary>The beginning of the text, up to the end of the word and punctuation at this position.</summary>
    internal static string SpokenPart(string text, int characters)
    {
        var end = Math.Clamp(characters, 0, text.Length);
        if (end == 0) return "";
        // Chinese and Japanese have no spaces, so each character counts as a word.
        while (end < text.Length && char.IsLetterOrDigit(text[end]) && text[end] < 0x2E80
            && char.IsLetterOrDigit(text[end - 1]) && text[end - 1] < 0x2E80) end++;
        while (end < text.Length && char.IsPunctuation(text[end])
            && char.GetUnicodeCategory(text[end]) is not (UnicodeCategory.OpenPunctuation or UnicodeCategory.InitialQuotePunctuation)) end++;
        return text[..end];
    }

    [RelayCommand]
    private void DismissNotice()
    {
        ChatNotice = "";
        if (CanContinue) (_host.Chat as IRecoveringChat)?.ForgetInterrupted();
        CanContinue = false;
    }

    [ObservableProperty] private string _replyHtml = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Activity))] private string _replyActivity = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsBusy), nameof(ShowStop), nameof(Activity))] private bool _isReplyPending;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsBusy), nameof(ShowStop), nameof(Caption), nameof(HasReplyText), nameof(Activity))] private bool _isReading;
    [ObservableProperty] private double _readingProgress;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyPropertyChangedFor(nameof(IsListening), nameof(IsDictating), nameof(ShowStop), nameof(ComposerHint), nameof(ShowComposer), nameof(FitsText), nameof(Activity), nameof(ShowFreeMicStatus))]
    private DictationPhase _dictation;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasAttachments), nameof(AttachmentLabel))] private int _attachedCount;
    [ObservableProperty] private string _modelLabel = "";
    [ObservableProperty] private string _conversationTitle = "";
    [ObservableProperty] private ModelPickerState _modelState = ModelPickerState.Empty;
    [ObservableProperty] private string _modelLoadError = "";
    [ObservableProperty] private bool _isLocked;
    [ObservableProperty] private bool _autoHide;
    [ObservableProperty] private string _petState = "idle";
    // The overlay has three views, chosen by where the mouse is (see OverlayWindow):
    // only the pet; the small view (a few subtitle rows of the reply); the full view
    // (header, whole conversation and composer).
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsSmallView), nameof(ShowComposer), nameof(FitsText))] private bool _isExpanded;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsSmallView), nameof(FitsText))] private bool _isContentVisible = true;
    [ObservableProperty] private double _replyMaxHeight = 520;
    /// <summary>The full view's conversation height chosen with the top edge; NaN fits the content.</summary>
    [ObservableProperty] private double _replyHeight = double.NaN;

    public bool IsSmallView => IsContentVisible && !IsExpanded;
    public bool ShowComposer => IsExpanded || IsDictating;
    /// <summary>The small view only covers its text. The composer needs the full width.</summary>
    public bool FitsText => IsSmallView && !ShowComposer;
    public const double SubtitleFontSize = 20;
    public const double SubtitleLineHeight = 30;
    /// <summary>The small view shows three rows of the reply, as many as fit beside the pet.</summary>
    public const int SubtitleRows = 3;
    // A little extra so the third row is never cut by rounding.
    public double SubtitleHeight => SubtitleRows * SubtitleLineHeight + 2;
    /// <summary>Something is going on that the small view should show without the mouse over the pet.</summary>
    public bool NeedsAttention => WatchAlert.Length > 0 || DateTime.UtcNow < _announceUntil || HasToolRequest || IsBusy || UserIsTalking || StatusIsError || !IsConnected;
    public string PetPath => Settings.PetPath;
    public string PetIdleMode => Settings.PetIdleMode;
    public int PetIdleSeconds => Settings.PetIdleSeconds;

    public bool IsBusy => IsReplyPending || IsReading;
    public bool ShowStop => IsBusy && !IsDictating && !HasRecording && string.IsNullOrWhiteSpace(ComposerText);
    public bool IsListening => Dictation == DictationPhase.Listening;
    public bool IsDictating => Dictation != DictationPhase.Idle;
    public bool HasAttachments => AttachedCount > 0;
    public string AttachmentLabel => AttachedCount == 1 ? T("1 screenshot") : T("{0} screenshots", AttachedCount);
    public bool HasConversation => Prompt.Length > 0 || ReplyText.Length > 0 || History.Count > 0;
    /// <summary>The latest prompt shows as a bubble above its reply, like the earlier ones.</summary>
    public bool ShowPromptBubble => Prompt.Length > 0 && !PromptIsReport;
    public bool ShowPromptReport => Prompt.Length > 0 && PromptIsReport;
    public bool HasReplyText => Caption.Length > 0;
    public string ConnectionLabel => IsConnected ? T("Connected") : T("Not connected");

    public string ComposerHint => Dictation switch
    {
        DictationPhase.Starting => T("Starting the microphone…"),
        DictationPhase.Listening when !_sendOnFinish => T("Recording… click to stop"),
        DictationPhase.Listening when _directAudio => T("Recording… release to send audio"),
        DictationPhase.Listening => T("Listening… release to send"),
        DictationPhase.Finishing when _directAudio => T("Preparing audio…"),
        DictationPhase.Finishing => T("Transcribing…"),
        DictationPhase.Cancelling => T("Cancelling…"),
        _ when SpeakFreely => T("Ask anything · just speak"),
        _ => T("Ask anything · hold {0} to talk", Settings.HotkeyTalk),
    };

    /// <summary>Show the overlay (auto-hide mode); the view decides how.</summary>
    public event Action? RevealRequested;
    /// <summary>Hide after the given delay when nothing is happening.</summary>
    public event Action<int>? AutoHideRequested;
    public event Action? SettingsRequested;
    /// <summary>The close button: the app hides or quits, asking first unless told not to.</summary>
    public event Action? CloseRequested;
    /// <summary>Return keyboard focus to the app the user was in (the game).</summary>
    public event Action? RestoreFocusRequested;

    public void Start()
    {
        _host.Platform.Hotkeys.SetBindings(_host.HotkeyBindings());
        _host.Platform.Hotkeys.Start();
        _host.Chat.Start();
        _host.Agents.Start();
        // What was left open when LiveAI closed is the first thing to know.
        RefreshTasks();
        TasksOpen = HasTasks;
        _desktopTimer.Start();
        if (_host.UsesLocalVoice) _host.Voice.Preload();
        _host.PreloadSpeech();
        StartSavedFreeMic();
        SetStatus(T($"Connecting to {_host.ChatName}…"));
    }

    private void RefreshLocalizedText()
    {
        if (Session?.Title == null) ConversationTitle = Retranslate(ConversationTitle);
        Status = Retranslate(Status);
        ConnectionStatus = Retranslate(ConnectionStatus);
        ReplyActivity = Retranslate(ReplyActivity);
        OnPropertyChanged(nameof(AutoScreenshotsTip));
        OnPropertyChanged(nameof(ComposerHint));
        OnPropertyChanged(nameof(ConnectionLabel));
        OnPropertyChanged(nameof(AttachmentLabel));
        OnPropertyChanged(nameof(ProactiveTip));
        OnPropertyChanged(nameof(FreeMicTip));
        if (HasTasks) RefreshTasks();
    }

    private void SetStatus(string message, bool error = false)
    {
        Status = message;
        StatusDetails = null;
        StatusIsError = error;
        UpdatePet();
    }

    internal void ShowError(string message, int hideAfterMs = 5_000)
    {
        RevealRequested?.Invoke();
        SetStatus(UserErrors.Explain(message), error: true);
        // The original words, for looking it up.
        StatusDetails = Status == message || T(message) != message ? null : message;
        AutoHideRequested?.Invoke(hideAfterMs);
    }

    public bool CanAutoHide => !Watching && !SpeakFreely && _freeMicMissing == null && !HasToolRequest && !IsBusy && !IsDictating && !StatusIsError;

    private void UpdatePet()
    {
        PetState = StatusIsError ? "failed"
            : FreeMicHearing || Dictation is DictationPhase.Listening or DictationPhase.Starting ? "waiting"
            : IsReading ? "review"
            : IsReplyPending || Dictation == DictationPhase.Finishing ? "running"
            : "idle";
    }

    partial void OnIsReplyPendingChanged(bool value)
    {
        if (value) InterruptObservation();
        OnPropertyChanged(nameof(CanNavigate));
        UpdatePet();
    }
    partial void OnIsReadingChanged(bool value) => UpdatePet();
    partial void OnDictationChanged(DictationPhase value)
    {
        HoldPlayback();
        if (value != DictationPhase.Idle) InterruptObservation();
        if (value == DictationPhase.Starting) _host.Voice.InterruptDesktop();
        OnPropertyChanged(nameof(CanNavigate));
        UpdatePet();
        SyncFreeMic();
        if (value == DictationPhase.Idle) _ = SendFreeTurnsAsync();
    }

    // ------------------------------------------------------------------
    // Chat events

    private void WireChat(ILocalChatBackend chat)
    {
        static void Post(Action action) => Dispatcher.UIThread.Post(action);
        chat.StatusChanged += message => Post(() =>
        {
            ConnectionStatus = T(message);
            if (!IsBusy && !IsDictating && (Status.Length == 0 || !StatusIsError)) SetStatus(T(message));
        });
        chat.ConnectionChanged += connected => Post(() => IsConnected = connected);
        chat.SessionChanged += session => Post(() => OnChatSessionChanged(session));
        chat.RecentChatsLoaded += (id, chats, error) => Post(() =>
        {
            if (id != Session?.Id) return;
            if (chats.FirstOrDefault(c => c.IsCurrent) is { } current)
                ConversationTitle = current.Title;
            UpdateToolTargets(chats);
            RecentChatsLoaded?.Invoke(chats, error);
        });
        chat.ConversationTitleChanged += (id, title) => Post(() =>
        {
            if (id == Session?.Id && !string.IsNullOrWhiteSpace(title)) ConversationTitle = title;
        });
        chat.OpeningFailed += message => Post(() => ShowError(message));
        chat.SendFinished += (success, text, message) => Post(() =>
        {
            var voice = _sendingVoice;
            _sendingVoice = null;
            _awaitingSend = false;
            if (AgentReport.Visible(text) != text)
            {
                OnReportSent(success);
                text = ""; // Not something to edit and send again.
            }
            if (_stopping)
            {
                if (!success) FinishInterruption();
                return;
            }
            if (!success && voice != null && voice.SessionId == Session?.Id && _host.UsesDirectAudio)
                PendingAudio ??= voice.OggOpus;
            if (!success && ComposerText.Length == 0) ComposerText = text;
            OnSendFinished(success, message);
            SendWaiting();
        });
        WireAgentTasks();
        WireFeatures(chat);
        chat.ResponseChanged += (activity, text) => Post(() =>
        {
            if (_stopping || _ignored) return;
            ReplyActivity = T(activity);
            if (text.Length > 0) AwaitVoice();
            if (text.Length > 0 || ReplyText.Length == 0) ReplyText = text;
        });
        chat.LocalVoiceUpdated += (text, final) => Post(() =>
        {
            // The voice reports the text it is reading together with its position.
            if (_readLocalReply && !_stopping) _host.Voice.Update(text, final);
        });
        chat.ResponseHtmlChanged += (html, links) => Post(() =>
        {
            if (_stopping || _ignored) return;
            ReplyHtml = html;
            if (!links.SequenceEqual(Links))
            {
                Links.Clear();
                foreach (var link in links) Links.Add(link);
            }
        });
        chat.ResponseFinished += (success, message) => Post(() =>
        {
            if (_stopping) { FinishInterruption(); return; }
            if (_readLocalReply || _readCodexReply)
            {
                if (!success) DropReply();
                _readLocalReply = _readCodexReply = false;
            }
            OnResponseFinished(success, message);
        });
        if (chat is not IModelPicker picker) return;
        picker.ModelStateChanged += (tabId, state) => Post(() => OnModelStateChanged(tabId, state));
        picker.ModelSelected += (success, message) => Post(() =>
        {
            if (success) return;
            if (ModelState.Models.Count == 0) ModelLoadError = message;
            if (_quietModels) _quietModels = false;
            else ShowError(message);
        });
    }

    private void WireVoice()
    {
        static void Post(Action action) => Dispatcher.UIThread.Post(action);
        _host.Dictation.Started += (success, message) => Post(() => OnDictationStarted(success, message));
        _host.Dictation.Finished += result => Post(() => OnDictationFinished(result));
        _host.Voice.Started += _ => Post(() =>
        {
            if (!_host.Voice.IsPlaying) return;
            IsReading = true;
            ReadingProgress = 0;
        });
        // A late progress update must not revive a finished reading.
        _host.Voice.Progress += (text, fraction) =>
        {
            var reply = _host.Voice.ReplyBeingRead;
            Post(() => OnReadingProgress(reply, text, fraction));
        };
        _host.Voice.Completed += (success, message) =>
        {
            var reply = _host.Voice.ReplyBeingRead;
            Post(() => OnReadingFinished(success, message, reply));
        };

        void OnReadingProgress(int reply, string text, double fraction)
        {
            _ownSpeech = new Spoken(text, DateTime.UtcNow);
            // The subtitles belong to the newest reply. The rest of an earlier one is only heard.
            if (!IsReading || reply != _host.Voice.Reply) return;
            var known = !double.IsNaN(fraction);
            if (!_speakingAlert)
            {
                // Keep the length, so the position still fits.
                SpokenText = text.Replace('\n', ' ').Replace('\r', ' ');
                SpokenCharacters = !known ? null : fraction >= 0.99 ? text.Length : (int)Math.Round(fraction * text.Length);
                AwaitingVoice = false;
            }
            ReadingProgress = known ? fraction : 0;
        }
    }

    private void OnChatSessionChanged(ChatSession? session)
    {
        // A first question can attach a workspace to this draft while the reply is pending.
        if (session != null && session.Id == Session?.Id)
        {
            Session = session;
            return;
        }
        CancelCaptions();
        // Proactive mode follows the window, not the chat, so it stays on.
        ClearOffer();
        ClearAlert();
        DisconnectTools();
        CompanionOpen = false;
        Session = session;
        ModelLoadError = "";
        OnPropertyChanged(nameof(HasModelPicker));
        if (session is null)
        {
            StopPlayback(announce: false);
            ForgetAddedScreenshots();
            ClearConversation();
            ModelState = ModelPickerState.Empty;
            ConversationTitle = T("New conversation");
            ModelLabel = T("Model");
            SetStatus("");
            return;
        }
        SetStatus("");
        ConversationTitle = string.IsNullOrWhiteSpace(session.Title) ? T("New conversation") : session.Title;
        ModelLabel = T("Model");
        if (session.History is { Count: > 0 } messages)
        {
            var end = messages.Count;
            if (messages[end - 1].IsReply)
            {
                var reply = messages[--end];
                ReplyText = reply.Text;
                ReplyHtml = reply.Html;
            }
            if (end > 0 && !messages[end - 1].IsReply)
            {
                var question = messages[--end];
                Prompt = question.Text;
                PromptIsReport = question.IsReport;
                PromptPictures = question.Pictures ?? [];
            }
            foreach (var message in messages.Take(end)) History.Add(message);
            OnPropertyChanged(nameof(HasConversation));
            HistoryChanged?.Invoke();
            _ = RestoreCaptionsAsync(messages, CaptionToken);
        }
    }

    private CancellationToken CaptionToken => (_captions ??= new()).Token;

    private void CancelCaptions()
    {
        _captions?.Cancel();
        _captions?.Dispose();
        _captions = null;
        LocalCaption = null;
    }

    private async Task RestoreCaptionsAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancel)
    {
        // Show recent speech first and decode at most one historical recording at a time.
        for (var i = messages.Count - 1; i >= 0 && !cancel.IsCancellationRequested; i--)
            if (messages[i].PendingCaption is { } caption)
                await CaptionAsync(caption, i, messages[i].Text, cancel);
    }

    private async Task CaptionAsync(VoiceCaption caption, int index, string placeholder, CancellationToken cancel)
    {
        var text = await _host.CaptionAsync(caption, cancel);
        if (cancel.IsCancellationRequested || string.IsNullOrWhiteSpace(text)) return;
        // History is append-only within a session. The next send may already have
        // archived this bubble. Never overwrite a transcript returned by Codex.
        if (index == History.Count && Prompt == placeholder)
            LocalCaption = text;
        else if (index < History.Count && History[index] is { IsUser: true } message && message.Text == placeholder)
            History[index] = message with { Text = text, PendingCaption = null };
    }

    public event Action<IReadOnlyList<RecentChat>, string>? RecentChatsLoaded;
    public void RefreshRecentChats()
    {
        if (Session is { } session) _host.Chat.RequestRecentChats(session.Id);
    }

    public void OpenRecentChat(RecentChat chat)
    {
        if (Session is not { } session || !CanNavigate) return;
        _host.RefreshChatSettings();
        _host.Chat.OpenRecentChat(session.Id, chat);
    }

    private void OnModelStateChanged(string tabId, ModelPickerState state)
    {
        if (Session is not { } session || tabId != session.Id) return;
        ModelLoadError = "";
        ModelState = state;
        var selected = state.Selected;
        // The name of the model only comes with the list of them.
        if (state.Models.Count > 0 || _quietModels) _quietModels = false;
        else LoadModelsQuietly();
        if (state.Current.Length > 0 || selected is { Label.Length: 0 } or { Available: false })
        {
            var name = state.Current.Length > 0 ? state.Current : selected!.Id.Length == 0 ? T("Model") : AgentModelPicker.Title(selected);
            ModelLabel = state.SelectedThinkingId.Length > 0 ? $"{name} · {AgentModelPicker.Level(state.SelectedThinkingId)}" : name;
        }
        else ModelLabel = selected is null ? (state.SelectedModelId.Length > 0 ? state.SelectedModelId : T("Model"))
            : state.SelectedThinkingLabel.Length > 0 ? $"{selected.Label} · {state.SelectedThinkingLabel}"
            : selected.Label;
    }

    public void SelectModel(string modelId, string thinkingId)
    {
        if (Session is not { } tab) return;
        if (_host.Chat is IModelChoiceChat) _host.ChooseChatModel(new(modelId, thinkingId));
        else (_host.Chat as IModelPicker)?.RequestSelectModel(tab.Id, modelId, thinkingId);
    }

    // The user did not ask for the list, so an error is no news to them.
    private bool _quietModels;

    private void LoadModelsQuietly()
    {
        if (Session is not { } tab || _host.Chat is not IModelPicker picker) return;
        _quietModels = true;
        picker.RequestModelOptions(tab.Id);
    }

    public void RefreshModelOptions()
    {
        _quietModels = false;
        ModelLoadError = "";
        if (Session is { } tab) (_host.Chat as IModelPicker)?.RequestModelOptions(tab.Id);
    }

    private void ClearConversation()
    {
        _stopping = _awaitingSend = _ignored = false;
        _afterReply.Clear();
        _steeredFrom = null;
        FollowUp = null;
        PendingAudio = null;
        _sendingVoice = null;
        _typedWithAudio = null;
        History.Clear();
        Prompt = "";
        PromptIsReport = false;
        PromptPictures = [];
        ChatNotice = SpokenText = "";
        CanContinue = false;
        ReplyText = "";
        ReplyHtml = "";
        ReplyActivity = "";
        IsReplyPending = false;
        Links.Clear();
        OnPropertyChanged(nameof(HasConversation));
        OnPropertyChanged(nameof(ShowPromptBubble));
        HistoryChanged?.Invoke();
    }

    [RelayCommand]
    private void NewChat()
    {
        _host.RefreshChatSettings();
        _host.Chat.OpenChat(_host.Chat.ProviderId);
    }

    /// <summary>The conversation was replaced; the window scrolls to its end.</summary>
    public event Action? HistoryChanged;

    /// <summary>Keep the finished exchange visible above the next one.</summary>
    private void ArchiveCurrentExchange()
    {
        if (Prompt.Length > 0) History.Add(new ChatMessage(PromptIsReport ? ChatMessage.ReportRole : "user", DisplayPrompt, Pictures: PromptPictures));
        if (ReplyText.Length > 0 || ReplyHtml.Length > 0) History.Add(new ChatMessage("assistant", ReplyText, ReplyHtml));
        OnPropertyChanged(nameof(ShowPromptBubble));
    }

    // ------------------------------------------------------------------
    // Screenshots

    /// <summary>Native handles of LiveAI's own windows, set by the views.</summary>
    public Func<IReadOnlySet<nint>> OwnWindows { get; set; } = () => new HashSet<nint>();

    private bool SelectedChatAccepts(Capability capability) =>
        Session is { } tab && _host.Chat.Capabilities(tab.ProviderId).HasFlag(capability);

    /// <summary>
    /// Capture without LiveAI's own windows in the picture. They are hidden from capture only
    /// for this moment, so other tools (screenshots, recording, screen sharing) still see them.
    /// </summary>
    private async Task<byte[]?> CaptureAsync(CaptureSource source)
    {
        var cursor = Settings.CaptureCursor;
        var own = OwnWindows();
        foreach (var window in own) _host.Platform.Desktop.ExcludeFromCapture(window, true);
        try
        {
            // The compositor applies the exclusion on its next frame.
            await Task.Delay(50);
            return await Task.Run(() => _host.Platform.Capture.CaptureWebp(source, cursor));
        }
        finally
        {
            foreach (var window in own) _host.Platform.Desktop.ExcludeFromCapture(window, false);
        }
    }

    // ------------------------------------------------------------------
    // Hotkeys

    internal void OnHotkeyPressed(HotkeyAction action)
    {
        // A click recording stays a draft even if the talk shortcut is pressed.
        if (IsDictating && !_sendOnFinish && action is not HotkeyAction.ToggleFreeMic) return;
        switch (action)
        {
            case HotkeyAction.HoldToTalk: StartDictation(sendOnFinish: true); break;
            case HotkeyAction.ToggleFreeMic: ToggleFreeMic(); break;
        }
    }

    private void OnHotkeyReleased(HotkeyAction action)
    {
        if (_sendOnFinish && action is HotkeyAction.HoldToTalk) FinishDictation();
    }

    private void CheckElevatedForeground()
    {
        var desktop = _host.Platform.Desktop;
        var window = desktop.ElevatedForegroundWindow();
        if (window != _elevatedWindow)
        {
            _elevatedWindow = window;
            _elevatedSince = DateTime.UtcNow;
            DismissElevationWarning();
        }
        if (window == 0 || _elevationWarned.Contains(window) || DateTime.UtcNow - _elevatedSince < TimeSpan.FromSeconds(15)) return;
        _elevationWarned.Add(window);

        var title = desktop.WindowTitle(window).Trim();
        _elevationMessage = title.Length > 0
            ? T("\"{0}\" runs as administrator, so LiveAI cannot see your shortcuts there. Run LiveAI as administrator too.", title)
            : T("The app in front runs as administrator, so LiveAI cannot see your shortcuts there. Run LiveAI as administrator too.");
        RevealRequested?.Invoke();
        SetStatus(_elevationMessage, error: true);
        AutoHideRequested?.Invoke(10_000);
    }

    /// <summary>Take the elevation warning away if it is still the message shown.</summary>
    private void DismissElevationWarning()
    {
        if (_elevationMessage is null) return;
        if (StatusIsError && Status == _elevationMessage) SetStatus("");
        _elevationMessage = null;
    }

    // ------------------------------------------------------------------
    // Dictation (hold to talk)

    /// <summary>Click twice to record a draft, then send it from the composer.</summary>
    [RelayCommand]
    private void ToggleDictation()
    {
        if (Dictation == DictationPhase.Idle)
        {
            // A click has no hold, so the short-press cancel does not apply.
            StartDictation(sendOnFinish: false, initialHeld: TimeSpan.FromSeconds(1));
        }
        else
            FinishDictation();
    }

    private void StartDictation(bool sendOnFinish, TimeSpan initialHeld = default)
    {
        if (Dictation == DictationPhase.Idle) _dictationHeard = HeardNow();
        _sendOnFinish = sendOnFinish;
        _dictationHeld = sendOnFinish;
        _pressedAt = DateTime.UtcNow - initialHeld;
        if (Dictation != DictationPhase.Idle) return;
        RevealRequested?.Invoke();
        if (Session is not { } tab)
        {
            _dictationHeld = false;
            ShowError("Wait for the chat to be ready");
            return;
        }
        if (HasRecording)
        {
            _dictationHeld = false;
            ShowError("Send or remove the current recording first.");
            return;
        }
        _directAudio = _host.UsesDirectAudio;
        _dictationTabId = tab.Id;
        _startingMicrophone = false;
        Dictation = DictationPhase.Starting;
        // With automatic screenshots on, the pictures start with the key, which is when the user begins to speak.
        _dictationUtterance = BeginSnapshots();
        SetStatus("");

        _startingMicrophone = true;
        _host.Dictation.Start(_directAudio ? null : Settings.SttModel, Settings.SttInputDevice);
    }

    private void FinishDictation()
    {
        _dictationHeld = false;
        if (_dictationTabId is null || Dictation == DictationPhase.Idle) return;
        if (Dictation == DictationPhase.Starting)
        {
            // Released before the microphone was asked to start.
            if (!_startingMicrophone) return;
            CancelDictation(T("Dictation cancelled"));
            return;
        }
        if (Dictation != DictationPhase.Listening) return;
        EndSnapshots(_dictationUtterance);
        if (DateTime.UtcNow - _pressedAt < ShortHold)
        {
            CancelDictation(T("Dictation was too short; cancelling…"));
            return;
        }
        Dictation = DictationPhase.Finishing;
        SetStatus("");
        _host.Dictation.Stop(cancel: false);
    }

    private void CancelDictation(string message)
    {
        Dictation = DictationPhase.Cancelling;
        if (_dictationUtterance is { } utterance) Snapshots.Discard(utterance);
        _dictationUtterance = null;
        SetStatus(message);
        _host.Dictation.Stop(cancel: true);
    }

    private void OnDictationStarted(bool success, string message)
    {
        if (Dictation != DictationPhase.Starting || _dictationTabId is null) return;
        if (success)
        {
            Dictation = DictationPhase.Listening;
            _startingMicrophone = false;
            if (!_dictationHeld && _sendOnFinish)
            {
                CancelDictation(T("Dictation was too short; cancelling…"));
                return;
            }
            SetStatus("");
            return;
        }
        ResetDictation();
        ShowError(message);
    }

    private void OnDictationFinished(DictationResult result)
    {
        if (_dictationTabId == null) return;
        var (success, message, text, audio) = result;
        var wasCancelled = Dictation == DictationPhase.Cancelling || _dictationTabId != Session?.Id;
        var restart = _dictationHeld;
        var heldFor = DateTime.UtcNow - _pressedAt;
        var heard = _dictationHeard;
        var snapshots = SnapshotNote(_dictationUtterance);
        ResetDictation();
        if (!success)
        {
            _dictationHeld = false;
            ShowError(message);
            return;
        }

        if (restart)
        {
            StartDictation(_sendOnFinish, heldFor);
            return;
        }
        if (audio != null)
        {
            if (wasCancelled || !_host.UsesDirectAudio) SetStatus(T("Dictation cancelled"));
            else if (_sendOnFinish) _ = SendAsync("", fromDictation: true, audio: audio, heard: heard, snapshots: snapshots);
            else
            {
                SetStatus("");
                PendingAudio = audio;
            }
            return;
        }

        var recognized = text.Trim();
        var effectiveLength = recognized.Count(char.IsLetterOrDigit);
        var tooShort = !wasCancelled && recognized.Length > 0 && effectiveLength < MinVoiceSendCharacters;
        if (wasCancelled) SetStatus(T(message));
        else if (tooShort) SetStatus(T("Voice input must contain at least 2 characters to send"));
        else
        {
            ComposerText = recognized;
            SetStatus(recognized.Length > 0 ? T(message) : T("Nothing was heard"));
        }

        if (_sendOnFinish && !wasCancelled && effectiveLength >= MinVoiceSendCharacters)
            _ = SendAsync(recognized, fromDictation: true, heard: heard, snapshots: snapshots);
        else AutoHideRequested?.Invoke(6_000);
    }

    // What the user had heard when they pressed the key.
    private string? _dictationHeard;

    private void ResetDictation()
    {
        Dictation = DictationPhase.Idle;
        _dictationTabId = null;
        _startingMicrophone = false;
        _dictationHeard = null;
        EndSnapshots(_dictationUtterance);
        _dictationUtterance = null;
    }

    // ------------------------------------------------------------------
    // Waiting pictures: those of a message that could not be sent, shown above the message box until the next one.

    private static string DataUrl(byte[] webp) => "data:image/webp;base64," + Convert.ToBase64String(webp);

    private bool HasAddedScreenshots(string tabId) => AttachedCount > 0 && _addedScreenshotTabId == tabId;

    private void ExpireAddedScreenshots()
    {
        if (IsDictating) return; // Check again on the next tick.
        _addedScreenshotTimer.Stop();
        if (_addedScreenshotTabId is null || AttachedCount == 0) return;
        Log.Info($"Clearing {AttachedCount} expired added screenshots");
        ForgetAddedScreenshots();
        SetStatus(T("Added screenshots expired"));
    }

    [RelayCommand]
    private void ClearAttachments()
    {
        ForgetAddedScreenshots();
        if (!StatusIsError) SetStatus("");
    }

    /// <summary>Remove one waiting screenshot, by its place among <see cref="PendingPictures"/>.</summary>
    [RelayCommand]
    private void RemovePendingPicture(int index)
    {
        if (_addedScreenshotTabId is not { } tabId || index < 0 || index >= _addedPictures.Count) return;
        if (_addedPictures.Count == 1) { ClearAttachments(); return; }
        _addedPictures.RemoveAt(index);
        AttachedCount = _addedPictures.Count;
        PendingPictures = _addedPictures.Select(DataUrl).ToList();
    }

    private void ForgetAddedScreenshots()
    {
        _addedScreenshotTabId = null;
        AttachedCount = 0;
        _addedPictures.Clear();
        PendingPictures = [];
        _addedScreenshotTimer.Stop();
    }

    // ------------------------------------------------------------------
    // Sending and replies

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task Send()
    {
        await SendAsync(ComposerText, fromDictation: false, audio: PendingAudio);
        RestoreFocusRequested?.Invoke();
    }

    private bool CanSend() => Session is not null && FollowUp == null && !IsDictating
        && (HasRecording || !string.IsNullOrWhiteSpace(ComposerText));

    private async Task SendAsync(string text, bool fromDictation, byte[]? takenScreenshot = null, byte[]? audio = null,
        bool freeMic = false, bool keepDraft = false, string? heard = null, string? snapshots = null)
    {
        text = text.Trim();
        if (Session is not { } tab) { ShowError("Wait for the chat to be ready"); return; }
        if (text.Length == 0 && audio == null) return;

        byte[]? screenshot = takenScreenshot;
        var withAdded = HasAddedScreenshots(tab.Id);
        // An empty picture means that this message must not take one.
        if (screenshot is { Length: 0 }) screenshot = null;

        if (Session != tab || FollowUp != null) return;
        Log.Info($"Send requested tab={tab.Id} characters={text.Length} screenshot={screenshot is not null}");
        var pictures = new List<byte[]>();
        if (withAdded) pictures.AddRange(_addedPictures);
        if (screenshot is not null) pictures.Add(screenshot);
        if (audio != null && !_host.UsesDirectAudio) return;
        var request = new ChatRequest(tab.Id, text, pictures, audio, freeMic) { Heard = heard, Snapshots = snapshots };
        ForgetAddedScreenshots();
        if (!fromDictation) PendingAudio = null;
        if (!keepDraft && (!fromDictation || audio == null)) ComposerText = "";
        // Speech does not cut off a reply. What is left of it is read before the next one.
        if (!fromDictation || (keepDraft && !freeMic)) StopPlayback(announce: false);
        if (IsReplyPending && fromDictation && !_stopping)
        {
            await SteerAsync(request);
            return;
        }
        if (IsReplyPending)
        {
            FollowUp = request;
            InterruptReply();
            return;
        }
        StartReply(request);
    }

    private void StartReply(ChatRequest request)
    {
        CompanionOpen = false;
        ProactiveChoices = [];
        _asking = false;
        // Only the picked choice may start proactive mode, not another question asked instead.
        if (request.Text != _picked) _picked = null;
        InterruptObservation();
        _steeredFrom = null;
        NextReply();
        ShowQuestion(request);
        ReplyActivity = T("Sending…");
        IsReplyPending = true;
        _awaitingSend = true;
        _sendingVoice = request.OggOpus == null ? null : request;
        _host.Chat.RequestSend(request);
        CaptionQuestion(request);
    }

    /// <summary>Quitting now would cut off the task Codex is working on for the user.</summary>
    public bool QuittingStopsTask => _host.Agents.OwnsRunningTask || IsReplyPending && _host.OwnsRunningTask;

    /// <summary>Show a new question with an empty answer, and get the voice ready.</summary>
    private void ShowQuestion(ChatRequest request)
    {
        ArchiveCurrentExchange();
        LocalCaption = null;
        if (ConversationTitle == T("New conversation")) ConversationTitle = request.DisplayText.ReplaceLineEndings(" ");
        Prompt = request.DisplayText;
        PromptIsReport = request.Report;
        _typedWithAudio = request.OggOpus == null ? null : request.Text;
        _freeMicQuestion = request.FreeMic;
        _isReport = request.Report || request.Continues;
        PromptPictures = request.Pictures.Select(DataUrl).ToList();
        ExpectAnswer();
    }

    /// <summary>Clear the answer on the screen and get the voice ready for the next one.</summary>
    private void ExpectAnswer()
    {
        _droppedLast = _readEarly = false;
        _playbackError = null;
        _replyNumber++;
        _awaitedVoice = AwaitingVoice = KeepSpokenText = false;
        SpokenCharacters = null;
        ChatNotice = SpokenText = "";
        CanContinue = _continueStopped = false;
        ReplyText = "";
        ReplyHtml = "";
        Links.Clear();
        _ignored = false;
        SetStatus("");
        // Checking the audio.cpp installation walks the filesystem. Do it once per reply.
        _readCodexReply = _host.PlayingBackend == "codex" && _host.Chat is ICodexVoiceChat;
        _readLocalReply = !_readCodexReply && _host.UsesLocalVoice;
        if (_readCodexReply) _host.Voice.PrepareCodexReply();
    }

    private void CaptionQuestion(ChatRequest request)
    {
        if (request.OggOpus is { } audio)
            _ = CaptionAsync(new VoiceCaption(audio, request.Text), History.Count, Prompt, CaptionToken);
    }

    // Spoken messages that could not join the running task. They are sent after it instead of stopping it.
    private readonly Queue<ChatRequest> _afterReply = new();
    internal IEnumerable<ChatRequest> WaitingMessages => _afterReply;
    private sealed record Exchange(int HistoryCount, string Prompt, string? Caption, string? TypedWithAudio, IReadOnlyList<string> Pictures, string Text, string Html,
        bool FreeMic, bool IsReport, Exchange? Before);
    // What was on the screen before the last added message, in case Codex ignores that message.
    private Exchange? _steeredFrom;
    // The question on the screen came from the open microphone.
    private bool _freeMicQuestion;
    // Codex ignored a message that came after the question on the screen.
    private bool _droppedLast;

    /// <summary>Speaking adds to the running task, or waits for its end. Only Stop and a typed message end it.</summary>
    private async Task SteerAsync(ChatRequest request)
    {
        _awaitingSend = true;
        var added = false;
        try { if (_host.Chat is ISteeringChat steering) added = await steering.SteerAsync(request); }
        finally { _awaitingSend = false; }
        if (request.SessionId != Session?.Id) return;
        if (_stopping && !added) KeepAsDraft(request);
        else if (added && !_stopping)
        {
            _steeredFrom = new Exchange(History.Count, Prompt, LocalCaption, _typedWithAudio, PromptPictures, ReplyText, ReplyHtml, _freeMicQuestion, PromptIsReport, _steeredFrom);
            ShowQuestion(request);
            if (IsReplyPending) ReplyActivity = T("Added to the current task…");
            CaptionQuestion(request);
        }
        else if (!added && IsReplyPending)
        {
            _afterReply.Enqueue(request);
            ChatNotice = T("{0} gets your message after this reply.", _host.ChatName);
        }
        else if (!added) StartReply(request);
        _ = SendFreeTurnsAsync();
    }

    /// <summary>Send what waited for the reply, one message at a time.</summary>
    private void SendWaiting()
    {
        if (!IsReplyPending && !_stopping && _afterReply.TryDequeue(out var next) && next.SessionId == Session?.Id) StartReply(next);
        else _ = SendFreeTurnsAsync();
    }

    private void OnSendFinished(bool success, string message)
    {
        if (success)
        {
            ReplyActivity = T("Waiting for the reply…");
            return;
        }
        IsReplyPending = false;
        ReplyActivity = "";
        _readLocalReply = _readCodexReply = false;
        if (_asking) ClearOffer();
        if (_host.UsesLocalVoice) _host.Voice.Announce(UserErrors.Explain(message));
        ShowError(message, 8_000);
    }

    private bool HasAnswer => ReplyText.Length > 0 || ReplyHtml.Length > 0;

    internal void OnResponseFinished(bool success, string message)
    {
        _awaitingSend = false;
        // Codex can ignore several messages with one call. Then the ones before get no reply either.
        var ignored = success && (_ignored || _droppedLast && _freeMicQuestion && ReplyText.Length == 0 && ReplyHtml.Length == 0 && SpokenText.Length == 0);
        // Only learn from an exchange sent through this overlay, never from restored history.
        if (success && !ignored && !_isReport && IsReplyPending && Session is { } session)
            _host.Preferences.Observe(session, PreferenceEvidence);
        IsReplyPending = false;
        ReplyActivity = "";
        var asked = _asking;
        _asking = false;
        // Other utterances may have waited for this reply. Send them after it is settled here.
        Dispatcher.UIThread.Post(SendWaiting);
        if (ignored) { FinishIgnored(); return; }
        if (!success && message != "Stopped")
        {
            // With an answer on the screen, the error only says that something may be missing. It must not look like the answer itself.
            if (HasAnswer)
            {
                SetStatus("");
                ChatNotice = T("The answer above may be incomplete. {0}", UserErrors.Explain(message));
                AutoHideRequested?.Invoke(8_000);
            }
            else ShowError(message, 8_000);
            return;
        }
        // The tools can be unavailable in this chat. The user still wanted proactive mode on.
        FinishAsking(asked, success);
        // Desktop playback can fail before the successful chat completion reaches the UI.
        if (success && StatusIsError && Status == _playbackError) return;
        SetStatus(success ? "" : T("Reply stopped"));
        if (!IsReading) AutoHideRequested?.Invoke(8_000);
    }

    private void OnReadingFinished(bool success, string message, int reply)
    {
        var alert = _speakingAlert;
        if (reply != _host.Voice.Reply && _host.Voice.IsPlaying)
        {
            // The next reply waited for this one and is read now.
            if (!success && !message.StartsWith("Stopped", StringComparison.Ordinal)) ShowError(message, 8_000);
            return;
        }
        if (!alert) KeepSpokenText = success && SpokenText.Length > 0;
        _speakingAlert = false;
        AwaitingVoice = false;
        IsReading = false;
        ReadingProgress = success ? 1 : ReadingProgress;
        // The hint is on screen anyway.
        if (!success && !alert && !message.StartsWith("Stopped", StringComparison.Ordinal) && message.Length > 0)
        {
            ShowError(message, 8_000);
            _playbackError = Status;
            return;
        }
        if (!IsReplyPending) AutoHideRequested?.Invoke(6_000);
    }

    /// <summary>Stop the reply being written and any voice reading it.</summary>
    [RelayCommand]
    private void Stop()
    {
        Log.Info("Stop requested for the current reply");
        StopPlayback(announce: true);
        _freeTurns.RemoveAll(t => t.Said != null);
        if (FollowUp is { } pending)
        {
            FollowUp = null;
            KeepAsDraft(pending);
        }
        else if (_afterReply.TryPeek(out var waiting)) KeepAsDraft(waiting);
        _afterReply.Clear();
        if (!IsReplyPending) return;
        // A stop can be a mistake. A report comes back by itself, and proactive mode asks again.
        _offerContinue = !_isReport && !_asking && HasAnswer;
        InterruptReply();
    }

    private void KeepAsDraft(ChatRequest pending)
    {
        if (_host.UsesDirectAudio) PendingAudio ??= pending.OggOpus;
        // The user may have typed something else meanwhile.
        if (pending.Text.Length > 0 && pending.Text != ComposerText) ComposerText = (ComposerText + " " + pending.Text).Trim();
        if (pending.Pictures.Count == 0 || HasAddedScreenshots(pending.SessionId)) return;
        _addedScreenshotTabId = pending.SessionId;
        _addedPictures.AddRange(pending.Pictures);
        AttachedCount = _addedPictures.Count;
        PendingPictures = _addedPictures.Select(DataUrl).ToList();
        _addedScreenshotTimer.Start();
    }

    private void InterruptReply()
    {
        if (_stopping) return;
        _stopping = true;
        ChatNotice = "";
        ReplyActivity = T("Stopping the previous reply…");
        SetStatus("");
        _host.Chat.RequestStopReply();
    }

    private void FinishInterruption()
    {
        _stopping = false;
        var request = FollowUp;
        FollowUp = null;
        if (request != null && request.SessionId == Session?.Id && (request.OggOpus == null || _host.UsesDirectAudio))
            StartReply(request);
        else
        {
            OnResponseFinished(false, "Stopped");
            if (_offerContinue && request == null && !IsReplyPending)
            {
                ChatNotice = T("You stopped this reply.");
                CanContinue = _continueStopped = true;
            }
        }
        _offerContinue = false;
        _ = SendFreeTurnsAsync();
    }

    private void NextReply()
    {
        _host.Voice.NextReply();
        // They were about the reply before.
        SpokenText = "";
        SpokenCharacters = null;
        KeepSpokenText = false;
    }

    /// <summary>The newest reply is not read. The rest of the ones before it still is.</summary>
    private void DropReply()
    {
        _readLocalReply = _readCodexReply = false;
        _host.Voice.DropReply();
        AwaitingVoice = false;
        IsReading = _host.Voice.IsPlaying;
    }

    private void StopPlayback(bool announce)
    {
        _readLocalReply = _readCodexReply = false;
        var wasReading = IsReading;
        _host.Voice.Stop();
        AwaitingVoice = false;
        if (wasReading) IsReading = false;
        if (announce) SetStatus(T("Reply stopped"));
    }

    // ------------------------------------------------------------------
    // Window chrome

    partial void OnIsLockedChanged(bool value) => _host.Store.Update(s => s.WindowLocked = value);
    partial void OnAutoHideChanged(bool value) => _host.Store.Update(s => s.AutoHide = value);

    [RelayCommand] private void OpenSettings() => SettingsRequested?.Invoke();
    [RelayCommand] private void Close() => CloseRequested?.Invoke();
    [RelayCommand] private void OpenLinkItem(ReplyLink link) => OpenLink(link);

    /// <summary>
    /// Fill the overlay with a sample conversation and touch nothing else (no agent, no
    /// shortcuts). Started with --demo, for working on the UI.
    /// </summary>
    public void LoadDemo()
    {
        IsConnected = true;
        ConnectionStatus = "Demo";
        Session = new ChatSession("demo-1", CodexAppServerBackend.Id);
        ConversationTitle = "Boss strategy and attack patterns";
        OnPropertyChanged(nameof(HasModelPicker));
        ModelLabel = "GPT-5 · Thinking";
        Prompt = "How do I beat this boss? It keeps one-shotting me in the second phase.";
        ReplyHtml = "<p>In phase two the boss telegraphs its <strong>one-shot slam</strong> by raising both arms for about a second.</p>"
            + "<ol><li><strong>Dodge late</strong>: roll <em>toward</em> the boss just as the arms come down.</li>"
            + "<li>Punish with two light attacks, then back off before the shockwave.</li>"
            + "<li>Keep the <code>Frost Resin</code> buff active; the slam deals fire damage.</li></ol>"
            + "<blockquote><p>Tip: the slam always follows the spinning sweep, so start watching for it then.</p></blockquote>"
            + "<pre data-language=\"text\"><code>Phase 2 loop: sweep → slam → 3s opening</code></pre>";
        Links.Add(new ReplyLink("Boss guide", "https://example.com/guide"));
        Links.Add(new ReplyLink("Frost Resin", "https://example.com/frost-resin"));
        AttachedCount = 1;
        IsReading = true;
        ReadingProgress = 0.42;
        SetStatus(T("Reply complete"));
    }

    public void OpenLink(ReplyLink link) => _host.Platform.Desktop.OpenUrl(link.Url);
}

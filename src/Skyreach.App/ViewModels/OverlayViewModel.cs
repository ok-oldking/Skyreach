using System.Globalization;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;
using Skyreach.Core.Phone;
using Skyreach.Core.Voice;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

public enum DictationPhase { Idle, Starting, Listening, Finishing, Cancelling }

/// <summary>
/// The overlay's state and the voice → screenshot → send → reply flow, ported from the
/// Python controller. Chat and voice events arrive on worker threads and are posted here.
/// </summary>
public sealed partial class OverlayViewModel : ObservableObject
{
    private const int MinVoiceSendCharacters = 2;
    private static readonly TimeSpan ShortHold = TimeSpan.FromMilliseconds(500);

    private readonly AppHost _host;
    private readonly DispatcherTimer _desktopTimer;

    // Dictation
    private string? _dictationTabId;
    private bool _dictationHeld;
    private bool _directAudio;
    private ChatRequest? _sendingVoice;
    // What was typed along with the recording on the screen. Null without a recording.
    private string? _typedWithAudio;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyPropertyChangedFor(nameof(HasRecording))]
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


    // Elevation warning
    private nint _elevatedWindow;
    private DateTime _elevatedSince;
    private readonly HashSet<nint> _elevationWarned = new();
    // The warning text while it is on screen, so it can be taken away when its window leaves the front.
    private string? _elevationMessage;

    public OverlayViewModel(AppHost host)
    {
        _host = host;
        foreach (var agent in UsageAgents) agent.UseReset = UseResetAsync;
        host.Platform.Audio.SelectedDevice = host.Settings.AudioChoices.PcOutput;
        MainQuota = new(host);
        host.Guide.Changed += _ => RefreshGuideCard();
        host.Guide.Notice += message =>
        {
            var notice = T(message);
            if (!ChatNotice.Contains(notice)) ChatNotice = (ChatNotice + " " + notice).Trim();
        };
        PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AgentModelLabel)) OnPropertyChanged(nameof(ChatHeading)); };
        SendCommand.CanExecuteChanged += (_, _) => OnPropertyChanged(nameof(SendTip));
        MicPanel.View = this;
        MicPanel.RoutingChanged += ShowAudio;
        MicPanel.Ending += () =>
        {
            if (FreeMicOn)
            {
                _suspendSavedMic = true;
                foreach (var turn in _freeTurns)
                    if (turn.Said is { } speech) KeepSpeech(speech.Text, speech.OggOpus);
                if (_freeOptions?.Cable is { Active: false, AudioStalled: true })
                    _ = KeepInterruptedSpeechAsync();
                StopFreeMic();
            }
            if (Dictation == DictationPhase.Listening)
            {
                // A lost uplink must not send a partial question or discard the captured draft.
                _sendOnFinish = false;
                FinishDictation(keepShortRecording: true);
            }
            else if (Dictation == DictationPhase.Starting) CancelTalking();
        };
        WireFeedback();
        IdleTime = host.Platform.Desktop.IdleTime;
        Snapshots = new SpeechSnapshots(new AutoCamera(this));
        Control = new AppControl(host, this);
        Lines = new ConversationLedger();
        Past = new ConversationHistory(Lines, () => host.Agents);
        _desktopTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _desktopTimer.Tick += (_, _) =>
        {
            CheckElevatedForeground();
            ReducedMotion = host.Platform.Desktop.ReducedMotion;
            TickTasks();
            KeepRingsFresh(DateTime.UtcNow);
            TickStatistics(DateTime.UtcNow);
            MicPanel.Recover();
            if (IsExpanded) _ = MicPanel.CheckInputAsync();
            PollDevices();
            Control.RunWaiting();
            TickSchedules();
            TickSession(DateTime.UtcNow);
        };
        _isLocked = host.Settings.WindowLocked;
        _autoHide = host.Settings.AutoHide;
        _keepExpanded = host.Settings.KeepExpanded;
        ConversationTitle = T("New conversation");
        ModelLabel = T("Model");
        WireChat(host.Chat);
        WireAgentTasks();
        ShowMainAgent();
        host.ChatIsBusy = () => ChatIsBusy;
        host.ChatChanging += OnChatChanging;
        host.ChatToOpen = ChatToOpen;
        host.ChatChanged += OnChatChanged;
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
            _log.Save(DateTime.UtcNow);
        };
        host.Platform.Hotkeys.Pressed += action =>
        {
            // The log counts from the key itself, also when the app is busy.
            var down = System.Diagnostics.Stopwatch.GetTimestamp();
            Dispatcher.UIThread.Post(() => OnHotkeyPressed(action, down));
        };
        host.Platform.Hotkeys.Released += action => Dispatcher.UIThread.Post(() => OnHotkeyReleased(action));
        Instance.LanguageChanged += () => Dispatcher.UIThread.Post(RefreshLocalizedText);
        host.Store.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (!_host.UsesDirectAudio) PendingAudio = null;
            SyncFreeMic();
            MicPanel.Refresh();
            OnPropertyChanged(nameof(FreeMicTip));
            UpdateProactiveState();
            OnPropertyChanged(nameof(PetPath));
            OnPropertyChanged(nameof(PetIdleMode));
            OnPropertyChanged(nameof(PetIdleSeconds));
            OnPropertyChanged(nameof(ComposerHint));
            ShowMicMode();
            OnPropertyChanged(nameof(AutoScreenshots));
            OnPropertyChanged(nameof(AutoScreenshotsTip));
            ShowReadAloud();
            if (IsLocked != Settings.WindowLocked) IsLocked = Settings.WindowLocked;
            if (AutoHide != Settings.AutoHide) AutoHide = Settings.AutoHide;
            if (KeepExpanded != Settings.KeepExpanded) KeepExpanded = Settings.KeepExpanded;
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
    [NotifyPropertyChangedFor(nameof(BoxIsEmpty), nameof(ShowsSpeechInBox), nameof(DictatesBesideDraft), nameof(ShowRecordingRow))]
    private string _composerText = "";
    private bool _uneditedDictation;
    partial void OnComposerTextChanged(string value) => _uneditedDictation = false;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowStatus), nameof(ShowRecordingNote), nameof(ShowRecordingRow))] private string _status = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowStatus))] private bool _statusIsError;
    /// <summary>The error in the words of the app that sent it.</summary>
    [ObservableProperty] private string? _statusDetails;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ConnectionLabel), nameof(ShowStatus))] private bool _isConnected;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowStatus))] private string _connectionStatus = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasConversation), nameof(ShowPromptBubble), nameof(ShowPromptReport), nameof(DisplayPrompt), nameof(SubtitlePrompt))]
    private string _prompt = "";
    /// <summary>Skyreach wrote the question on the screen itself, to bring back the result of a task.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowPromptBubble), nameof(ShowPromptReport), nameof(SubtitlePrompt))]
    private bool _promptIsReport;
    // Local captions are presentation only, unless the agent wrote no transcript.
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(DisplayPrompt), nameof(SubtitlePrompt))] private string? _localCaption;
    /// <summary>One line for what the reply does now. The message box already tells about a recording, so nothing is said twice.</summary>
    public string Activity => ShowsBackground ? T("Still working in the background. You can go on talking.") : IsDictating || !IsReplyPending ? "" : _searchCard != null ? "" : _searches.Count > 0 && !_delegatedSearch ? T("Looking up information…") : IsReading && ReplyActivity == T("Waiting for the reply…") ? T("Reading aloud. The rest is still being written…") : ReplyActivity;
    public string DisplayPrompt => LocalCaption ?? Prompt;

    [ObservableProperty] private string? _originalPrompt;
    [ObservableProperty] private bool _promptIsVoice;
    private string? _voiceId;
    private bool _restoredCorrection;
    private ChatMessage CurrentQuestion() => new(PromptIsReport ? ChatMessage.ReportRole : "user", DisplayPrompt)
    {
        Attachments = PromptAttachments, Task = PromptTask, OriginalText = OriginalPrompt, WasCorrected = _restoredCorrection, IsVoice = !PromptIsReport && PromptIsVoice
    };
    /// <summary>The small view has no room for the card of a report, so its text says who wrote it.</summary>
    public string SubtitlePrompt => PromptIsReport ? T("Skyreach task notification") + "\n" + Prompt : DisplayPrompt.Length > 0 ? DisplayPrompt : Attachment.Names(PromptAttachments);
    partial void OnPromptChanged(string value)
    {
        LocalCaption = OriginalPrompt = null;
        _restoredCorrection = false;
        _voiceId = null;
        PromptIsVoice = false;
    }
    private CancellationTokenSource? _captions;
    /// <summary>What the user pasted into <see cref="Prompt"/>.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasConversation), nameof(ShowPromptBubble), nameof(SubtitlePrompt))] private IReadOnlyList<Attachment> _promptAttachments = [];
    /// <summary>The task that the report on the screen is about.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsApprovalReply), nameof(Caption))] private TaskReport? _promptTask;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Caption), nameof(HasReplyText))] private string _replyText = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Caption), nameof(HasReplyText))] private string _spokenText = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowChatNotice))] private string _chatNotice = "";
    /// <summary>
    /// The small view's text. While a voice reads, only the words heard so far. They stay until the next reply,
    /// so the text does not change under the reader when the voice ends.
    /// </summary>
    public bool IsApprovalReply => PromptTask is { CommandPrompt: not null } or { IsPrompt: true };
    public string Caption => IsApprovalReply ? RawCaption : ProductName.Assistant(RawCaption);
    private string RawCaption =>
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
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsBusy), nameof(Activity), nameof(ShowsBackground))] private bool _isReplyPending;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsBusy), nameof(Caption), nameof(HasReplyText), nameof(Activity))] private bool _isReading;
    [ObservableProperty] private double _readingProgress;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyPropertyChangedFor(nameof(IsListening), nameof(IsDictating), nameof(ComposerHint), nameof(ShowComposer), nameof(FitsText), nameof(Activity), nameof(ShowsBackground), nameof(ShowFreeMicStatus), nameof(ShowStatus), nameof(ShowsSpeechInBox), nameof(DictatesBesideDraft), nameof(ShowRecordingNote), nameof(ShowRecordingRow))]
    private DictationPhase _dictation;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(AgentModelLabel))] private string _modelLabel = "";
    /// <summary>Who answers, for the button that changes it.</summary>
    public string ChatHeading => ProductName.Current == ProductName.Default ? AgentModelLabel : $"{ProductName.Current} · {AgentModelLabel}";
    public string AgentModelLabel => SingleAgent ? (ModelLabel.Length > 0 ? ModelLabel : T("Model"))
        : ModelLabel.Length == 0 || ModelLabel == T("Model") ? AgentName : $"{AgentName} · {ModelLabel}";
    [ObservableProperty] private string _conversationTitle = "";
    [ObservableProperty] private ModelPickerState _modelState = ModelPickerState.Empty;
    [ObservableProperty] private string _modelLoadError = "";
    [ObservableProperty] private bool _isLocked;
    [ObservableProperty] private bool _autoHide;
    [ObservableProperty] private bool _keepExpanded;
    [ObservableProperty] private string _petState = "idle";
    // The overlay has three views, chosen by where the mouse is (see OverlayWindow):
    // only the pet; the small view (a few subtitle rows of the reply); the full view
    // (header, whole conversation and composer).
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsSmallView), nameof(ShowComposer), nameof(FitsText), nameof(ShowStatus), nameof(ShowRecordingNote), nameof(ShowRecordingRow))] private bool _isExpanded;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsSmallView), nameof(FitsText), nameof(ShowStatus))] private bool _isContentVisible = true;
    [ObservableProperty] private double _replyMaxHeight = double.PositiveInfinity;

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
    public bool NeedsAttention => HasPinnedPrompt || WatchAlert.Length > 0 || DateTime.UtcNow < _announceUntil || IsBusy || UserIsTalking || StatusIsError || !IsConnected;
    public string PetPath => Settings.PetPath;
    public string PetIdleMode => Settings.PetIdleMode;
    public int PetIdleSeconds => Settings.PetIdleSeconds;

    public bool IsBusy => IsReplyPending || IsReading;
    public bool IsListening => Dictation == DictationPhase.Listening;
    public bool IsDictating => Dictation != DictationPhase.Idle;
    private bool HasPrompt => Prompt.Length > 0 || PromptAttachments.Count > 0;
    public bool HasConversation => HasPrompt || ReplyText.Length > 0 || History.Count > 0;
    /// <summary>The latest prompt shows as a bubble above its reply, like the earlier ones.</summary>
    public bool ShowPromptBubble => HasPrompt && !PromptIsReport;
    public bool ShowPromptReport => Prompt.Length > 0 && PromptIsReport;
    public bool HasReplyText => Caption.Length > 0;
    public string ConnectionLabel => IsConnected ? T("Connected") : T("Offline");

    public string ComposerHint => Dictation switch
    {
        DictationPhase.Starting => T("Starting the microphone…"),
        DictationPhase.Listening when _directAudio => T("Recording… release to send audio"),
        DictationPhase.Listening => T("Listening… release to send"),
        DictationPhase.Finishing when _directAudio => T("Preparing audio…"),
        DictationPhase.Finishing => T("Transcribing…"),
        DictationPhase.Cancelling => T("Cancelling…"),
        _ when SpeakFreely => T("Ask anything · just speak"),
        // The button beside it names the key.
        _ => T("Ask anything"),
    };

    /// <summary>Show the overlay (auto-hide mode); the view decides how.</summary>
    public event Action? RevealRequested;
    /// <summary>Hide after the given delay when nothing is happening.</summary>
    public event Action<int>? AutoHideRequested;
    public event Action? SettingsRequested;
    internal event Action<string>? ViewFileRequested;
    /// <summary>The close button: the app hides or quits, asking first unless told not to.</summary>
    public event Action? CloseRequested;
    /// <summary>Return keyboard focus to the app the user was in (the game).</summary>
    public event Action? RestoreFocusRequested;

    /// <summary>The agent, the shortcuts and free mic may work. Before the first setup, nothing does.</summary>
    internal bool HasStarted { get; private set; }

    public void Start()
    {
        _host.Platform.Hotkeys.SetBindings(_host.HotkeyBindings());
        _host.Platform.Hotkeys.Start();
        HasStarted = true;
        _host.Chat.Start();
        _host.Agents.Start();
        _ = Task.Run(PastedContent.DeleteOld);
        // What was left open when Skyreach closed is the first thing to know.
        RefreshTasks();
        _desktopTimer.Start();
        if (_host.UsesLocalVoice) _host.Voice.Preload();
        _host.PreloadSpeech();
        MicPanel.Restore();
        StartSavedFreeMic();
        _host.Phones?.Apply();
        SetStatus(T($"Connecting to {_host.ChatName}…"));
    }

    private void RefreshLocalizedText()
    {
        if (Session?.Title == null && !HasConversation) ConversationTitle = Retranslate(ConversationTitle);
        ModelLabel = Retranslate(ModelLabel);
        Status = _shownError is { } error && UserErrors.IsLimit(error.Message) ? Explain(error.Message, error.Agent) : Retranslate(Status);
        ConnectionStatus = Retranslate(ConnectionStatus);
        ReplyActivity = Retranslate(ReplyActivity);
        ChatNotice = Retranslate(ChatNotice);
        OnPropertyChanged(nameof(SubtitlePrompt));
        RefreshSending();
        OnPropertyChanged(nameof(AutoScreenshotsTip));
        MicPanel.Refresh();
        OnPropertyChanged(nameof(PlaybackLabel));
        OnPropertyChanged(nameof(AudioStatus));
        ShowReadAloud();
        ShowMicMode();
        OnPropertyChanged(nameof(ComposerHint));
        OnPropertyChanged(nameof(ConnectionLabel));
        OnPropertyChanged(nameof(AgentModelLabel));
        OnPropertyChanged(nameof(ModelMenuLabel));
        OnPropertyChanged(nameof(ModelMenuTip));
        OnPropertyChanged(nameof(Caption));
        RefreshGuideCard();
        OnPropertyChanged(nameof(FreeMicTip));
        RefreshUsageTexts();
        if (Tasks.Count > 0) RefreshTasks();
    }

    private void SetStatus(string message, bool error = false)
    {
        Status = message;
        StatusDetails = null;
        _shownError = null;
        StatusIsError = error;
        EndStatusLater();
        UpdatePet();
    }

    // For another language.
    private (string Message, string Agent)? _shownError;

    /// <param name="explain">False for a text that names a task, whose title can look like an error.</param>
    /// <param name="agent">The name of the agent that the error comes from. The voice and a task can use another one than the chat.</param>
    internal void ShowError(string message, int hideAfterMs = 5_000, string agent = "", bool explain = true)
    {
        RevealRequested?.Invoke();
        SetStatus(explain ? Explain(message, agent) : message, error: true);
        if (explain) _shownError = (message, agent);
        // The original words, for looking it up.
        StatusDetails = Status == message || T(message) != message ? null : message;
        AutoHideRequested?.Invoke(hideAfterMs);
    }

    public bool CanAutoHide => !KeepExpanded && !Watching && !SpeakFreely && AudioOwner?.FreeMicOn != true && _freeMicMissing == null && !IsBusy && !IsDictating && !StatusIsError;

    private void UpdatePet()
    {
        PetState = StatusIsError ? "failed"
            : FreeMicHearing || PhoneHearsUser || Dictation is DictationPhase.Listening or DictationPhase.Starting ? "waiting"
            : IsReading ? "review"
            : IsReplyPending || Dictation == DictationPhase.Finishing ? "running"
            : "idle";
    }

    partial void OnIsReplyPendingChanged(bool value)
    {
        if (!value) EndSearch();
        if (value) InterruptObservation();
        PauseCountdowns();
        OnPropertyChanged(nameof(CanNavigate));
        UpdatePet();
    }
    partial void OnIsReadingChanged(bool value)
    {
        PauseCountdowns();
        UpdatePet();
    }
    partial void OnDictationChanged(DictationPhase value)
    {
        foreach (var phone in _connectedPhones) phone.FollowPc(value);
        RefreshScene();
        OnPropertyChanged(nameof(CanUseMic));
        HoldPlayback();
        PauseCountdowns();
        if (value != DictationPhase.Idle) InterruptObservation();
        OnPropertyChanged(nameof(CanNavigate));
        UpdatePet();
        SyncFreeMic();
        SyncRecording();
        if (value == DictationPhase.Idle) _ = SendFreeTurnsAsync();
    }

    // ------------------------------------------------------------------
    // Chat events

    /// <summary>Like Post, but what comes from a chat that was replaced meanwhile is no longer news.</summary>
    private void PostFrom(ILocalChatBackend chat, Action action) => Dispatcher.UIThread.Post(() =>
    {
        if (chat == _host.Chat) action();
    });

    private void WireChat(ILocalChatBackend chat)
    {
        void Post(Action action) => PostFrom(chat, action);
        chat.StatusChanged += message => Post(() =>
        {
            ConnectionStatus = T(message);
            if (!IsBusy && !IsDictating && (Status.Length == 0 || !StatusIsError)) SetStatus(T(message));
        });
        chat.ConnectionChanged += connected => Post(() => IsConnected = connected);
        chat.SessionChanged += session => Post(() => OnChatSessionChanged(session));
        // For a chat that already exists, this comes after its session.
        chat.ChatOpened += id => Post(() => OnChatNamed(id));
        if (chat is IApiUsageSource api)
            api.UsageReported += (id, usage, key) => Post(() =>
            {
                if (ReferenceEquals(_host.Chat, chat)) ReportUsage(id, usage, key);
            });
        else if (chat is IContextCompactionSource source)
            source.ContextCompacted += id => Post(() =>
            {
                if (!_compacting && id == _chatId) Lines.Compact(_host.Provider.App, id);
            });
        chat.RecentChatsLoaded += (id, chats, error) => Post(() =>
        {
            if (id != Session?.Id) return;
            if (chats.FirstOrDefault(c => c.IsCurrent) is { } current)
                ConversationTitle = current.Title;
            RecentChatsLoaded?.Invoke(chats, error);
        });
        chat.ConversationTitleChanged += (id, title) => Post(() =>
        {
            if (id == Session?.Id && !string.IsNullOrWhiteSpace(title)) ConversationTitle = title;
        });
        chat.OpeningFailed += message => Post(() =>
        {
            OnMoveFailed();
            ShowError(message, agent: AgentName);
        });
        chat.SendFinished += (success, text, message) => Post(async () =>
        {
            var voice = _sendingVoice;
            _sendingVoice = null;
            AwaitingSend = false;
            if (!success && await SwitchForQuotaAsync(_handingOver, message)) return;
            if (!success && RetryInNewSession(_handingOver, message)) return;
            if (success) NoteDelivery(_handingOver);
            if (success && !_stopping) OnHandoverDelivered();
            if (AgentReport.Visible(text) != text)
            {
                TryReportLater(ReportRetry);
                text = ""; // Not something to edit and send again.
            }
            if (_stopping)
            {
                if (!success) FinishInterruption();
                return;
            }
            if (!success && _handingOver?.Origin != null)
            {
                // Nothing of a phone goes into the draft of this PC.
                LosePhoneMessage(_handingOver);
                (voice, text) = (null, "");
            }
            if (!success && voice != null && voice.SessionId == Session?.Id && _host.UsesDirectAudio && !InSetupTest)
                PendingAudio ??= voice.OggOpus;
            if (!success && ComposerText.Length == 0 && !(InSetupTest && _handingOver?.FreeMic == true)) ComposerText = text;
            if (!success && _handingOver is { } unsent) ReturnAttachments(unsent.Attachments);
            var accepted = success ? _handingOver : null;
            _handingOver = null;
            OnSendFinished(success, message);
            if (accepted != null && !_alreadyAccepted) MessageAccepted?.Invoke(accepted);
            SendWaiting();
        });
        WireFeatures(chat);
        if (chat is CodexAppServerBackend codex)
            codex.WebSearch += (id, started) => Post(() => SearchChanged(id, started, DateTime.UtcNow));
        chat.ResponseChanged += (activity, text) =>
        {
            var early = chat is IInterimReplyChat { ShowsEarlyMessage: true };
            Post(() =>
            {
                if (_stopping || _ignored) return;
                ReplyActivity = T(activity);
                if (text.Length > 0) AwaitVoice();
                if (text.Length > 0 || ReplyText.Length == 0) ReplyText = text;
                if (text.Length > 0) NoteReply(early);
            });
        };
        chat.LocalVoiceUpdated += (text, final) => Post(() =>
        {
            text = ProductName.Assistant(text);
            if (!_stopping && !_ignored) PhoneReply?.Invoke(text, final);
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
        chat.ResponseFinished += (success, message) => Post(async () =>
        {
            if (_stopping) { FinishInterruption(completed: success); return; }
            if (!success && await SwitchForQuotaAsync(_lastRequest, message, accepted: true)) return;
            if (!success && LeaveBrokenSession(message)) return;
            if (_readLocalReply || _readCodexReply)
            {
                if (!success) DropReply();
                _readLocalReply = _readCodexReply = false;
            }
            // Nobody stopped it here, so it can have been stopped in another app.
            if (!success && IsReplyPending) KeepInterrupted(message == "Stopped" ? ReplyEnd.Unknown : ReplyEnd.Failed);
            OnResponseFinished(success, message);
        });
        if (chat is not IModelPicker picker) return;
        picker.ModelStateChanged += (tabId, state) => Post(() => OnModelStateChanged(tabId, state));
        picker.ModelSelected += (success, message) => Post(() =>
        {
            if (success) return;
            if (ModelState.Models.Count == 0) ModelLoadError = message;
            if (_quietModels) _quietModels = false;
            else ShowError(message, agent: AgentName);
        });
    }

    private void WireVoice()
    {
        static void Post(Action action) => Dispatcher.UIThread.Post(action);
        _recordingTimer.Tick += (_, _) => ShowRecording();
        _host.Dictation.Started += (success, message) => Post(() => OnDictationStarted(success, message));
        _host.Dictation.Finished += result => Post(() => OnDictationFinished(result));
        _host.Voice.Started += _ => Post(() =>
        {
            _playbackStarts++;
            if (!_host.Voice.IsPlaying) return;
            _lastActivity = DateTime.UtcNow;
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
            NoteReading(text, fraction);
            // The subtitles belong to the newest reply. The rest of an earlier one is only heard.
            if (!IsReading || reply != _host.Voice.Reply) return;
            if (!_speakingAlert)
            {
                // Keep the length, so the position still fits.
                SpokenText = text.Replace('\n', ' ').Replace('\r', ' ');
                SpokenCharacters = fraction >= LocalVoice.AlmostRead ? text.Length : (int)Math.Round(fraction * text.Length);
                AwaitingVoice = false;
            }
            ReadingProgress = fraction;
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
        if (TakeOver(session)) return;
        ResetLength();
        EndScheduledRun("The chat was closed before the reply ended.", certain: false);
        OnChatLeft();
        CancelCaptions();
        // Watching follows the window, not the chat, so it stays on.
        ClearAlert();
        ClosePanels();
        Session = session;
        ModelLoadError = "";
        OnPropertyChanged(nameof(HasModelPicker));
        if (session is null)
        {
            StopPlayback(announce: false);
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
        _sessionAnswers = session.History is { Count: > 0 };
        if (session.History is { Count: > 0 } messages)
        {
            ShowMessages(messages);
            _ = RestoreCaptionsAsync(messages, CaptionToken);
        }
        else RestoreConversation(session);
        RestoreResults();
    }

    private void ShowMessages(IReadOnlyList<ChatMessage> messages)
    {
        messages = CompactRestoredReportReplies(messages);
        var end = messages.Count;
        if (messages[end - 1].IsReply)
        {
            var reply = messages[--end];
            ReplyText = reply.Text;
            ReplyHtml = reply.Html;
        }
        if (end > 0 && messages[end - 1] is { IsReply: false, IsDivider: false })
        {
            var question = messages[--end];
            Prompt = question.Text;
            OriginalPrompt = question.OriginalText;
            _restoredCorrection = question.WasCorrected;
            PromptIsReport = question.IsReport;
            PromptIsVoice = question.IsVoice;
            PromptTask = question.Task;
            PromptAttachments = question.Attachments;
        }
        Desk?.RestoreExchange(messages.ElementAtOrDefault(end) is { IsReply: false } prompt ? prompt : null,
            messages[^1].IsReply ? messages[^1] : null);
        foreach (var message in messages.Take(end)) History.Add(message);
        OnPropertyChanged(nameof(HasConversation));
        HistoryChanged?.Invoke();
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
        var text = await (Transcriber ?? _host.CaptionAsync)(caption, cancel);
        if (cancel.IsCancellationRequested || string.IsNullOrWhiteSpace(text)) return;
        // Restored results only move a message further down. The next send may already have
        // archived this bubble. Never overwrite a transcript returned by Codex.
        var at = Enumerable.Range(0, History.Count).FirstOrDefault(i => ReferenceEquals(History[i].PendingCaption, caption), -1);
        if (at < 0) at = Enumerable.Range(0, History.Count).FirstOrDefault(i => i >= index && History[i] is { IsUser: true, PendingCaption: null }, -1);
        if (at >= 0)
        {
            if (History[at].Text == placeholder) History[at] = History[at] with { Text = text, PendingCaption = null };
        }
        else if (Prompt == placeholder) LocalCaption = text;
    }

    /// <summary>Replaces the speech recognition in tests.</summary>
    internal Func<VoiceCaption, CancellationToken, Task<string?>>? Transcriber { get; set; }

    public event Action<IReadOnlyList<RecentChat>, string>? RecentChatsLoaded;
    public void RefreshRecentChats()
    {
        if (Session is { } session) _host.Chat.RequestRecentChats(session.Id);
    }

    public void OpenRecentChat(RecentChat chat)
    {
        if (Session is not { } session || !CanNavigate) return;
        LeaveConversation();
        _host.RefreshChatSettings();
        _host.Chat.OpenRecentChat(session.Id, chat);
    }

    private void OnModelStateChanged(string tabId, ModelPickerState state)
    {
        if (Session is not { } session || tabId != session.Id) return;
        ModelLoadError = state.LoadError;
        ModelState = state;
        var selected = state.Selected;
        // The name of the model only comes with the list of them.
        if (state.Models.Count > 0 || _quietModels || state.LoadError.Length > 0) _quietModels = false;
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
        foreach (var lost in _afterReply.Append(FollowUp)) LosePhoneMessage(lost);
        LeaveInterrupted();
        ShowLine(null);
        _lastRequest = null;
        _stopping = AwaitingSend = _ignored = false;
        _afterReply.Clear();
        _steeredFrom = null;
        _humanWords = null;
        FollowUp = null;
        PendingAudio = null;
        _sendingVoice = null;
        _typedWithAudio = null;
        OpenTask = null;
        if (_lastOpened is { } last) _lastOpened = last with { Report = null };
        History.Clear();
        Prompt = "";
        PromptIsReport = false;
        PromptTask = null;
        PromptAttachments = [];
        _handingOver = null;
        ChatNotice = SpokenText = "";
        CanContinue = false;
        ReplyText = "";
        ReplyHtml = "";
        NoteReply(early: false);
        ReplyActivity = "";
        IsReplyPending = false;
        Links.Clear();
        OnPropertyChanged(nameof(HasConversation));
        OnPropertyChanged(nameof(ShowPromptBubble));
        HistoryChanged?.Invoke();
    }

    /// <summary>The user goes somewhere else, so nothing of the conversation on the screen comes along.</summary>
    private void LeaveConversation()
    {
        _handover = null;
        _moving = false;
        SavedConversation.DropPending();
        // Nothing would come to replace what is left from a session that is gone.
        if (Session == null) ClearConversation();
    }

    /// <summary>Start fresh: an empty conversation that knows nothing of this one.</summary>
    [RelayCommand]
    private void NewChat()
    {
        LeaveConversation();
        _host.RefreshChatSettings();
        _host.Chat.OpenChat(_host.Chat.ProviderId);
    }

    /// <summary>The conversation was replaced or a user message was shown. Resume following the end.</summary>
    public event Action? HistoryChanged;

    /// <summary>Keep the finished exchange visible above the next one.</summary>
    /// <param name="joined">The next message joined the same reply, so an early message on the screen is not its answer.</param>
    private void ArchiveCurrentExchange(bool joined = false)
    {
        var question = HasPrompt ? CurrentQuestion() : null;
        var reply = HasAnswer && !(joined && _replyIsEarly) ? new ChatMessage("assistant", ReplyText, ReplyHtml) { IsApproval = IsApprovalReply } : null;
        Desk?.Archive(question, reply);
        if (question != null) History.Add(question);
        if (reply != null) History.Add(reply);
        OnPropertyChanged(nameof(ShowPromptBubble));
    }

    // ------------------------------------------------------------------
    // Screenshots

    /// <summary>Native handles of Skyreach's own windows, set by the views.</summary>
    public Func<IReadOnlySet<nint>> OwnWindows { get; set; } = () => new HashSet<nint>();

    // ------------------------------------------------------------------
    // Hotkeys

    internal void OnHotkeyPressed(HotkeyAction action, long? down = null)
    {
        switch (action)
        {
            // Until its microphone page, the setup wizard hides what would be recorded and sent.
            case HotkeyAction.HoldToTalk: if (!InSetup || InSetupTest) BeginTalk(down: down); break;
            case HotkeyAction.ToggleFreeMic: ToggleFreeMic(); break;
        }
    }

    private void OnHotkeyReleased(HotkeyAction action)
    {
        if (_holding && action is HotkeyAction.HoldToTalk) EndTalk("send");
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
            ? T("\"{0}\" runs as administrator, so Skyreach cannot see your shortcuts there. Run Skyreach as administrator too.", title)
            : T("The app in front runs as administrator, so Skyreach cannot see your shortcuts there. Run Skyreach as administrator too.");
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

    private void StartDictation(TimeSpan initialHeld = default)
    {
        if (!PcAudio || FreeMicOn || !CanUseMic) return;
        if (Dictation == DictationPhase.Idle) _dictationHeard = HeardNow();
        _sendOnFinish = _dictationHeld = true;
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
        _dictationApproval = BeginApprovalSpeech();
        _dictationTabId = tab.Id;
        _startingMicrophone = false;
        Dictation = DictationPhase.Starting;
        // With automatic screenshots on, the pictures start with the key, which is when the user begins to speak.
        _dictationUtterance = BeginSnapshots();
        SetStatus("");

        _startingMicrophone = true;
        _host.Dictation.Start(_directAudio ? null : Settings.SttModel, _host.RecordingInput);
    }

    private void FinishDictation(bool keepShortRecording = false)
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
        if (!keepShortRecording && DateTime.UtcNow - _pressedAt < ShortHold)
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
        _recordingNote = message;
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

    private ApprovalSpeech _dictationApproval;

    private async void OnDictationFinished(DictationResult result)
    {
        if (_dictationTabId == null) return;
        var remote = _remoteTalk;
        _remoteTalk = null;
        var (success, message, text, audio) = result;
        var approval = _dictationApproval;
        var final = success && _sendOnFinish && Dictation == DictationPhase.Finishing && audio != null
            ? await InputTranscriptAsync(audio) : text;
        if (_dictationTabId == null) return;
        var wasCancelled = Dictation == DictationPhase.Cancelling || _dictationTabId != Session?.Id;
        var finalInput = Dictation == DictationPhase.Finishing && !wasCancelled && _sendOnFinish;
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
            StartDictation(heldFor);
            return;
        }
        if (finalInput && TrySpokenDecision(approval, final)) return;
        if (!wasCancelled && remote != null)
        {
            if (_sendOnFinish) SendFromPhone(new PhoneOrigin(remote.Device, null, "voice"), text, audio, heard, transcript: final);
            else remote.KeepDraft(text, audio);
            return;
        }
        if (audio != null)
        {
            if (wasCancelled || !_host.UsesDirectAudio) SetStatus(T("Dictation cancelled"));
            else if (_sendOnFinish) _ = SendAsync("", fromDictation: true, audio: audio, heard: heard, snapshots: snapshots, transcript: final);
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
            SetDictatedText(recognized, _sendOnFinish);
            SetStatus(recognized.Length > 0 ? T(message) : T("Nothing was heard"));
        }

        if (_sendOnFinish && !wasCancelled && effectiveLength >= MinVoiceSendCharacters)
            _ = SendAsync(recognized, fromDictation: true, heard: heard, snapshots: snapshots);
        else AutoHideRequested?.Invoke(6_000);
    }

    internal void SetDictatedText(string text, bool sendOnFinish)
    {
        ComposerText = text;
        _spokenDraft = _uneditedDictation = !sendOnFinish;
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
    // Sending and replies

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task Send()
    {
        _sendsDraft = true;
        RefreshSending();
        try { await SendAsync(ComposerText, fromDictation: false, audio: PendingAudio); }
        finally
        {
            _sendsDraft = false;
            RefreshSending();
        }
        RestoreFocusRequested?.Invoke();
    }

    public string SendTip => Session == null ? T("Wait for the chat to be ready")
        : FollowUp != null ? T("Finish the follow-up first.")
        : IsDictating ? T("Finish recording before sending.")
        : IsSending && (_sendsDraft || !CanSend()) ? _taskOnItsWay.Length > 0 ? _taskOnItsWay : T("Sending…")
        : CanSend() ? T("Send") : T("Enter a message or attach a file to send.");

    private bool CanSend() => Session is not null && FollowUp == null && !IsDictating
        && (HasRecording || HasAttachments || !_attaching.IsCompleted || !string.IsNullOrWhiteSpace(ComposerText));

    private async Task SendAsync(string text, bool fromDictation, byte[]? audio = null,
        bool freeMic = false, bool keepDraft = false, string? heard = null, string? snapshots = null, string? transcript = null,
        DateTimeOffset? submitted = null)
    {
        text = text.Trim();
        var stamp = Submission(text, fromDictation || audio != null || _uneditedDictation, freeMic, submitted);
        if (Session is not { } tab) { ShowError("Wait for the chat to be ready"); return; }
        // What was pasted goes along with speech from the open microphone too. Only the words in the box stay.
        var attach = !keepDraft || freeMic;
        if (attach) await _attaching;
        if (text.Length == 0 && audio == null && (keepDraft || !HasAttachments)) return;

        if (Session != tab || FollowUp != null) return;
        if (!fromDictation && audio == null && !HasAttachments &&
            (text == "/authorize-test" || text.StartsWith("/authorize-test ", StringComparison.Ordinal)))
        {
            SetStatus(_host.Agents.AuthorizeTest(tab.Id, OpenTask?.Id, text["/authorize-test".Length..].Trim()));
            ComposerText = "";
            return;
        }
        if (!fromDictation && audio == null && !HasAttachments && _host.Agents.AnswerCommand(text) is { } decision)
        {
            ComposerText = "";
            SetStatus(decision);
            return;
        }
        Log.Info($"Send requested tab={tab.Id} characters={text.Length}");
        if (audio != null && !_host.UsesDirectAudio) return;
        if (attach && !AttachmentsAreThere())
        {
            if (freeMic) KeepSpeech(text, audio);
            else PendingAudio ??= audio;
            return;
        }
        var attachments = attach ? TakeAttachments() : [];
        var request = new ChatRequest(tab.Id, text, attachments.Select(a => a.Picture).OfType<byte[]>().ToList(), audio, freeMic)
        {
            Stamp = stamp,
            Heard = heard, Snapshots = snapshots, Transcript = transcript, Attachments = attachments
        };
        if (!fromDictation) PendingAudio = null;
        if (!keepDraft && (!fromDictation || audio == null)) ComposerText = "";
        // Speech does not cut off a reply. What is left of it is read before the next one.
        if (!fromDictation || (keepDraft && !freeMic)) StopPlayback(announce: false);
        if (HandleGuideEdit(request)) return;
        if (IsReplyPending && fromDictation && !_stopping)
        {
            await SteerAsync(request);
            return;
        }
        if (IsReplyPending)
        {
            // Ending the process of the reply would also end what runs in the background.
            if (!_stopping && _host.Chat is IBackgroundWorkChat { WorksInBackground: true } chat)
            {
                if (chat.TryInterruptReply())
                {
                    FollowUp = request;
                    InterruptReply(interrupted: true);
                }
                else SendAfterReply(request);
                return;
            }
            FollowUp = request;
            InterruptReply();
            return;
        }
        StartReply(request);
    }

    // Only the two human input paths opt in. Reports, recovery, scheduled work and internal commands stay untouched.
    private static MessageStamp? Submission(string text, bool voice, bool freeMic, DateTimeOffset? submitted = null) =>
        text.StartsWith('/') ? null : new(submitted ?? DateTimeOffset.Now,
            freeMic ? MessageInput.Mic : voice ? MessageInput.Voice : MessageInput.Typed);

    /// <summary>How many messages of the user the chat has got, never reports or what Skyreach sends itself.</summary>
    internal int UserMessages { get; set; }

    private void StartReply(ChatRequest request)
    {
        if (_moving)
        {
            _afterReply.Enqueue(request);
            return;
        }
        ClosePanels();
        InterruptObservation();
        _host.PrepareMessage();
        _steeredFrom = null;
        NextReply();
        if (request.Stamp != null) UserMessages++;
        BeginTurn();
        NoteUserWords(request);
        request = WithNews(WithHandover(request));
        ShowQuestion(request);
        ReplyActivity = T("Sending…");
        IsReplyPending = true;
        MainQuota.BeginMessage();
        _alreadyAccepted = false;
        _ = SendFirstAttemptAsync(request);
    }

    private async Task SendFirstAttemptAsync(ChatRequest request)
    {
        if (await SwitchForQuotaAsync(request)) return;
        Hand(request);
        CaptionQuestion(request);
    }

    private void Hand(ChatRequest request, bool retry = false)
    {
        request = ForDelivery(request, retry);
        AwaitingSend = true;
        _sendingVoice = request.OggOpus == null ? null : request;
        _handingOver = _lastRequest = request;
        _host.Chat.RequestSend(request);
    }

    /// <summary>Quitting now would cut off the task Codex is working on for the user.</summary>
    public bool QuittingStopsTask => _host.Agents.OwnsRunningTask || (IsReplyPending || WorksInBackground) && _host.OwnsRunningTask;

    /// <summary>Show a new question with an empty answer, and get the voice ready.</summary>
    /// <param name="answered">Skyreach answers it itself, so nothing goes on in a new session yet.</param>
    /// <param name="joined">It was added to the reply that is running.</param>
    private void ShowQuestion(ChatRequest request, bool answered = false, bool joined = false)
    {
        ArchiveCurrentExchange(joined);
        if (!answered) MarkHandover();
        LocalCaption = null;
        if (ConversationTitle == T("New conversation")) ConversationTitle = request.Title;
        Prompt = request.DisplayText;
        OriginalPrompt = null;
        _restoredCorrection = false;
        _voiceId = request.Stamp?.VoiceId;
        PromptIsReport = request.Report;
        PromptIsVoice = request.IsVoice;
        _typedWithAudio = request.OggOpus == null ? null : request.Text;
        _freeMicQuestion = request.FreeMic;
        _humanWords = HumanInput(request);
        _isReport = request.Report || request.Continues;
        PromptTask = request.Report ? AgentReport.Task(request.Text) : null;
        PromptAttachments = request.Attachments;
        NotePhoneQuestion(request.Origin);
        ExpectAnswer(forPhone: request.Origin != null && !HasPhoneAudioControl);
        if (!request.Report && !request.Continues) HistoryChanged?.Invoke();
    }

    /// <summary>Clear the answer on the screen and get the voice ready for the next one.</summary>
    /// <param name="forPhone">The question came from a phone, so this PC stays quiet.</param>
    private void ExpectAnswer(bool forPhone = false)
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
        NoteReply(early: false);
        Links.Clear();
        _ignored = false;
        SetStatus("");
        // Checking whether the voice is installed reads the disk. Do it once per reply.
        _readCodexReply = PcAudio && !forPhone && _host.PlayingBackend == "codex" && _host.Chat is ICodexVoiceChat;
        _readLocalReply = PcAudio && !forPhone && !_readCodexReply && _host.UsesLocalVoice;
        if (_readCodexReply) _host.Voice.PrepareCodexReply();
    }

    // Ends the recognition for the question on the screen when the agent ignores that question.
    // The next one takes its place, so a late result would look like the words of the next one.
    private CancellationTokenSource? _questionCaption;

    private void CaptionQuestion(ChatRequest request)
    {
        if (request.OggOpus is not { } audio) return;
        _questionCaption = null;
        // Free mic already recognized the whole utterance. The recording that is sent has less silence around it,
        // and recognizing it again can lose a word.
        if (!string.IsNullOrWhiteSpace(request.Transcript))
        {
            if (Prompt != request.DisplayText) return; // The agent's transcript is there already.
            LocalCaption = ChatRequest.VoicePrompt(request.Text, request.Transcript.Trim());
            return;
        }
        _questionCaption = CancellationTokenSource.CreateLinkedTokenSource(CaptionToken);
        _ = CaptionAsync(new VoiceCaption(audio, request.Text), History.Count, Prompt, _questionCaption.Token);
    }

    // Spoken messages that could not join the running task. They are sent after it instead of stopping it.
    private readonly Queue<ChatRequest> _afterReply = new();
    internal IEnumerable<ChatRequest> WaitingMessages => _afterReply;
    private sealed record Exchange(int HistoryCount, string? VoiceId, string Prompt, string? Caption, string? TypedWithAudio, IReadOnlyList<Attachment> Attachments, TaskReport? Task, string Text, string Html,
        bool FreeMic, bool IsVoice, bool IsReport, Interim Interim, Exchange? Before, string? HumanWords);
    // What was on the screen before the last added message, in case Codex ignores that message.
    private Exchange? _steeredFrom;
    // The question on the screen came from the open microphone.
    private bool _freeMicQuestion;
    // Codex ignored a message that came after the question on the screen.
    private bool _droppedLast;

    /// <summary>Speaking adds to the running task, or waits for its end. Only Stop and a typed message end it.</summary>
    private async Task SteerAsync(ChatRequest request)
    {
        if (request.Stamp != null) UserMessages++;
        if (_checkingQuota != null) { SendAfterReply(request); return; }
        request = ForDelivery(request, joining: _handingOver?.Stamp);
        AwaitingSend = true;
        var added = false;
        // The agent can emit a tool result before the join acknowledgement reaches the UI.
        var id = request.Stamp?.VoiceId;
        if (id != null) _joining[id] = new(request);
        JoiningVoice? joining = null;
        var (turn, missing) = (_taskCalls, NotCarried());
        try { if (_host.Chat is ISteeringChat steering) added = await steering.SteerAsync(WithMissing(request, missing)); }
        finally
        {
            AwaitingSend = false;
            if (id != null) _joining.Remove(id, out joining);
        }
        if (request.SessionId != Session?.Id) return;
        if (added && turn == _taskCalls)
        {
            Carry(missing, id);
            NoteUserWords(request);
        }
        if (id != null && joining == null)
        {
            // Already shown in order with the provider's answer.
            _ = SendFreeTurnsAsync();
            return;
        }
        if (added) NoteDelivery(request);
        if (_stopping && !added) KeepAsDraft(request);
        else if (_stopping) JoinedLate(request);
        else if (added)
        {
            ShowJoined(request, joining?.Correction);
        }
        else if (IsReplyPending)
        {
            SendAfterReply(request);
        }
        else StartReply(request);
        _ = SendFreeTurnsAsync();
    }

    private void ShowJoined(ChatRequest request, string? early)
    {
        _steeredFrom = new Exchange(History.Count, _voiceId, Prompt, LocalCaption, _typedWithAudio, PromptAttachments, PromptTask, ReplyText, ReplyHtml, _freeMicQuestion, PromptIsVoice, PromptIsReport, TakeInterim(), _steeredFrom, _humanWords);
        ShowQuestion(request, joined: true);
        KeepInterim(_steeredFrom.Interim);
        if (IsReplyPending) ReplyActivity = T("Added to the current task…");
        CaptionQuestion(request);
        if (early != null && request.Stamp?.VoiceId is { } id) CorrectVoice(id, early);
        MessageAccepted?.Invoke(request);
    }

    private void SendAfterReply(ChatRequest request)
    {
        _afterReply.Enqueue(request);
        ChatNotice = T("{0} gets your message after this reply.", _host.ChatName);
    }

    /// <summary>Send what waited for the reply, one message at a time.</summary>
    private void SendWaiting()
    {
        if (_moving) return;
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
        EndScheduledRun(message, sent: false);
        IsReplyPending = false;
        ReplyActivity = "";
        _readLocalReply = _readCodexReply = false;
        if (_host.UsesLocalVoice && _phoneQuestion == null) _host.Voice.Announce(Explain(message, AgentName));
        ShowError(message, 8_000, AgentName);
    }

    /// <summary>The words of a message. A recording has none until the agent or the speech model on this PC wrote them down.</summary>
    private static string WordsOf(string prompt, string? typedWithAudio, string? caption) =>
        typedWithAudio == null || prompt != ChatRequest.VoicePrompt(typedWithAudio) ? prompt : caption ?? typedWithAudio;

    private string WordsOf(Exchange before) => before.HistoryCount < History.Count && History[before.HistoryCount].OriginalText != null
        ? History[before.HistoryCount].Text : WordsOf(before.Prompt, before.TypedWithAudio, before.Caption);

    private bool HasAnswer => ReplyText.Length > 0 || ReplyHtml.Length > 0;

    internal void OnResponseFinished(bool success, string message)
    {
        AwaitingSend = false;
        // Codex can ignore several messages with one call. Then the ones before get no reply either.
        var ignored = success && (_ignored || _droppedLast && _freeMicQuestion && ReplyText.Length == 0 && ReplyHtml.Length == 0 && SpokenText.Length == 0);
        if (success && IsReplyPending && !ignored && !_stopping) MarkGuideInput();
        _sessionAnswers |= success;
        SettleHandover(ignored);
        if (success) SettleInterrupted(ignored);
        // The last message is the answer when no other one came. A reply that was stopped keeps what it said until the next question.
        if (success && HasAnswer) NoteReply(early: false);
        _lastRequest = null;
        (_lastReply, _compactionTried) = (DateTime.UtcNow, false);
        Lines.FinishUsage(_host.Provider.App, _chatId);
        Lines.Use(_host.Provider.App, _chatId);
        EndScheduledRun(success ? null : message);
        IsReplyPending = false;
        ReplyActivity = "";
        // Other utterances may have waited for this reply. Send them after it is settled here.
        Dispatcher.UIThread.Post(SendWaiting);
        if (ignored) { FinishIgnored(); return; }
        if (!success && message != "Stopped")
        {
            // With an answer on the screen, the error only says that something may be missing. It must not look like the answer itself.
            if (HasAnswer)
            {
                SetStatus("");
                ChatNotice = T("The answer above may be incomplete. {0}", Explain(message, AgentName));
                AutoHideRequested?.Invoke(8_000);
            }
            else ShowError(message, 8_000, AgentName);
            return;
        }
        // Playback can fail before the successful chat completion reaches the UI.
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

    /// <summary>Stop the reply being written and any voice reading it. The card of a scheduled task that runs in this chat does this.</summary>
    internal void Stop()
    {
        Log.Info("Stop requested for the current reply");
        StopPlayback(announce: true);
        _freeTurns.RemoveAll(t => t.Said != null);
        RefreshSending();
        if (FollowUp is { } pending)
        {
            FollowUp = null;
            KeepAsDraft(pending);
        }
        else if (_afterReply.TryPeek(out var waiting)) KeepAsDraft(waiting);
        _afterReply.Clear();
        if (!IsReplyPending)
        {
            if (WorksInBackground) _host.Chat.RequestStopReply();
            return;
        }
        Control.Drop("Dropped, because the user stopped the reply.");
        // A stop can be a mistake. A report comes back by itself.
        _offerContinue = !_isReport && HasAnswer;
        _stoppedByUser = true;
        InterruptReply();
    }

    private void KeepAsDraft(ChatRequest pending)
    {
        if (LosePhoneMessage(pending)) return;
        if (_host.UsesDirectAudio) PendingAudio ??= pending.OggOpus;
        // The user may have typed something else meanwhile.
        ReturnAttachments(pending.Attachments);
        if (pending.Text.Length > 0 && pending.Text != ComposerText) ComposerText = (ComposerText + " " + pending.Text).Trim();
    }

    /// <param name="interrupted">The agent already knows.</param>
    private void InterruptReply(bool interrupted = false)
    {
        if (_stopping) return;
        PhoneReplyDropped?.Invoke();
        _stopping = true;
        ChatNotice = "";
        ReplyActivity = T("Stopping the previous reply…");
        SetStatus("");
        if (_checkingQuota != null) _checkingQuota.Cancel();
        else if (_moving && Session == null && _handover?.Resend != null)
        {
            _handover.Resend = null;
            FinishInterruption();
        }
        else if (!interrupted) _host.Chat.RequestStopReply();
    }

    /// <param name="completed">The reply was finished just before it could be stopped.</param>
    private void FinishInterruption(bool completed = false)
    {
        _stopping = false;
        EndScheduledRun("Stopped");
        var request = FollowUp;
        FollowUp = null;
        if (completed) SettleInterrupted(_ignored);
        else KeepInterrupted(_stoppedByUser ? ReplyEnd.Stopped : request != null ? ReplyEnd.NewMessage : ReplyEnd.Unknown);
        if (request != null && request.SessionId == Session?.Id && (request.OggOpus == null || _host.UsesDirectAudio))
            StartReply(request);
        else
        {
            LosePhoneMessage(request);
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
        PhoneNextReply?.Invoke();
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
        PhoneReplyDropped?.Invoke();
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
    partial void OnKeepExpandedChanged(bool value) => _host.Store.Update(s => s.KeepExpanded = value);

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
        IsReading = true;
        ReadingProgress = 0.42;
        SetStatus(T("Reply complete"));
    }

    public void OpenLink(ReplyLink link) => OpenLink(link.Url);

    /// <summary>Open a link of a reply. A file that could run is only shown in its folder.</summary>
    internal void OpenLink(string url, bool reveal = false)
    {
        if (LinkTarget.Address(url) is not { } address) return;
        var desktop = _host.Platform.Desktop;
        try
        {
            if (LinkTarget.LocalPath(address) is not { } path)
            {
                if (!reveal) desktop.OpenUrl(url);
            }
            else if (reveal && (File.Exists(path) || Directory.Exists(path))) desktop.RevealFile(path);
            else if (Directory.Exists(path)) desktop.OpenFolder(path);
            else if (!File.Exists(path)) ShowError(T("“{0}” is no longer there.", Path.GetFileName(path)));
            else if ((LinkTarget.IsMarkdown(path) || LinkTarget.IsImage(path)) && ViewFileRequested is { } view) view(path);
            else if (LinkTarget.IsViewable(path)) desktop.OpenUrl(path);
            else desktop.RevealFile(path);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not open a link of a reply ({error.GetType().Name}).");
            ShowError(error.Message);
        }
    }
}

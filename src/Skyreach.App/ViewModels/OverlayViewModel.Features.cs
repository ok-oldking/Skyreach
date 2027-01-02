using Avalonia.Threading;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>
/// What only some providers can do. Each part of the overlay is there when the main chat implements the interface behind it,
/// whichever provider that is.
/// </summary>
public sealed partial class OverlayViewModel
{
    /// <summary>Only the look of the conversation, which follows the provider's own app.</summary>
    public bool IsCodex => _host.Chat.ProviderId == CodexAppServerBackend.Id;
    /// <summary>The agent can watch a window between messages when the user asks for it.</summary>
    public bool CanWatch => _host.Chat is IProactiveChat;
    /// <summary>The agent takes the pictures through a tool. Without it, they would be taken for nothing.</summary>
    public bool HasAutoScreenshots => _host.Chat is IToolChat;

    /// <summary>The agent that runs the main chat, for the texts that name it.</summary>
    public string AgentName => _host.ChatName;

    /// <summary>A message, a reply or a recording is under way, and would be lost with the chat it belongs to.</summary>
    private bool ChatIsBusy => (IsReplyPending || _afterReply.Count > 0) && _quotaResend == null
        || _stopping || AwaitingSend || FollowUp != null || _freeTurns.Count > 0
        || HasRecording || IsDictating || _moving;

    /// <summary>Another agent runs the main chat. The old chat was closed before.</summary>
    private void OnChatChanged()
    {
        StopWatching();
        IsConnected = false;
        // The former agent was closed with all that it ran.
        if (WorksInBackground) ChatNotice = T(BackgroundStopped);
        WorksInBackground = false;
        _compacting = _askedAgain = false;
        ConnectionStatus = "";
        WireChat(_host.Chat);
        KeepForSwitch();
        foreach (var name in new[] { nameof(IsCodex), nameof(CanWatch), nameof(HasAutoScreenshots), nameof(HasModelPicker),
            nameof(AgentName), nameof(AgentModelLabel), nameof(AutoScreenshotsTip), nameof(ComposerHint), nameof(FreeMicTip), nameof(ChatUsage), nameof(ShowChatUsage) }) OnPropertyChanged(name);
        ShowMainAgent();
        ShowReadAloud();
        if (!HasStarted) return;
        _host.Chat.Start();
        // One agent hears the recording itself, and another one needs a speech model for it.
        if (FreeMicOn && MissingSpeechModel) StopFreeMic("Download the speech model in Settings, Recording first");
        else if (!FreeMicOn) StartSavedFreeMic();
        if (!StatusIsError) SetStatus(T($"Connecting to {_host.ChatName}…"));
    }

    private void WireFeatures(ILocalChatBackend chat)
    {
        void Post(Action action) => PostFrom(chat, action);
        if (chat is IVoiceCorrections corrections)
            corrections.VoiceCorrected += (id, words) => Post(() => CorrectVoice(id, words));
        if (chat is IAudioChat audio)
            audio.VoicePromptUpdated += (session, prompt) => Post(() =>
            {
                if (session == Session?.Id && IsReplyPending && !_stopping && !_ignored && _typedWithAudio != null && OriginalPrompt == null)
                {
                    var (voice, voiceId) = (PromptIsVoice, _voiceId);
                    Prompt = prompt;
                    PromptIsVoice = voice;
                    _voiceId = voiceId;
                }
            });
        if (chat is IEarlySpeechChat speech)
            speech.SpeechLineReady += (line, answer) =>
            {
                var separate = speech.SeparatesEarlyMessages;
                Post(() => OnSpeechLine(line, answer, separate));
            };
        if (chat is IInterimReplyChat interim) interim.InterimReply += message => Post(() => OnInterimReply(message));
        if (chat is ISteeringChat steering) steering.AnswerRestarted += request => Post(() =>
        {
            if (request.SessionId != Session?.Id) return;
            NextReply();
            // The following output is already for this message. SteerAsync may still be awaiting its receipt.
            if (IsReplyPending && !_stopping && request.Stamp?.VoiceId is { } id && _joining.Remove(id, out var joining))
            {
                NoteDelivery(request);
                ShowJoined(request, joining.Correction);
            }
        });
        if (chat is ICodexVoiceChat voice)
            voice.NativeReplyReady += reply => Post(() =>
            {
                reply = Core.Localization.ProductName.Assistant(reply);
                if (!_stopping && !_ignored) PhoneCodexReply?.Invoke(reply);
                if (!_readCodexReply || _stopping || _host.PlayingBackend != "codex") return;
                // Keep Stop available while Codex is fetching the audio.
                if (_host.Voice.ReadCodexReply(reply)) return;
                ReadingProgress = 0;
                IsReading = true;
            });
        if (chat is IBackgroundWorkChat background) WireBackground(background, Post);
        if (chat is IRecoveringChat recovering)
            recovering.ReplyRecovered += (session, state, question) => Post(() => OnReplyRecovered(session, state, question));
        if (chat is IProactiveChat proactive)
        {
            UpdateProactiveState();
            proactive.ProactiveState = () => _proactiveState;
            proactive.WatchProblem = window => _host.Platform.Capture is Skyreach.Core.Platform.IWindowCapture capture
                ? capture.FindWindow(window) is { Source: null, Problem: var problem } ? problem : null
                : "Skyreach cannot watch windows on this system.";
            proactive.ProactiveRequested += (tool, text) => Post(() => OnProactiveRequested(tool, text));
        }
        if (chat is IToolChat tools) WireTools(chat, tools);
    }

    private void WireTools(ILocalChatBackend chat, IToolChat tools)
    {
        void Post(Action action) => PostFrom(chat, action);
        tools.Snapshots = Snapshots;
        tools.App = Control;
        tools.History = Past;
        tools.UtteranceIgnored += () => Post(OnUtteranceIgnored);
        tools.Progress += text => Post(() =>
        {
            if (_stopping || _ignored || !IsReplyPending) return;
            ReplyActivity = text;
        });
        tools.Operating += title => Post(() =>
        {
            if (!_stopping && !_ignored && IsReplyPending) ReplyActivity = T("Controlling {0}…", Shorten(title));
        });
        tools.Notice += text => Post(() =>
        {
            if (!_stopping && IsReplyPending) ChatNotice = T(text);
        });
    }

    private void OnSpeechLine(string line, bool answer, bool separate)
    {
        line = Core.Localization.ProductName.Assistant(line);
        // A local voice gets the answer through LocalVoiceUpdated, but not the messages before it.
        if (_readLocalReply && separate && !_stopping && !_ignored && !answer) _host.Voice.ReadEarlyMessage(line);
        if (!_readCodexReply || _stopping || _host.PlayingBackend != "codex") return;
        // The Codex voice reads one growing text, so more than one early message would hold up the answer.
        if (!answer && _readEarly) return;
        _readEarly = true;
        if (!_host.Voice.ReadCodexLine(line, answer) || IsReading) return;
        ReadingProgress = 0;
        IsReading = true;
    }
}

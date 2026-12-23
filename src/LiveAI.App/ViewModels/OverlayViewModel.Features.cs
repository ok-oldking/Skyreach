using Avalonia.Threading;
using LiveAI.Core.Chat;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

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
    /// <summary>The panel with the hint notes and the tools connected by hand.</summary>
    public bool HasCompanion => CanWatch && _host.Chat is IReviewedToolsChat;
    /// <summary>The agent takes the pictures through a tool. Without it, they would be taken for nothing.</summary>
    public bool HasAutoScreenshots => _host.Chat is IToolChat;

    private void WireFeatures(ILocalChatBackend chat)
    {
        static void Post(Action action) => Dispatcher.UIThread.Post(action);
        if (chat is IAudioChat audio)
            audio.VoicePromptUpdated += (session, prompt) => Post(() =>
            {
                if (session == Session?.Id && IsReplyPending && !_stopping && !_ignored && _typedWithAudio != null)
                    Prompt = prompt;
            });
        if (chat is IEarlySpeechChat speech)
            speech.SpeechLineReady += (line, answer) =>
            {
                var separate = speech.SeparatesEarlyMessages;
                Post(() => OnSpeechLine(line, answer, separate));
            };
        if (chat is ISteeringChat steering) steering.AnswerRestarted += () => Post(NextReply);
        if (chat is ICodexVoiceChat voice)
            voice.NativeReplyReady += reply => Post(() =>
            {
                if (!_readCodexReply || _stopping || _host.PlayingBackend != "codex") return;
                // Keep Stop available while Codex is fetching the audio.
                if (_host.Voice.ReadCodexReply(reply)) return;
                ReadingProgress = 0;
                IsReading = true;
            });
        if (chat is IRecoveringChat recovering)
            recovering.ReplyRecovered += (session, state, question) => Post(() => OnReplyRecovered(session, state, question));
        if (chat is IProactiveChat proactive)
        {
            UpdateProactiveState();
            proactive.ProactiveState = () => _proactiveState;
            proactive.ProactiveRequested += (tool, text) => Post(() => OnProactiveRequested(tool, text));
        }
        if (chat is IToolChat tools) WireTools(tools);
    }

    private void WireTools(IToolChat tools)
    {
        static void Post(Action action) => Dispatcher.UIThread.Post(action);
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

namespace Skyreach.Core.Chat;

/// <summary>Pictures are supplied at send time in display order.</summary>
public sealed record ChatRequest(string SessionId, string Text, IReadOnlyList<byte[]> Pictures, byte[]? OggOpus = null,
    bool FreeMic = false)
{
    /// <summary>Skyreach sends the result of a task in another chat: see <see cref="AgentReport"/>.</summary>
    public bool Report { get; init; }
    /// <summary>The user pressed Continue for a reply that was cut off: see <see cref="Continue"/>.</summary>
    public bool Continues { get; init; }
    /// <summary>Asks Codex to check what the reply that was cut off already did, and to finish the rest.</summary>
    public static ChatRequest Continue(string sessionId) => new(sessionId, ContinueMessage.Text, []) { Continues = true };
    /// <summary>What the user had just heard when they began to speak: see <see cref="Voice.HeardSpeech"/>. Never part of their message.</summary>
    public string? Heard { get; init; }
    /// <summary>The phone that sent it. The reply is read there and not on this PC, and a failure never ends up in the draft here.</summary>
    public Phone.PhoneOrigin? Origin { get; init; }
    /// <summary>What Skyreach already understood of <see cref="OggOpus"/> itself, or null.
    /// A voice message shows it immediately and the agent can correct it: see <see cref="RecordingNote"/>.</summary>
    public string? Transcript { get; init; }
    /// <summary>In Auto screenshot mode, tells Codex which pictures Skyreach saved while the user spoke this. Never part of their message.</summary>
    public string? Snapshots { get; init; }
    /// <summary>What Skyreach adds for the agent: a <see cref="HandoverNote"/> with the first message of a new session, an <see cref="InterruptionNote"/>, and news about tasks. Never part of their message.</summary>
    public string? Handover { get; init; }
    /// <summary>Messages that join the turn while Claude Code runs it.</summary>
    internal ClaudeInput? More { get; init; }
    public string DisplayText => Report || Continues ? AgentReport.Visible(Text) : OggOpus == null ? Text : VoicePrompt(Text);
    /// <summary>What the user pasted into the message. Its images are also in <see cref="Pictures"/>.</summary>
    public IReadOnlyList<Attachment> Attachments { get; init; } = [];
    /// <summary>What the agent gets: the words of the user, and a note about the attachments.</summary>
    internal string Message => AttachmentNote.Add(Text, Attachments);
    internal MessageStamp? Stamp { get; init; }
    internal bool IsVoice => !Report && !Continues &&
        (Stamp?.Input is MessageInput.Voice or MessageInput.Mic || OggOpus != null || FreeMic || Origin?.Input == "voice");
    /// <summary>Only for the provider input. Delivery matching, drafts and display use the original words.</summary>
    internal string AgentMessage => Stamp?.Add(Message) ?? Message;
    /// <summary>One line that names the message, also when it only consists of attachments.</summary>
    public string Title => (DisplayText.Length > 0 ? DisplayText : Attachment.Names(Attachments)).ReplaceLineEndings(" ");

    public static string VoicePrompt(string text, string? transcript = null) =>
        (transcript ?? Localization.Localizer.T("Voice message")) + (text.Length == 0 ? "" : "\n" + text);
}

/// <summary>One active connection. Calls return immediately. Events may arrive on a worker thread.</summary>
public interface IChatBackend : IAsyncDisposable
{
    string DisplayName(string providerId);
    void Start();
    void RequestReconnect();
    void OpenChat(string providerId);
    void RequestSend(ChatRequest request);
    void RequestStopReply();

    event Action<string>? StatusChanged;
    event Action<bool>? ConnectionChanged;
    event Action<ChatSession?>? SessionChanged;
    event Action<string>? OpeningFailed;
    event Action<bool, string, string>? SendFinished;
    event Action<string, string>? ResponseChanged;
    event Action<string, IReadOnlyList<ReplyLink>>? ResponseHtmlChanged;
    event Action<bool, string>? ResponseFinished;
}

/// <summary>
/// What every provider of Skyreach's main chat needs: folder-scoped sessions and text to read aloud. What only some can do
/// is in ChatFeatures.cs.
/// </summary>
public interface ILocalChatBackend : IChatBackend, IChatHistory
{
    string ProviderId { get; }
    /// <summary>The folder of Skyreach's own chats. It never changes, or their history would be split.</summary>
    ChatProject SkyreachProject();
    /// <summary>True until the first connection was tried. Skyreach does not restart itself before that.</summary>
    bool IsConnecting { get; }
    /// <summary>The running reply ends when Skyreach does.</summary>
    bool OwnsRunningTask { get; }
    string? OpeningPrompt { get; set; }
    string RestoreChat { get; set; }
    event Action<string>? ChatOpened;
    /// <summary>Cumulative speech excluding links, tables and code blocks. The final update closes playback.</summary>
    event Action<string, bool>? LocalVoiceUpdated;
}

public interface IChatHistory
{
    event Action<string, string>? ConversationTitleChanged;
    void RequestRecentChats(string sessionId);
    void OpenRecentChat(string sessionId, RecentChat chat);
    event Action<string, IReadOnlyList<RecentChat>, string>? RecentChatsLoaded;
}

/// <summary>The model picker shows a choice that the settings keep.</summary>
public interface IModelChoiceChat : IModelPicker
{
    /// <summary>Applies to the next message. Null when the user never chose here.</summary>
    void Choose(ModelChoice? choice);
}

public interface IModelPicker
{
    void RequestModelOptions(string sessionId);
    void RequestSelectModel(string sessionId, string modelId, string thinkingId);
    event Action<string, ModelPickerState>? ModelStateChanged;
    event Action<bool, string>? ModelSelected;
}

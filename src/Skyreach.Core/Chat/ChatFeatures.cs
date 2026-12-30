using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.Core.Chat;

// What a provider can do beyond ILocalChatBackend. A backend implements only what its agent really supports. The app asks for
// these interfaces, never for a certain backend, and leaves out what is missing. See docs/chat-providers.md.

/// <summary>A message can join the reply that is running. Without this, spoken messages wait for its end.</summary>
public interface ISteeringChat
{
    /// <summary>False when it could not join, so Skyreach sends it after the reply.</summary>
    Task<bool> SteerAsync(ChatRequest request);
    /// <summary>A message joined the task. The speech events after this belong to a new answer.</summary>
    event Action<ChatRequest>? AnswerRestarted;
}

/// <summary>
/// What the agent started in the background, such as a command, goes on after its answer. The chat takes the next message meanwhile. Stopping the
/// reply, opening another chat and closing the backend also end the work in the background.
/// </summary>
public interface IBackgroundWorkChat
{
    bool WorksInBackground { get; }
    /// <summary><see cref="WorksInBackground"/> changed.</summary>
    event Action? BackgroundChanged;
    /// <summary>The work in the background was ended before it was done.</summary>
    event Action? BackgroundStopped;
    /// <summary>
    /// What the agent says by itself about work in the background, and the text to read aloud or "". It answers no message. When a message
    /// waits for its reply, this came before it.
    /// </summary>
    event Action<ChatMessage, string>? LateAnswer;
    /// <summary>End only the reply, which then finishes as stopped. False when that is not possible now: nothing changed.</summary>
    bool TryInterruptReply();
}

/// <summary>A provider can also compact the context on its own while a reply is running.</summary>
internal interface IContextCompactionSource
{
    event Action<string>? ContextCompacted;
}

/// <summary>Can make a long chat shorter: the agent sums it up and goes on with the summary. What the user sees stays as it is. See <see cref="ChatLength"/>.</summary>
public interface ICompactingChat
{
    /// <summary>The size of the open chat in tokens, or 0 while it is not known.</summary>
    int ContextTokens { get; }
    /// <summary>When the open chat was used last before Skyreach opened it, or null.</summary>
    DateTime? LastUsed { get; }
    /// <summary>How long after that the agent still has the chat in its cache.</summary>
    TimeSpan CacheLasts { get; }
    /// <summary>The size from which Skyreach shortens the chat between replies. The agent gets a higher limit for the middle of a long reply.</summary>
    int CompactAt { get; set; }
    /// <summary>Whether the agent did anything for the last message. If not, the message can be sent again.</summary>
    bool HasWorked { get; }
    /// <summary>False when nothing was changed. A message that is sent meanwhile waits for the end.</summary>
    Task<bool> CompactAsync();
}

/// <summary>Finds the reply that was open when Skyreach last closed, and takes <see cref="ChatRequest.Continue"/>.</summary>
public interface IRecoveringChat
{
    /// <summary>What became of the reply that was open in a chat (session ID), and the question if the history lacks it.</summary>
    event Action<string, RecoveredReply, ChatMessage?>? ReplyRecovered;
    /// <summary>The user does not want to continue the reply that was cut off.</summary>
    void ForgetInterrupted();
}

/// <summary>Transcripts addressed to one voice or mic message, including messages added during a reply.</summary>
public interface IVoiceCorrections
{
    event Action<string, string>? VoiceCorrected;
}

/// <summary>Takes <see cref="ChatRequest.OggOpus"/>. Without this, Skyreach transcribes speech on this PC.</summary>
public interface IAudioChat
{
    /// <summary>What the agent heard: the session ID and the text for the user's bubble.</summary>
    event Action<string, string>? VoicePromptUpdated;
}

/// <summary>Sends words along with a recording when the recording may get lost on its way.</summary>
public interface ITranscriptChat
{
    /// <summary>Transcribes an Ogg Opus recording on this PC. Null when that is not possible.</summary>
    Func<byte[], CancellationToken, Task<string?>>? Transcribe { get; set; }
}

/// <summary>Tells what to say before the reply is complete.</summary>
public interface IEarlySpeechChat
{
    /// <summary>False when <see cref="ILocalChatBackend.LocalVoiceUpdated"/> already includes the messages from before the answer.</summary>
    bool SeparatesEarlyMessages { get; }
    /// <summary>Text to speak now. True when it is part of the answer, false for an early message such as "I'll look that up".</summary>
    event Action<string, bool>? SpeechLineReady;
}

/// <summary>Tells what the agent says before its answer, so that it stays on the screen until the answer is there.</summary>
public interface IInterimReplyChat
{
    /// <summary>True while <see cref="ILocalChatBackend.ResponseChanged"/> shows an early message and not the answer. Read it in that event.</summary>
    bool ShowsEarlyMessage { get; }
    /// <summary>A complete early message or spoken phrase.</summary>
    event Action<ChatMessage>? InterimReply;
}

/// <summary>Its replies can be read with Codex Read Aloud, which finds them in Codex's own chat.</summary>
public interface ICodexVoiceChat
{
    event Action<string>? NativeReplyReady;
}

/// <summary>Gives the agent Skyreach's own tools: the overlay, the PC, other chats and the pictures taken during speech.</summary>
public interface IToolChat
{
    /// <summary>Lets the chat see and operate the windows of this PC. Taking it away applies at once.</summary>
    IDesktopControl? Desktop { get; set; }
    /// <summary>Lets the chat give work to the user's other chats. Applies like <see cref="Desktop"/>.</summary>
    IAgentTools? Agents { get; set; }
    /// <summary>The pictures of Auto screenshot mode. Set once.</summary>
    ISnapshotTools? Snapshots { get; set; }
    /// <summary>Looks up what was said earlier in the open conversation. Set once.</summary>
    IHistoryTools? History { get; set; }
    /// <summary>Reads and controls Skyreach itself. Set once.</summary>
    IAppTools? App { get; set; }
    /// <summary>The title of the window the agent is about to operate.</summary>
    event Action<string>? Operating;
    event Action<string>? Progress;
    event Action<string>? Notice;
    /// <summary>The agent decided that the current free mic message was not meant for it.</summary>
    event Action? UtteranceIgnored;
}

/// <summary>Can start, tune and stop watching a window when the user asks, and look at the window for it.</summary>
public interface IProactiveChat
{
    /// <summary>Read by the agent through a tool, on a server thread.</summary>
    Func<string>? ProactiveState { get; set; }
    /// <summary>Why the window that the agent wants to watch cannot be watched, or null when it can. Called on a server thread.</summary>
    Func<string, string?>? WatchProblem { get; set; }
    /// <summary>The user asked to start, stop or tune watching: the tool and its text, for a start as in <see cref="WatchRequest"/>.</summary>
    event Action<string, string>? ProactiveRequested;
    /// <summary>A private conversation that never appears in the chat.</summary>
    IWindowObserver CreateObserver(string folder);
}

/// <summary>Has a model that can go through the user's messages for lasting notes, outside of every chat.</summary>
public interface IReviewingChat
{
    IPrivateModel CreatePrivateModel(string folder);
}

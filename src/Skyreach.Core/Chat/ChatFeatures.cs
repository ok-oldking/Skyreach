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
    event Action? AnswerRestarted;
}

/// <summary>Finds the reply that was open when Skyreach last closed, and takes <see cref="ChatRequest.Continue"/>.</summary>
public interface IRecoveringChat
{
    /// <summary>What became of the reply that was open in a chat (session ID), and the question if the history lacks it.</summary>
    event Action<string, RecoveredReply, ChatMessage?>? ReplyRecovered;
    /// <summary>The user does not want to continue the reply that was cut off.</summary>
    void ForgetInterrupted();
}

/// <summary>Takes <see cref="ChatRequest.OggOpus"/>. Without this, Skyreach transcribes speech on this PC.</summary>
public interface IAudioChat
{
    /// <summary>What the agent heard: the session ID and the text for the user's bubble.</summary>
    event Action<string, string>? VoicePromptUpdated;
}

/// <summary>Tells what to say before the reply is complete.</summary>
public interface IEarlySpeechChat
{
    /// <summary>False when <see cref="ILocalChatBackend.LocalVoiceUpdated"/> already includes the messages from before the answer.</summary>
    bool SeparatesEarlyMessages { get; }
    /// <summary>Text to speak now. True when it is part of the answer, false for an early message such as "I'll look that up".</summary>
    event Action<string, bool>? SpeechLineReady;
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
    /// <summary>The user asked to start, stop or tune watching: the tool and its text.</summary>
    event Action<string, string>? ProactiveRequested;
    /// <summary>A private conversation that never appears in the chat.</summary>
    IWindowObserver CreateObserver(string folder);
}

/// <summary>Takes the tools the user connects for an hour, whose changes need a click in Skyreach.</summary>
public interface IReviewedToolsChat
{
    void SetTools(string sessionId, CodexMcpHost? host);
    /// <summary>One message to another chat of this provider, which the user has approved. It gets no Skyreach tools.</summary>
    Task<bool> SendApprovedAsync(string target, string message, CancellationToken token);
}

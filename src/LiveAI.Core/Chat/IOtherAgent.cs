namespace LiveAI.Core.Chat;

/// <summary>Whether a message reached a task that is running.</summary>
internal enum Steered { No, Yes, Unsure }

/// <summary>Follows one task in another chat.</summary>
internal interface IAgentRelay : IAsyncDisposable
{
    /// <summary>The task ends when LiveAI does.</summary>
    bool OwnsRunningTask { get; }
    /// <summary>Another app runs the task and LiveAI only reads along.</summary>
    bool FollowsDesktop { get; }
    /// <summary>Add a message to the task while it runs. No means that nothing was sent.</summary>
    Task<Steered> SteerAsync(string message, CancellationToken token);
}

internal interface IOtherRelay : IAgentRelay
{
    /// <summary>LiveAI runs the task itself, so it cannot outlive LiveAI.</summary>
    event Action? RunsHere;
    /// <summary>What the user may have to do in the app, or "" once that is over.</summary>
    event Action<string>? Note;
    /// <summary>The chat's ID and what finds the message in it after a restart.</summary>
    event Action<string, string>? Placed;

    Task<RelayResult> SendAsync(OtherChat chat, string task, string message, CancellationToken token);
    Task<RelayResult> StartAsync(string folder, string title, string task, string message, CancellationToken token);
    /// <summary>Find a task sent before LiveAI was restarted and wait for its answer.</summary>
    Task<RelayResult> RejoinAsync(OtherChat chat, string task, string place, bool ranHere, CancellationToken token);
    /// <summary>Only read along until a turn that someone else started has ended. Ending this leaves the turn alone.</summary>
    Task<RelayResult> FollowAsync(OtherChat chat, string place, CancellationToken token);
}

internal sealed record OtherChat(string App, string Id, string Title, string Folder, DateTime Active);

/// <summary>
/// The latest turn of a chat: what the user asked for last, with everything typed while the agent was still working on it.
/// </summary>
/// <param name="Place">Finds the turn again, also after a restart.</param>
/// <param name="Problem">Why it ended without a proper answer, or null.</param>
/// <param name="Note">What the user may have to do in the app, or "".</param>
/// <param name="Sent">The IDs of LiveAI's own messages in it.</param>
internal sealed record ChatTurn(string Place, bool Running, string Message, string Answer, string? Problem = null, string Note = "", string Sent = "");

/// <summary>A coding agent besides Codex whose chats are kept on this PC.</summary>
internal interface IOtherAgent
{
    /// <summary>What the tools call it.</summary>
    string App { get; }
    string Name { get; }
    /// <summary>Why it cannot start a chat in this folder, or null.</summary>
    string? CannotStart(string folder);
    Task<List<OtherChat>> ChatsAsync(CancellationToken token);
    Task<IReadOnlyList<ChatMessage>> HistoryAsync(OtherChat chat, CancellationToken token);
    bool Busy(string id);
    /// <summary>Null without any turn.</summary>
    Task<ChatTurn?> LatestAsync(OtherChat chat, CancellationToken token);
    IOtherRelay NewRelay();
    /// <summary>The user turned tasks in other chats on or off.</summary>
    void Allow(bool allowed) { }
}

/// <summary>An error whose text can be shown.</summary>
internal sealed class AgentError(string message) : Exception(message);

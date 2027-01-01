namespace Skyreach.Core.Chat;

/// <summary>How far a message to another chat got. Only what the other agent confirmed counts, never that Skyreach wrote it somewhere.</summary>
public enum Delivery
{
    /// <summary>On its way, or written without a receipt yet.</summary>
    Sending,
    /// <summary>It waits for its turn, or for the next step of the running one. It has no effect yet.</summary>
    Queued,
    /// <summary>The turn that is running has it.</summary>
    Active,
    /// <summary>The turn had just ended, so the message started another one in the same chat.</summary>
    NewTurn,
    /// <summary>It was handed over without a receipt. Sending it again could do the work twice.</summary>
    Unconfirmed,
    /// <summary>Certainly not delivered.</summary>
    NotSent
}

/// <summary>Follows one task in another chat.</summary>
internal interface IAgentRelay : IAsyncDisposable
{
    /// <summary>The task ends when Skyreach does.</summary>
    bool OwnsRunningTask { get; }
    /// <summary>Another app runs the task and Skyreach only reads along.</summary>
    bool RunsElsewhere { get; }
    /// <summary>The running turn takes a message now.</summary>
    bool CanSteer { get; }
    /// <summary>What the agent has written in this turn so far, as Markdown. It stays after the turn has ended.</summary>
    string Written { get; }
    /// <summary>What the turn does now, or null when nothing tells. Reading it takes no lock.</summary>
    AgentStep? Step => null;
    /// <summary>The latest steps of the turn, oldest first. Empty when nothing tells. Reading it takes no lock.</summary>
    IReadOnlyList<AgentTaskStep> Steps => [];
    /// <summary>The tokens of this turn so far, or null when the agent has not told. It stays after the turn has ended. Reading it takes no lock.</summary>
    TokenUse? Tokens { get; }
    ApiUsage? Usage => null;
    /// <summary>
    /// Add a message to the task while it runs. It reports how far the message got, and can still report after it has returned,
    /// when a receipt comes late.
    /// </summary>
    Task SteerAsync(string message, Action<Delivery> report, CancellationToken token);
    /// <summary>The model and level that the user chose for this task, or null to leave both alone.</summary>
    ModelRun? Run { get; set; }
    /// <summary>What the chat uses, as soon as that is known. Only for a task with a choice.</summary>
    event Action<ModelUse>? Used;
}

internal interface IOtherRelay : IAgentRelay
{
    /// <summary>Only a new side chat may keep its account default after an explicit pre-send model refusal.</summary>
    CodexMcpHost? LookupHost { get => null; set { } }
    /// <summary>Apply a read-only sandbox when the agent supports it.</summary>
    bool ReadOnly { get => false; set { } }
    Action<Exception>? ModelFallback { get => null; set { } }
    /// <summary>A final answer that can precede the end of the task. Never a delta or a tool result.</summary>
    event Action<string>? TurnResult { add { } remove { } }
    /// <summary>Skyreach runs the task itself, so it cannot outlive Skyreach.</summary>
    event Action? RunsHere;
    /// <summary>What the user may have to do in the app, or "" once that is over.</summary>
    event Action<string>? Note;
    /// <summary>The chat's ID and what finds the message in it after a restart.</summary>
    event Action<string, string>? Placed;
    /// <summary>How far the task's own message got.</summary>
    event Action<Delivery>? Delivered;

    /// <param name="now">Send nothing when the chat is busy. Otherwise the message waits until the chat is free.</param>
    Task<RelayResult> SendAsync(OtherChat chat, string task, string message, bool now, CancellationToken token);
    Task<RelayResult> StartAsync(string folder, string title, string task, string message, CancellationToken token);
    /// <summary>Find a task sent before Skyreach was restarted and wait for its answer.</summary>
    Task<RelayResult> RejoinAsync(OtherChat chat, string task, string place, bool ranHere, CancellationToken token);
    /// <summary>Only read along until a turn that someone else started has ended. Ending this leaves the turn alone.</summary>
    Task<RelayResult> FollowAsync(OtherChat chat, string place, CancellationToken token);
}

/// <param name="CannotContinue">Why this chat can only be read, or null.</param>
internal sealed record OtherChat(string App, string Id, string Title, string Folder, DateTime Active, string? CannotContinue = null);

/// <summary>
/// The latest turn of a chat: what the user asked for last, with everything typed while the agent was still working on it.
/// </summary>
/// <param name="Place">Finds the turn again, also after a restart.</param>
/// <param name="Problem">Why it ended without a proper answer, or null.</param>
/// <param name="Note">What the user may have to do in the app, or "".</param>
/// <param name="Sent">The IDs of Skyreach's own messages in it.</param>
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
    /// <summary>Null when nothing tells, or when it was used just now.</summary>
    Task<ChatRest?> RestAsync(OtherChat chat, CancellationToken token);
    bool Busy(string id);
    /// <summary>Whether the turn that runs in this chat takes a message, whoever started it.</summary>
    bool CanSteer(string id);
    /// <summary>Null without any turn.</summary>
    Task<ChatTurn?> LatestAsync(OtherChat chat, CancellationToken token);
    /// <summary>The turn that got the message of a task, by what <see cref="IOtherRelay.Placed"/> told. Known is false when nothing can tell, and the turn is null when the message is certainly not there.</summary>
    Task<(bool Known, ChatTurn? Turn)> FindAsync(OtherChat chat, string task, string place, string message, CancellationToken token) => Task.FromResult((false, (ChatTurn?)null));
    IOtherRelay NewRelay();
    /// <summary>The models that a task can choose now.</summary>
    Task<AgentModels> ModelsAsync(CancellationToken token) => throw new AgentError($"Skyreach cannot read the models of {Name}.");
}

/// <summary>An error whose text can be shown.</summary>
internal sealed class AgentError(string message) : Exception(message);

namespace Skyreach.Core.Chat;

/// <summary>
/// What the user sees above a session that goes on with an earlier conversation. The agent only knows its own session, so without this the
/// messages before it would be gone after a restart.
/// </summary>
/// <param name="Chat">The agent's ID of the new session, or "" while it has no message.</param>
public sealed record SavedConversation(string Provider, string Chat, IReadOnlyList<ChatMessage> Messages)
{
    /// <summary>The ID of the conversation in <see cref="ConversationLedger"/>, or "".</summary>
    public string Line { get; init; } = "";
    private const int Limit = 40;
    private static string File => Path.Combine(AppPaths.ConfigDirectory, "conversation.json");

    public bool IsPending => Chat.Length == 0;

    public static SavedConversation? Read() => SavedFile.Read<SavedConversation>(File) is { Provider: not null, Chat: not null, Messages: not null } saved
        ? saved with { Messages = saved.Messages.Where(m => m is { Role: not null, Text: not null, Html: not null, Attachments: not null }).ToList() } : null;

    public void Save() => SavedFile.Write(File, this with
    {
        Messages = Messages.TakeLast(Limit).Select(m => m with { Attachments = m.Attachments.Select(a => a with { Picture = null }).ToList() }).ToList()
    });

    /// <summary>The user wants to start without it.</summary>
    public static void DropPending()
    {
        if (Read() is not { IsPending: true }) return;
        try { System.IO.File.Delete(File); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Diagnostics.Log.Warning($"Could not delete a saved conversation ({error.GetType().Name})."); }
    }
}

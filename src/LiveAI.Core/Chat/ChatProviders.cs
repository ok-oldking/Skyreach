using LiveAI.Core.Configuration;
using LiveAI.Core.Platform;

namespace LiveAI.Core.Chat;

/// <summary>The folder where LiveAI's own chats run, with the user's prompt as project instructions.</summary>
public interface IChatWorkspace
{
    string Folder { get; }
    /// <summary>Write the prompt where the provider reads it. Throws an I/O error when that is not possible.</summary>
    void SyncPrompt();
}

/// <summary>An agent that can run LiveAI's main chat. What it can do is told by the interfaces its backend implements.</summary>
public sealed record ChatProvider(string Id)
{
    public required Func<SettingsStore, IDesktopIntegration, ILocalChatBackend> CreateChat { get; init; }
    public required Func<SettingsStore, IDesktopIntegration, IChatWorkspace> CreateWorkspace { get; init; }
    // Each provider keeps its own setting. An ID means nothing to another one.
    /// <summary>The chat to reopen at launch, or "".</summary>
    public required Func<AppSettings, string> SavedChat { get; init; }
    public required Action<AppSettings, string> SaveChat { get; init; }
    /// <summary>The model for the main chat, for a backend with <see cref="IModelChoiceChat"/>. Null when the user never chose one.</summary>
    public Func<AppSettings, ModelChoice?>? SavedModel { get; init; }
    public Action<AppSettings, ModelChoice>? SaveModel { get; init; }
}

/// <summary>
/// The providers a user can really use for the main chat. Being able to give an app tasks (<see cref="IOtherAgent"/>) is not
/// enough: Claude Code and Antigravity are missing here until their backends are complete.
/// </summary>
public static class ChatProviders
{
    public static ChatProvider Codex { get; } = new(CodexAppServerBackend.Id)
    {
        CreateChat = (store, desktop) => new CodexAppServerBackend(desktop.FindBundledCodex)
        {
            RestoreChat = store.Settings.CodexChat, EnablePresentation = true,
            RecoveryFile = Path.Combine(AppPaths.ConfigDirectory, "open-reply.json")
        },
        CreateWorkspace = (store, desktop) => new CodexWorkspace(store, desktop.OpenUrl),
        SavedChat = settings => settings.CodexChat,
        SaveChat = (settings, chat) => settings.CodexChat = chat,
        SavedModel = settings => settings.CodexChatModel is { } model ? new(model, settings.CodexChatEffort) : null,
        SaveModel = (settings, choice) => (settings.CodexChatModel, settings.CodexChatEffort) = (choice.Model, choice.Effort)
    };

    public static ChatProvider Default => Codex;
    public static IReadOnlyList<ChatProvider> All { get; } = [Codex];
    /// <summary>Null for a provider that this version does not offer.</summary>
    public static ChatProvider? Find(string? id) => All.FirstOrDefault(p => p.Id == id);
}

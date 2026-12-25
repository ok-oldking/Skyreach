using Skyreach.Core.Chat.Antigravity;
using Skyreach.Core.Configuration;

namespace Skyreach.Core.Chat;

/// <summary>The folder where Skyreach's own chats run. Its instruction file only points to the AGENTS.md that all agents share.</summary>
public interface IChatWorkspace
{
    string Folder { get; }
    /// <summary>The file in <see cref="Folder"/> that the provider reads by itself.</summary>
    string PointerFile { get; }
    /// <summary>Have a chat that the user opens there without Skyreach find the shared file. Throws an I/O error when that is not possible.</summary>
    void WritePointer();
}

/// <summary>An agent that can run Skyreach's main chat. What it can do is told by the interfaces its backend implements.</summary>
public sealed record ChatProvider(string Id)
{
    /// <summary>The name that the user knows it by.</summary>
    public required string Name { get; init; }
    public required Func<SettingsStore, ILocalChatBackend> CreateChat { get; init; }
    public required Func<SettingsStore, IChatWorkspace> CreateWorkspace { get; init; }
    // Each provider keeps its own setting. An ID means nothing to another one.
    /// <summary>The chat to reopen at launch, or "".</summary>
    public required Func<AppSettings, string> SavedChat { get; init; }
    public required Action<AppSettings, string> SaveChat { get; init; }
    /// <summary>The model for the main chat, for a backend with <see cref="IModelChoiceChat"/>. Null when the user never chose one.</summary>
    public Func<AppSettings, ModelChoice?>? SavedModel { get; init; }
    public Action<AppSettings, ModelChoice>? SaveModel { get; init; }
    /// <summary>The name of this agent in <see cref="AgentTasks.ModelsAsync"/>, which lists its models.</summary>
    public required string App { get; init; }
    /// <summary>How the user installs it and signs in, for the setup wizard. Null when there is nothing to check.</summary>
    public AgentSetup? Setup { get; init; }
}

/// <summary>
/// The providers a user can really use for the main chat. Being able to give an app tasks (<see cref="IOtherAgent"/>) is not
/// enough. It also needs a backend for the main chat.
/// </summary>
public static class ChatProviders
{
    public static ChatProvider Codex { get; } = new(CodexAppServerBackend.Id)
    {
        Name = "Codex",
        App = "codex",
        Setup = AgentSetup.Codex,
        CreateChat = store => new CodexAppServerBackend
        {
            RestoreChat = store.Settings.CodexChat, EnablePresentation = true,
            RecoveryFile = Path.Combine(AppPaths.ConfigDirectory, "open-reply.json")
        },
        CreateWorkspace = store => new CodexWorkspace(store),
        SavedChat = settings => settings.CodexChat,
        SaveChat = (settings, chat) => settings.CodexChat = chat,
        SavedModel = settings => settings.CodexChatModel is { } model ? new(model, settings.CodexChatEffort) : null,
        SaveModel = (settings, choice) => (settings.CodexChatModel, settings.CodexChatEffort) = (choice.Model, choice.Effort)
    };

    public static ChatProvider ClaudeCode { get; } = new(ClaudeCodeBackend.Id)
    {
        Name = ClaudeCodeBackend.Name,
        App = "claude",
        Setup = AgentSetup.ClaudeCode,
        CreateChat = store => new ClaudeCodeBackend
        {
            RestoreChat = store.Settings.ClaudeChat, RecoveryFile = Path.Combine(AppPaths.ConfigDirectory, "claude-open-reply.json")
        },
        CreateWorkspace = store => new ClaudeWorkspace(store),
        SavedChat = settings => settings.ClaudeChat,
        SaveChat = (settings, chat) => settings.ClaudeChat = chat,
        SavedModel = settings => settings.ClaudeChatModel is { } model ? new(model, settings.ClaudeChatEffort) : null,
        SaveModel = (settings, choice) => (settings.ClaudeChatModel, settings.ClaudeChatEffort) = (choice.Model, choice.Effort)
    };

    public static ChatProvider Antigravity { get; } = new(AntigravityBackend.Id)
    {
        Name = AntigravityBackend.Name,
        App = AntigravityStore.App,
        Setup = AgentSetup.Antigravity,
        CreateChat = store => new AntigravityBackend
        {
            RestoreChat = store.Settings.AntigravityChat, RecoveryFile = Path.Combine(AppPaths.ConfigDirectory, "antigravity-open-reply.json")
        },
        CreateWorkspace = store => new AntigravityWorkspace(store),
        SavedChat = settings => settings.AntigravityChat,
        SaveChat = (settings, chat) => settings.AntigravityChat = chat,
        SavedModel = settings => settings.AntigravityChatModel is { } model ? new(model, settings.AntigravityChatEffort) : null,
        SaveModel = (settings, choice) => (settings.AntigravityChatModel, settings.AntigravityChatEffort) = (choice.Model, choice.Effort)
    };

    public static ChatProvider Default => Codex;
    public static IReadOnlyList<ChatProvider> All { get; } = [Codex, ClaudeCode, Antigravity];
    /// <summary>Null for a provider that this version does not offer.</summary>
    public static ChatProvider? Find(string? id) => All.FirstOrDefault(p => p.Id == id);
}

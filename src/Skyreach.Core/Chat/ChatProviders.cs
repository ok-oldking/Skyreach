using Skyreach.Core.Chat.Antigravity;
using Skyreach.Core.Chat.Dsh;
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
    /// <summary>Its one model, for the main chat (a backend with <see cref="IModelChoiceChat"/>) and for tasks. Null when the user never chose one.</summary>
    public Func<AppSettings, ModelChoice?>? SavedModel { get; init; }
    public Action<AppSettings, ModelChoice>? SaveModel { get; init; }
    /// <summary>The name of this agent in <see cref="AgentTasks.ModelsAsync"/>, which lists its models.</summary>
    public required string App { get; init; }
    /// <summary>Non-empty for a secondary Codex or Claude Code account (e.g. "zhongzhuan" or "work").</summary>
    public string AccountId { get; init; } = "";
    /// <summary>The provider ID persisted in <see cref="AppSettings.DefaultProvider"/>.</summary>
    public string StorageId => AccountId.Length == 0 ? Id : ClaudeAccounts.IsClaude(App) ? ClaudeCodeBackend.Id : CodexAppServerBackend.Id;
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
        SavedModel = settings => settings.CodexModel is { } model ? new(model, settings.CodexEffort) : null,
        SaveModel = (settings, choice) => (settings.CodexModel, settings.CodexEffort) = (choice.Model, choice.Effort)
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
        SavedModel = settings => settings.ClaudeModel is { } model ? new(model, settings.ClaudeEffort) : null,
        SaveModel = (settings, choice) => (settings.ClaudeModel, settings.ClaudeEffort) = (choice.Model, choice.Effort)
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
        SavedModel = settings => settings.AntigravityModel is { } model ? new(model, settings.AntigravityEffort) : null,
        SaveModel = (settings, choice) => (settings.AntigravityModel, settings.AntigravityEffort) = (choice.Model, choice.Effort)
    };

    public static ChatProvider DeepSeekHarness { get; } = new(DshBackend.Id)
    {
        Name = DshCli.Name,
        App = DshBackend.Id,
        Setup = AgentSetup.DeepSeekHarness,
        CreateChat = store => new DshBackend { RestoreChat = store.Settings.DshChat },
        CreateWorkspace = store => new DshWorkspace(store),
        SavedChat = settings => settings.DshChat,
        SaveChat = (settings, chat) => settings.DshChat = chat,
        SavedModel = settings => settings.DshModel is { } model ? new(model, settings.DshEffort) : null,
        SaveModel = (settings, choice) => (settings.DshModel, settings.DshEffort) = (choice.Model, choice.Effort)
    };

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<CodexAccount>,
        System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<ClaudeAccount>, IReadOnlyList<ChatProvider>>> _byAccounts = new();

    public static ChatProvider CodexOf(CodexAccount account) => account.IsDefault ? Codex : new(CodexAppServerBackend.Id + "@" + account.Id)
    {
        Name = account.Name,
        App = account.App,
        AccountId = account.Id,
        Setup = AgentSetup.CodexOf(account),
        CreateChat = store => new CodexAppServerBackend
        {
            Account = account,
            RestoreChat = store.Settings.CodexAccountChats.GetValueOrDefault(account.Id, ""),
            EnablePresentation = true,
            RecoveryFile = Path.Combine(AppPaths.ConfigDirectory, $"open-reply-{account.Id}.json")
        },
        CreateWorkspace = store => new CodexWorkspace(store),
        SavedChat = settings => settings.CodexAccountChats.GetValueOrDefault(account.Id, ""),
        SaveChat = (settings, chat) =>
        {
            if (chat.Length > 0) settings.CodexAccountChats[account.Id] = chat;
            else settings.CodexAccountChats.Remove(account.Id);
        },
        SavedModel = settings => settings.CodexAccountModels.GetValueOrDefault(account.Id),
        SaveModel = (settings, choice) => settings.CodexAccountModels[account.Id] = choice
    };

    public static ChatProvider ClaudeOf(ClaudeAccount account) => account.IsDefault ? ClaudeCode : new(ClaudeCodeBackend.Id + "@" + account.Id)
    {
        Name = account.Name,
        App = account.App,
        AccountId = account.Id,
        Setup = AgentSetup.ClaudeOf(account),
        CreateChat = store => new ClaudeCodeBackend(account)
        {
            RestoreChat = store.Settings.ClaudeAccountChats.GetValueOrDefault(account.Id, ""),
            RecoveryFile = Path.Combine(AppPaths.ConfigDirectory, $"claude-open-reply-{account.Id}.json")
        },
        CreateWorkspace = store => new ClaudeWorkspace(store),
        SavedChat = settings => settings.ClaudeAccountChats.GetValueOrDefault(account.Id, ""),
        SaveChat = (settings, chat) =>
        {
            if (chat.Length > 0) settings.ClaudeAccountChats[account.Id] = chat;
            else settings.ClaudeAccountChats.Remove(account.Id);
        },
        SavedModel = settings => settings.ClaudeAccountModels.GetValueOrDefault(account.Id),
        SaveModel = (settings, choice) => settings.ClaudeAccountModels[account.Id] = choice
    };

    public static ChatProvider Default => Codex;
    public static IReadOnlyList<ChatProvider> All => _byAccounts
        .GetValue(CodexAccounts.All, _ => new())
        .GetValue(ClaudeAccounts.All, claude => [.. CodexAccounts.All.Select(CodexOf), .. claude.Select(ClaudeOf), Antigravity, DeepSeekHarness]);
    /// <summary>Null for a provider that this version does not offer.</summary>
    public static ChatProvider? Find(string? id) => All.FirstOrDefault(p => p.Id == id);
    /// <summary>Resolves the saved main-chat provider, including a secondary Codex account when configured.</summary>
    public static ChatProvider? Find(string? id, string? codexAccount) => Find(id, codexAccount, null);
    /// <summary>Resolves the saved main-chat provider, including a secondary Codex or Claude Code account when configured.</summary>
    public static ChatProvider? Find(string? id, string? codexAccount, string? claudeAccount)
    {
        if (id == CodexAppServerBackend.Id && !string.IsNullOrWhiteSpace(codexAccount))
        {
            var account = codexAccount.Trim().ToLowerInvariant();
            return All.FirstOrDefault(p => p.StorageId == CodexAppServerBackend.Id && p.AccountId == account) ?? Codex;
        }
        if (id == ClaudeCodeBackend.Id && !string.IsNullOrWhiteSpace(claudeAccount))
        {
            var account = claudeAccount.Trim().ToLowerInvariant();
            return All.FirstOrDefault(p => p.StorageId == ClaudeCodeBackend.Id && p.AccountId == account)
                ?? ClaudeOf(ClaudeAccounts.Unconfigured(account));
        }
        return Find(id);
    }
}

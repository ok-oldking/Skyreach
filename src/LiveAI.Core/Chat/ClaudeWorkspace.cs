using LiveAI.Core.Configuration;

namespace LiveAI.Core.Chat;

/// <summary>Claude Code reads the user's prompt here as well when the user opens one of these chats without LiveAI.</summary>
public sealed class ClaudeWorkspace(SettingsStore store) : ManagedWorkspace(store, "CLAUDE.md")
{
    private readonly string _folder = LocalProjects.DefaultFolder;
    public override string Folder => _folder;
    internal ClaudeWorkspace(SettingsStore store, string folder) : this(store) => _folder = folder;
}

using Skyreach.Core.Configuration;

namespace Skyreach.Core.Chat;

/// <summary>Claude Code reads the user's prompt here as well when the user opens one of these chats without Skyreach.</summary>
public sealed class ClaudeWorkspace(SettingsStore store) : ManagedWorkspace(store, "CLAUDE.md")
{
    private readonly string _folder = LocalProjects.DefaultFolder;
    public override string Folder => _folder;
    internal ClaudeWorkspace(SettingsStore store, string folder) : this(store) => _folder = folder;
}

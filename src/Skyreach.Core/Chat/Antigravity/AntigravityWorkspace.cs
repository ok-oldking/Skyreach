using Skyreach.Core.Configuration;

namespace Skyreach.Core.Chat.Antigravity;

/// <summary>Antigravity reads the user's prompt here as well when the user opens one of these chats without Skyreach.</summary>
public sealed class AntigravityWorkspace(SettingsStore store) : ManagedWorkspace(store, "AGENTS.md")
{
    private readonly string _folder = LocalProjects.AntigravityFolder;
    public override string Folder => _folder;
    internal AntigravityWorkspace(SettingsStore store, string folder) : this(store) => _folder = folder;
}

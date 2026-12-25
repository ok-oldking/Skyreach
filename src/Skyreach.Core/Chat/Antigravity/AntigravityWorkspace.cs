using Skyreach.Core.Configuration;

namespace Skyreach.Core.Chat.Antigravity;

/// <summary>Where Antigravity runs Skyreach's chats.</summary>
public sealed class AntigravityWorkspace(SettingsStore store) : ManagedWorkspace(store, "AGENTS.md")
{
    private readonly string _folder = LocalProjects.AntigravityFolder;
    public override string Folder => _folder;
    internal AntigravityWorkspace(SettingsStore store, string folder) : this(store) => _folder = folder;
}

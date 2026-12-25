using Skyreach.Core.Configuration;

namespace Skyreach.Core.Chat;

/// <summary>Where Codex runs Skyreach's chats.</summary>
public sealed class CodexWorkspace(SettingsStore store) : ManagedWorkspace(store, "AGENTS.md")
{
    private readonly string _folder = LocalProjects.CodexFolder;
    public override string Folder => _folder;
    internal CodexWorkspace(SettingsStore store, string folder) : this(store) => _folder = folder;
}

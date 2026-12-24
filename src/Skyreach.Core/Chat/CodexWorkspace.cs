using Skyreach.Core.Configuration;

namespace Skyreach.Core.Chat;

/// <summary>Codex reads the same instructions as Skyreach when it starts a chat in this folder.</summary>
public sealed class CodexWorkspace(SettingsStore store) : ManagedWorkspace(store, "AGENTS.md")
{
    private readonly string _folder = LocalProjects.CodexFolder;
    public override string Folder => _folder;
    internal CodexWorkspace(SettingsStore store, string folder) : this(store) => _folder = folder;
}

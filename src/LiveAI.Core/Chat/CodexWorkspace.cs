using LiveAI.Core.Configuration;

namespace LiveAI.Core.Chat;

/// <summary>Codex reads the same instructions as LiveAI when it starts a chat in this folder.</summary>
public sealed class CodexWorkspace(SettingsStore store) : ManagedWorkspace(store, "AGENTS.md")
{
    private readonly string _folder = LocalProjects.CodexFolder;
    public override string Folder => _folder;
    internal CodexWorkspace(SettingsStore store, string folder) : this(store) => _folder = folder;
}

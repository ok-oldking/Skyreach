using Skyreach.Core.Configuration;

namespace Skyreach.Core.Chat;

/// <summary>
/// CLAUDE.md, because older versions of Claude Code read no AGENTS.md. It also keeps newer ones from loading the shared file a second time, which
/// they would find in a folder above this one.
/// </summary>
public sealed class ClaudeWorkspace(SettingsStore store) : ManagedWorkspace(store, "CLAUDE.md")
{
    private readonly string _folder = LocalProjects.DefaultFolder;
    public override string Folder => _folder;
    internal ClaudeWorkspace(SettingsStore store, string folder) : this(store) => _folder = folder;
}

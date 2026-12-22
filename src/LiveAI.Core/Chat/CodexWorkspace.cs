using LiveAI.Core.Configuration;

namespace LiveAI.Core.Chat;

/// <summary>Desktop reads the same instructions as LiveAI when it starts a chat in this folder.</summary>
public sealed class CodexWorkspace(SettingsStore store, Action<string> openUrl) : IChatWorkspace
{
    private const string Header = "<!-- Managed by LiveAI. Edit the prompt in LiveAI settings. -->";
    private readonly Lock _gate = new();
    public string Folder { get; internal init; } = LocalProjects.CodexFolder;

    public void SyncPrompt()
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Folder);
            var path = Path.Combine(Folder, "AGENTS.md");
            var instructions = store.Settings.Instructions.Trim().ReplaceLineEndings("\n");
            var content = Header + "\n\n" + instructions + "\n";
            var exists = File.Exists(path);
            if (exists)
            {
                var previous = File.ReadAllText(path);
                if (!previous.StartsWith(Header, StringComparison.Ordinal))
                    throw new IOException("AGENTS.md is not managed by LiveAI.");
                if (previous == content) return;
            }
            if (instructions.Length == 0)
            {
                if (exists) File.Delete(path);
                return;
            }
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, content);
                File.Move(temp, path, overwrite: exists);
            }
            finally { File.Delete(temp); }
        }
    }

    /// <summary>Only the explicit settings action should open a Desktop draft.</summary>
    public void AddToSidebar()
    {
        SyncPrompt();
        openUrl("codex://new?path=" + Uri.EscapeDataString(Folder));
    }
}

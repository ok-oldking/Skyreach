using Skyreach.Core.Configuration;

namespace Skyreach.Core.Chat;

/// <summary>Keeps the user's prompt in the file where an agent looks for project instructions.</summary>
public abstract class ManagedWorkspace(SettingsStore store, string fileName) : IChatWorkspace
{
    private const string Header = "<!-- Managed by Skyreach. Edit the prompt in Skyreach settings. -->";
    private readonly Lock _gate = new();
    public abstract string Folder { get; }
    public string PromptFile => fileName;

    public void SyncPrompt()
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Folder);
            var path = Path.Combine(Folder, fileName);
            var instructions = store.Settings.Instructions.Trim().ReplaceLineEndings("\n");
            var content = Header + "\n\n" + instructions + "\n";
            var exists = File.Exists(path);
            if (exists)
            {
                var previous = File.ReadAllText(path);
                if (!previous.StartsWith(Header, StringComparison.Ordinal))
                    throw new IOException($"{fileName} is not managed by Skyreach.");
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
}

using Skyreach.Core.Configuration;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Guide;

namespace Skyreach.Core.Chat;

/// <summary>
/// Keeps a pointer to the user's AGENTS.md where an agent looks for project instructions. A copy of the text would reach the agent twice, and
/// contradict the current one in a Codex chat that began before an edit.
/// </summary>
public abstract class ManagedWorkspace(SettingsStore store, string fileName) : IChatWorkspace
{
    // The files with the whole prompt that older versions wrote begin like this as well.
    private const string Managed = "<!-- Managed by Skyreach.";
    private readonly Lock _gate = new();
    public abstract string Folder { get; }
    public string PointerFile => fileName;

    internal static string Pointer(string guide) => $"""
        {Managed} It replaces this file. -->

        This folder belongs to Skyreach. The user's lasting instructions for every agent are in one file: {guide}
        If your instructions say that you are replying in the Skyreach overlay, you already have them. Do not read the file then.
        Otherwise, read it before your first answer and follow it. Never edit it unless the user asks for that.

        """.ReplaceLineEndings("\n");

    public void WritePointer()
    {
        lock (_gate) Write(Path.Combine(Folder, fileName), Pointer(GuidePath(store)));
    }

    private static string GuidePath(SettingsStore store) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(store.Path))!, UserGuide.FileName);

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var exists = File.Exists(path);
        if (exists)
        {
            var previous = File.ReadAllText(path);
            if (!previous.StartsWith(Managed, StringComparison.Ordinal)) throw new IOException($"{Path.GetFileName(path)} is not managed by Skyreach.");
            if (previous == content) return;
        }
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content);
            File.Move(temp, path, overwrite: exists);
        }
        finally { File.Delete(temp); }
    }

    /// <summary>Replace the prompt that older versions copied into the folders of all agents, also of those that are not in use now.</summary>
    /// <returns>How many files changed.</returns>
    public static int ReplaceCopies(SettingsStore store) => ReplaceCopies(store, Path.GetDirectoryName(LocalProjects.DefaultFolder)!);

    internal static int ReplaceCopies(SettingsStore store, string root)
    {
        var changed = 0;
        var pointer = Pointer(GuidePath(store));
        try
        {
            if (!Directory.Exists(root)) return 0;
            var folders = Directory.GetDirectories(root).SelectMany(f => Directory.GetDirectories(f).Prepend(f));
            foreach (var path in folders.SelectMany(f => new[] { Path.Combine(f, "AGENTS.md"), Path.Combine(f, "CLAUDE.md") }).Where(File.Exists))
                try
                {
                    var text = File.ReadAllText(path);
                    if (!text.StartsWith(Managed, StringComparison.Ordinal) || text == pointer) continue;
                    Write(path, pointer);
                    changed++;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log.Warning($"Could not replace an old copy of the prompt ({error.GetType().Name})."); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log.Warning($"Could not look for old copies of the prompt ({error.GetType().Name})."); }
        if (changed > 0) Log.Info($"Replaced {changed} old copies of the prompt with a pointer to {UserGuide.FileName}");
        return changed;
    }
}

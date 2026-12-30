using System.Security.Cryptography;
using System.Text;

namespace Skyreach.Core.Chat;

/// <summary>Workspaces managed by the CLI providers.</summary>
public static class LocalProjects
{
    private static string Root => Path.GetFullPath(Path.Combine(AppPaths.ConfigDirectory, "projects"));

    // Desktop uses the folder name for new sidebar entries. Keep existing roots
    // stable so renaming the project doesn't split history or require fresh trust.
    internal static string CodexFolder
    {
        get
        {
            var previous = Path.Combine(Root, "codex", "Skyreach");
            return Directory.Exists(previous) ? previous : Path.Combine(Root, "codex", ChatProject.ManagedName);
        }
    }

    internal static bool IsCodexFolder(string path) =>
        string.Equals(Path.TrimEndingDirectorySeparator(path), CodexFolder, StringComparison.OrdinalIgnoreCase);

    /// <summary>Skyreach's folder for providers that need no folder of their own, such as Claude Code.</summary>
    internal static string DefaultFolder => Path.Combine(Root, "Skyreach");

    /// <summary>Antigravity gets its own, because it also reads instruction files that Skyreach writes for others.</summary>
    internal static string AntigravityFolder => Path.Combine(Root, "Skyreach - Antigravity");
    internal static string DshFolder => Path.Combine(Root, "Skyreach - DSH");

    internal static string Fingerprint(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static bool IsManaged(ChatProject project)
    {
        var folder = Path.TrimEndingDirectorySeparator(project.Id);
        if (IsCodexFolder(folder)) return true;
        var name = Path.GetFileName(folder);
        return string.Equals(Path.GetDirectoryName(folder), Root, StringComparison.OrdinalIgnoreCase)
            && (name.Equals("Skyreach", StringComparison.OrdinalIgnoreCase) || name.StartsWith("skyreach-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Skyreach - ", StringComparison.OrdinalIgnoreCase));
    }

    internal static void EnsureWorkspace(ChatProject project)
    {
        // Only create Skyreach's own folder. Never recreate a missing user project.
        if (IsManaged(project)) Directory.CreateDirectory(project.Id);
    }
}

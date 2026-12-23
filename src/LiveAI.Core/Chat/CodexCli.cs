using System.Text.RegularExpressions;

namespace LiveAI.Core.Chat;

/// <summary>Finds the Codex CLI that the user installed. The copy inside Codex Desktop belongs to that app and is never used.</summary>
internal static partial class CodexCli
{
    /// <summary>
    /// The oldest version that has everything LiveAI needs, such as the voices of the account. It also keeps an old CLI away
    /// from chats that a newer Codex has written.
    /// </summary>
    internal static readonly Version Oldest = new(0, 179, 0);
    internal const string Missing = "Codex CLI is not installed. Install it, sign in with \"codex login\", then choose Reconnect in Settings → Chat.";
    internal const string TooOld = "The installed Codex CLI is too old for LiveAI. Update it, then choose Reconnect in Settings → Chat.";
    internal const string Unusable = "The installed Codex CLI does not start. Reinstall it, then choose Reconnect in Settings → Chat.";

    /// <summary>What the user has installed, without what belongs to a desktop app.</summary>
    internal static List<string> Installed(string localData, string path)
    {
        // The installer adds its folder to PATH, but a LiveAI that already runs does not see that.
        var folders = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(f => f.Trim().Trim('"'))
            .Prepend(Path.Combine(localData, "Programs", "OpenAI", "Codex", "bin"));
        string[] desktop = [Path.Combine(localData, "OpenAI", "Codex"), Path.Combine(localData, "Microsoft", "WindowsApps")];
        var found = new List<string>();
        foreach (var folder in folders)
        {
            if (!Path.IsPathFullyQualified(folder) || folder.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
                || desktop.Any(d => Inside(folder, d))) continue;
            // In one folder, the program is what the shim next to it would start.
            if (new[] { "codex.exe", "codex.cmd" }.Select(name => Path.Combine(folder, name)).FirstOrDefault(File.Exists) is { } file
                && !found.Contains(file, StringComparer.OrdinalIgnoreCase)) found.Add(file);
        }
        return found;

        static bool Inside(string folder, string parent) =>
            (Path.TrimEndingDirectorySeparator(folder) + '\\').StartsWith(parent + '\\', StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"\b(\d+)\.(\d+)\.(\d+)")] private static partial Regex Number();
    /// <summary>A preview of a version already has what the version brings.</summary>
    internal static Version? Version(string? output) =>
        output != null && Number().Match(output) is { Success: true } match && System.Version.TryParse(match.Value, out var version) ? version : null;

    /// <summary>The newest CLI, or an error that says what the user has to do. Asking for a version does not touch any chat.</summary>
    internal static async Task<string> FindAsync(IReadOnlyList<string> installed, Func<string, Task<string?>> ask)
    {
        if (installed.Count == 0) throw new CodexAppServerException(Missing);
        var versions = await Task.WhenAll(installed.Select(async file => (File: file, Version: Version(await ask(file)))));
        // Of two that are the same, the first one wins.
        var newest = versions.Where(v => v.Version != null).OrderByDescending(v => v.Version).FirstOrDefault();
        if (newest.Version == null) throw new CodexAppServerException(Unusable);
        return newest.Version >= Oldest ? newest.File : throw new CodexAppServerException(TooOld);
    }

    public static Task<string> FindAsync(CancellationToken token) => FindAsync(
        Installed(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetEnvironmentVariable("PATH") ?? ""),
        async file => await CliProcess.RunAsync(CliProcess.Command(file, Path.GetTempPath(), "--version"), TimeSpan.FromSeconds(15), token) is (0, var output) ? output : null);
}

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>
/// A version as programs print it, such as 0.180.0-alpha.5. A preview comes before its release, and previews compare part by part.
/// </summary>
internal sealed record CodexVersion(Version Number, string Preview) : IComparable<CodexVersion>
{
    public int CompareTo(CodexVersion? other)
    {
        if (other == null) return 1;
        if (Number.CompareTo(other.Number) is not 0 and var number) return number;
        if (Preview.Length == 0 || other.Preview.Length == 0) return other.Preview.Length.CompareTo(Preview.Length);
        var (mine, others) = (Preview.Split('.'), other.Preview.Split('.'));
        for (var i = 0; i < Math.Min(mine.Length, others.Length); i++)
        {
            var (isNumber, otherIsNumber) = (long.TryParse(mine[i], out var a), long.TryParse(others[i], out var b));
            var part = isNumber && otherIsNumber ? a.CompareTo(b) : isNumber != otherIsNumber ? (isNumber ? -1 : 1) : string.CompareOrdinal(mine[i], others[i]);
            if (part != 0) return part;
        }
        return mine.Length.CompareTo(others.Length);
    }

    public override string ToString() => Preview.Length == 0 ? $"{Number}" : $"{Number}-{Preview}";
}

/// <summary>Finds the newest Codex CLI: the one that the user installed, or the one that Codex Desktop brings.</summary>
internal static partial class CodexCli
{
    /// <summary>
    /// The oldest version that has everything Skyreach needs, such as the voices of the account. It also keeps an old CLI away
    /// from chats that a newer Codex has written.
    /// </summary>
    internal static readonly Version Oldest = new(0, 179, 0);
    internal const string Missing = "Codex is not installed. Install the Codex CLI or Codex Desktop and sign in, then choose Reconnect in Settings → Chat.";
    internal const string TooOld = "The installed Codex is too old for Skyreach. Update the Codex CLI or Codex Desktop, then choose Reconnect in Settings → Chat.";
    internal const string Unusable = "The installed Codex does not start. Reinstall the Codex CLI or Codex Desktop, then choose Reconnect in Settings → Chat.";

    /// <summary>
    /// What the user has installed. In these folders, Desktop leaves copies of older versions and a link that starts the app, so they do
    /// not count. <see cref="Bundled"/> finds the program that belongs to the installed Desktop.
    /// </summary>
    internal static List<string> Installed(string localData, string path)
    {
        // The installer adds its folder to PATH, but a Skyreach that already runs does not see that.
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

    private const string DesktopFamily = "OpenAI.Codex_2p2nqsd0c76g0";

    /// <summary>The program inside Codex Desktop, or null. Windows knows where the current user has it, also on another drive.</summary>
    internal static string? Bundled() => OperatingSystem.IsWindows() ? Bundled(PackageFolders(DesktopFamily)) : null;
    internal static string? Bundled(IEnumerable<string> packages) =>
        packages.Select(p => Path.Combine(p, "app", "resources", "codex.exe")).FirstOrDefault(File.Exists);

    [SupportedOSPlatform("windows")]
    private static unsafe List<string> PackageFolders(string family)
    {
        var folders = new List<string>();
        uint count = 0, length = 0;
        if (GetPackagesByPackageFamily(family, ref count, null, ref length, null) != TooSmall || count == 0) return folders;
        var names = new nint[count];
        var text = new char[length];
        fixed (nint* name = names)
        fixed (char* buffer = text)
        {
            // Desktop can be updated between the two calls. The next start of Codex looks again.
            if (GetPackagesByPackageFamily(family, ref count, name, ref length, buffer) != 0) return folders;
            for (var i = 0; i < count; i++)
            {
                uint size = 0;
                if (GetPackagePathByFullName(names[i], ref size, null) != TooSmall) continue;
                var path = new char[size];
                fixed (char* start = path)
                    if (GetPackagePathByFullName(names[i], ref size, start) == 0) folders.Add(new string(start));
            }
        }
        return folders;
    }

    private const int TooSmall = 122;
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int GetPackagesByPackageFamily(string family, ref uint count, nint* names, ref uint length, char* buffer);
    [LibraryImport("kernel32.dll")]
    private static unsafe partial int GetPackagePathByFullName(nint name, ref uint length, char* path);

    [GeneratedRegex(@"\b(\d+\.\d+\.\d+)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?")] private static partial Regex Number();
    internal static CodexVersion? Version(string? output) =>
        output != null && Number().Match(output) is { Success: true } match && System.Version.TryParse(match.Groups[1].Value, out var version)
            ? new(version, match.Groups[2].Value) : null;

    /// <summary>The newest CLI, or an error that says what the user has to do. Asking for a version does not touch any chat.</summary>
    internal static async Task<string> FindAsync(IReadOnlyList<string> installed, Func<string, Task<string?>> ask)
    {
        if (installed.Count == 0) throw new CodexAppServerException(Missing);
        var versions = await Task.WhenAll(installed.Select(async file => (File: file, Version: Version(await ask(file)))));
        // Of two that are the same, the first one wins.
        var newest = versions.Where(v => v.Version != null).OrderByDescending(v => v.Version).FirstOrDefault();
        if (newest.Version == null) throw new CodexAppServerException(Unusable);
        // A preview of the oldest version already has what that version brings.
        if (newest.Version.Number < Oldest) throw new CodexAppServerException(TooOld);
        Log.Info($"Codex {newest.Version}, the newest of {installed.Count} installed");
        return newest.File;
    }

    /// <summary>The user's own come first, so one of them is used when Desktop has the same version.</summary>
    private static List<string> All()
    {
        if (InstalledAgents.Hidden) return [];
        var all = Installed(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetEnvironmentVariable("PATH") ?? "");
        if (Bundled() is { } bundled) all.Add(bundled);
        return all;
    }

    public static Task<string> FindAsync(CancellationToken token) => FindAsync(All(),
        async file => await CliProcess.RunAsync(CliProcess.Command(file, Path.GetTempPath(), "--version"), TimeSpan.FromSeconds(15), token) is (0, var output) ? output : null);
}

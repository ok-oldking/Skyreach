using System.Text.Json;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>Evidence from this live turn only. No paths supplied by tools, no saved grants,
/// and no filesystem changes. A successful, exclusive New-Item must have created an empty directory.</summary>
internal sealed class TemporaryBuilds(string folder, Func<string, bool, string> inspect) : IDisposable
{
    internal sealed record Snapshot(string Path, string Identity, string Contents, long Generation);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (string Command, string Path)> _starting = [];
    private readonly Dictionary<string, string> _created = [];
    private long _generation;

    public void Observe(JsonElement item, bool completed)
    {
        var id = item.Str("id");
        lock (_gate)
        {
            _generation++;
            if (item.Str("type") != "commandExecution" || id == "" || item.Str("cwd") != folder) return;
            var command = item.Str("command");
            try
            {
                if (!completed)
                {
                    if (SafeCommand.BuildPath(command, folder, create: true) is not { } path) return;
                    _created.Remove(path);
                    // Verify the parent and require an actual missing entry, including dangling links.
                    if (!LocalTestOperation.LocalPath(Path.GetDirectoryName(path)!)) return;
                    try { File.GetAttributes(path); }
                    catch (FileNotFoundException) { _starting[id] = (command, path); }
                    return;
                }
                if (!_starting.Remove(id, out var start) || start.Command != command ||
                    item.Str("status") != "completed" || item.Num("exitCode") != 0) return;
                var identity = inspect(start.Path, false);
                if (identity.Length > 0 && !Directory.EnumerateFileSystemEntries(start.Path).Any())
                    _created[start.Path] = identity;
            }
            catch (Exception error) when (error is not OutOfMemoryException) { _starting.Remove(id); }
        }
    }

    internal Snapshot? Check(string path, string project)
    {
        string? identity;
        long generation;
        lock (_gate)
        {
            if (folder != project || !_created.TryGetValue(path, out identity)) return null;
            generation = _generation;
        }
        var contents = inspect(path, true);
        return contents.Length > 0 && inspect(path, false) == identity ? new(path, identity, contents, generation) : null;
    }

    internal bool Consume(Snapshot snapshot)
    {
        lock (_gate) return snapshot.Generation == _generation && _created.Remove(snapshot.Path, out var id) && id == snapshot.Identity;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _created.Clear();
            _starting.Clear();
            _generation++;
        }
    }
}

internal sealed partial record SafeCommand
{
    // Require a single literal operand. Exclude aliases, -Force creation, providers, normalized
    // traversal, profiles supplied by the caller, wildcards and compound scripts.
    internal static string? BuildPath(string command, string cwd, bool create)
    {
        if (command.Length > Longest || Arguments(command) is not [var shell, .. var rest] ||
            !LocalTestOperation.Shells.Contains(shell, StringComparer.OrdinalIgnoreCase) || !LocalTestOperation.LocalPath(shell)) return null;
        if (rest is ["-NoProfile", .. var after]) rest = after;
        if (rest is not ["-Command", var script] || Steps(script) is not [(var words, false)] || words[0].Quoted) return null;
        var tokens = words.Select(w => w.Text.ToLowerInvariant()).ToArray();
        var operand = tokens switch
        {
            ["new-item", "-itemtype", "directory", "-path", _] when create => 4,
            ["new-item", "-path", _, "-itemtype", "directory"] when create => 2,
            ["remove-item", "-literalpath", _, "-recurse"] or
            ["remove-item", "-literalpath", _, "-recurse", "-force"] or
            ["remove-item", "-literalpath", _, "-force", "-recurse"] when !create => 2,
            ["remove-item", "-recurse", "-literalpath", _] when !create => 3,
            ["remove-item", "-recurse", "-force", "-literalpath", _] or
            ["remove-item", "-force", "-recurse", "-literalpath", _] when !create => 4,
            _ => -1
        };
        if (operand < 0 || words.Where((_, i) => i != operand).Any(w => w.Quoted)) return null;
        var path = words[operand].Text.Replace('/', '\\');
        if (path.StartsWith(@".\", StringComparison.Ordinal)) path = path[2..];
        if (!Path.IsPathFullyQualified(path)) path = Path.Combine(cwd, path);
        if (Path.GetFullPath(path) != path || !BuildName().IsMatch(Path.GetFileName(path))) return null;
        var parent = Path.GetDirectoryName(path);
        return parent == Path.Combine(cwd, ".cache") || parent == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ? path : null;
    }

    [GeneratedRegex(@"\Abuild-[a-f0-9]{10,40}\z")]
    private static partial Regex BuildName();
}

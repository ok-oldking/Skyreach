using System.Text.Json;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>
/// What this live turn of a task made in the temp folder or in .cache of its project, for approving its cleanup. What a command says only tells where to look.
/// It counts when Skyreach saw that the path was missing before, or that only one new entry with the made-up name appeared, which the command also printed.
/// It also has to be newer than the start of the command, and the command must not say that something was there already.
/// Nothing is saved, and nothing here changes the file system.
/// </summary>
internal sealed partial class TemporaryBuilds(string folder, Func<string, bool, string> inspect) : IDisposable
{
    /// <param name="Paths">What the command deletes, one per line.</param>
    internal sealed record Snapshot(string Paths, string Identity, string Contents, long Generation);
    private sealed record Start(string Command, DateTime At, List<(SafeCommand.Creation Creation, HashSet<string> Known)> Expected);

    // The times of the file system can be a little behind the clock.
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(100);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Start> _starting = [];
    private readonly Dictionary<string, string> _created = new(StringComparer.OrdinalIgnoreCase);
    private readonly string[] _places = [Path.TrimEndingDirectorySeparator(Path.GetTempPath()), Path.Combine(folder, ".cache")];
    private long _generation;

    public void Observe(JsonElement item, bool completed)
    {
        var id = item.Str("id");
        lock (_gate)
        {
            _generation++;
            // What was moved there is not the task's own, whatever the folder is.
            if (item.Str("type") == "fileChange" && item.Items("changes").Any(c => c.Prop("kind").Str("move_path").Length > 0)) Forget();
            if (item.Str("type") != "commandExecution" || id == "") return;
            var command = item.Str("command");
            try
            {
                // At its end too, because something can be made while it still runs.
                if (Moving(command)) { Forget(); return; }
                if (!completed)
                {
                    var cwd = item.Str("cwd");
                    if (!Path.IsPathFullyQualified(cwd) || !IsWithin(Path.GetFullPath(cwd), folder)) return;
                    var expected = SafeCommand.Creations(command, Path.GetFullPath(cwd)).Where(c => IsTemporary(c.Parent) && !IsProtected(c.Parent, c.Name) && (c.IsRandom || IsMissing(c.Path)))
                        .Select(c => (c, c.IsRandom ? Fitting(c).ToHashSet(StringComparer.OrdinalIgnoreCase) : [])).ToList();
                    if (expected.Count > 0) _starting[id] = new(command, DateTime.UtcNow, expected);
                    return;
                }
                if (!_starting.Remove(id, out var start) || start.Command != command) return;
                // A later part of the command can fail after it made the folder. One that was refused or never ran made nothing.
                if (item.Str("status") is not ("completed" or "failed") || item.Num("exitCode") is not { } code) return;
                var output = item.Str("aggregatedOutput");
                if (Exists().IsMatch(output) || code != 0 && output.Length == 0) return;
                foreach (var (creation, known) in start.Expected)
                {
                    var path = creation.Path;
                    if (creation.IsRandom)
                    {
                        if (Fitting(creation).Where(n => !known.Contains(n)).Take(2).ToList() is not [var name]
                            || !creation.Pattern.Matches(output).Any(m => m.Groups[1].Value.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
                        path = Path.Combine(creation.Parent, name);
                    }
                    if (creation.IsFile ? !File.Exists(path) : !Directory.Exists(path)) continue;
                    if (File.GetCreationTimeUtc(path) < start.At - Slack) continue;
                    if (inspect(path, false) is { Length: > 0 } identity) _created[path] = identity;
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException) { _starting.Remove(id); }
        }

        void Forget()
        {
            _created.Clear();
            _starting.Clear();
        }
    }

    /// <summary>Whether a command could move something that was there before into a folder of this turn. What a search looks for does not count.</summary>
    internal static bool Moving(string command) => Moves().IsMatch(Searches().Replace(SafeCommand.ShellScript(command, profiles: true) ?? command, "$1 "));

    private static IEnumerable<string> Fitting(SafeCommand.Creation creation) => !Directory.Exists(creation.Parent) ? []
        : (creation.IsFile ? Directory.EnumerateFiles(creation.Parent) : Directory.EnumerateDirectories(creation.Parent)).Select(p => Path.GetFileName(p)).Where(creation.Fits);

    /// <summary>Also false for a link that leads nowhere.</summary>
    private static bool IsMissing(string path)
    {
        try { File.GetAttributes(path); return false; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return true; }
    }

    private static bool IsWithin(string path, string parent) =>
        path.Equals(parent, StringComparison.OrdinalIgnoreCase) || path.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>A project can be in the temp folder itself. Of that one, only .cache counts.</summary>
    private bool IsTemporary(string parent) => IsWithin(parent, _places[1]) || IsWithin(parent, _places[0]) && !IsWithin(parent, folder);

    private bool IsProtected(string parent, string name) =>
        IsProtected(name) || _places.Where(p => IsWithin(parent, p)).Any(p => parent[p.Length..].Split('\\').Any(IsProtected));

    /// <summary>Repositories, settings with passwords, and keys. They are worth a look of the user, wherever they are.</summary>
    internal static bool IsProtected(string name) => Protected().IsMatch(name);

    private string? RootOf(string path) => _created.Keys.Where(r => IsWithin(path, r)).MinBy(r => r.Length);

    /// <summary>In something that this turn made. Whether it is still the same is up to <see cref="Check"/>.</summary>
    internal bool Owns(string path)
    {
        lock (_gate) return RootOf(path) != null;
    }

    /// <summary>A folder that something of this turn is in.</summary>
    internal bool IsNear(string path)
    {
        lock (_gate) return _created.Keys.Any(r => IsWithin(r, path));
    }

    /// <summary>Evidence that all of these paths are this turn's own, with everything in them as it is now. Null when a part of it is missing.</summary>
    internal Snapshot? Check(IReadOnlyList<string> paths, string project)
    {
        List<(string Path, string Identity)> roots;
        long generation;
        lock (_gate)
        {
            if (folder != project || paths.Count == 0) return null;
            var found = paths.Select(RootOf).ToList();
            if (found.Any(r => r == null)) return null;
            roots = found.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(r => (r!, _created[r!])).ToList();
            generation = _generation;
        }
        try
        {
            var contents = new List<string>();
            foreach (var (path, identity) in roots)
            {
                var all = inspect(path, true);
                if (all.Length == 0 || inspect(path, false) != identity) return null;
                contents.Add(all);
            }
            return new(string.Join('\n', paths), string.Join('\n', roots.Select(r => r.Path + "|" + r.Identity)), string.Join("\n\n", contents), generation);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }

    /// <summary>Uses the evidence for one answer. What goes as a whole needs new evidence after that.</summary>
    internal bool Consume(Snapshot snapshot)
    {
        lock (_gate)
        {
            if (snapshot.Generation != _generation) return false;
            _generation++;
            foreach (var path in snapshot.Paths.Split('\n'))
                foreach (var root in _created.Keys.Where(r => IsWithin(r, path)).ToList()) _created.Remove(root);
            return true;
        }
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

    [GeneratedRegex(@"\b(move-item|rename-item|robocopy|mklink|junction|symboliclink|hardlink)\b|(^|[;|&({\n'""]|/c|\bgit|\bsudo|\bxargs)\s*(mi|mv|move|ren|rni|rename)\s|\.(move|moveto|rename)\s*\(|\b(os\.|file\]::)replace\s*\(|\.replace\s*\([^(),]*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Moves();
    [GeneratedRegex(@"\b(rg|select-string)(?:\s+-[\w-]+(?:\s+[0-9]+)?)*\s+(?:'[^']*'|""[^""$`]*"")", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Searches();
    [GeneratedRegex(@"already exists?\b|ResourceExists|File exists|\u5DF2\u5B58\u5728|\u5DF2\u7ECF\u5B58\u5728", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Exists();
    [GeneratedRegex(@"\A(\.(git|hg|svn|ssh|gnupg|aws|azure|kube|docker|netrc|npmrc|pypirc|git-credentials)|_netrc|\.env(?!\.(example|sample|template)\z)(\..+)?|.+\.(pem|key|pfx|p12|kdbx|ppk|jks|keystore)|id_(rsa|dsa|ecdsa|ed25519)(\..+)?|(credentials|secrets|auth)(\.json)?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Protected();
}

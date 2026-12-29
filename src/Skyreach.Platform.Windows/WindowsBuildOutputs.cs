using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Skyreach.Core.Chat;

namespace Skyreach.Platform.Windows;

/// <summary>Only byte-identical copies of installed NuGet binaries in standard SDK builds.
/// Never evaluate a project's build scripts or run a clean target in a user's checkout.</summary>
internal static class WindowsBuildOutputs
{
    internal static Task<long> CleanAsync(TaskWorktree work, Func<Action, bool> tryRemove, CancellationToken token) =>
        CleanAsync(work, tryRemove, token, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages"));

    internal static async Task<long> CleanAsync(TaskWorktree work, Func<Action, bool> tryRemove, CancellationToken token, string packages)
    {
        if (work.Integrated is not { } at || work.Marked.Count != 0 || !Regex.IsMatch(work.Id, @"\A[a-f0-9]{8}\z") ||
            !Regex.IsMatch(work.Base, @"\A[a-f0-9]{40}\z") || work.Branch != "skyreach/" + work.Id ||
            work.Repo != Path.Combine(work.ProjectTop, ".git") || Path.GetDirectoryName(work.ProjectTop) is not { } parent) return 0;
        var relative = Path.Combine(Path.GetFileName(work.ProjectTop), work.Id);
        if (work.Top != Path.Combine(parent, RepoWorktrees.Holder, relative) &&
            work.Top != Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Skyreach", "worktrees", relative)) return 0;
        if (RepoWorktrees.IsUnder(work.ProjectTop, work.Top) || RepoWorktrees.IsUnder(work.Top, work.ProjectTop) ||
            !RepoWorktrees.IsUnder(work.Project, work.ProjectTop) ||
            work.Folder != Path.GetFullPath(Path.GetRelativePath(work.ProjectTop, work.Project), work.Top)) return 0;

        using var handles = new BuildOutputHandles();
        handles.Pin(work.Top);
        handles.Pin(packages);
        var git = Path.Combine(work.Repo, "worktrees", work.Id);
        handles.Pin(git);
        using var link = handles.Read(Path.Combine(work.Top, ".git"));
        using var back = handles.Read(Path.Combine(git, "gitdir"));
        using var common = handles.Read(Path.Combine(git, "commondir"));
        using var head = handles.Read(Path.Combine(git, "HEAD"));
        if (Text(link) != "gitdir: " + git.Replace('\\', '/') || Text(back).Replace('/', '\\') != Path.Combine(work.Top, ".git") ||
            Text(common) != "../.." || Text(head) != "ref: refs/heads/" + work.Branch || Busy()) return 0;

        Task<string> Git(params string[] args) => RepoWorktrees.MustWithAsync(work.Top, token, null, null, args);
        var identity = (await Git("rev-parse", "--path-format=absolute", "--show-toplevel", "--absolute-git-dir", "--git-common-dir",
            "--verify", "refs/skyreach/combined/" + work.Id)).Replace('/', '\\').Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!identity.SequenceEqual([work.Top, git, work.Repo, work.Base], StringComparer.OrdinalIgnoreCase)) return 0;
        if (await Git("rev-parse", "HEAD") != await Git("rev-parse", "refs/skyreach/task/" + work.Id + "^1")) return 0;
        // Hold the index against replacement until disposition. Cover staged deletions as well as additions.
        using var index = handles.Read(Path.Combine(git, "index"));
        if ((await Git("ls-files", "-u")).Length != 0) return 0;
        var tracked = Paths(await Git("ls-files", "--cached", "--with-tree=HEAD", "-z"));
        var integrated = Paths(await Git("ls-tree", "-r", "--name-only", "-z", work.Base));
        var copies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var project in tracked.Where(p => p.EndsWith(".csproj", StringComparison.Ordinal) && integrated.Contains(p)))
        {
            token.ThrowIfCancellationRequested();
            try { FindCopies(project); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException) { }
        }
        if (copies.Count == 0) return 0;
        var ignored = Paths(await RepoWorktrees.MustWithAsync(work.Top, token, null, string.Join('\0', copies.Keys) + "\0",
            "check-ignore", "--stdin", "-z"));
        long bytes = 0;
        foreach (var (file, sources) in copies)
        {
            token.ThrowIfCancellationRequested();
            if (!ignored.Contains(file) || tracked.Contains(file) || integrated.Contains(file)) continue;
            try
            {
                if (Busy() || !tryRemove(() => { })) break;
                using var output = handles.Read(Path.Combine(work.Top, file.Replace('/', '\\')), forDeletion: true);
                if (output.Length == 0 || File.GetLastWriteTimeUtc(output.SafeFileHandle) > at || File.GetCreationTimeUtc(output.SafeFileHandle) > at) continue;
                foreach (var source in sources)
                {
                    using var original = handles.Read(source);
                    if (output.Length != original.Length) continue;
                    output.Position = 0;
                    if (!SHA256.HashData(output).AsSpan().SequenceEqual(SHA256.HashData(original))) continue;
                    var size = output.Length;
                    // IntegrateAsync holds this exclusively, including in other Skyreach processes.
                    using var integration = handles.Read(Path.Combine(work.Repo, "skyreach-integrate.lock"));
                    if (Busy() || !tryRemove(() => BuildOutputHandles.Remove(output.SafeFileHandle))) return bytes;
                    bytes += size;
                    break;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return bytes;

        bool Busy() => new[] { "locked", "index.lock", "HEAD.lock", "MERGE_HEAD", "rebase-merge", "rebase-apply", "CHERRY_PICK_HEAD" }
            .Any(name => Path.Exists(Path.Combine(git, name)));

        void FindCopies(string project)
        {
            if (project.Split('/').Any(s => s.StartsWith('.') || s.ToLowerInvariant() is "bin" or "obj" or "models" or "logs" or "chats" or "cache")) return;
            var path = Path.Combine(work.Top, project.Replace('/', '\\'));
            var root = Path.GetDirectoryName(path)!;
            using var csproj = handles.Read(path);
            var obj = Path.Combine(root, "obj");
            using var assets = handles.Read(Path.Combine(obj, "project.assets.json"));
            if (assets.Length > 32 << 20 || File.GetLastWriteTimeUtc(assets.SafeFileHandle) > at) return;
            using var document = JsonDocument.Parse(assets);
            var restore = document.RootElement.GetProperty("project").GetProperty("restore");
            if (restore.GetProperty("projectPath").GetString() != path ||
                restore.GetProperty("packagesPath").GetString()?.TrimEnd('\\') != packages) return;
            var libraries = PackageBinaries(document.RootElement, packages);
            foreach (var build in new[] { "Debug", "Release" })
            {
                var configuration = Path.Combine(obj, build);
                try { handles.Pin(configuration); }
                catch (IOException) { continue; }
                foreach (var framework in Directory.EnumerateDirectories(configuration, "net*"))
                {
                    var tfm = Path.GetFileName(framework);
                    if (!Regex.IsMatch(tfm, @"\Anet[0-9][a-z0-9.-]*\z")) continue;
                    using var list = handles.Read(Path.Combine(framework, Path.GetFileName(path) + ".FileListAbsolute.txt"));
                    if (list.Length > 4 << 20 || File.GetLastWriteTimeUtc(list.SafeFileHandle) > at) continue;
                    using var reader = new StreamReader(list);
                    var prefix = Path.Combine(root, "bin", build, tfm) + "\\";
                    while (reader.ReadLine() is { } line)
                    {
                        if (!line.StartsWith(prefix, StringComparison.Ordinal) ||
                            !libraries.TryGetValue(line[prefix.Length..], out var sources)) continue;
                        handles.Pin(Path.GetDirectoryName(line)!);
                        if (NestedCheckout(line, work.Top)) continue;
                        copies[line[(work.Top.Length + 1)..].Replace('\\', '/')] = sources;
                    }
                }
            }
        }
    }

    private static HashSet<string> Paths(string nulSeparated) =>
        new(nulSeparated.Split('\0', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    private static string Text(FileStream file)
    {
        if (file.Length > 4096) throw new IOException();
        using var reader = new StreamReader(file, leaveOpen: true);
        return reader.ReadToEnd().TrimEnd('\r', '\n');
    }

    private static bool NestedCheckout(string path, string top)
    {
        for (var dir = Path.GetDirectoryName(path); dir != top; dir = Path.GetDirectoryName(dir))
            if (dir == null || Path.Exists(Path.Combine(dir, ".git"))) return true;
        return false;
    }

    private static Dictionary<string, List<string>> PackageBinaries(JsonElement assets, string packages)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var entry in assets.GetProperty("libraries").EnumerateObject())
        {
            var library = entry.Value;
            if (library.GetProperty("type").GetString() != "package" ||
                library.GetProperty("path").GetString() is not { } package ||
                !Regex.IsMatch(package, @"\A[a-z0-9][a-z0-9_.-]*/[0-9][a-z0-9.+-]*\z")) continue;
            foreach (var item in library.GetProperty("files").EnumerateArray())
            {
                if (item.GetString() is not { } asset ||
                    !Regex.IsMatch(asset, @"\A(lib/[a-zA-Z0-9.-]+|runtimes/[a-z0-9-]+/native)/[a-zA-Z0-9_][a-zA-Z0-9_.+-]*\.(dll|so|dylib|pdb)\z")) continue;
                var output = asset.StartsWith("lib/", StringComparison.Ordinal) ? Path.GetFileName(asset) : asset.Replace('/', '\\');
                if (!result.TryGetValue(output, out var paths)) result.Add(output, paths = []);
                paths.Add(Path.Combine(packages, package.Replace('/', '\\'), asset.Replace('/', '\\')));
            }
        }
        return result;
    }
}

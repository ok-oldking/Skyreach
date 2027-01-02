using System.Security.Cryptography;
using System.Text;

namespace Skyreach.Core.Chat;

/// <summary>Only fingerprints go into the queue. An edit that appeared or changed after dispatch needs a person.</summary>
internal sealed record LocalEdit(string File, string Base, string Index, string Working);

/// <summary>Pin the path and exclude other writers until the move or rollback has finished.</summary>
internal interface ILandingFiles : IDisposable
{
    FileStream OpenForUpdate(string path, bool create);
    void RemoveNew(FileStream stream);
}

internal sealed partial class BranchMerges
{
    private const string OverlapReason = "The project's folder has uncommitted changes in files that this merge changes too: {0}. Commit or move them.";
    private const string LayerProblem = "Skyreach could not safely keep both staged and unstaged edits in {0}. Check the local changes before merging.";
    private const string LocalBackup = "skyreach-local-landing";
    private const int MaxBytes = 4 * 1024 * 1024;

    // Ordinary, tracked files only. Do not follow links or use a case-insensitive alias of a Git name.
    private static bool Plain(string top, string file)
    {
        var path = top;
        foreach (var part in file.Split('/'))
        {
            if (part is "" or "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase)
                || part.IndexOfAny([':', '\\', '\r', '\n', '\uFFFD']) >= 0) return false;
            path = Path.Combine(path, part);
            if (Path.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return false;
        }
        return true;
    }

    private static string Fingerprint(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static async Task<Dictionary<string, string>> EntriesAsync(string top, string[] files, CancellationToken token)
    {
        var entries = await RepoWorktrees.MustAsync(top, token, ["--literal-pathspecs", "ls-files", "-v", "--stage", "-z", "--", .. files]);
        return entries.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t', 2))
            .Where(p => p[0].StartsWith("H 100644 ", StringComparison.Ordinal) && p[0].EndsWith(" 0", StringComparison.Ordinal))
            .ToDictionary(p => p[1], p => p[0][9..^2]);
    }

    internal static async Task<List<LocalEdit>> LocalEditsAsync(string top, List<string> dirty, CancellationToken token)
    {
        List<LocalEdit> edits = [];
        if (dirty.Count == 0) return edits;
        try
        {
            var files = dirty.Take(20).Where(f => Plain(top, f) && new FileInfo(Path.Combine(top, f)) is { Exists: true, Length: <= MaxBytes }).ToArray();
            if (files.Length == 0) return edits;
            var index = await EntriesAsync(top, files, token);
            var tree = await RepoWorktrees.MustAsync(top, token, ["--literal-pathspecs", "ls-tree", "-z", "HEAD", "--", .. files]);
            foreach (var line in tree.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t', 2);
                if (!parts[0].StartsWith("100644 blob ", StringComparison.Ordinal) || !index.TryGetValue(parts[1], out var staged)) continue;
                var bytes = await File.ReadAllBytesAsync(Path.Combine(top, parts[1]), token);
                if (!bytes.Contains((byte)0)) edits.Add(new(parts[1], parts[0][12..], staged, Fingerprint(bytes)));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or AgentError) { return []; }
        return edits;
    }

    private static bool CanTry(BranchMerge merge, List<FileChange> changes, List<string> overlap) =>
        changes.Count <= 64 && changes.All(c => c.NewMode == "100644" && (c.IsNew || c.OldMode == "100644")
            && Path.GetFileName(c.File) != ".gitattributes") &&
        overlap.All(f => merge.LocalEdits.Any(e => e.File == f && changes.Any(c => c.File == f && c.Before == e.Base)));

    /// <summary>Build both layers away from the checkout. Keep Git's index lock from the final inspection through publication.</summary>
    private static async Task<bool> TryLayeredAsync(BranchMerge merge, List<FileChange> changes, List<string> overlap, Func<ILandingFiles> files)
    {
        var top = merge.ProjectTop;
        var index = await MustAsync(top, default, "rev-parse", "--path-format=absolute", "--git-path", "index");
        var guard = index + ".lock";
        var copy = index + ".skyreach-" + Guid.NewGuid().ToString("N");
        if (!Path.GetFullPath(index).Equals(Path.GetFullPath(Path.Combine(merge.Repo, "index")), StringComparison.OrdinalIgnoreCase)
            || UnfinishedIn(merge.Repo) != null || !await HasAsync(top, merge.On, merge.Candidate, default)) return false;
        using var held = LockFileExclusive(guard);
        if (held == null) return false;
        var temp = Directory.CreateTempSubdirectory("skyreach-layers-");
        try
        {
            var paths = changes.Select(c => c.File).ToArray();
            if (paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length || paths.Any(f => !Plain(top, f))) return false;
            var attributes = await RepoWorktrees.MustWithAsync(top, default, null, Names(paths), "check-attr", "-z", "--stdin", "filter", "working-tree-encoding", "ident", "merge");
            if (attributes.Split('\0', StringSplitOptions.RemoveEmptyEntries).Chunk(3).Any(a => a[2] != "unspecified")) return false;
            File.Copy(index, copy);
            var entries = await EntriesAsync(top, paths, default);
            var before = await ExportAsync("base", merge.On, changes.Where(c => !c.IsNew).Select(c => c.File));
            var incoming = await ExportAsync("incoming", merge.Candidate, paths);
            var staged = await ExportAsync("index", null, overlap);
            var updates = new StringBuilder();
            List<Replacement> plan = [];
            foreach (var change in changes)
            {
                var file = change.File;
                var path = Path.Combine(top, file);
                var local = overlap.Contains(file) ? merge.LocalEdits.Find(e => e.File == file) : null;
                var old = change.IsNew ? null : Path.Combine(before, file);
                var next = Path.Combine(incoming, file);
                var blob = change.After;
                if (change.IsNew)
                {
                    if (Path.Exists(path) || entries.ContainsKey(file)) return false;
                }
                else if (!entries.TryGetValue(file, out var current) || current != (local?.Index ?? change.Before)) return false;

                var expected = old == null ? null : ReadText(old);
                if (local != null)
                {
                    var work = ReadText(path);
                    if (Fingerprint(work) != local.Working) return false;
                    var stagedFile = Path.Combine(staged, file);
                    var result = Path.Combine(temp.FullName, "merged-index");
                    File.Copy(stagedFile, result, true);
                    // I' = merge(I, HEAD, candidate). W' = merge(W, I, I'). A reversal in W must stay unstaged.
                    if (!await Combine(result, old!, next)) return false;
                    blob = await MustAsync(top, default, "hash-object", "-w", "--path=" + file, "--", result);
                    next = Path.Combine(temp.FullName, "merged-working");
                    File.WriteAllBytes(next, work);
                    if (!await Combine(next, stagedFile, result)) return false;
                    expected = work;
                }
                updates.Append($"100644 {blob}\t{file}\0");
                plan.Add(new(path, expected, ReadText(next)));
            }
            await RepoWorktrees.MustWithAsync(top, default, copy, updates.ToString(), "update-index", "-z", "--index-info");
            using var pins = files();
            return await PublishAsync(merge, plan, index, copy, pins);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or AgentError) { return false; }
        finally
        {
            File.Delete(copy);
            temp.Delete(true);
        }

        static string Names(IEnumerable<string> files) => string.Join('\0', files) + "\0";
        async Task<string> ExportAsync(string name, string? tree, IEnumerable<string> files)
        {
            var folder = temp.CreateSubdirectory(name).FullName;
            var other = Path.Combine(temp.FullName, "export.index");
            if (tree != null) await RepoWorktrees.MustWithAsync(top, default, other, null, "read-tree", tree);
            await RepoWorktrees.MustWithAsync(top, default, tree == null ? copy : other, Names(files), "checkout-index", "-z", "--stdin", "--prefix=" + folder.Replace('\\', '/') + "/");
            return folder;
        }
        async Task<bool> Combine(string ours, string ancestor, string theirs) =>
            (await TryAsync(top, default, "merge-file", "-q", "--", ours, ancestor, theirs)).Code == 0;
    }

    private static FileStream? LockFileExclusive(string path)
    {
        try { return new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static byte[] ReadText(string path)
    {
        if (new FileInfo(path).Length > MaxBytes) throw new IOException();
        var bytes = File.ReadAllBytes(path);
        return bytes.Contains((byte)0) ? throw new IOException() : bytes;
    }

    private sealed record Replacement(string Path, byte[]? Original, byte[] Content);

    // Holding the files open without write/delete sharing prevents editors replacing them between compare and write.
    private static async Task<bool> PublishAsync(BranchMerge merge, List<Replacement> plan, string index, string copy, ILandingFiles pins)
    {
        List<(Replacement File, FileStream Stream)> opened = [];
        var recovery = Path.Combine(merge.Repo, LocalBackup);
        var backup = Path.Combine(recovery, "index");
        bool published = false, replaced = false, saved = false;
        int written = 0;
        try
        {
            if (await BranchOf(merge.ProjectTop, default) != merge.Target || await CommitOf(merge.ProjectTop, "HEAD", default) != merge.On ||
                Unfinished.Any(f => f != "index.lock" && Path.Exists(Path.Combine(merge.Repo, f)))) return false;
            // A power loss must leave the original bytes and index available. An interrupted
            // publication blocks future automatic moves, never replay a backup over later edits.
            var empty = Directory.CreateDirectory(copy + ".backup");
            empty.MoveTo(recovery);
            saved = true;
            foreach (var file in plan.Where(f => f.Original != null))
            {
                var path = Path.Combine(recovery, "files", Path.GetRelativePath(merge.ProjectTop, file.Path));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, file.Original!);
            }
            foreach (var file in plan.OrderBy(f => f.Original == null))
            {
                var stream = pins.OpenForUpdate(file.Path, file.Original == null);
                opened.Add((file, stream));
                if (file.Original == null) continue;
                if (stream.Length != file.Original.Length) return false;
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                if (!bytes.AsSpan().SequenceEqual(file.Original)) return false;
            }
            foreach (var (file, stream) in opened)
            {
                written++;
                Put(stream, file.Content);
            }
            File.Replace(copy, index, backup);
            replaced = true;
            var moved = await TryAsync(merge.ProjectTop, default, "update-ref", "-m", "Skyreach: integrate with local edits", Head(merge.Target), merge.Candidate, merge.On);
            published = moved.Code == 0 || await LandedAsync(merge);
            return published;
        }
        finally
        {
            try
            {
                if (!published)
                {
                    if (replaced) File.Replace(backup, index, null);
                    foreach (var (file, stream) in opened.Take(written))
                        if (file.Original != null) Put(stream, file.Original);
                    foreach (var (file, stream) in opened)
                        if (file.Original == null) pins.RemoveNew(stream);
                }
                if (saved) Directory.Delete(recovery, true);
            }
            finally
            {
                foreach (var (_, stream) in opened) stream.Dispose();
            }
        }

        static void Put(FileStream stream, byte[] bytes)
        {
            stream.Position = 0;
            stream.Write(bytes);
            stream.SetLength(bytes.Length);
            stream.Flush(true);
        }
    }
}

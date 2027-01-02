using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>Where a task works.</summary>
/// <param name="Repo">The repository's common Git folder. It is the same for all of its worktrees, whichever agent uses them.</param>
/// <param name="Top">The top folder of the checkout.</param>
/// <param name="Folder">Where the agent starts: the project's folder in that checkout.</param>
/// <param name="Branch">The task's own branch, or "" in the project's own checkout.</param>
/// <param name="Base">A snapshot of the checkout from before the task.</param>
/// <param name="Plain">A folder without Git. Repo and Top are its real path then.</param>
/// <param name="Snapshot">A copy of the commit in Base for a task that only reads. It has no branch.</param>
internal sealed record WorkPlace(string Repo, string Top, string Folder, string Branch = "", string? Base = null, bool Plain = false, bool Snapshot = false)
{
    [System.Text.Json.Serialization.JsonIgnore] public bool IsOwn => Branch.Length > 0;
}

/// <summary>A worktree that Skyreach made for a task. It stays until the user removes it, except for a copy that was only read.</summary>
internal sealed class TaskWorktree
{
    public string Id { get; set; } = "";
    public string Repo { get; set; } = "";
    /// <summary>The project's folder and the top of its checkout, where the changes go.</summary>
    public string Project { get; set; } = "";
    public string ProjectTop { get; set; } = "";
    public string Top { get; set; } = "";
    public string Folder { get; set; } = "";
    public string Branch { get; set; } = "";
    /// <summary>The state of the project that the worktree already has.</summary>
    public string Base { get; set; } = "";
    public DateTime? Integrated { get; set; }
    public bool ReusedSinceIntegration { get; set; }
    /// <summary>Files in which conflicts were marked.</summary>
    public List<string> Marked { get; set; } = [];
    /// <summary>A copy of the commit in Base without a branch, for a task that only reads.</summary>
    public bool Snapshot { get; set; }
    /// <summary>It is being made or removed, so its files mean nothing.</summary>
    public bool Removing { get; set; }
    /// <summary>Files that Git calls changed although nobody touched them, such as because of line endings.</summary>
    public List<string> Noise { get; set; } = [];
    public WorkPlace Place => new(Repo, Top, Folder, Branch, Base, Snapshot: Snapshot);
}

/// <summary>
/// Gives tasks their own Git worktrees and brings their changes together. It works on snapshots: commits that no branch has, kept under refs/skyreach. So it needs
/// no commit of the user or the agent, sees uncommitted work as well, and never changes a branch or the index of the project.
/// </summary>
internal sealed partial class RepoWorktrees
{
    internal const string Holder = ".skyreach-worktrees";
    private static readonly TimeSpan GitLimit = TimeSpan.FromMinutes(5);
    /// <summary>How long the project's own check of a combination can take.</summary>
    internal static TimeSpan VerifyLimit = TimeSpan.FromMinutes(30);

    internal sealed record Repository(string Common, string Top, bool HasCommits);
    internal sealed record Snapshot(string Commit, string Tree);
    internal sealed record Outcome(bool Applied, string Text, string? Problem = null);

    private readonly string _path;
    private readonly Lock _gate = new();
    private readonly List<TaskWorktree> _known;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _repos = new(StringComparer.OrdinalIgnoreCase);

    public RepoWorktrees(string directory)
    {
        _path = Path.Combine(directory, "task-worktrees.json");
        _known = SavedFile.Read<List<TaskWorktree>>(_path) ?? [];
    }

    /// <summary>Held while something decides about a repository's checkouts, takes a snapshot of them or writes into them.</summary>
    public SemaphoreSlim Gate(string repo) => _repos.GetOrAdd(repo, _ => new(1));

    internal TaskWorktree[] IntegratedWorktrees()
    {
        lock (_gate) return _known.Where(w => w is { Integrated: not null, ReusedSinceIntegration: false }).ToArray();
    }

    internal bool StillRegistered(TaskWorktree work)
    {
        var matches = SavedFile.Read<List<TaskWorktree>>(_path)?.Where(w =>
            string.Equals(w.Top, work.Top, StringComparison.OrdinalIgnoreCase) || w.Id == work.Id).ToArray();
        return matches is [{ ReusedSinceIntegration: false, Marked.Count: 0 } saved] && saved.Id == work.Id &&
            saved.Integrated == work.Integrated && saved.Place == work.Place && saved.ProjectTop == work.ProjectTop && saved.Project == work.Project;
    }

    /// <summary>The task's commits are in the project now.</summary>
    internal void Integrated(string top, string commit)
    {
        lock (_gate)
        {
            if (Of(top) is not { } work) return;
            (work.Base, work.Integrated, work.ReusedSinceIntegration) = (commit, DateTime.UtcNow, false);
            Save();
        }
    }

    // Completion of an earlier integration says nothing about a new turn, even if it fails.
    internal void Reusing(TaskWorktree work)
    {
        lock (_gate)
        {
            if (work.Integrated == null || work.ReusedSinceIntegration) return;
            work.ReusedSinceIntegration = true;
            Save();
        }
    }

    public TaskWorktree? Of(string folder)
    {
        lock (_gate) return folder.Length == 0 ? null : _known.LastOrDefault(w => IsUnder(folder, w.Top));
    }

    /// <summary>The worktree that was made for this task, if it is still there.</summary>
    public WorkPlace? MadeFor(string id)
    {
        lock (_gate) return _known.FirstOrDefault(w => w.Id == id && !w.Snapshot && Directory.Exists(w.Top))?.Place;
    }

    /// <summary>The project of a folder. For the user, a chat in a worktree belongs to the project it was made for.</summary>
    public string ProjectOf(string folder) => Of(folder)?.Project ?? folder;

    public IReadOnlyList<string> FoldersOf(string project)
    {
        lock (_gate)
        {
            var own = _known.Where(w => w.Project.Equals(project, StringComparison.OrdinalIgnoreCase)).ToLookup(w => w.Snapshot, w => w.Folder);
            return [.. own[false].TakeLast(10), .. own[true].TakeLast(ListedCopies)];
        }
    }

    private void Save()
    {
        lock (_gate) SavedFile.Write(_path, _known);
    }

    internal static bool IsUnder(string folder, string top) => folder.Equals(top, StringComparison.OrdinalIgnoreCase)
        // The root of a drive keeps its separator.
        || folder.StartsWith(Path.EndsInDirectorySeparator(top) ? top : top + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>One spelling for each folder: absolute, without a separator at its end, and with links and junctions followed.</summary>
    internal static string RealPath(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        try
        {
            var root = Path.GetPathRoot(full)!;
            var at = root;
            foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                at = Path.Combine(at, part);
                if (new DirectoryInfo(at).ResolveLinkTarget(returnFinalTarget: true) is { } target) at = target.FullName;
            }
            return Path.TrimEndingDirectorySeparator(at);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return full; }
    }

    /// <summary>The top of the checkout that a folder is in, or null without Git. Starts no program.</summary>
    public static string? TopOf(string folder)
    {
        for (var at = folder; at is { Length: > 0 }; at = Path.GetDirectoryName(at))
            if (Path.Exists(Path.Combine(at, ".git"))) return Path.TrimEndingDirectorySeparator(at);
        return null;
    }

    public static async Task<Repository?> FindAsync(string folder, CancellationToken token)
    {
        if (TopOf(folder) is not { } top) return null;
        var common = await GitAsync(top, token, "rev-parse", "--path-format=absolute", "--git-common-dir");
        // Tasks still take turns in a repository that Git does not want to read.
        if (common.Code != 0) return new(top, top, false);
        var head = await GitAsync(top, token, "rev-parse", "-q", "--verify", "HEAD");
        return new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(common.Output.Trim())), top, head.Code == 0);
    }

    /// <summary>Everything in a checkout that Git does not ignore, also what is not committed.</summary>
    public static async Task<Snapshot> SnapshotAsync(string top, string name, CancellationToken token)
    {
        if ((await MustAsync(top, token, "ls-files", "-u")).Length > 0) throw new AgentError($"{top} is in the middle of a merge with conflicts.");
        var index = (await MustAsync(top, token, "rev-parse", "--path-format=absolute", "--git-path", "index")).Trim();
        var copy = Path.Combine(Path.GetTempPath(), $"skyreach-{Guid.NewGuid():N}.index");
        try
        {
            if (File.Exists(index))
            {
                File.Copy(index, copy);
                // Git compares this with the files, to tell which of them it has to read again.
                File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(index));
            }
            await MustWithAsync(top, token, copy, null, "-c", "core.fsmonitor=false", "-c", "core.safecrlf=false", "add", "-A", "--", ".");
            var tree = (await MustWithAsync(top, token, copy, null, "write-tree")).Trim();
            var commit = await CommitAsync(top, tree, "HEAD", token);
            await MustAsync(top, token, "update-ref", "refs/skyreach/" + name, commit);
            return new(commit, tree);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw new AgentError($"Skyreach could not read the Git index of {top}."); }
        finally
        {
            try { File.Delete(copy); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<string> CommitAsync(string top, string tree, string parent, CancellationToken token) =>
        (await MustAsync(top, token, "-c", "user.name=Skyreach", "-c", "user.email=skyreach@localhost", "commit-tree", tree, "-p", parent, "-m", "Skyreach snapshot")).Trim();

    /// <summary>Start from HEAD only. Never copy edits made while the worktree is being prepared.</summary>
    public async Task<TaskWorktree> CreateAsync(Repository repo, string id, string project, CancellationToken token, Func<TaskWorktree, string, bool>? committed = null, string upstream = "")
    {
        var start = (await MustAsync(repo.Top, token, "rev-parse", "HEAD")).Trim();
        await MustAsync(repo.Top, token, "update-ref", "refs/skyreach/base/" + id, start);
        var branch = "skyreach/" + id;
        var (top, problem) = ("", "");
        foreach (var place in Places(repo))
        {
            var path = Path.Combine(place, Path.GetFileName(repo.Top), id);
            var made = await GitAsync(repo.Top, token, "-c", "core.longpaths=true", "worktree", "add", "-b", branch, path, start);
            if (made.Code == 0)
            {
                top = path;
                await HideAsync(place, token);
                break;
            }
            problem = made.Error;
            await DropNewAsync(repo.Top, path, branch);
        }
        if (top.Length == 0) throw new AgentError("Git could not create a worktree. " + Short(problem));
        try
        {
            if (upstream.Length > 0 && !await BranchMerges.HasAsync(top, upstream, "HEAD", token)) throw new AgentError("The new worktree does not have the latest commit of its upstream.");
            var folder = Path.Combine(top, Path.GetRelativePath(repo.Top, project) is var inside and not "." ? inside : "");
            Directory.CreateDirectory(folder);
            var worktree = new TaskWorktree { Id = id, Repo = repo.Common, Project = project, ProjectTop = repo.Top, Top = top, Folder = Path.TrimEndingDirectorySeparator(folder), Branch = branch, Base = start };
            if (committed != null && !committed(worktree, (await MustAsync(top, token, "rev-parse", "HEAD")).Trim())) throw new AgentError("Skyreach could not save the new worktree.");
            lock (_gate) _known.Add(worktree);
            Save();
            Log.Info($"Created a worktree for task {id}");
            return worktree;
        }
        catch
        {
            await DropNewAsync(repo.Top, top, branch);
            throw;
        }
    }

    private static string Shared => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Skyreach", "worktrees");

    /// <summary>Beside the project, so that settings in the folders above it apply to both. Otherwise in a folder of Skyreach.</summary>
    private static string[] Places(Repository repo) => [.. Path.GetDirectoryName(repo.Top) is { } parent ? [Path.Combine(parent, Holder)] : Array.Empty<string>(), Shared];

    /// <summary>A repository around the project does not list the worktrees as new files.</summary>
    private static async Task HideAsync(string place, CancellationToken token)
    {
        if (TopOf(place) != null) try { await File.WriteAllTextAsync(Path.Combine(place, ".gitignore"), "*\n", token); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Takes back what was just made and nobody has worked in yet.</summary>
    private static async Task DropNewAsync(string top, string path, string branch)
    {
        await GitAsync(top, default, "worktree", "remove", "--force", path);
        await GitAsync(top, default, "branch", "-D", branch);
    }

    /// <summary>
    /// Brings a task's changes into the project's checkout, where they stay uncommitted. The combination is made and checked in the task's worktree first, against the project as
    /// it is then. On a conflict or a failed check, the project stays as it is. The caller holds both checkouts.
    /// </summary>
    /// <param name="mark">On a conflict, write it into the task's worktree, so that an agent can resolve it there.</param>
    public async Task<Outcome> IntegrateAsync(TaskWorktree work, string verify, bool mark, Action<string> step, CancellationToken token)
    {
        if (!Directory.Exists(work.Top)) return Failed($"The worktree {work.Top} no longer exists.");
        if (!Directory.Exists(work.ProjectTop)) return Failed("The project's folder no longer exists.");
        FileStream lockFile;
        // Another Skyreach can have other settings and does not see this queue.
        try { lockFile = new(Path.Combine(work.Repo, "skyreach-integrate.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Failed("Another Skyreach is integrating into this repository. Try again later."); }
        using (lockFile)
        {
            Reusing(work);
            var gate = Gate(work.Repo);
            Snapshot? theirs = null;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                Snapshot ours;
                step("combining");
                await gate.WaitAsync(token);
                try
                {
                    if (await CheckoutProblemAsync(work.ProjectTop, token) is { } problem) return Failed(problem);
                    if (theirs == null)
                    {
                        if (Unresolved(work) is { Count: > 0 } open) return Failed("Conflicts are still marked in the worktree: " + List(open));
                        theirs = await SnapshotAsync(work.Top, "task/" + work.Id, token);
                        if (work.Marked.Count > 0)
                        {
                            work.Marked = [];
                            Save();
                        }
                    }
                    ours = await SnapshotAsync(work.ProjectTop, "project/" + work.Id, token);
                    var (tree, conflicts) = await CombineAsync(work.Top, work.Base, ours.Commit, theirs.Commit, token);
                    if (conflicts.Count > 0) return await ConflictAsync(work, ours, theirs, tree, conflicts, mark, token);
                    if (tree == ours.Tree) return new(true, "The project already has everything from this worktree. Nothing was changed.");
                    var combined = new Snapshot(await CommitAsync(work.Top, tree, ours.Commit, token), tree);
                    await MustAsync(work.Top, token, "update-ref", "refs/skyreach/combined/" + work.Id, combined.Commit);
                    await ApplyAsync(work.Top, theirs.Commit, combined.Commit, token);
                    work.Base = ours.Commit;
                    Save();
                    theirs = combined;
                }
                finally { gate.Release(); }

                step("verifying");
                var (passed, output) = await VerifyAsync(work.Folder, verify, token);
                if (!passed)
                    return Failed($"The check of the combined changes failed, so the project was not changed. The worktree {work.Top} now has the project's current state together with the task's changes, so it can be fixed there and integrated again. " +
                        $"Check: {verify}\nEnd of its output:\n{output}");

                await gate.WaitAsync(token);
                try
                {
                    // What was checked has to be what the project gets.
                    if ((await SnapshotAsync(work.ProjectTop, "project/" + work.Id, token)).Tree != ours.Tree) continue;
                    step("applying");
                    if (await CheckoutProblemAsync(work.ProjectTop, token) is { } problem) return Failed(problem);
                    if ((await SnapshotAsync(work.Top, "task/" + work.Id, token)).Tree != theirs.Tree)
                        return Failed("The worktree changed during verification. Nothing was integrated.");
                    var files = await ApplyAsync(work.ProjectTop, ours.Commit, theirs.Commit, default);
                    (work.Base, work.Integrated, work.ReusedSinceIntegration) = (theirs.Commit, DateTime.UtcNow, false);
                    Save();
                    var commits = (await GitAsync(work.Top, default, "rev-list", "--count", work.Branch, "--not", "--exclude=" + work.Branch, "--branches")).Output.Trim();
                    return new(true, $"The combined changes passed \"{verify}\" and are now in {work.ProjectTop}. They are not committed there, and nothing was pushed. Changed files: {List(files)}." +
                        (commits is "" or "0" ? "" : $" The task also made {commits} commits on branch {work.Branch}. Their changes are included, but the commits themselves were not merged.") +
                        $" The worktree {work.Top} and its branch {work.Branch} were kept.");
                }
                finally { gate.Release(); }
            }
            return Failed("The project changed again each time while the combination was being checked, so nothing was applied. Try again when nothing else works in it.");
        }
    }

    private static Outcome Failed(string problem) => new(false, "", problem);
    private static string List(IReadOnlyList<string> files) => files.Count == 0 ? "none" : string.Join(", ", files.Take(20)) + (files.Count > 20 ? $" and {files.Count - 20} more" : "");
    private static string Short(string text) => text.Trim() is var trimmed && trimmed.Length > 400 ? trimmed[^400..] : trimmed;

    private static async Task<(string Tree, List<string> Conflicts)> CombineAsync(string top, string from, string ours, string theirs, CancellationToken token)
    {
        var merged = await GitAsync(top, token, "merge-tree", "--write-tree", "-z", "--name-only", "--no-messages", "--merge-base=" + from, ours, theirs);
        if (merged.Code is not (0 or 1)) throw new AgentError("Git could not combine the changes. It needs Git 2.40 or newer. " + Short(merged.Error));
        var parts = merged.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return (parts[0].Trim(), merged.Code == 0 ? [] : parts.Skip(1).Distinct().DefaultIfEmpty("(unknown file)").ToList());
    }

    private async Task<Outcome> ConflictAsync(TaskWorktree work, Snapshot ours, Snapshot theirs, string tree, List<string> conflicts, bool mark, CancellationToken token)
    {
        var problem = $"The task's changes conflict with the project in: {List(conflicts)}. ";
        const string Kept = "The project was not changed. ";
        if (!mark) return Failed(problem + Kept + $"The worktree {work.Top} was not changed either.");
        foreach (var file in conflicts)
        {
            // Without marks nobody would see that one side is missing, such as in a picture or a file that one side deleted.
            var content = await GitAsync(work.Top, token, "cat-file", "blob", $"{tree}:{file}");
            if (content.Code != 0 || !HasMarks(content.Output.Split('\n')))
                return Failed(problem + Kept + $"{file} cannot be marked, because one side deleted, moved or replaced it as a whole. The worktree {work.Top} was not changed either. The user has to decide which side counts.");
        }
        var marked = await CommitAsync(work.Top, tree, ours.Commit, token);
        // Known first, so that a half-written worktree is never taken for a finished one.
        work.Marked = conflicts;
        Save();
        await ApplyAsync(work.Top, theirs.Commit, marked, token);
        work.Base = ours.Commit;
        Save();
        return Failed(problem + Kept + $"The conflicts are now marked in the worktree {work.Top}, together with the project's other changes. The task's state before that is kept as refs/skyreach/task/{work.Id}. " +
            "After they are resolved there, it can be integrated again.");
    }

    private static bool HasMarks(IEnumerable<string> lines) => lines.Any(l => l.StartsWith("<<<<<<< ", StringComparison.Ordinal) || l.StartsWith(">>>>>>> ", StringComparison.Ordinal));

    private static List<string> Unresolved(TaskWorktree work) =>
        work.Marked.Where(f => Path.Combine(work.Top, f) is var path && File.Exists(path) && HasMarks(File.ReadLines(path))).ToList();

    /// <summary>
    /// Turns the files that differ between two states into the second one. The checkout has to be in the first one. The index stays as it is. If one file cannot be written, all of them
    /// go back.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ApplyAsync(string top, string from, string to, CancellationToken token)
    {
        var parts = (await MustAsync(top, token, "diff-tree", "-r", "-z", "--no-renames", "--name-status", from, to)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var changes = parts.Chunk(2).Where(c => c.Length == 2).Select(c => (Kind: c[0][0], File: c[1])).ToList();
        if (changes.Count == 0) return [];
        var (added, deleted) = (Files('A'), Files('D'));
        // A snapshot does not have ignored files, so nobody knows about them yet.
        if (added.FirstOrDefault(f => Path.Exists(Path.Combine(top, f)) && !deleted.Any(d => d.Equals(f, StringComparison.OrdinalIgnoreCase) || f.StartsWith(d + "/", StringComparison.OrdinalIgnoreCase))
                && !Directory.Exists(Path.Combine(top, f))) is { } hidden)
            throw new AgentError($"{Path.Combine(top, hidden)} exists already, but Git ignores it. Nothing was written, so that it is not lost.");
        var all = changes.Select(c => c.File).ToList();
        try { await WriteAsync(top, deleted, all.Except(deleted).ToList(), to); }
        catch (Exception error) when (error is AgentError or IOException or UnauthorizedAccessException)
        {
            try { await WriteAsync(top, added, all.Except(added).ToList(), from); }
            catch (Exception again) when (again is AgentError or IOException or UnauthorizedAccessException)
            {
                throw new AgentError($"Only some of the files in {top} could be written, and they could not all be put back. Its state before is kept as commit {from}. {Short(error.Message)}");
            }
            throw new AgentError($"A file in {top} could not be written, so all of them were put back. Another program may have it open. {Short(error.Message)}");
        }
        return all;

        List<string> Files(char kind) => changes.Where(c => c.Kind == kind).Select(c => c.File).ToList();
    }

    /// <summary>It is never cut short, because that would leave half of a change.</summary>
    internal static async Task WriteAsync(string top, IReadOnlyList<string> delete, IReadOnlyList<string> write, string source)
    {
        foreach (var file in delete)
        {
            var path = Path.Combine(top, file);
            if (!File.Exists(path)) continue;
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
            for (var folder = Path.GetDirectoryName(path); folder != null && folder.Length > top.Length && !Directory.EnumerateFileSystemEntries(folder).Any(); folder = Path.GetDirectoryName(folder))
                Directory.Delete(folder);
        }
        if (write.Count > 0)
            await MustWithAsync(top, default, null, string.Join('\0', write), "--literal-pathspecs", "-c", "core.longpaths=true", "restore", "--source=" + source, "--worktree", "--pathspec-from-file=-", "--pathspec-file-nul");
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^\s*Failed ([\w.+]+).* \[[^\]\n]*\d m?s\]\s*$", System.Text.RegularExpressions.RegexOptions.Multiline)] private static partial System.Text.RegularExpressions.Regex FailedTest();

    /// <summary>The names of the tests that "dotnet test" calls failed, without their arguments. Several projects at once print them long before the end.</summary>
    internal static string FailedTests(string output)
    {
        var names = FailedTest().Matches(output).Select(m => m.Groups[1].Value).Distinct().ToList();
        return string.Join(", ", names.Take(10)) + (names.Count > 10 ? $" and {names.Count - 10} more" : "");
    }

    /// <summary>Runs the project's own check, such as its tests, and returns the end of what it printed.</summary>
    /// <param name="printed">Gets each line while the check runs.</param>
    internal static async Task<(bool Passed, string Output)> VerifyAsync(string folder, string command, CancellationToken token, Action<string>? printed = null)
    {
        string? script = null;
        try
        {
            System.Diagnostics.ProcessStartInfo info;
            if (OperatingSystem.IsWindows())
            {
                // cmd has its own rules for quotes in arguments, and none in a file.
                script = Path.Combine(Path.GetTempPath(), $"skyreach-{Guid.NewGuid():N}.cmd");
                await File.WriteAllTextAsync(script, $"@echo off\r\nchcp 65001 >nul\r\n{command}\r\n", new UTF8Encoding(false), token);
                info = CliProcess.Command("cmd.exe", folder, "/d", "/c", script);
            }
            else info = CliProcess.Command("/bin/sh", folder, "-c", command);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            stop.CancelAfter(VerifyLimit);
            using var process = CliProcess.Start(info, keepTree: true);
            try
            {
                process.StandardInput.Close();
                var (output, errors) = (CheckOutput.ReadAsync(process.StandardOutput, printed, stop.Token), CheckOutput.ReadAsync(process.StandardError, printed, stop.Token));
                await process.WaitForExitAsync(stop.Token);
                // What it left running can keep the pipes open.
                process.Kill();
                var text = (await output).Trim() + "\n" + (await errors).Trim();
                var failed = process.ExitCode == 0 ? "" : FailedTests(text);
                // A second try can pass, and then nothing else tells which test is not reliable.
                if (failed.Length > 0) Log.Info($"The check failed in {failed}.");
                var cut = text.Length > 3000;
                // Before the cut, which could leave half of a password.
                text = CheckOutput.Hide(text.Length > 12000 ? text[^12000..] : text);
                string End(int most) => text.Length <= most ? text : text[^most..];
                return (process.ExitCode == 0, !cut ? text.Trim() : failed.Length == 0 ? "…" + End(3000) : $"…{End(2000)}\nFailed tests: {failed}");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (false, "It took too long and was stopped."); }
            finally { process.Kill(); }
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException) { return (false, "It could not be started: " + error.Message); }
        finally
        {
            if (script != null) try { File.Delete(script); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static Task<string> MustAsync(string folder, CancellationToken token, params string[] arguments) => MustWithAsync(folder, token, null, null, arguments);

    internal static async Task<string> MustWithAsync(string folder, CancellationToken token, string? index, string? input, params string[] arguments)
    {
        var (code, output, error) = await GitAsync(folder, token, index, input, arguments);
        return code == 0 ? output : throw new AgentError($"Git failed in {folder}. {Short(error)}");
    }

    internal static Task<(int Code, string Output, string Error)> GitAsync(string folder, CancellationToken token, params string[] arguments) => GitAsync(folder, token, null, null, arguments);

    private static async Task<(int Code, string Output, string Error)> GitAsync(string folder, CancellationToken token, string? index, string? input, string[] arguments, Action<IDictionary<string, string?>>? environment = null)
    {
        var info = CliProcess.Command("git", folder, arguments);
        // Set when a Git hook started Skyreach.
        foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_PREFIX" }) info.Environment.Remove(name);
        if (index != null) info.Environment["GIT_INDEX_FILE"] = index;
        // The agent of another chat may be using Git there.
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        environment?.Invoke(info.Environment);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(GitLimit);
        try
        {
            using var process = CliProcess.Start(info);
            try
            {
                var (output, errors) = (process.StandardOutput.ReadToEndAsync(stop.Token), process.StandardError.ReadToEndAsync(stop.Token));
                if (input != null) await process.StandardInput.WriteAsync(input.AsMemory(), stop.Token);
                process.StandardInput.Close();
                await process.WaitForExitAsync(stop.Token);
                return (process.ExitCode, await output, await errors);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (-1, "", "Git took too long."); }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    // Until it is really gone, it holds the folder.
                    await process.WaitForExitAsync(CancellationToken.None);
                }
            }
        }
        catch (Exception error) when (error is Win32Exception or IOException) { return (-1, "", error.Message); }
    }
}

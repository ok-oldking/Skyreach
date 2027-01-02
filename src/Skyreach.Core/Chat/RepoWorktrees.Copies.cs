using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>
/// Copies of the last commit for tasks that only read. Each is a worktree without a branch. So it starts while others change files of the project, and nothing of it
/// is merged. Skyreach removes it after the task, but never one in which somebody changed something.
/// </summary>
internal sealed partial class RepoWorktrees
{
    private const int KeptCopies = 200, ListedCopies = 5;
    // A hook of the project could write into the checkout that somebody works in.
    private static readonly string[] Quietly = ["-c", "core.longpaths=true", "-c", "core.hooksPath=/dev/null"];

    /// <summary>Held while copies of a repository are made, moved or removed. An update of the main branch has its own gate and does not hold readers up.</summary>
    public SemaphoreSlim CopyGate(string repo) => Gate("copies|" + repo);

    public TaskWorktree? CopyAt(string top)
    {
        lock (_gate) return _known.LastOrDefault(w => w.Snapshot && w.Top.Equals(top, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What is still on the disk, or was only half removed.</summary>
    public IReadOnlyList<TaskWorktree> Copies()
    {
        lock (_gate) return _known.Where(w => w.Snapshot && (w.Removing || Directory.Exists(w.Top))).ToList();
    }

    /// <summary>Whether the last commit has the project's folder. One that Git ignores or does not know yet would be empty in a copy.</summary>
    public static async Task<bool> HasFolderAsync(Repository repo, string project, CancellationToken token) =>
        Inside(repo, project) is var inside && (inside.Length == 0 || await GitAsync(repo.Top, token, "cat-file", "-t", "HEAD:" + inside.Replace('\\', '/')) is (0, var kind, _) && kind.Trim() == "tree");

    private static string Inside(Repository repo, string project) => Path.GetRelativePath(repo.Top, project) is var inside and not "." ? inside : "";

    /// <summary>Makes a copy of the last commit, or of an earlier one. Call it inside the <see cref="CopyGate"/>.</summary>
    /// <param name="top">Where the chat of the task works already, or "" for a new place.</param>
    public async Task<TaskWorktree> CreateCopyAsync(Repository repo, string id, string project, string top, string commit, CancellationToken token)
    {
        if (commit.Length == 0) commit = (await MustAsync(repo.Top, token, "rev-parse", "HEAD")).Trim();
        var problem = "";
        foreach (var path in top.Length > 0 ? [top] : Places(repo).Select(p => Path.Combine(p, Path.GetFileName(repo.Top), id)))
        {
            // Nothing that is there already is Skyreach's to replace.
            if (Path.Exists(path)) { problem = $"{path} exists already."; continue; }
            var copy = new TaskWorktree
            {
                Id = Path.GetFileName(path), Repo = repo.Common, Project = project, ProjectTop = repo.Top, Top = path, Folder = Path.TrimEndingDirectorySeparator(Path.Combine(path, Inside(repo, project))),
                Base = commit, Snapshot = true, Removing = true
            };
            // Known before it is there, so that a crash leaves nothing behind that nobody removes.
            Remember(copy);
            try
            {
                await MustAsync(repo.Top, token, [.. Quietly, "worktree", "add", "--force", "--detach", path, commit]);
                if ((await MustAsync(path, token, "rev-parse", "HEAD")).Trim() != commit) throw new AgentError("Git checked out another commit.");
                await HideAsync(Path.GetDirectoryName(Path.GetDirectoryName(path))!, token);
                // Line endings or filters can make files look changed from the start.
                copy.Noise = await BranchMerges.DirtyAsync(path, token);
                copy.Removing = false;
                Save();
                Log.Info($"Made a copy of commit {commit[..10]} for task {id}, which only reads");
                return copy;
            }
            catch (Exception error)
            {
                await DropCopyAsync(copy);
                if (error is not AgentError) throw;
                problem = error.Message;
            }
        }
        throw new AgentError("Skyreach could not make a separate copy of the last commit for this read-only task, so it was not started. The project's folder was not used instead. " + Short(problem));
    }

    /// <summary>Brings a clean copy to another commit, for a new message to its chat. Call it inside the <see cref="CopyGate"/>.</summary>
    public async Task MoveCopyAsync(TaskWorktree copy, string commit, CancellationToken token)
    {
        if (copy.Base == commit) return;
        await MustAsync(copy.Top, token, [.. Quietly, "checkout", "--quiet", "--detach", commit]);
        copy.Base = commit;
        copy.Noise = await BranchMerges.DirtyAsync(copy.Top, token);
        Save();
    }

    /// <summary>Why this is not the untouched copy that Skyreach made, or null. Nothing that somebody left there may be lost.</summary>
    public async Task<string?> CopyProblemAsync(TaskWorktree copy, CancellationToken token)
    {
        var at = await GitAsync(copy.Top, token, "rev-parse", "--path-format=absolute", "--show-toplevel", "--git-common-dir", "HEAD");
        if (at.Code != 0 || at.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is not [var top, var common, var head]
            || !Same(top, copy.Top) || !Same(common, copy.Repo)) return $"Git no longer knows {copy.Top}.";
        if (head != copy.Base) return $"{copy.Top} has other commits.";
        var dirty = (await BranchMerges.DirtyAsync(copy.Top, token)).Except(copy.Noise).ToList();
        return dirty.Count == 0 ? null : $"Files were changed in {copy.Top}: {BranchMerges.List(dirty)}.";

        static bool Same(string a, string b) => RealPath(a).Equals(RealPath(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>False while it has to stay, because somebody changed something there or a program still uses it. Call it inside the <see cref="CopyGate"/>.</summary>
    public async Task<bool> RemoveCopyAsync(TaskWorktree copy, CancellationToken token)
    {
        if (!copy.Removing && Directory.Exists(copy.Top))
        {
            if (await CopyProblemAsync(copy, token) is { } why)
            {
                Log.Warning($"The copy of task {copy.Id} stays. {why}");
                return false;
            }
            copy.Removing = true;
            Save();
        }
        return await DropCopyAsync(copy);
    }

    private async Task<bool> DropCopyAsync(TaskWorktree copy)
    {
        // Only a folder that has the shape of those that are made above.
        if (!copy.Snapshot || Path.GetFileName(copy.Top) != copy.Id || Path.GetDirectoryName(Path.GetDirectoryName(copy.Top)) is not { } holder || Path.GetFileName(holder) != Holder && holder != Shared) return false;
        try
        {
            if (Directory.Exists(copy.Top)) await Task.Run(() => Delete(new(copy.Top)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"The copy of task {copy.Id} could not be removed yet ({error.GetType().Name}).");
            return false;
        }
        var from = Directory.Exists(copy.ProjectTop) ? copy.ProjectTop : copy.Repo;
        if (Directory.Exists(from)) await GitAsync(from, default, "worktree", "remove", "--force", copy.Top);
        copy.Removing = false;
        Save();
        return true;
    }

    /// <summary>A link or junction goes away itself, and never what it points to.</summary>
    private static void Delete(DirectoryInfo folder)
    {
        foreach (var entry in folder.EnumerateFileSystemInfos())
            if (entry is DirectoryInfo inner && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) Delete(inner);
            else
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReadOnly)) entry.Attributes &= ~FileAttributes.ReadOnly;
                entry.Delete();
            }
        if (folder.Attributes.HasFlag(FileAttributes.ReadOnly)) folder.Attributes &= ~FileAttributes.ReadOnly;
        folder.Delete();
    }

    /// <summary>A removed one stays known for a while, because its chat still belongs to the project.</summary>
    private void Remember(TaskWorktree copy)
    {
        lock (_gate)
        {
            _known.RemoveAll(w => w.Snapshot && w.Top.Equals(copy.Top, StringComparison.OrdinalIgnoreCase));
            foreach (var old in _known.Where(w => w.Snapshot).SkipLast(KeptCopies).Where(w => !w.Removing && !Directory.Exists(w.Top)).ToList()) _known.Remove(old);
            _known.Add(copy);
            if (SavedFile.Write(_path, _known)) return;
            _known.Remove(copy);
        }
        throw new AgentError("Skyreach could not save where the copy for this read-only task is, so it was not started.");
    }
}

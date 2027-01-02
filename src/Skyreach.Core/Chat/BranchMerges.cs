using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>How far the commits of a task are on their way into the project's main branch.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MergeState>))]
public enum MergeState
{
    /// <summary>A task works in the worktree.</summary>
    Working,
    /// <summary>It ended and left nothing that the main branch does not have.</summary>
    Nothing,
    Queued, Checking, Landing,
    /// <summary>It goes on by itself as soon as something else is over or put right.</summary>
    Waiting,
    /// <summary>Somebody has to do something first. <see cref="BranchMerge.Need"/> says what.</summary>
    Blocked,
    Merged
}

/// <summary>What a merge needs from the user or an agent.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MergeNeed>))]
public enum MergeNeed
{
    None,
    /// <summary>Skyreach knows no check for this project, so the user decides.</summary>
    Command,
    /// <summary>The user or the agent asked not to merge it yet.</summary>
    Hold,
    /// <summary>The task did not say clearly that it is done.</summary>
    Task,
    /// <summary>Something is not committed.</summary>
    Commit,
    Conflict,
    /// <summary>The check fails with the changes, but not without them.</summary>
    Check,
    /// <summary>The check fails on the main branch already.</summary>
    Baseline,
    /// <summary>The task changes a file that the check itself runs.</summary>
    Script,
    /// <summary>The project's folder is not ready.</summary>
    Folder,
    /// <summary>Skyreach cannot tell or do this safely.</summary>
    Manual
}

/// <summary>The commits of one worktree that Skyreach made in automatic mode. Saved from the moment the worktree exists, so no restart forgets it.</summary>
internal sealed record BranchMerge
{
    public string Id { get; init; } = "";
    public string Repo { get; init; } = "";
    public string Project { get; init; } = "";
    public string ProjectTop { get; init; } = "";
    public string Top { get; init; } = "";
    public string Branch { get; init; } = "";
    /// <summary>The local main branch that the project's folder was on.</summary>
    public string Target { get; init; } = "";
    /// <summary>The commit that the worktree began with.</summary>
    public string Start { get; init; } = "";
    /// <summary>The commit of the main branch's own upstream that the task was asked to merge into its branch first, or "". See <see cref="SyncWork"/>.</summary>
    public string Upstream { get; init; } = "";
    /// <summary>What was not committed in the project then, so the worktree does not have it.</summary>
    public List<string> Missing { get; init; } = [];
    public List<LocalEdit> LocalEdits { get; init; } = [];
    public string Label { get; init; } = "";
    public MergeState State { get; init; }
    public MergeNeed Need { get; init; }
    /// <summary>In English, with places for <see cref="Parts"/>, so that the user can read it in their language.</summary>
    public string Reason { get; init; } = "";
    public string[] Parts { get; init; } = [];
    /// <summary>The end of what a failed check printed.</summary>
    public string Output { get; init; } = "";
    /// <summary>Why the user or the agent holds it, or null. Only the user takes that back.</summary>
    public string? Hold { get; init; }
    /// <summary>The commit whose unclear outcome the user accepted.</summary>
    public string Accepted { get; init; } = "";
    /// <summary>The commit that the user merges although it changes the check itself, or although there is no check.</summary>
    public string Reviewed { get; init; } = "";
    /// <summary>The task's last commit. A ref keeps it as well.</summary>
    public string Commit { get; init; } = "";
    /// <summary>The merge commit, what it was made on, and the check that it passed.</summary>
    public string Candidate { get; init; } = "";
    public string On { get; init; } = "";
    public string Passed { get; init; } = "";
    /// <summary>How often Skyreach has sent a conflict back to the task's chat.</summary>
    public int Returns { get; init; }
    public DateTime Created { get; init; }
    public DateTime Changed { get; init; }
    public DateTime? Merged { get; init; }
    public bool Dismissed { get; init; }

    [JsonIgnore] public string Text => Parts.Length == 0 ? Reason : string.Format(Reason, Parts);
    public BranchMerge At(MergeState state, MergeNeed need = MergeNeed.None, string reason = "", params string[] parts) => this with { State = state, Need = need, Reason = reason, Parts = parts, Output = "" };
    public string ApprovedTip { get; init; } = "";
    public RegressionState Regression { get; init; }
    public string RegressionKey { get; init; } = "";
    public string TestedRevision { get; init; } = "";
    [JsonIgnore] public bool NeedsUser => Hold == null && Need != MergeNeed.Hold && (State == MergeState.Blocked ||
        State == MergeState.Waiting && Need != MergeNeed.None || State == MergeState.Merged && Regression is RegressionState.Failed or RegressionState.Missing);
}

/// <summary>The user's choices for one repository.</summary>
internal sealed record MergeProject(string Repo, string Top)
{
    /// <summary>Only in files from before there was one switch for all projects. See <see cref="BranchMerges"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Auto { get; init; }
    /// <summary>What the user wants instead of the check that Skyreach finds, or "".</summary>
    public string Command { get; init; } = "";
    /// <summary>Binds the user's confirmation to this command in this repository.</summary>
    public string Confirmed { get; init; } = "";
    public DateTime? ConfirmedAt { get; init; }
    [JsonIgnore] public string? Key => Command.Length > 0 && Confirmed == Fingerprint(Repo, Command) ? Confirmed : null;
    internal static string Fingerprint(string repo, string command) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(repo.ToUpperInvariant() + "\n" + command)));
}

/// <summary>
/// Brings the commits of finished tasks into the local main branch: a merge commit is made without touching any checkout, then the
/// project's folder is fast-forwarded to exactly that commit. It never takes what is not committed, never rewrites or deletes a branch, and never pushes.
/// </summary>
internal sealed partial class BranchMerges
{
    /// <param name="Auto">The switch for all projects. Null in files from before there was one.</param>
    private sealed record Saved(List<MergeProject> Projects, List<BranchMerge> Merges, bool? Auto = null);
    internal const string RegressionMissing = "Merged. The integrated regression has no confirmed result.";
    internal const string WasOff = "Automatic merging was off for this project before.";
    private const int KeptMerged = 100;
    private readonly string _path;
    private readonly Lock _gate = new();
    private List<MergeProject> _projects = [];
    private List<BranchMerge> _merges = [];

    /// <summary>The saved queue exists but cannot be read, so nothing is merged and nothing is written over it.</summary>
    public bool Failed { get; }
    /// <summary>The user's switch for all projects.</summary>
    public bool Auto { get { lock (_gate) return _auto && !Failed; } }
    private bool _auto = true;

    public BranchMerges(string directory)
    {
        _path = Path.Combine(directory, "branch-merges.json");
        if (!File.Exists(_path) && !File.Exists(_path + ".bak")) return;
        var saved = SavedFile.Read<Saved>(_path) ?? SavedFile.Read<Saved>(_path + ".bak");
        if (saved is not { Projects: not null, Merges: not null }) Failed = true;
        else
        {
            (_projects, _merges, _auto) = (saved.Projects, saved.Merges, saved.Auto ?? true);
            if (saved.Auto == null) LeaveProjectSwitches();
            // Never execute persisted shell commands. Keep failed checks and explicit holds for review.
            _projects = [];
            _merges = _merges.Select(m => m switch
            {
                { Regression: RegressionState.Running } => m with { Regression = RegressionState.Missing, Reason = RegressionMissing, Parts = [] },
                { State: MergeState.Checking } or { State: MergeState.Blocked or MergeState.Waiting, Need: MergeNeed.Command }
                    => m.At(MergeState.Working) with { Passed = "", On = "", Candidate = "" },
                { State: MergeState.Blocked, Need: MergeNeed.Script } => m with { Reason = "Review the changes to the project's scripts.", Parts = [] },
                _ => m
            }).ToList();
        }
    }

    /// <summary>
    /// Every project had a switch once. Now all follow the one switch, which is on. Only what already waited in a project that the user had switched off is held, because nobody asked for that.
    /// </summary>
    private void LeaveProjectSwitches()
    {
        var off = _projects.Where(p => p.Auto == false).Select(p => p.Repo).ToList();
        _merges = _merges.Select(m => m.Hold != null || m.State is MergeState.Merged or MergeState.Nothing || !off.Any(o => Same(o, Key(m.Repo))) ? m
            : (m.State is MergeState.Queued or MergeState.Checking or MergeState.Waiting ? m.At(MergeState.Blocked, MergeNeed.Hold, WasOff) : m) with { Hold = WasOff }).ToList();
        _projects = _projects.Select(p => p with { Auto = null }).ToList();
    }

    internal static string Key(string repo) => RepoWorktrees.RealPath(repo);
    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>On the disk before anything relies on it. The last good file stays beside it.</summary>
    private bool Save()
    {
        if (Failed) return false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var file = new FileStream(_path + ".tmp", FileMode.Create, FileAccess.Write))
            {
                JsonSerializer.Serialize(file, new Saved(_projects, _merges, _auto));
                file.Flush(flushToDisk: true);
            }
            if (File.Exists(_path)) File.Replace(_path + ".tmp", _path, _path + ".bak");
            else File.Move(_path + ".tmp", _path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not save the merge queue ({error.GetType().Name}).");
            return false;
        }
    }

    // Projects

    /// <summary>The Git folder of a project whose own checkout this is, or null for a linked worktree and without Git. Starts no program.</summary>
    public static string? RepoOf(string top) => Path.Combine(top, ".git") is var git && Directory.Exists(git) ? Key(git) : null;

    public bool IsAuto(string top) => Auto && RepoOf(top) != null;

    public bool SetAuto(bool auto)
    {
        lock (_gate)
        {
            var before = _auto;
            _auto = auto;
            if (Save())
            {
                // Also in the file that is read when this one is damaged, so that "off" never comes back as "on".
                if (before != auto) Save();
                return true;
            }
            _auto = before;
            return false;
        }
    }

    // Merges

    public IReadOnlyList<BranchMerge> All { get { lock (_gate) return _merges.ToList(); } }
    public BranchMerge? Find(string id) { lock (_gate) return _merges.FirstOrDefault(m => m.Id == id); }
    public BranchMerge? Of(string top) { lock (_gate) return _merges.FirstOrDefault(m => Same(m.Top, top)); }

    public bool Add(BranchMerge merge)
    {
        lock (_gate)
        {
            var before = _merges;
            var old = _merges.Where(m => m.State is MergeState.Merged or MergeState.Nothing && !Directory.Exists(m.Top)).OrderByDescending(m => m.Changed).Skip(KeptMerged).ToHashSet();
            _merges = [.. _merges.Where(m => !old.Contains(m)), merge with { Created = DateTime.UtcNow, Changed = DateTime.UtcNow }];
            if (Save()) return true;
            _merges = before;
            return false;
        }
    }

    /// <summary>Null when it changed since <paramref name="seen"/> or could not be saved. Then nothing may be done that relies on it.</summary>
    public BranchMerge? Update(BranchMerge seen, Func<BranchMerge, BranchMerge> change)
    {
        lock (_gate)
        {
            var at = _merges.FindIndex(m => m.Id == seen.Id);
            if (at < 0 || !ReferenceEquals(_merges[at], seen)) return null;
            var next = change(seen);
            next = next with { Changed = DateTime.UtcNow, Dismissed = next.Dismissed && (next.State, next.Need) == (seen.State, seen.Need) };
            _merges[at] = next;
            if (Save()) return next;
            _merges[at] = seen;
            return null;
        }
    }

    public BranchMerge? Update(string id, Func<BranchMerge, BranchMerge> change)
    {
        lock (_gate) return Find(id) is { } merge ? Update(merge, change) : null;
    }

    // Git

    private static Task<(int Code, string Output, string Error)> TryAsync(string top, CancellationToken token, params string[] arguments) => RepoWorktrees.GitAsync(top, token, arguments);
    private static async Task<string> MustAsync(string top, CancellationToken token, params string[] arguments) => (await RepoWorktrees.MustAsync(top, token, arguments)).Trim();

    private static async Task<string?> CommitOf(string top, string name, CancellationToken token) =>
        await TryAsync(top, token, "rev-parse", "-q", "--verify", name + "^{commit}") is (0, var output, _) ? output.Trim() : null;

    internal static async Task<bool> HasAsync(string top, string commit, string within, CancellationToken token) => (await TryAsync(top, token, "merge-base", "--is-ancestor", commit, within)).Code switch
    {
        0 => true, 1 => false, _ => throw new AgentError("Git could not compare two commits.")
    };

    private static string Head(string branch) => "refs/heads/" + branch;
    private static async Task<string?> BranchOf(string top, CancellationToken token) => await TryAsync(top, token, "symbolic-ref", "-q", "--short", "HEAD") is (0, var output, _) ? output.Trim() : null;

    /// <summary>The local main branch when the project's folder is on it, or null when that is another branch or nobody can tell which one is the main one.</summary>
    public static async Task<string?> TargetAsync(string top, CancellationToken token)
    {
        if (await BranchOf(top, token) is not { } branch) return null;
        string? main = null;
        if (await TryAsync(top, token, "symbolic-ref", "-q", "--short", "refs/remotes/origin/HEAD") is (0, var origin, _)) main = origin.Trim()["origin/".Length..];
        else if ((await MustAsync(top, token, "for-each-ref", "--format=%(refname)", Head("main"), Head("master"))).Split('\n', StringSplitOptions.RemoveEmptyEntries) is [var only]) main = only.Trim()["refs/heads/".Length..];
        return main == branch ? branch : null;
    }

    /// <summary>What Git shows as changed in a checkout, staged or not, with files that it does not know. Both names of a renamed file.</summary>
    public static async Task<List<string>> DirtyAsync(string top, CancellationToken token)
    {
        var output = await RepoWorktrees.MustAsync(top, token, "-c", "core.fsmonitor=false", "status", "--porcelain", "-z", "--no-renames", "--untracked-files=all");
        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(l => l.Length > 3).Select(l => l[3..]).ToList();
    }

    internal static string List(IReadOnlyList<string> files) => string.Join(", ", files.Take(10)) + (files.Count > 10 ? $" and {files.Count - 10} more" : "");

    private static BranchMerge Block(BranchMerge merge, MergeNeed need, string reason, params string[] parts) => merge.At(MergeState.Blocked, need, reason, parts);

    /// <summary>
    /// What the worktree has for the main branch now that nobody works in it. Only commits that can be told apart as the task's own are pinned and queued.
    /// </summary>
    public static async Task<BranchMerge> AssessAsync(BranchMerge merge, CancellationToken token)
    {
        if (!Directory.Exists(merge.Top)) return Block(merge, MergeNeed.Manual, "The worktree {0} is gone. Its commits may still be on branch {1}.", merge.Top, merge.Branch);
        if (!File.Exists(Path.Combine(merge.Top, ".git")) || !Same(Key(merge.Repo), RepoOf(merge.ProjectTop) ?? "")
            || !Same(Key(merge.Repo), Key(await MustAsync(merge.Top, token, "rev-parse", "--path-format=absolute", "--git-common-dir"))))
            return Block(merge, MergeNeed.Manual, "The worktree no longer belongs to this project.");
        if (await CommitOf(merge.Top, Head(merge.Target), token) is not { } target) return Block(merge, MergeNeed.Manual, "The branch {0} no longer exists.", merge.Target);
        if (await BranchOf(merge.Top, token) != merge.Branch) return Block(merge, MergeNeed.Manual, "The worktree {0} is no longer on its branch {1}.", merge.Top, merge.Branch);
        var commit = await MustAsync(merge.Top, token, "rev-parse", "HEAD");
        var dirty = await DirtyAsync(merge.Top, token);
        // Somebody may commit just now. Both have to be about the same moment.
        for (var tries = 0; await MustAsync(merge.Top, token, "rev-parse", "HEAD") is var now && now != commit; tries++)
        {
            if (tries == 3) return Block(merge, MergeNeed.Commit, "Something still commits in the worktree {0}. It is looked at again.", merge.Top);
            (commit, dirty) = (now, await DirtyAsync(merge.Top, token));
        }
        var known = await HasAsync(merge.Top, commit, target, token);
        if (dirty.Count > 0) return Block(merge with { Commit = commit }, MergeNeed.Commit, "Not everything in the worktree {0} is committed: {1}. Commit or remove it there. Nothing was merged.", merge.Top, List(dirty));
        if (known) return merge.At(merge.Merged == null ? MergeState.Nothing : MergeState.Merged) with { Commit = commit };
        if (!await HasAsync(merge.Top, merge.Start, commit, token) || !await HasAsync(merge.Top, merge.Start, target, token))
            return Block(merge, MergeNeed.Manual, "The history of {0} or {1} was rewritten since the task began, so its commits cannot be told apart. Merge it by hand.", merge.Branch, merge.Target);
        // What came in from the main branch is there already. Everything else has to be in the branch's own line and in no other branch.
        // So is what belongs to the main branch's upstream, when the task had to bring that in.
        string[] there = merge.Upstream.Length > 0 && await HasAsync(merge.Top, merge.Upstream, commit, token) ? [target, merge.Upstream] : [target];
        var own = (await MustAsync(merge.Top, token, ["rev-list", "--first-parent", "--reverse", commit, "--not", .. there])).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var all = (await MustAsync(merge.Top, token, ["rev-list", commit, "--not", .. there])).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var others = own.Length == 0 ? [] : (await MustAsync(merge.Top, token, "for-each-ref", "--format=%(refname:short)", "--contains", own[0], "refs/heads"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(b => b != merge.Branch).ToList();
        if (own.Length != all.Length || others.Count > 0)
            return Block(merge, MergeNeed.Manual, "{0} also has commits of other work ({1}), which must not be merged with it. Merge it by hand.", merge.Branch, others.Count > 0 ? List(others) : "?");
        if ((await TryAsync(merge.Top, token, "cat-file", "-e", commit + ":.gitmodules")).Code == 0) return Block(merge, MergeNeed.Manual, "The project has submodules, which Skyreach does not merge by itself.");
        if (await TryAsync(merge.Top, token, "config", "--type=bool", "commit.gpgsign") is (0, var sign, _) && sign.Trim() == "true") return Block(merge, MergeNeed.Manual, "The project signs its commits, which Skyreach does not do by itself.");
        await MustAsync(merge.Top, token, "update-ref", "refs/skyreach/queue/" + merge.Id, commit);
        return merge.At(MergeState.Queued) with { Commit = commit };
    }

    /// <summary>The merge commit of the task with the main branch as it is now. No checkout changes. Null in Candidate when the state already says why there is none.</summary>
    public static async Task<BranchMerge> CombineAsync(BranchMerge merge, CancellationToken token)
    {
        var top = merge.ProjectTop;
        if (await CommitOf(top, Head(merge.Target), token) is not { } target) return Block(merge, MergeNeed.Manual, "The branch {0} no longer exists.", merge.Target);
        if (await HasAsync(top, merge.Commit, target, token)) return merge.At(MergeState.Merged) with { Candidate = "", Merged = DateTime.UtcNow };
        var (commit, conflicts) = await JoinAsync(merge, target, token);
        if (commit == null)
            return Block(merge with { On = target, Candidate = "", Passed = "" }, MergeNeed.Conflict,
                "It conflicts with {0} in: {1}. Ask the task's chat to merge {0} into its branch {2}, resolve that, check and commit it.", merge.Target, List(conflicts), merge.Branch);
        if (commit == merge.Candidate && target == merge.On) return merge;
        await MustAsync(top, token, "update-ref", "refs/skyreach/candidate/" + merge.Id, commit);
        return merge with { Candidate = commit, On = target, Passed = "" };
    }

    /// <summary>The merge commit of a task's commits on top of another commit, or null with the files that conflict. No checkout and no ref changes.</summary>
    internal static async Task<(string? Commit, List<string> Conflicts)> JoinAsync(BranchMerge merge, string onto, CancellationToken token)
    {
        var top = merge.ProjectTop;
        var made = await TryAsync(top, token, "merge-tree", "--write-tree", "-z", "--name-only", "--no-messages", onto, merge.Commit);
        if (made.Code is not (0 or 1)) throw new AgentError("Git could not combine the changes. It needs Git 2.40 or newer.");
        var parts = made.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (made.Code == 1) return (null, parts.Skip(1).Distinct().ToList());
        // On recovery, reuse the exact commit only when a fresh combination of
        // the current parents produces the same tree. A saved hash alone proves neither.
        if (merge.On == onto && merge.Candidate.Length > 0 &&
            await TryAsync(top, token, "show", "-s", "--format=%H %P %T", merge.Candidate) is (0, var saved, _) &&
            saved.Trim() == $"{merge.Candidate} {onto} {merge.Commit} {parts[0].Trim()}")
            return (merge.Candidate, []);
        var title = merge.Label.ReplaceLineEndings(" ").Trim();
        List<string> arguments = ["commit-tree", parts[0].Trim(), "-p", onto, "-p", merge.Commit, "-m", "Merge task: " + (title.Length > 0 ? title : merge.Id), "-m", $"Merged by Skyreach from {merge.Branch}."];
        if ((await TryAsync(top, token, "var", "GIT_COMMITTER_IDENT")).Code != 0) arguments.InsertRange(0, ["-c", "user.name=Skyreach", "-c", "user.email=skyreach@localhost"]);
        return (await MustAsync(top, token, [.. arguments]), []);
    }

    internal sealed record FileChange(string File, string Before, string After, string OldMode, string NewMode)
    {
        public bool IsNew => Before.All(c => c == '0');
        public bool IsGone => After.All(c => c == '0');
    }

    internal static async Task<List<FileChange>> ChangesAsync(string top, string from, string to, CancellationToken token)
    {
        var parts = (await RepoWorktrees.MustAsync(top, token, "diff-tree", "-r", "--raw", "-z", "--no-renames", "--no-abbrev", from, to)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return parts.Chunk(2).Where(c => c.Length == 2).Select(c => (Raw: c[0].Split(' '), File: c[1])).Select(c => new FileChange(c.File, c.Raw[2], c.Raw[3], c.Raw[0][1..], c.Raw[1])).ToList();
    }

    /// <summary>The files of the change that the check names, such as a script. A task must not choose what that runs.</summary>
    public static async Task<List<string>> ScriptsAsync(BranchMerge merge, string command, CancellationToken token)
    {
        var text = command.Replace('\\', '/');
        List<string> found = [];
        foreach (var file in (await ChangesAsync(merge.ProjectTop, merge.On, merge.Candidate, token)).Select(c => c.File).Where(IsRun))
        {
            // Another version of a package is ordinary work. Only the scripts there decide what runs.
            if (Path.GetFileName(file) == "package.json" && await ScriptsOf(merge.On) is var before && await ScriptsOf(merge.Candidate) is var after && before.Count == after.Count && !before.Except(after).Any()) continue;
            found.Add(file);
            Task<Dictionary<string, string>> ScriptsOf(string commit) => ProjectCheck.ScriptsAsync(merge.ProjectTop, commit, file, token);
        }
        return found;

        bool Names(params string[] words) => words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
        bool IsRun(string file)
        {
            var name = Path.GetFileName(file);
            if (Names(file)) return true;
            if (Names("dotnet") && Path.GetExtension(name).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj" or ".targets" or ".props") return true;
            return name.ToLowerInvariant() switch
            {
                "package.json" => Names("npm", "yarn", "bun"),
                "gradlew" or "gradle-wrapper.properties" or "gradle-wrapper.jar" => Names("gradle"),
                "makefile" => Names("make"),
                "justfile" => Names("just"),
                "taskfile.yml" => Names("task"),
                _ => Path.GetExtension(name).ToLowerInvariant() is ".ps1" or ".cmd" or ".bat" or ".sh" or ".py" or ".js" or ".mjs" or ".cjs" && Names(name)
            };
        }
    }

    /// <summary>
    /// Runs the check on exactly this commit, in a worktree that is only for that and is emptied before each check. Null output when another Skyreach uses it.
    /// </summary>
    /// <param name="stage">What to call it while it runs, with its parts.</param>
    public static async Task<(bool Passed, string? Output)> CheckAsync(BranchMerge merge, string commit, ProjectCheck check, MergeProgress progress, string[] stage, CancellationToken token, bool requireResults = false)
    {
        using var only = LockFile(merge.Repo, "skyreach-merge-check.lock");
        if (only == null) return (false, null);
        progress.Begin(false, "Preparing a clean copy for the check");
        var name = "_check-" + MergeProject.Fingerprint(Key(merge.Repo), "")[..8].ToLowerInvariant();
        var folder = Path.Combine(Path.GetDirectoryName(merge.Top)!, name);
        if (!Directory.Exists(folder)) await MustAsync(merge.ProjectTop, token, "-c", "core.longpaths=true", "worktree", "add", "-f", "--detach", folder, commit);
        else
        {
            // Everything in it is deleted next, so it has to be the one that Skyreach made.
            if (!File.Exists(Path.Combine(folder, ".git")) || RepoWorktrees.TopOf(folder) != folder
                || Key(await MustAsync(folder, token, "rev-parse", "--path-format=absolute", "--git-common-dir")) != Key(merge.Repo)
                || await BranchOf(folder, token) != null) throw new AgentError($"{folder} is not the folder that Skyreach made for its checks. Move it away.");
            await MustAsync(folder, token, "-c", "core.longpaths=true", "checkout", "-q", "--detach", "--force", commit);
            await MustAsync(folder, token, "-c", "core.longpaths=true", "clean", "-ffdxq");
        }
        if (await MustAsync(folder, token, "rev-parse", "HEAD") != commit || (await DirtyAsync(folder, token)).Count > 0) throw new AgentError($"{folder} could not be prepared for the check.");
        var at = Path.Combine(folder, check.Folder);
        if (!Directory.Exists(at)) return (false, "The project's folder is not in this commit.");
        progress.Begin(true, stage[0], stage[1..]);
        var results = ".skyreach-tests-" + Guid.NewGuid().ToString("N");
        var started = 0;
        void Observe(string line)
        {
            if (line.StartsWith("Test run for ", StringComparison.Ordinal)) Interlocked.Increment(ref started);
            progress.Print(line);
        }
        var command = requireResults ? check.Command + " --logger trx --results-directory " + results : check.Command;
        var result = await RepoWorktrees.VerifyAsync(at, command, token, Observe);
        if (requireResults && result.Passed && (string.IsNullOrWhiteSpace(result.Output)
            || !CompleteResults(Path.Combine(at, results), started) || await MustAsync(folder, token, "rev-parse", "HEAD") != commit
            || (await TryAsync(folder, token, "diff", "--quiet", "HEAD")).Code != 0))
        {
            progress.End();
            return (false, null);
        }
        progress.End(result.Passed);
        return result;
    }

    internal static bool CompleteResults(string directory, int started = 0)
    {
        if (!Directory.Exists(directory)) return false;
        var files = Directory.GetFiles(directory, "*.trx");
        return files.Length > 0 && files.Length >= started && files.All(file =>
        {
            var root = System.Xml.Linq.XDocument.Load(file).Root;
            var summary = root?.Element(root.Name.Namespace + "ResultSummary");
            var counts = summary?.Element(summary.Name.Namespace + "Counters");
            return (string?)summary?.Attribute("outcome") == "Completed" && counts != null
                && (int?)counts.Attribute("failed") == 0 && (int?)counts.Attribute("passed") is > 0 and var passed
                && (int?)counts.Attribute("executed") == passed && (int?)counts.Attribute("total") == passed;
        });
    }

    /// <summary>Another Skyreach can have other settings and does not see this queue.</summary>
    internal static FileStream? LockFile(string repo, string name)
    {
        try { return new(Path.Combine(repo, name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static readonly string[] Unfinished = ["MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-merge", "rebase-apply", "BISECT_LOG", "index.lock", LocalBackup];

    /// <summary>The sign of a Git operation that somebody has begun and not finished, or null.</summary>
    /// <param name="directory">The Git directory of this one checkout.</param>
    internal static string? UnfinishedIn(string directory) => Unfinished.FirstOrDefault(f => Path.Exists(Path.Combine(directory, f)));

    /// <summary>Why the project's folder cannot take the checked commit now, or null.</summary>
    /// <param name="despiteChanges">Leave out what is not committed but known to Git as changed or new. What Git ignores still counts.</param>
    public static async Task<BranchMerge?> NotReadyAsync(BranchMerge merge, CancellationToken token, bool despiteChanges = false)
    {
        var top = merge.ProjectTop;
        if (await BranchOf(top, token) is var branch && branch != merge.Target) return Wait("The project's folder is on {0} and not on {1}. Switch back when you are done there.", branch ?? "HEAD", merge.Target);
        if (UnfinishedIn(merge.Repo) is { } open) return Wait("A Git operation is not finished in the project's folder ({0}). Finish or cancel it there.", open);
        var changes = await ChangesAsync(top, merge.On, merge.Candidate, token);
        var dirty = (await DirtyAsync(top, token)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var overlap = changes.Where(c => dirty.Contains(c.File)).Select(c => c.File).ToList();
        if (overlap.Count > 0 && !despiteChanges)
        {
            if (!CanTry(merge, changes, overlap)) return Wait(OverlapReason, List(overlap));
            if (merge.Reason == LayerProblem) return Wait(LayerProblem, List(overlap));
        }
        // Also what Git ignores. It would be replaced without a word.
        var gone = changes.Where(c => c.IsGone).Select(c => c.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hidden = changes.Where(c => c.IsNew && File.Exists(Path.Combine(top, c.File)) && !gone.Contains(c.File) && !dirty.Contains(c.File)).Select(c => c.File).ToList();
        return hidden.Count > 0 ? Wait("The project's folder already has files that this merge would create: {0}. Move them away.", List(hidden)) : null;

        BranchMerge Wait(string reason, params string[] parts) => merge.At(MergeState.Waiting, MergeNeed.Folder, reason, parts);
    }

    /// <summary>
    /// Moves the project's folder and its branch to the checked merge commit. Git itself refuses when the branch has moved or a file would be lost. Call it with the saved state
    /// <see cref="MergeState.Landing"/> and nobody else in that folder. Null when it is there, and otherwise what went wrong.
    /// </summary>
    public static async Task<BranchMerge?> LandAsync(BranchMerge merge, Func<ILandingFiles>? files)
    {
        var top = merge.ProjectTop;
        // Git would move whatever branch is there.
        if (await BranchOf(top, default) != merge.Target || await CommitOf(top, "HEAD", default) != merge.On)
            return await LandedAsync(merge) ? null : Wait("{0}", $"The project's folder is no longer on {merge.Target} as it was checked.");
        if (UnfinishedIn(merge.Repo) is { } open)
            return Wait("A Git operation is not finished in the project's folder ({0}). Finish or cancel it there.", open);
        var changes = await ChangesAsync(top, merge.On, merge.Candidate, default);
        var dirty = (await DirtyAsync(top, default)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var overlap = changes.Where(c => dirty.Contains(c.File)).Select(c => c.File).ToList();
        if (overlap.Count > 0)
            return files != null && CanTry(merge, changes, overlap) && await TryLayeredAsync(merge, changes, overlap, files)
                ? null : Wait(LayerProblem, List(overlap));
        // Closing Skyreach does not cut it short, because that could leave half of a change.
        var result = await TryAsync(top, default, "-c", "core.longpaths=true", "-c", "gc.auto=0", "merge", "--ff-only", "--no-overwrite-ignore", "--no-autostash", "--no-verify-signatures", "--no-stat", "-q", merge.Candidate);
        if (await LandedAsync(merge)) return null;
        var left = await TakeBackAsync(merge);
        var why = result.Error.Trim() is var text && text.Length > 400 ? text[..400] : text;
        return Wait("{0}", $"Git did not move {merge.Target} to the checked commit. {why}" + (left.Count > 0 ? $" These files need a look, because they are neither as before nor as in the merge: {List(left)}." : ""));

        BranchMerge Wait(string reason, string part) => merge.At(MergeState.Waiting, MergeNeed.Folder, reason, part);
    }

    /// <summary>Both the task's commit and the merge commit are in the main branch.</summary>
    public static async Task<bool> LandedAsync(BranchMerge merge) => merge.Candidate.Length > 0 && await HasAsync(merge.ProjectTop, merge.Candidate, Head(merge.Target), default)
        && await HasAsync(merge.ProjectTop, merge.Commit, Head(merge.Target), default);

    /// <summary>
    /// After a move that stopped halfway: files that are exactly as in the merge commit go back to what the branch has. They were like that before, or the move would not have begun.
    /// Anything else is left alone and returned.
    /// </summary>
    internal static async Task<List<string>> TakeBackAsync(BranchMerge merge)
    {
        var top = merge.ProjectTop;
        if (await CommitOf(top, "HEAD", default) != merge.On) return [];
        List<string> delete = [], write = [], left = [];
        var changes = await ChangesAsync(top, merge.On, merge.Candidate, default);
        var there = changes.Select(c => c.File).Where(f => File.Exists(Path.Combine(top, f))).ToList();
        var hashes = there.Count == 0 ? [] : (await RepoWorktrees.MustWithAsync(top, default, null, string.Join('\n', there) + "\n", "hash-object", "--stdin-paths"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (hashes.Length != there.Count) return there;
        var found = there.Zip(hashes).ToDictionary(p => p.First, p => p.Second);
        foreach (var change in changes)
        {
            var now = found.GetValueOrDefault(change.File);
            if (now == null ? change.IsNew : now == change.Before) continue;
            if (now == null || now == change.After) (change.IsNew ? delete : write).Add(change.File);
            else left.Add(change.File);
        }
        await RepoWorktrees.WriteAsync(top, delete, write, merge.On);
        return left;
    }
}

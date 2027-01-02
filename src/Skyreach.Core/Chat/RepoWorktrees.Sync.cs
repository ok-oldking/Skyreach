using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>
/// What an agent has to solve before its task, because the main branch and its upstream have diverged or files that are not committed are in the way. It is saved with the task.
/// </summary>
/// <param name="Top">The project's checkout.</param>
/// <param name="Ours">The local commit, and <paramref name="Theirs"/> the one of the upstream, which <paramref name="Ref"/> keeps.</param>
/// <param name="Commits">The first of those that are only local.</param>
/// <param name="Files">What was not committed in the checkout.</param>
/// <param name="Clash">The ones of them that the upstream changes too.</param>
/// <param name="Backup">A commit with the checkout as it was, or "".</param>
/// <param name="Open">The task has ended without solving it.</param>
internal sealed record SyncWork(string Top, string Branch, string Ours, string Theirs, string Upstream, string Ref, int Ahead, int Behind, string[] Commits, string[] Files, string[] Clash,
    string Backup = "", bool Open = false)
{
    /// <summary>Nothing has changed since, so another try meets the same.</summary>
    public bool IsSame(SyncWork other) => Top.Equals(other.Top, StringComparison.OrdinalIgnoreCase) && (Branch, Ours, Theirs) == (other.Branch, other.Ours, other.Theirs) && Files.SequenceEqual(other.Files);
}

internal sealed partial class RepoWorktrees
{
    /// <summary>How a local main branch stands to its upstream.</summary>
    /// <param name="Upstream">The upstream commit that the local branch certainly has now, or "" without an upstream.</param>
    /// <param name="NeedsCheckout">It is only behind, and the caller does not hold its checkout yet, which the update would change.</param>
    /// <param name="Problem">Why work must not start from it, with the facts to solve that, or "".</param>
    /// <param name="LocalChanges">Only what is not committed stands in the way.</param>
    /// <param name="Work">What an agent can try to solve, or null when the problem is not of that kind.</param>
    /// <param name="InFolder">The task solves it in the project's folder, so it gets no worktree.</param>
    internal sealed record BaseSync(string Upstream = "", bool NeedsCheckout = false, string Problem = "", bool LocalChanges = false, SyncWork? Work = null, bool InFolder = false);

    private sealed record Upstream(string Remote, string Ref, string SshCommand)
    {
        public string Name => CheckOutput.Hide(Remote) + "/" + (Ref.StartsWith("refs/heads/", StringComparison.Ordinal) ? Ref["refs/heads/".Length..] : Ref);
    }

    /// <summary>The project's main branch, and not one that somebody chose for other work.</summary>
    internal static async Task<bool> IsMainAsync(string top, string branch, CancellationToken token) =>
        branch is "master" or "main" || branch.Length > 0 && branch == await UsualBranchAsync(top, token);

    /// <summary>The branch of a checkout, or "" when it is on none.</summary>
    internal static async Task<string> BranchAsync(string top, CancellationToken token) =>
        await GitAsync(top, token, "symbolic-ref", "-q", "HEAD") is (0, var head, _) && head.StartsWith("refs/heads/", StringComparison.Ordinal) ? head.Trim()["refs/heads/".Length..] : "";

    /// <summary>
    /// Fetches the upstream of a main branch and moves the branch there when nothing can get lost. It never merges, resets, stashes or pushes, and tries nothing twice.
    /// What an agent can solve is in <see cref="BaseSync.Work"/>.
    /// Call it inside the <see cref="Gate"/>.
    /// </summary>
    /// <param name="top">The checkout that is on this branch.</param>
    /// <param name="use">Null while the caller does not hold the checkout. Otherwise it tells who else still uses that, or null.</param>
    internal static async Task<BaseSync> SyncAsync(string common, string top, string branch, Func<Task<string?>>? use, Func<ILandingFiles>? files, CancellationToken token)
    {
        if (await UpstreamAsync(top, branch, token) is not { } upstream) return new();
        var head = "refs/heads/" + branch;
        // A ref of its own, so that no other fetch can change what is compared. Git updates the usual remote branch along with it.
        var kept = "refs/skyreach/upstream/" + branch;
        var fetched = await FetchAsync(top, upstream, kept, token);
        if (fetched.Code != 0)
            return Held($"{upstream.Name} could not be fetched, so nobody knows whether {branch} in {top} is current. Git said: {CheckOutput.Hide(Short(fetched.Error))} Check the network, the remote and its sign-in.");
        var theirs = (await MustAsync(top, token, "rev-parse", "--verify", kept + "^{commit}")).Trim();
        var ours = (await MustAsync(top, token, "rev-parse", "--verify", head + "^{commit}")).Trim();
        if (ours == theirs) return new(theirs);
        var counts = (await MustAsync(top, token, "rev-list", "--left-right", "--count", ours + "..." + theirs, "--")).Split('\t', StringSplitOptions.TrimEntries);
        var (ahead, behind) = (int.Parse(counts[0]), int.Parse(counts[1]));
        // Commits that are only local stay there. Whether and when they are pushed is the user's decision.
        if (behind == 0) return new(theirs);
        var state = $"{branch} in {top} is at {ours[..10]} and {upstream.Name} at {theirs[..10]}.";
        if (ahead > 0) state += $" They have diverged. Commits only local: {ahead}, only upstream: {behind}.";
        // A worktree can bring both together without the checkout.
        if (use == null) return ahead > 0 ? await ForAgentAsync(state) : new(NeedsCheckout: true);

        if (ahead == 0) state += $" It has no commits of its own and lacks these from upstream: {behind}. It could not be updated safely.";
        if (await use() is { } busy) return Held($"{state} {busy}");
        var changed = (await MustAsync(top, token, "-c", "core.fsmonitor=false", "status", "--porcelain", "-z", "--no-renames", "--untracked-files=no"))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(l => l.Length > 3).Select(l => l[3..]).ToList();
        // The same careful move as for a checked merge: Git refuses to overwrite anything, and a move that stops halfway is taken back.
        var move = new BranchMerge
        {
            ProjectTop = top, Repo = (await MustAsync(top, token, "rev-parse", "--absolute-git-dir")).Trim(), Target = branch, On = ours, Candidate = theirs, Commit = theirs
        };
        if (files != null && ahead == 0 && changed.Count > 0)
        {
            var incoming = await BranchMerges.ChangesAsync(top, ours, theirs, token);
            var shared = changed.Where(f => incoming.Any(c => c.File == f)).ToList();
            move = move with { LocalEdits = await BranchMerges.LocalEditsAsync(top, shared, token) };
        }
        var not = await BranchMerges.NotReadyAsync(move, token);
        if (ahead > 0 || changed.Count > 0 && move.LocalEdits.Count == 0 || not != null)
        {
            // An unfinished Git operation is somebody's, and no copy is made of a file that Git ignores. Nobody replaces those.
            if (await BranchMerges.NotReadyAsync(move, token, despiteChanges: true) is { } unsafely) return Held($"{state} {unsafely.Text}");
            return await ForAgentAsync(changed.Count > 0 ? $"{state} These files have uncommitted changes: {BranchMerges.List(changed)}. Commit or move them." : $"{state} {not?.Text}".TrimEnd(), ahead == 0 && changed.Count > 0);
        }
        using (var only = BranchMerges.LockFile(common, "skyreach-integrate.lock"))
        {
            if (only == null) return Held($"{state} Another Skyreach is integrating into this repository.");
            if (await BranchMerges.LandAsync(move, files) is { } problem) return Held($"{state} {CheckOutput.Hide(problem.Text)}");
        }
        if ((await MustAsync(top, token, "rev-parse", "HEAD")).Trim() != theirs || await BranchAsync(top, token) != branch)
            return Held($"{state} The checkout changed during the update. Look at it first.");
        if (changed.Count == 0 && (await MustAsync(top, token, "-c", "core.fsmonitor=false", "status", "--porcelain", "--untracked-files=no")).Trim() is { Length: > 0 } left)
            return Held($"{branch} in {top} was updated to {theirs[..10]}, but its files differ from that commit: {Short(left)} A submodule or a filter may need an update.");
        Log.Info($"Updated {branch} by {behind} commits before a task");
        return new(theirs);

        static BaseSync Held(string problem) => new(Problem: problem);

        async Task<BaseSync> ForAgentAsync(string problem, bool local = false)
        {
            var commits = (await MustAsync(top, token, "log", "--max-count=10", "--format=%h %s", theirs + ".." + ours, "--")).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var files = (await BranchMerges.DirtyAsync(top, token)).Order(StringComparer.Ordinal).ToArray();
            var changes = (await MustAsync(top, token, "diff", "--name-only", "-z", "--no-renames", ours + "..." + theirs, "--")).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return new(Problem: problem, LocalChanges: local, Work: new(top, branch, ours, theirs, upstream.Name, kept, ahead, behind, commits, files, [.. files.Where(changes.Contains)]));
        }
    }

    /// <summary>What the branch is configured to follow on a remote. Without that, the branch of the same name on the only remote, when it was there before. Null for a project that is only local.</summary>
    private static async Task<Upstream?> UpstreamAsync(string top, string branch, CancellationToken token)
    {
        var settings = (await MustAsync(top, token, "config", "--list", "-z")).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Split('\n', 2)).Where(s => s.Length == 2).ToLookup(s => s[0], s => s[1]);
        string Last(string key) => settings[key].LastOrDefault() ?? "";
        var (remote, name) = (Last($"branch.{branch}.remote"), Last($"branch.{branch}.merge"));
        if (remote.Length == 0 || name.Length == 0)
        {
            var remotes = settings.Select(s => s.Key).Where(k => k.StartsWith("remote.", StringComparison.Ordinal) && k.EndsWith(".url", StringComparison.Ordinal)).Select(k => k["remote.".Length..^".url".Length]).ToList();
            if (remotes is not [var only] || (await GitAsync(top, token, "rev-parse", "-q", "--verify", $"refs/remotes/{only}/{branch}")).Code != 0) return null;
            (remote, name) = (only, "refs/heads/" + branch);
        }
        // "." follows another local branch. A branch without a commit has nothing to compare.
        return remote == "." || (await GitAsync(top, token, "rev-parse", "-q", "--verify", "refs/heads/" + branch)).Code != 0 ? null : new(remote, name, Last("core.sshcommand"));
    }

    private static Task<(int Code, string Output, string Error)> FetchAsync(string top, Upstream upstream, string into, CancellationToken token)
    {
        // Nobody is there to answer a question, and a transfer that stands still ends.
        var ssh = new[] { Environment.GetEnvironmentVariable("GIT_SSH_COMMAND"), upstream.SshCommand, Environment.GetEnvironmentVariable("GIT_SSH") is { Length: > 0 } ? null : "ssh" }.FirstOrDefault(s => !string.IsNullOrEmpty(s));
        return GitAsync(top, token, null, null,
        [
            "-c", "core.askPass=", "-c", "credential.interactive=false", "-c", "http.lowSpeedLimit=1000", "-c", "http.lowSpeedTime=30",
            "fetch", "--quiet", "--no-tags", "--no-prune", "--no-recurse-submodules", "--no-write-fetch-head", "--no-auto-maintenance", "--", upstream.Remote, $"+{upstream.Ref}:{into}"
        ], environment =>
        {
            (environment["GIT_ASKPASS"], environment["SSH_ASKPASS_REQUIRE"], environment["GCM_INTERACTIVE"]) = ("", "never", "never");
            // PuTTY's program has other options.
            if (ssh != null && !ssh.Contains("plink", StringComparison.OrdinalIgnoreCase)) environment["GIT_SSH_COMMAND"] = ssh + " -oBatchMode=yes -oConnectTimeout=20";
        });
    }
}

using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>Legacy state for rejoining a sync already delivered by a previous version.</summary>
internal sealed record SyncWork(string Top, string Branch, string Ours, string Theirs, string Upstream, string Ref, int Ahead, int Behind, string[] Commits, string[] Files, string[] Clash,
    string Backup = "", bool Open = false);

internal sealed partial class RepoWorktrees
{
    /// <summary>How a local main branch stands to its upstream.</summary>
    /// <param name="Upstream">The upstream commit that the local branch certainly has now, or "" without an upstream.</param>
    /// <param name="NeedsCheckout">It is only behind, and the caller does not hold its checkout yet, which the update would change.</param>
    /// <param name="Problem">Why work must not start from it, with the facts to solve that, or "".</param>
    internal sealed record BaseSync(string Upstream = "", bool NeedsCheckout = false, string Problem = "");

    internal static async Task<string?> CheckoutProblemAsync(string top, CancellationToken token)
    {
        var git = (await MustAsync(top, token, "rev-parse", "--absolute-git-dir")).Trim();
        if (BranchMerges.UnfinishedIn(git) is { } open) return Localizer.T("Unfinished Git operation in {0} ({1}).", top, open);
        var dirty = await BranchMerges.DirtyAsync(top, token);
        return dirty.Count == 0 ? null : Localizer.T("Uncommitted changes in {0}: {1}.", top, BranchMerges.List(dirty));
    }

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
    /// Call it inside the <see cref="Gate"/>.
    /// </summary>
    /// <param name="top">The checkout that is on this branch.</param>
    /// <param name="use">Null while the caller does not hold the checkout. Otherwise it tells who else still uses that, or null.</param>
    internal static async Task<BaseSync> SyncAsync(string common, string top, string branch, Func<Task<string?>>? use, CancellationToken token)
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
        if (ahead > 0) throw new CheckoutBlocked(new(top, $"{state} They have diverged. Resolve the divergence in the project checkout first. Fetched {theirs}.", ours, theirs));
        if (use == null) return new(NeedsCheckout: true);
        if (await use() is { } busy) return Held($"{state} {busy}");
        // The same careful move as for a checked merge: Git refuses to overwrite anything, and a move that stops halfway is taken back.
        var move = new BranchMerge
        {
            ProjectTop = top, Repo = (await MustAsync(top, token, "rev-parse", "--absolute-git-dir")).Trim(), Target = branch, On = ours, Candidate = theirs, Commit = theirs
        };
        if (await BranchMerges.NotReadyAsync(move, token) is { } not) return Held($"{state} {not.Text}");
        using (var only = BranchMerges.LockFile(common, "skyreach-integrate.lock"))
        {
            if (only == null) return Held($"{state} Another Skyreach is integrating into this repository.");
            if (await BranchMerges.LandAsync(move) is { } problem) return Held($"{state} {CheckOutput.Hide(problem.Text)}");
        }
        if ((await MustAsync(top, token, "rev-parse", "HEAD")).Trim() != theirs || await BranchAsync(top, token) != branch)
            return Held($"{state} The checkout changed during the update. Look at it first.");
        Log.Info($"Updated {branch} by {behind} commits before a task");
        return new(theirs);

        static BaseSync Held(string problem) => new(Problem: problem);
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

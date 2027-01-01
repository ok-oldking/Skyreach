namespace Skyreach.Core.Chat;

internal sealed partial class RepoWorktrees
{
    private static async Task<string[]> BranchesAsync(string top, CancellationToken token) =>
        (await MustAsync(top, token, "for-each-ref", "--format=%(refname:strip=2)", "refs/heads/")).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The branch for work without a branch of its own, or "" when nothing tells.</summary>
    internal static async Task<string> UsualBranchAsync(string top, CancellationToken token) => await UsualBranchAsync(top, await BranchesAsync(top, token), "", token);

    private static async Task<string> UsualBranchAsync(string top, string[] branches, string current, CancellationToken token)
    {
        if (branches.Contains("master")) return "master";
        if (await GitAsync(top, token, "symbolic-ref", "-q", "refs/remotes/origin/HEAD") is (0, var remote, _)
            && remote.StartsWith("refs/remotes/origin/", StringComparison.Ordinal))
            return remote.Trim()["refs/remotes/origin/".Length..];
        return branches.Contains("main") ? "main" : branches.Length == 1 ? branches[0] : branches.Length == 0 ? current : "";
    }

    // The repository gate is held. A linked checkout is still the actual named branch.
    // Never switch a user's working tree, reset it, or fall back to editing another branch.
    internal static async Task<(WorkPlace Place, string Target)> CheckoutAsync(Repository repo, string folder,
        string requested, bool fixedChat, CancellationToken token)
    {
        var top = repo.Top;
        var head = await GitAsync(top, token, "symbolic-ref", "-q", "HEAD");
        var current = head.Code == 0 ? head.Output.Trim()["refs/heads/".Length..] : "";
        var branches = await BranchesAsync(top, token);
        var target = requested.Length > 0 ? requested : await UsualBranchAsync(top, branches, current, token);
        if (target.Length == 0 || target != current && !branches.Contains(target))
            throw new AgentError($"Cannot determine or find the local branch '{target}'. Check the repository default or specify a local branch.");
        if (target == current) return (new(repo.Common, top, folder), target);
        if (fixedChat) throw new AgentError($"This chat is on '{current}', not '{target}'. Use a new project chat for '{target}'.");
        var listing = await MustAsync(top, token, "worktree", "list", "--porcelain", "-z");
        var checkout = listing.Split("\0\0").Select(row => row.Split('\0'))
            .FirstOrDefault(row => row.Contains("branch refs/heads/" + target))?[0]["worktree ".Length..];
        if (checkout == null)
        {
            var parent = Path.GetDirectoryName(top) ?? throw new AgentError("No folder beside this repository for a checkout.");
            checkout = Path.Combine(parent, Holder, Path.GetFileName(top), Guid.NewGuid().ToString("N")[..12]);
            await MustAsync(top, token, "worktree", "add", "--", checkout, target);
        }
        checkout = Path.GetFullPath(checkout);
        var path = Path.GetFullPath(Path.Combine(checkout, Path.GetRelativePath(top, folder)));
        if (!Directory.Exists(path) || !IsUnder(RealPath(path), RealPath(checkout)))
            throw new AgentError($"The project folder is missing or outside the checkout on '{target}'.");
        return (new(repo.Common, checkout, path), target);
    }
}

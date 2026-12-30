namespace Skyreach.Core.Chat;

internal sealed partial class RepoWorktrees
{
    // The repository gate is held. A linked checkout is still the actual named branch.
    // Never switch a user's working tree, reset it, or fall back to editing another branch.
    internal static async Task<(WorkPlace Place, string Target)> CheckoutAsync(Repository repo, string folder,
        string requested, bool fixedChat, CancellationToken token)
    {
        var top = repo.Top;
        var head = await GitAsync(top, token, "symbolic-ref", "-q", "HEAD");
        var current = head.Code == 0 ? head.Output.Trim()["refs/heads/".Length..] : "";
        var branches = (await MustAsync(top, token, "for-each-ref", "--format=%(refname:strip=2)", "refs/heads/"))
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var target = requested;
        if (target.Length == 0)
        {
            if (branches.Contains("master")) target = "master";
            else if (await GitAsync(top, token, "symbolic-ref", "-q", "refs/remotes/origin/HEAD") is (0, var remote, _)
                && remote.StartsWith("refs/remotes/origin/", StringComparison.Ordinal))
                target = remote.Trim()["refs/remotes/origin/".Length..];
            else if (branches.Contains("main")) target = "main";
            else if (branches.Length == 1) target = branches[0];
            else if (branches.Length == 0) target = current;
        }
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

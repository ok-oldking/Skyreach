using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

[JsonConverter(typeof(JsonStringEnumConverter<RegressionState>))]
internal enum RegressionState { None, Pending, Running, Passed, Failed, Missing }

public sealed partial class AgentTasks
{
    [GeneratedRegex(@"^[ \t]*SKYREACH-REGRESSION[ \t\r]*$\n?", RegexOptions.Multiline)]
    private static partial Regex RegressionLine();

    // Test seam for projects with no toolchain. The request carries no executable text.
    internal Func<string, CancellationToken, Task<(bool Passed, string? Output)>>? RegressionRunner { get; init; }

    private async Task RunRegressionsAsync(string repo, CancellationToken token)
    {
        foreach (var pending in _merges.All.Where(m => m.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase)
            && IsPending(m) && m.State == MergeState.Merged).GroupBy(m => (m.ProjectTop, m.Target)))
        {
            var group = pending.ToList();
            var first = group[0];
            if (_denied || !IsAuto(first) || HeldWriter(first.ProjectTop) != null) continue;
            var ticket = EnterFolder(first);
            if (!ticket.Granted)
            {
                lock (_pumps) _pumps[repo].Waiting.Add(ticket.Turn.Task);
                continue;
            }

            var progress = NewProgress(group);
            await EnterCheckAsync(progress, token);
            string revision = "", key = "";
            try
            {
                if (_denied || !IsAuto(first)) continue;
                if (!string.Equals(BranchMerges.RepoOf(first.ProjectTop), BranchMerges.Key(repo), StringComparison.OrdinalIgnoreCase))
                    throw new AgentError("The project repository changed.");
                revision = (await RepoWorktrees.MustAsync(first.ProjectTop, token, "rev-parse", "refs/heads/" + first.Target)).Trim();
                foreach (var member in group)
                    if (!await BranchMerges.HasAsync(first.ProjectTop, member.Commit, revision, token))
                        throw new AgentError("The target no longer includes the requested commits.");

                var check = RegressionRunner == null ? await ProjectCheck.FindAsync(repo, first.ProjectTop, revision, token) : new ProjectCheck("fixture", "", "fixture");
                // Only known test scopes. Never inherit a shell command from legacy settings,
                // execute a newly substituted build script or count a build alone as tests.
                if (check == null || RegressionRunner == null && (!check.Command.Contains("dotnet test ", StringComparison.Ordinal)
                    || check.Command.Split(" && ").Length != 2 ||
                    (await BranchMerges.ScriptsAsync(first with { On = first.Start, Candidate = revision }, check.Command, token)).Count > 0))
                {
                    Finish(RegressionState.Missing, null);
                    continue;
                }
                var tree = (await RepoWorktrees.MustAsync(first.ProjectTop, token, "rev-parse", revision + "^{tree}")).Trim();
                key = RegressionKey(repo, tree, check.Key);
                if (_merges.All.LastOrDefault(m => m.RegressionKey == key && m.Regression is RegressionState.Passed or RegressionState.Failed or RegressionState.Missing) is { } previous)
                {
                    Finish(previous.Regression, previous.Output);
                    continue;
                }
                // Persist the claim before starting a process. A restart cannot know how a
                // disconnected process ended and therefore never automatically repeats it.
                for (int i = 0; i < group.Count; i++)
                    group[i] = _merges.Update(group[i], m => m with { Regression = RegressionState.Running, RegressionKey = key, TestedRevision = revision })
                        ?? throw new AgentError(NotSaved);
                Changed?.Invoke();
                if (_denied || !IsAuto(first)) throw new AgentError(NotAllowed);
                var result = RegressionRunner != null ? await RegressionRunner(revision, token)
                    : await BranchMerges.CheckAsync(first, revision, check, progress, ["Running integrated regression"], token, requireResults: true);
                token.ThrowIfCancellationRequested();
                Finish(string.IsNullOrWhiteSpace(result.Output) ? RegressionState.Missing : result.Passed ? RegressionState.Passed : RegressionState.Failed, result.Output);
            }
            catch (Exception error)
            {
                Log.Warning($"Integrated regression for {first.Id} has no confirmed result ({error.GetType().Name}).");
                Finish(RegressionState.Missing, null);
            }
            finally
            {
                progress.End();
                _checks.Release();
            }

            void Finish(RegressionState state, string? output)
            {
                var reason = state switch
                {
                    RegressionState.Passed => "Merged. Integrated regression passed.",
                    RegressionState.Failed => "Merged. Integrated regression failed.",
                    _ => BranchMerges.RegressionMissing
                };
                foreach (var member in group)
                    _merges.Update(member, m => m with
                    {
                        Regression = state, RegressionKey = key, TestedRevision = revision, Reason = reason, Parts = [],
                        Output = output == null ? "" : CheckOutput.Hide(output.Length > MostOutput ? output[^MostOutput..] : output)
                    });
                Changed?.Invoke();
            }
        }
    }

    internal static string RegressionKey(string repo, string tree, string scope)
    {
        var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(e => (string)e.Key is not ("SKYREACH_TASK" or "SKYREACH_MCP_KEY"))
            .OrderBy(e => (string)e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}");
        return MergeProject.Fingerprint(repo, string.Join('\0', new[] { tree, scope, Environment.MachineName,
            Environment.OSVersion.ToString(), Environment.Version.ToString() }.Concat(environment)));
    }
}

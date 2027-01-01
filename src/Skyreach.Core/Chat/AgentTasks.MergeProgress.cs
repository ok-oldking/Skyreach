using System.Collections.Concurrent;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>What the user can see of a merge while it is checked and brought in. See <see cref="MergeProgress"/>.</summary>
public sealed partial class AgentTasks
{
    // Merges that are checked together have the same one. After a restart there is none, and the saved state still tells the outcome.
    private readonly ConcurrentDictionary<string, MergeProgress> _progress = new();

    private MergeProgress? ProgressOf(BranchMerge merge) => _progress.GetValueOrDefault(merge.Id);

    private MergeProgress NewProgress(List<BranchMerge> group)
    {
        var shown = _merges.All.Where(m => m.State is not (MergeState.Nothing or MergeState.Working) && (m.State != MergeState.Merged || DateTime.UtcNow - m.Merged < MergedShown)).Select(m => m.Id).ToHashSet();
        foreach (var id in _progress.Keys.Where(id => !shown.Contains(id))) _progress.TryRemove(id, out _);
        var progress = group.Count == 1 && ProgressOf(group[0]) is { } before ? before.Next() : new(_clock);
        foreach (var merge in group) _progress[merge.Id] = progress;
        return progress;
    }

    private async Task EnterCheckAsync(MergeProgress progress, CancellationToken token)
    {
        if (_checks.CurrentCount == 0) progress.Begin(false, "Waiting for another check to finish");
        try { await _checks.WaitAsync(token); }
        finally { progress.End(); }
    }

    private void BeginLanding(BranchMerge merge)
    {
        // It is already checked, such as before a wait for the folder.
        var progress = _progress.GetOrAdd(merge.Id, _ => new(_clock));
        if (progress.Step == null) progress.Begin(false, "Updating the project's folder");
    }

    /// <summary>What Skyreach does for a merge now. Null when it only waits, or is over.</summary>
    private AgentStep? StepOf(BranchMerge merge) => merge.State is not (MergeState.Checking or MergeState.Landing) ? null
        : ProgressOf(merge)?.Step ?? (merge.State == MergeState.Checking ? new(Localizer.T("verifying"), merge.Changed) : null);
}

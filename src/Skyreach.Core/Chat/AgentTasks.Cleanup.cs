using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>Do slow verification outside the task lock. Only the final operation on an already verified handle goes through tryRemove.</summary>
internal delegate Task<long> BuildOutputCleanup(TaskWorktree work, Func<Action, bool> tryRemove, CancellationToken token);

public sealed partial class AgentTasks
{
    internal BuildOutputCleanup? CleanBuildOutputs { get; init; }
    private Task _cleanup = Task.CompletedTask;

    private async Task CleanupLoopAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromHours(1), _clock);
            do
            {
                try { await CleanWorktreesAsync(token); }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    Log.Warning($"Skipped worktree maintenance ({error.GetType().Name}).");
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (Exception) when (token.IsCancellationRequested) { }
    }

    internal async Task CleanWorktreesAsync(CancellationToken token)
    {
        foreach (var copy in _worktrees.Copies()) await CleanCopyAsync(copy.Top);
        if (CleanBuildOutputs == null) return;
        foreach (var work in _worktrees.IntegratedWorktrees())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (work.Integrated is not { } at || UtcNow - at < TimeSpan.FromHours(6) || work.Marked.Count != 0) continue;
                // Include even entries too old to have been restored. Missing/corrupt state is not evidence of completion.
                var stamp = State();
                if (!_worktrees.StillRegistered(work) || SavedFile.Read<List<Saved>>(_path) is not { } pending ||
                    SavedFile.Read<List<Interrupted>>(_interruptedPath) is not { } history) continue;
                var past = history.Where(t => Related(t.Id, t.Place, t.Folder)).ToList();
                if (!past.Any(t => t.Id == work.Id && t.Place?.Branch == work.Branch && Same(t.Place?.Top, work.Top)) ||
                    past.Any(t => t.Ended != "completed" || t.EndedAt > at || t.EndedAt < t.Created ||
                        t.Attention != null || HasRetired(t.Work) || t.Waiting || t.Delivery != Delivery.Active) ||
                    pending.Any(t => Related(t.Id, t.Place, t.Folder) || Blocks(t.Place, t.Folder, t.Integrates, t.Shares, t.Chat))) continue;

                var gate = _worktrees.Gate(work.Repo);
                if (!TryRemove(() => { })) continue;
                var bytes = await CleanBuildOutputs(work, TryRemove, token);
                if (bytes > 0) Log.Info($"Removed {bytes} bytes of verified build output for integrated task {work.Id}.");

                (DateTime, DateTime, DateTime) State() => (File.GetLastWriteTimeUtc(_path), File.GetLastWriteTimeUtc(_interruptedPath),
                    File.GetLastWriteTimeUtc(Path.Combine(Path.GetDirectoryName(_path)!, "task-worktrees.json")));

                static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
                bool Related(string id, WorkPlace? place, string folder) => id == work.Id || Same(place?.Top, work.Top)
                    || place?.Branch == work.Branch || RepoWorktrees.IsUnder(folder, work.Top);
                bool Blocks(WorkPlace? place, string folder, string? integrates, string? shares, string chat) =>
                    !string.IsNullOrEmpty(integrates) || place == null && Same(folder, work.Project) ||
                    past.Any(t => t.Id == shares || chat.Length > 0 && t.Chat == chat);

                bool TryRemove(Action remove)
                {
                    if (token.IsCancellationRequested || !gate.Wait(0)) return false;
                    try
                    {
                        lock (_gate)
                        {
                            if (_closing || work.Integrated != at || work.ReusedSinceIntegration || work.Marked.Count != 0 ||
                                State() != stamp || _queue.IsTaken(work.Top) ||
                                _tasks.Any(t => Related(t.Id, t.Place, t.Folder)
                                    ? !t.Reported || t.Ended != "completed" || t.EndedAt == null || t.EndedAt > at ||
                                      t.IsOpen || t.Unfinished || t.Waiting || t.ResumeAt != null || t.IsDraft
                                    : t.Ended == null && Blocks(t.Place, t.Folder, t.Integrates, t.Shares, t.Chat))) return false;
                            remove();
                            return true;
                        }
                    }
                    finally { gate.Release(); }
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                Log.Warning($"Skipped worktree build outputs ({error.GetType().Name}).");
            }
        }
    }
}

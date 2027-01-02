using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>
/// Serial development chooses the project turn first. Checkout and desktop claims also protect
/// overlapping folders, explicit parallel worktrees, integrations and previously dispatched work.
/// </summary>
public sealed partial class AgentTasks
{
    internal const string ClosedIntegrating = "Skyreach was closed before the changes were integrated. Nothing was discarded. Integrate them again.";
    private readonly RepoWorktrees _worktrees;
    private readonly WorkQueue<AgentTask> _queue = new((a, b) => a.Chat.Length > 0 && a.Chat == b.Chat);

    private static string FolderOf(AgentTask task) => task.Place?.Folder ?? task.Folder;

    /// <summary>What a task holds in the queue while it works in this place. Nobody else works in a worktree that Skyreach made, so no folder above it matters.</summary>
    private static List<WorkQueue<AgentTask>.Claim> ClaimsOf(AgentTask task, WorkPlace? place)
    {
        var claims = new List<WorkQueue<AgentTask>.Claim>();
        if (task.Prepared is { Scope: var scope } && (scope.Interactive || scope.Tab.Length != 0)) claims.Add(new(scope.Key));
        if (place != null) claims.Add(new(place.Top, task.Read, place.IsOwn || place.Snapshot ? "" : RepoWorktrees.RealPath(place.Top), place.Plain));
        return claims;
    }

    /// <summary>
    /// Finds out where a task works, once, and waits until it may start there and on the desktop. The ticket holds both until it is disposed.
    /// </summary>
    private async Task<IDisposable?> TakeTurnAsync(AgentTask task, CancellationToken token)
    {
        await LeaveCopyAsync(task, token);
        if (task.Development != null)
        {
            await ClaimDevelopmentAsync(task, token);
            if (!Directory.Exists(task.Folder)) throw new AgentError("The project folder no longer exists.");
        }
        task.SyncNote = "";
        if (await TakeCopyAsync(task, token) is { } copy) return copy;
        CheckoutHold? repair;
        WorkPlace? repairPlace;
        lock (_gate)
        {
            var held = CheckoutTarget(task.Repairs);
            repair = held?.Checkout;
            repairPlace = held?.Place is { } at && at.Top.Equals(repair?.Top, StringComparison.OrdinalIgnoreCase) ? at : null;
            if (task.Repairs.StartsWith(CheckoutPrefix, StringComparison.Ordinal) && repair == null)
                throw new AgentError("This checkout is no longer blocked. Nothing was sent.");
            if (repair != null) task.SyncNote = RepairOnly + repair.Reason + "\n\n";
            else if (RepairsSync(task)) task.SyncNote = RepairOnly;
            // It reads the worktree of another task, so the project's checkout does not matter to it.
            if (repair == null && task is { Read: true, Place: null, Chat.Length: 0 } && Inherited(task) is { IsOwn: true } there) task.Place = there;
        }
        await CheckProjectAsync(task, token);
        var claims = ClaimsOf(task, null);
        if (task.Followed || IsOwn(task.Folder) || !Directory.Exists(task.Folder)) return claims.Count == 0 ? null : await WaitAsync(task, _queue.Enter(task, claims), token);

        var place = task.Place;
        if (place == null && task.Chat.Length == 0)
        {
            AgentTask? with;
            lock (_gate)
            {
                place = Inherited(task);
                with = task.Shares.Length == 0 ? null : _tasks.FirstOrDefault(t => t.Id == task.Shares);
            }
            // It was sent only a moment ago.
            while (place == null && with is { Ended: null, Place: null, Read: false }) await Task.Delay(50, token);
            if (with?.Place is { Snapshot: false } its) place ??= its;
        }
        if (task.LimitChange == null && task.Development is { Git: true, Isolated: false }) place = null; // Resolve again after every wait or restart.
        // Skyreach ended right after it made the worktree.
        if (task.Development is { Isolated: true }) place ??= _worktrees.MadeFor(task.Id);
        if (task.Read)
        {
            if (repairPlace != null && task.Chat.Length == 0) place = repairPlace;
            // A read of a known checkout needs its shared claim, but no Git setup or repository gate.
            if (place != null)
            {
                task.Place = place;
                if (_worktrees.Of(place.Top) is { } reused) _worktrees.Reusing(reused);
                claims = ClaimsOf(task, place);
            }
            return claims.Count == 0 ? null : await WaitAsync(task, _queue.Enter(task, claims), token);
        }

        var repo = place != null ? null : await RepoWorktrees.FindAsync(task.Folder, token);
        if (task.Development is { Git: true } entry && ((repo?.Common ?? place?.Repo) is not { } common ||
            !entry.Key.Equals(RepoWorktrees.RealPath(common), StringComparison.OrdinalIgnoreCase)))
            throw new AgentError("The project repository changed while this task waited.");
        if (place == null && repo == null)
        {
            // Nothing can bring two versions of a file together here.
            var folder = RepoWorktrees.RealPath(task.Folder);
            place = new(folder, folder, task.Folder, Plain: true);
        }

        WorkQueue<AgentTask>.Ticket? ticket = null;
        var gate = _worktrees.Gate(place?.Repo ?? repo!.Common);
        // The project's checkout, only while its main branch is updated for a new worktree. Nobody waits for it inside the gate.
        IDisposable? updating = null;
        bool? apart = null;
        try
        {
            while (ticket == null)
            {
                var behind = false;
                await gate.WaitAsync(token);
                try
                {
                    if (task.Development is { Isolated: true } && place == null && repo is not { HasCommits: true })
                        throw new AgentError("A separate worktree requires a local commit.");
                    if (task.LimitChange != null && place is { IsOwn: true } &&
                        await RepoWorktrees.BranchAsync(place.Top, token) != place.Branch)
                        throw new AgentError("The checkout changed branch. Check it before retrying.");
                    if (task.Development is { Isolated: false } dev && repo != null)
                    {
                        var branch = FirstText(dev.Target, dev.Branch);
                        if (repair != null)
                        {
                            var current = await RepoWorktrees.BranchAsync(repair.Top, token);
                            if (current.Length == 0 || branch.Length > 0 && branch != current)
                                throw new AgentError("This repair must use the blocked checkout. Nothing was sent.");
                            branch = current;
                        }
                        var (checkout, target) = await RepoWorktrees.CheckoutAsync(repo, task.Folder, branch, task.Chat.Length > 0, token);
                        place = repairPlace is { IsOwn: true } && repairPlace.Top.Equals(checkout.Top, StringComparison.OrdinalIgnoreCase) ? repairPlace : checkout;
                        task.Development = dev with { Target = target };
                    }
                    else if (place == null && repo is { HasCommits: true } && task.Chat.Length == 0 && (apart ??= task.Development?.Isolated == true || task.HoldMerge || await IsOccupiedAsync(task, repo.Top, token)))
                    {
                        var synced = await SyncBaseAsync(task, repo.Common, repo.Top, holds: updating != null, token);
                        behind = synced.NeedsCheckout;
                        if (!behind)
                            try { place = await CreateCommittedAsync(task, repo, synced.Upstream, token) ?? (await _worktrees.CreateAsync(repo, task.Id, task.Folder, token, upstream: synced.Upstream)).Place; }
                            catch (AgentError error)
                            {
                                if (task.HoldMerge || task.Development?.Isolated == true) throw;
                                // Taking turns in the project's folder is safe as well.
                                Log.Warning($"Task {task.Id} gets no worktree and waits for the project's folder instead. {error.Message}");
                                // That is looked at again there.
                                task.Sync = null;
                            }
                    }
                    if (!behind)
                    {
                        task.Place = place ??= new(repo!.Common, repo.Top, task.Folder);
                        if (repair != null && !repair.Top.Equals(place.Top, StringComparison.OrdinalIgnoreCase))
                            throw new AgentError("This repair must use the blocked checkout. Nothing was sent.");
                        if (_worktrees.Of(place.Top) is { } reused) _worktrees.Reusing(reused);
                        WorksAgain(task);
                        if (task.Development is { Isolated: true } && !place.IsOwn) throw new AgentError("This task needs a separate worktree and did not get one. Nothing was changed.");
                        // Inside the gate, so that the next task sees it.
                        ticket = _queue.Enter(task, ClaimsOf(task, place));
                    }
                }
                finally { gate.Release(); }
                if (behind) updating = await WaitAsync(task, _queue.Enter(task, new WorkQueue<AgentTask>.Claim(repo!.Top, Path: RepoWorktrees.RealPath(repo.Top))), token);
            }
        }
        finally { updating?.Dispose(); }
        Log.Info($"Task {task.Id} app={task.App} worktree={place!.IsOwn} read={task.Read} waits={!ticket.Granted}");
        await WaitAsync(task, ticket, token);
        try
        {
            if (task.Development is { Git: true, Isolated: false } dev)
            {
                var head = await RepoWorktrees.MustAsync(place.Top, token, "symbolic-ref", "-q", "HEAD");
                if (head.Trim() != "refs/heads/" + dev.Target) throw new AgentError("The checkout changed branch. Check it before retrying.");
                if (await OutsiderAsync(place.Top, token) is { } busy)
                    throw new AgentError($"Another chat uses this checkout: {busy}. Retry after it finishes.");
            }
            await CheckProjectAsync(task, token);
            if (place is { IsOwn: false, Plain: false })
            {
                await gate.WaitAsync(token);
                try { await SyncBaseAsync(task, place.Repo, place.Top, holds: true, token); }
                finally { gate.Release(); }
            }
            if (place is { IsOwn: false, Plain: false } && !task.Read && (place.Base == null || task.ResumeCount == 0)) await RememberStartAsync(task, place, token);
            Save();
            return ticket;
        }
        catch
        {
            ticket.Dispose();
            throw;
        }
    }

    private async Task<WorkQueue<AgentTask>.Ticket> WaitAsync(AgentTask task, WorkQueue<AgentTask>.Ticket ticket, CancellationToken token)
    {
        try
        {
            if (ticket.Granted) return ticket;
            lock (_gate) (task.Ticket, task.Delivery) = (ticket, Delivery.Queued);
            Save();
            Changed?.Invoke();
            await ticket.WaitAsync(token);
            // The one before it ended only because Skyreach is closing. This one is saved and starts next time.
            if (_closing) throw new OperationCanceledException();
            lock (_gate) (task.Ticket, task.Delivery) = (null, Delivery.Sending);
            Save();
            Changed?.Invoke();
            return ticket;
        }
        catch
        {
            ticket.Dispose();
            throw;
        }
    }

    /// <summary>A worktree for another task then starts without the half-done changes of this one.</summary>
    private async Task RememberStartAsync(AgentTask task, WorkPlace place, CancellationToken token)
    {
        var gate = _worktrees.Gate(place.Repo);
        await gate.WaitAsync(token);
        try { task.Place = place with { Base = (await RepoWorktrees.SnapshotAsync(place.Top, "start/" + HashOf(place.Top.ToUpperInvariant()), token)).Commit }; }
        catch (AgentError error) { Log.Warning($"Could not take a snapshot before task {task.Id}. {error.Message}"); }
        finally { gate.Release(); }
    }

    private async Task<bool> IsOccupiedAsync(AgentTask task, string top, CancellationToken token)
    {
        if (_queue.IsTaken(top)) return true;
        lock (_gate)
            // One that waits for its usage limit has left its work half done there.
            if (_tasks.Any(t => t != task && t is { Ended: null, Read: false } && (t.ResumeAt != null && t.Place is { IsOwn: false } at && at.Top.Equals(top, StringComparison.OrdinalIgnoreCase)
                || t is { Followed: true, Place: null } && IsIn(t.Folder, top)))) return true;
        return await OutsiderAsync(top, token) != null;
    }

    private static bool IsIn(string folder, string top) => RepoWorktrees.TopOf(folder)?.Equals(top, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>A chat that the user runs in this checkout in an app or a terminal, or null.</summary>
    private async Task<string?> OutsiderAsync(string top, CancellationToken token)
    {
        HashSet<string> own;
        lock (_gate) own = _tasks.Where(t => t is { Ended: null, Followed: false, Chat.Length: > 0 }).Select(t => t.Chat).ToHashSet();
        var since = DateTime.UtcNow.AddDays(-1);
        foreach (var other in _others)
            try
            {
                if ((await other.ChatsAsync(token)).FirstOrDefault(c => c.Active.ToUniversalTime() > since && !own.Contains(c.Id) && IsIn(c.Folder, top) && other.Busy(c.Id)) is { } busy) return $"{other.Name}: {busy.Title}";
            }
            catch (Exception error) when (error is AgentError or ClaudeError or IOException or UnauthorizedAccessException) { Log.Warning($"Could not look for running chats of {other.App} ({error.GetType().Name})."); }
        foreach (var account in CodexAccounts.All)
            try
            {
                foreach (var thread in (await ThreadsAsync(account.App, "", "", 20, token)).Where(t => Updated(t) > since && !own.Contains(t.Str("id")) && IsIn(Clean(t.Str("cwd")), top)).Take(5))
                    if (IsOpen?.Invoke(thread.Str("id")) != false && (await TurnsAsync(account.App, thread.Str("id"), 1, token)).FirstOrDefault() is { ValueKind: System.Text.Json.JsonValueKind.Object } turn && Running(thread.Str("id"), turn))
                        return $"{account.Name}: {CodexThreads.Title(thread)}";
            }
            catch (Exception error) when (error is CodexAppServerException or AgentError or IOException) { Log.Warning($"Could not look for running chats of {account.App} ({error.GetType().Name})."); }
        return null;
    }

    /// <summary>What the agent has to know about where it works, for its first message there.</summary>
    private string PlaceNote(AgentTask task) => task.SyncNote + task switch
    {
        { Read: true, Place: { Snapshot: true } copy } => $"""
            This task only reads. Skyreach gave it a separate copy of the project at the last commit, {copy.Base}, in {copy.Folder}. Read the source files there, also when the message names paths
            in the project's own folder {task.Folder}. Others may be changing files in that folder: its staged, unstaged and untracked changes are not in the copy. Do not take files from there
            instead. Say in your answer that it is about commit {copy.Base?[..10]}, and what you could not see because of that. Logs and other data that the message asks for and that Git does not
            have, such as ignored files, may be read where they are. Submodules are empty in the copy. Do not change, create or delete files, and do not change the Git state. Skyreach removes the copy after the task.


            """,
        { Read: true } => "This task only reads. Do not change, create or delete files of the project, and do not change its Git state. Other tasks may be changing files at the same time.\n\n",
        _ when MergeOf(task) is { } merge && IsAuto(merge) => MergeNote(merge),
        { Development: { Git: true, Isolated: false } development } => $"Work in the actual local checkout {FolderOf(task)} on branch {development.Target}. Check the branch before editing. Do not switch branches or edit other checkouts. " +
            "Skyreach waits until you finish before it merges parallel work into this checkout.\n\n",
        { Place: { IsOwn: true } place } => $"""
            Skyreach gave this task a Git worktree of its own, because other tasks work in the same repository now. Work only in {place.Top}, on its branch {place.Branch}. Never change
            files in the project's own folder {task.Folder} or in another worktree, also when the message names paths there: use the same path in your worktree. Do not switch
            branches, merge, rebase, push or remove the worktree. The worktree starts from committed files. Files
            that Git ignores, such as installed packages, build output and local secrets, are not here. Committing follows the same rules and permissions as in the project, and only goes to this branch.
            Skyreach brings your changes into the project later, with or without a commit, when the user wants it. Say in your answer what you changed and checked, and that it is not in the project's folder yet.


            """,
        _ => ""
    };

    /// <summary>Its changes are in a worktree that the project does not have yet.</summary>
    private static bool IsApart(AgentTask task) => task is { Read: false, Followed: false, Integrates: "", Place.IsOwn: true };
    private string? Apart(AgentTask task) => MergeOf(task) is { } merge && IsApart(task) && IsAuto(merge)
        ? $"This task worked in its own worktree {merge.Top} on branch {merge.Branch}. Skyreach merges its commits into the local {merge.Target} by itself after the main writer finishes, so do not integrate or merge them. State: {merge.State.ToString().ToLowerInvariant()}. {MergeText(merge)}".TrimEnd()
        : task.Place is { Snapshot: true, Base: { } commit } ? $"This task read a separate copy of commit {commit[..10]}. Changes that were not committed then, staged or not, and new files were not in it. Tell the user when that matters."
        : IsApart(task)
        ? $"This task worked in its own worktree {task.Place!.Top} on branch {task.Place.Branch}. Its changes are not in the project's folder. When the user wants them there, use integrate_task with id {task.Id}." : null;

    private string? WaitsFor(AgentTask task) => task.Checkout?.Reason ?? (task.Ticket?.Blocker is not { } first ? DevelopmentWait(task)
        : $"waiting for task {first.Id} (\"{first.Label}\") to finish with the same {(task.Pc && first.Pc ? "desktop" : "files")}");

    private ToolResult? CannotShare(string id, string chat, string folder)
    {
        if (id.Length == 0) return null;
        if (chat.Length > 0) return new("A chat always works in its own folder. Leave same_work_as out, or give project instead of chat.", true);
        if (_tasks.FirstOrDefault(t => t.Id == id) is not { } task) return new("Unknown task in same_work_as. Nothing was sent. Use an id from task_status.", true);
        if (!task.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase)) return new($"Task {id} belongs to another project. Nothing was sent.", true);
        if (Pending(task) || task is { Ended: null, IsDraft: true } or { Ended: null, After: not null }) return new($"Task {id} has not started. Nothing was sent. Use after with its id instead.", true);
        return null;
    }

    // Integrating

    private ToolResult Integrate(string id, string verify, string conflicts)
    {
        if (verify.Length is 0 or > 1000) return new("Give the project's own build or test command in verify. Read its README or AGENTS.md if you do not know it.", true);
        if (conflicts is not ("" or AgentTools.ConflictStop or AgentTools.ConflictMark)) return new($"conflicts has to be \"{AgentTools.ConflictStop}\" or \"{AgentTools.ConflictMark}\".", true);
        AgentTask task;
        lock (_gate)
        {
            if (_closing) return new("Skyreach is closing.", true);
            if (_denied) return new(NotAllowed, true);
            if (_tasks.FirstOrDefault(t => t.Id == id) is not { } source) return new("Unknown task. Use an id from task_status.", true);
            if (source.Place is not { IsOwn: true } place || _worktrees.Of(place.Top) is not { } work)
                return new(source.Ended == null && source.Place == null ? $"Task {id} has not started yet." : $"Task {id} has no worktree of its own. What it changed is already in {source.Folder}.", true);
            if (_tasks.FirstOrDefault(t => t.Ended == null && t.Integrates.Length > 0 && t.Folder.Equals(work.Project, StringComparison.OrdinalIgnoreCase) && _tasks.FirstOrDefault(s => s.Id == t.Integrates)?.Place?.Top == place.Top) is { } same)
                return new($"Task {same.Id} already integrates this.");
            var wasRunning = _tasks.Any(t => t is { Ended: null, Read: false, Integrates: "" } && t.Place?.Top == place.Top);
            task = new AgentTask(source.App, Guid.NewGuid().ToString("N")[..8], "", "", UtcNow)
            {
                Conversation = source.Conversation,
                Title = source.Title, Folder = work.Project, Summary = source.Label, Integrates = id, Delivery = Delivery.Active
            };
            Add(task);
            _ = RunAsync(task, token => IntegrateAsync(task, work, verify, conflicts == AgentTools.ConflictMark, wasRunning, token));
        }
        Save();
        Changed?.Invoke();
        return new($"Task {task.Id} integrates the changes of task {id}. It waits until nothing else changes that worktree or the project's folder, combines both, runs the check, and only then writes to the project. " +
            "Nothing is committed or pushed. Skyreach brings the result to this chat later. Tell the user in one sentence, then end your turn.\n" + Details(task));
    }

    private async Task<RelayResult> IntegrateAsync(AgentTask task, TaskWorktree work, string verify, bool mark, bool wasRunning, CancellationToken token)
    {
        RelayResult Failed(string problem) => new(true, problem, "");
        // One at a time for each project, because each needs the project's own checkout.
        using var ticket = _queue.Enter(task, new(work.Top), new(work.ProjectTop, Path: RepoWorktrees.RealPath(work.ProjectTop)));
        lock (_gate) task.Ticket = ticket;
        Changed?.Invoke();
        await ticket.WaitAsync(token);
        if (_closing) throw new OperationCanceledException();
        lock (_gate)
        {
            task.Ticket = null;
            var last = _tasks.LastOrDefault(t => t != task && t is { Read: false, Integrates: "", IsDraft: false, After: null } && t.Place?.Top == work.Top);
            if (last is { Ended: null }) return Failed($"Task {last.Id} still has to go on in this worktree. Nothing was integrated.");
            if (wasRunning && last?.Ended is not (null or "completed")) return Failed($"Task {last!.Id} did not complete its work: {last.Ended}. Nothing was integrated.");
        }
        if (await OutsiderAsync(work.ProjectTop, token) is { } outsider)
            return Failed($"Another chat is working in the project's folder now ({outsider}). Nothing was integrated. Try again when it is done.");
        try
        {
            var result = await _worktrees.IntegrateAsync(work, verify, mark, step => { task.IntegrationStep = new(step, UtcNow); Changed?.Invoke(); }, token);
            Log.Info($"Task {task.Id} integration applied={result.Applied}");
            return result.Applied ? new(true, null, result.Text) : Failed(result.Problem!);
        }
        catch (AgentError error) { return Failed(error.Message); }
    }
}

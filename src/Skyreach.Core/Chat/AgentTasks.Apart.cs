using System.Text.RegularExpressions;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>Whether a waiting task can run beside the others, and why Skyreach recommends that or not.</summary>
/// <param name="Reason">In the user's language.</param>
public sealed record ParallelAdvice(bool Possible, bool Recommended, string Reason);

/// <summary>Work that the user takes out of the serial queue. It runs in a worktree of its own, and its commits are merged like those of any other worktree.</summary>
public sealed partial class AgentTasks
{
    private static readonly TimeSpan FilesKeep = TimeSpan.FromMinutes(1);

    /// <param name="Dirty">What is not committed in the project's checkout, which shows what the serial task changes.</param>
    private sealed record ProjectFiles(DateTime Read, ILookup<string, string> Names, HashSet<string> Dirty);
    private readonly Dictionary<string, ProjectFiles> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _looking = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"(?<![\w./\\-])(?:[\w.@+-]+[\\/])*[\w.@+-]*\.[A-Za-z][A-Za-z0-9]{0,9}(?![\w/\\-])")] private static partial Regex FileName();

    private static bool RunsApart(AgentTask task) => task is { Development.Parallel: true };

    /// <summary>Why a waiting task has to stay in the queue, or null. Call it inside the lock.</summary>
    private string? CannotRunApart(AgentTask task) =>
        task.Development is not { } entry || !Pending(task) || !Unstarted(task) ? "It has already started or ended."
        : task.Repairs.StartsWith(CheckoutPrefix, StringComparison.Ordinal) ? "This repair must use the blocked checkout."
        : task.EditingRequest ? "Save or cancel the draft edit first."
        : ManuallyPaused(task) ? "Queue paused"
        : !entry.Git ? "Only a project in Git can give it a separate worktree."
        : task.Chat.Length > 0 ? "It belongs to an existing chat."
        : task.Pc ? "It checks something on the desktop."
        : entry.Branch.Length > 0 ? "It is for a branch of its own."
        : task.After != null || task.Shares.Length > 0 || Needed(task) != null ? "It needs the result of another task."
        : task.Earlier != null || task.ResumesAction != null ? "It continues earlier work."
        : _tasks.Any(t => t.Ended == null && (t.After == task.Id || t.Shares == task.Id)) ? "Another waiting task builds on it."
        : null;

    /// <summary>The user wants this one now. It leaves the queue and starts in a worktree of its own, however many others run. Null when it is on its way, and otherwise why not.</summary>
    public async Task<string?> StartParallelAsync(string id, CancellationToken token = default)
    {
        AgentTask? task;
        lock (_gate)
        {
            task = _tasks.FirstOrDefault(t => t.Id == id);
            if (task == null) return "Skyreach does not know that task.";
            if (_denied) return NotAllowed;
            if (CannotRunApart(task) is { } problem) return problem;
        }
        // Known before anything changes, so that it never falls back to the project's folder.
        if (await RepoWorktrees.FindAsync(task.Folder, token) is not { HasCommits: true }) return "A separate worktree requires a local commit.";
        bool draft;
        lock (_gate)
        {
            if (_closing) return "Skyreach is closing.";
            if (CannotRunApart(task) is { } problem) return problem;
            var before = (task.Development, task.IsDraft, task.Countdown, task.DispatchAt, task.CountdownBegun, task.Delivery, task.StartedAt);
            draft = task.IsDraft;
            if (draft) Launch(task);
            // A worker that waits for its turn in the queue goes on with this. There is never a second one.
            task.Development = task.Development! with { Isolated = true, Parallel = true, Claimed = true, Manual = false };
            if (!Save())
            {
                (task.Development, task.IsDraft, task.Countdown, task.DispatchAt, task.CountdownBegun, task.Delivery, task.StartedAt) = before;
                return "Could not save this. The task stays in the queue.";
            }
        }
        Log.Info($"Task {id} leaves the queue and runs in a worktree of its own");
        if (draft)
        {
            Sending?.Invoke(task.Id, task.Label);
            _ = RunAsync(task, stop => DeliverAsync(task, stop));
        }
        Changed?.Invoke();
        return null;
    }

    private async Task<ToolResult> RunApartAsync(string id, CancellationToken token)
    {
        lock (_gate) if (_tasks.FirstOrDefault(t => t.Id == id) is { } draft && !MaySendDraft(draft)) return new(OnlyUserSends, true);
        if (await StartParallelAsync(id, token) is { } problem) return new($"Task {id} stays where it is. {problem}", true);
        lock (_gate) return new($"Task {id} starts now in a worktree of its own. When it is done, Skyreach merges its commits into the main branch by itself. Tell the user in one sentence.\n" + Details(_tasks.First(t => t.Id == id)));
    }

    /// <summary>It is worked out anew each time, so it follows whatever starts or ends. Null when nothing is in its way. Call it inside the lock.</summary>
    private ParallelAdvice? AdviceOf(AgentTask task)
    {
        if (!Pending(task) || !Unstarted(task)) return null;
        var entry = task.Development!;
        var others = _tasks.Where(t => t != task && t is { Ended: null, Development: { Claimed: true } other } && SameProject(entry, other)).ToList();
        if (Blocker(task) is { } blocker && !others.Contains(blocker)) others.Add(blocker);
        if (others.Count == 0) return null;
        if (CannotRunApart(task) is { } no) return new(false, false, Localizer.T(no));
        var own = FilesOf(task);
        if (own.Count == 0) return new(true, false, Localizer.T("It is not known which files it changes, so it could conflict with “{0}”.", others[0].Label));
        var dirty = _files.GetValueOrDefault(entry.Key)?.Dirty;
        foreach (var other in others)
        {
            if (other.Development == null) return new(true, false, Localizer.T("It is not known which files “{0}” changes.", other.Label));
            IReadOnlyCollection<string> its = other.Development.Parallel || dirty == null ? FilesOf(other) : [.. FilesOf(other), .. dirty];
            if (own.Where(f => its.Any(i => Meet(f, i))).ToList() is { Count: > 0 } same) return new(true, false, Localizer.T("“{0}” probably changes the same files: {1}", other.Label, Names(same)));
            if (its.Count == 0) return new(true, false, Localizer.T("It is not known which files “{0}” changes.", other.Label));
        }
        return new(true, true, Localizer.T("It probably changes other files than the running work: {0}", Names(own)));

        static string Names(IReadOnlyCollection<string> files) => string.Join(", ", files.Take(3).Select(f => Path.GetFileName(f.TrimEnd('/')))) + (files.Count > 3 ? " …" : "");
        static bool Meet(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase) || In(a, b) || In(b, a);
        static bool In(string file, string folder) => file.StartsWith(folder.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What the agent of Skyreach's chat expects it to change, and the files of the project that its message names.</summary>
    private IReadOnlyCollection<string> FilesOf(AgentTask task)
    {
        var entry = task.Development!;
        var project = _files.GetValueOrDefault(entry.Key);
        if (task.Expected is { } known && known.Message == task.Message && ReferenceEquals(known.Requests, entry.Requests) && ReferenceEquals(known.Files, entry.Files) && ReferenceEquals(known.Project, project?.Names)) return known.Found;
        var found = new HashSet<string>(entry.Files ?? [], StringComparer.OrdinalIgnoreCase);
        if (project != null)
            foreach (var text in (entry.Requests ?? []).Select(r => r.Message).Prepend(task.Message))
                foreach (Match match in FileName().Matches(text))
                {
                    var name = match.Value.Replace('\\', '/');
                    // A name that many folders have tells nothing.
                    var paths = project.Names[Path.GetFileName(name)].Where(p => p.Equals(name, StringComparison.OrdinalIgnoreCase) || p.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase) || name.EndsWith("/" + p, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (paths.Count <= 3) found.UnionWith(paths);
                }
        task.Expected = (task.Message, entry.Requests, entry.Files, project?.Names, found);
        return found;
    }

    private static string[]? Expected(string files)
    {
        var list = files.Replace('\\', '/').Split([',', '\n'], StringSplitOptions.TrimEntries).Select(f => (f.StartsWith("./", StringComparison.Ordinal) ? f[2..] : f).Trim('/')).Where(f => f.Length > 0).Distinct().Take(50).ToArray();
        return list.Length > 0 ? list : null;
    }

    // Programs that only look something up in a project. They end before Skyreach does.
    private Task _lookups = Task.CompletedTask;
    private void Track(Task lookup)
    {
        lock (_gate) _lookups = _lookups.IsCompleted ? lookup : Task.WhenAll(_lookups, lookup);
    }
    /// <summary>For tests: what is looked up now.</summary>
    internal Task Lookups { get { lock (_gate) return _lookups; } }

    /// <summary>Looks again at what the project has and what is changed there. Only the advice needs it, so nothing waits for it.</summary>
    private void LookAtFiles(AgentTask task, bool again = true)
    {
        if (task.Development is not { Git: true } entry) return;
        string folder;
        lock (_gate)
        {
            if (_closing || !_tasks.Any(t => Pending(t) && SameProject(t.Development!, entry)) || !again && _files.TryGetValue(entry.Key, out var known) && UtcNow - known.Read < FilesKeep || !_looking.Add(entry.Key)) return;
            folder = _tasks.LastOrDefault(t => t is { Ended: null, Place: not null, Development: { Claimed: true, Parallel: false } d } && SameProject(d, entry))?.Place!.Top ?? task.Folder;
        }
        Track(LookAsync());

        async Task LookAsync()
        {
            try
            {
                if (await RepoWorktrees.FindAsync(folder, _shutdown.Token) is not { } repo) return;
                var names = (await RepoWorktrees.MustAsync(repo.Top, _shutdown.Token, "ls-files", "-z")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                var dirty = await BranchMerges.DirtyAsync(repo.Top, _shutdown.Token);
                lock (_gate) _files[entry.Key] = new(UtcNow, names.ToLookup(n => Path.GetFileName(n)!, StringComparer.OrdinalIgnoreCase), dirty.ToHashSet(StringComparer.OrdinalIgnoreCase));
                Changed?.Invoke();
            }
            catch (Exception error) when (error is AgentError or OperationCanceledException or ObjectDisposedException or IOException or System.ComponentModel.Win32Exception) { Log.Warning($"Could not look at the files of a project ({error.GetType().Name})."); }
            finally { lock (_gate) _looking.Remove(entry.Key); }
        }
    }
}

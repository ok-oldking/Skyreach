using System.Text.Json;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>
/// What the agent of Skyreach's chat may do by itself while it answers a report. A report has text from other agents, so this never goes beyond the tasks and
/// projects that the report is about: go on with the same work a few times, set it aside, or put the waiting tasks in order. Nothing new starts here.
/// </summary>
public sealed partial class AgentTasks
{
    /// <summary>How often the agent goes on with the same work before only the user can.</summary>
    internal const int MostAttempts = 2;
    internal const string OnlyReport = "This message is a report, not a request from the user. Suggest the change and let the user decide.";
    private const string PolicyRefusal = "blocked the action by policy";

    /// <param name="Tasks">The tasks that the report is about.</param>
    /// <param name="Projects">Their folders.</param>
    /// <param name="Away">The user was not there, so they get a summary later.</param>
    private sealed record ReportScope(HashSet<string> Tasks, HashSet<string> Projects, bool Away);
    private ReportScope? _scope;

    /// <summary>The chat answers this report now, or something else when it is null.</summary>
    public void BeginReport(string? id, bool away = false)
    {
        lock (_gate)
        {
            _scope = null;
            if (id == null) return;
            var parts = id.StartsWith(UpdatesId, StringComparison.Ordinal) ? id[UpdatesId.Length..].Split(',') : [id];
            var about = parts.Select(p => p.StartsWith(HeldKey, StringComparison.Ordinal) ? p[HeldKey.Length..]
                : p.StartsWith(MergeKey, StringComparison.Ordinal) && _merges.Find(p.Split(':')[1]) is { } merge ? WorkerOf(merge)?.Id ?? "" : p).ToHashSet();
            var tasks = _tasks.Where(t => about.Contains(t.Id) && t is { Followed: false, Here: null, Integrates: "" }).ToList();
            if (tasks.Count == 0) return;
            _scope = new(tasks.Select(t => t.Id).ToHashSet(), tasks.Select(t => t.Folder).Where(f => !IsOwn(f)).ToHashSet(StringComparer.OrdinalIgnoreCase), away);
            foreach (var task in tasks.Where(t => HasProblem(t) || t.ResumeAt != null)) Handled(task, null);
        }
    }

    // Call these inside _gate.

    private void Handled(AgentTask task, string? step)
    {
        if (_scope is not { Away: true }) return;
        var chain = Chain(task).Select(t => t.Id).ToHashSet();
        var entry = Memory.Away.LastOrDefault(a => chain.Contains(a.Task));
        if (entry == null) Memory.Away.Add(entry = new(task.Id, $"\"{task.Label.ReplaceLineEndings(" ")}\" {(task.Ended == null ? "was held" : task.IsOpen ? "ended with something open" : task.Ended)}: {Short(FirstText(task.IsOpen ? task.Attention ?? "" : "", task.Problem ?? "").ReplaceLineEndings(" "))}", []));
        if (step != null) entry.Steps.Add(step);
        Remember();
    }

    /// <summary>The task and what it goes on with, the newest first.</summary>
    private static IEnumerable<AgentTask> Chain(AgentTask task)
    {
        for (AgentTask? part = task; part != null; part = part.Earlier ?? part.ResumesAction) yield return part;
    }

    private int AttemptsOf(AgentTask task) => Chain(task).Select(t => Memory.Attempts.TryGetValue(t.Id, out var used) ? used : (int?)null).FirstOrDefault(u => u != null) ?? 0;

    private List<string> AccountsBeside(AgentTask task) => (IsClaude(task.App) ? ClaudeApps() : IsCodex(task.App) ? CodexAccounts.All.Select(a => a.App) : []).Where(a => a != task.App).ToList();

    /// <summary>Why the agent cannot go on with a task without the user, or null.</summary>
    private string? CannotGoOn(AgentTask task) => task switch
    {
        { Scheduled: not null } => "It belongs to a schedule, so the user decides.",
        { Dismissed: true } or { Ended: "stopped" } => "The user stopped it or took it off the list, so it stays that way.",
        { Ended: not null, Delivery: Delivery.Unconfirmed } => "Nobody knows whether its message arrived, so it is not sent again. The user has to look into its chat first.",
        _ when task.Problem is { } problem && (problem.Contains(PolicyRefusal, StringComparison.OrdinalIgnoreCase) || problem == Localizer.T("Codex blocked the action by policy. There is no pending approval. Ask the Codex administrator to review the policy."))
            => "An action was refused. Only the user can decide about that.",
        { Unfinished: true } => "The task ended without completing the work.",
        { IsOpen: true } when Criteria(task).All(c => c.Owner is not ("review" or "agent")) => "Only the user or something outside can settle what is open.",
        { IsOpen: true, CanGoOn: false } => "Its chat cannot go on.",
        _ when AttemptsOf(task) >= MostAttempts => $"It has already gone on by itself {MostAttempts} times. Now it needs the user.",
        _ => null
    };

    private string? CannotMend(BranchMerge merge) => merge.Need is not (MergeNeed.Conflict or MergeNeed.Check or MergeNeed.Commit) ? "Only the user can decide about this merge."
        : WorkerOf(merge) is not { Ended: not null, Chat.Length: > 0, Scheduled: null } task ? "Its chat is not free or is gone."
        : AttemptsOf(task) >= MostAttempts ? $"It has already gone on by itself {MostAttempts} times. Now it needs the user." : null;

    /// <summary>A task that this report is about, or what goes on with it now.</summary>
    private AgentTask? InReport(string id) => _scope is { } scope && Newest(Holder(id)?.Id ?? id) is { } task && Chain(task).Any(t => scope.Tasks.Contains(t.Id)) ? task : null;

    // The tools

    private async Task<ToolResult> HandleReportAsync(string tool, JsonElement args, CancellationToken token)
    {
        lock (_gate) if (_scope == null) return new(OnlyReport, true);
        string Field(string name) => args.Str(name).Trim();
        var given = args.ValueKind == JsonValueKind.Object ? args.EnumerateObject().Where(p => p.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.False) && p.Value.ToString().Length > 0).Select(p => p.Name).ToList() : [];
        string[] allowed = tool switch
        {
            AgentTools.Send => ["app", "chat", "project", "message", "when", "summary", "continues", "workload", "work", "files", "acceptance", "dispatch", "notes"],
            AgentTools.Order => ["id", "action", "relative", "optimize", "dependents"],
            _ => ["id", "message", "acceptance", "requirement", "files", "group_into", "reason"]
        };
        if (given.Except(allowed).ToList() is { Count: > 0 } others)
            return new($"Nothing was done. While you answer a report, {tool} does not take {string.Join(", ", others)}. Only the user decides about that.", true);
        return tool switch
        {
            AgentTools.Send => await GoOnAsync(Field("continues"), Field("app"), Field("chat"), Field("project"), Field("message"), Field("when"), Field("summary"), Field("workload"), Field("work"), Field("files"), token),
            AgentTools.Order when Field("action") == "resume" => await SetAsideAsync(Field("id"), Field("dependents"), token),
            AgentTools.Order when Field("action") is "before" or "after" => Reorder(Field("id"), Field("relative"), Field("action") == "after"),
            AgentTools.Order => new("Nothing was changed. Parallel work needs the user's agreement. Suggest it.", true),
            _ => await UpdateWaitingAsync(Field("id"), Field("message"), Field("acceptance"), Field("requirement"), Field("files"), Field("group_into"), Field("reason"), token)
        };
    }

    /// <summary>One more try at the same work, in its chat or in a new one, also on another account of the same provider.</summary>
    private async Task<ToolResult> GoOnAsync(string id, string app, string chat, string project, string message, string when, string summary, string workload, string work, string files, CancellationToken token)
    {
        AgentTask? task;
        BranchMerge? merge = null;
        var held = false;
        int used;
        (string? Problem, DateTime? At, bool Retry) hold = default;
        lock (_gate)
        {
            if (id.Length == 0) return new("Nothing was sent. While you answer a report, you can only go on with a task that it is about. Name it in continues. Suggest anything new to the user.", true);
            task = InReport(id);
            if (task == null) return new("Nothing was sent. This report is not about that task.", true);
            held = task is { Ended: null, ResumeAt: not null };
            merge = task is { Ended: "completed", IsOpen: false } ? MergeOf(task) is { NeedsUser: true } blocked ? blocked : null : null;
            if (!held && merge == null && !HasProblem(task) && task.Ended != "stopped") return new($"Nothing was sent. Task {task.Id} is {task.State}, so there is nothing to go on with.", true);
            if ((merge != null ? CannotMend(merge) : CannotGoOn(task)) is { } no) return new($"Nothing was sent. {no} Set the task aside or leave it, and tell the user what is needed.", true);
            if (work.Length > 0 && work == AgentTools.WorkRead != task.Read) return new("Nothing was sent. The work has to stay of the same kind.", true);
            if (app.Length > 0 && app != task.App && !AccountsBeside(task).Contains(app)) return new($"Nothing was sent. Only another account of the same provider can take over by itself: {string.Join(", ", AccountsBeside(task))}. The user decides about another provider.", true);
            if (project.Length > 0 && !_worktrees.ProjectOf(Clean(project)).Equals(task.Folder, StringComparison.OrdinalIgnoreCase)) return new($"Nothing was sent. The work belongs to project {task.Folder}.", true);
            var moves = app.Length > 0 && app != task.App;
            if (held && !moves) return new($"Nothing was sent. Skyreach goes on with task {task.Id} by itself after the reset. Only move it, with its project and another account in app.", true);
            if (merge != null && (moves || project.Length > 0)) return new("Nothing was sent. The changes are in the worktree of its chat, so only that chat can go on.", true);
            // A new chat belongs to the new account. What never arrived has no chat yet.
            (chat, project) = moves || project.Length > 0 && chat.Length == 0 || task.Chat.Length == 0 ? ("", task.Folder) : (task.Chat, "");
            if (merge == null && !held && task.Delivery != Delivery.NotSent && Asks(task, message)) return new("Nothing was sent. The same message has already failed. Say what to do differently.", true);
            used = AttemptsOf(task);
            // Saved first, so that no crash makes this go on for ever.
            Memory.Attempts[task.Id] = used + 1;
            if (!Remember())
            {
                Memory.Attempts[task.Id] = used;
                return new("Could not save the attempt. Nothing was sent.", true);
            }
            if (held)
            {
                hold = (task.Problem, task.ResumeAt, task.IsPostResetRetry);
                (task.ResumeAt, task.IsPostResetRetry, task.EndedAt, task.Reported) = (null, false, UtcNow, true);
                task.Ended = "failed";
            }
        }
        var group = new Grouping("", "", "");
        ToolResult? result = null;
        try
        {
            result = await SendAsync(app, chat, project, message, chat.Length > 0 && (merge != null || when == AgentTools.Queue) ? AgentTools.Queue : AgentTools.Now, FirstText(summary, task.Label), "", merge != null ? "" : task.Id, token,
                bypassDraft: true, workload: workload, work: task.Read ? AgentTools.WorkRead : AgentTools.WorkEdit, holdMerge: task.HoldMerge, group: group, files: files);
        }
        finally
        {
            lock (_gate)
            {
                if (group.Sent is { } next)
                {
                    Memory.Attempts[next.Id] = used + 1;
                    Handled(task, $"You went on with it as task {next.Id} in {AppName(next.App)}, automatic attempt {used + 1} of {MostAttempts}.");
                }
                else
                {
                    Memory.Attempts[task.Id] = used;
                    if (held)
                    {
                        task.Ended = null;
                        (task.Problem, task.ResumeAt, task.IsPostResetRetry, task.EndedAt, task.Reported) = (hold.Problem, hold.At, hold.Retry, null, false);
                    }
                }
                Remember();
            }
            if (held) Save();
            Changed?.Invoke();
        }
        Log.Info($"The chat goes on with task {task.Id} by itself, attempt {used + 1}, sent={group.Sent != null}");
        return result;
    }

    /// <summary>Lets the queue go on without a failed task, but only when nothing that it left can get lost or into another commit.</summary>
    private async Task<ToolResult> SetAsideAsync(string id, string dependents, CancellationToken token)
    {
        AgentTask? task;
        lock (_gate)
        {
            task = InReport(id);
            if (task == null) return new("Nothing was changed. This report is not about that task.", true);
            if (Chain(task).FirstOrDefault(Paused) is not { } paused) return new($"Task {task.Id} does not pause the queue. The other tasks go on by themselves, and what is open stays on the user's list.");
            task = paused;
            if (task.Delivery == Delivery.Unconfirmed) return new("The queue stays paused. Nobody knows whether the task still works. The user has to look into its chat first.", true);
        }
        var (left, why) = await LeftAsync(task, token);
        List<AgentTask> needing = [];
        lock (_gate)
        {
            if (!Paused(task)) return new($"Task {task.Id} no longer pauses the queue.");
            Keep(task, left);
            if (left is not { Count: 0 })
            {
                var reason = left == null ? why : "Unfinished changes are still in the project: " + BranchMerges.List(left);
                Handled(task, "The queue stays paused. " + reason);
                Remember();
                return new($"The queue stays paused, because the next task could mix these changes into its commit. {reason} Go on with the task so that it finishes and commits or explains them, or tell the user.", true);
            }
            foreach (var name in dependents.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (_tasks.FirstOrDefault(t => t.Id == (Holder(name)?.Id ?? name)) is not { } waiting || !Pending(waiting) || !WaitingBeside(task).Contains(waiting))
                    return new($"Nothing was changed. Task {name} does not wait in this project.", true);
                needing.Add(waiting);
            }
            foreach (var waiting in needing) Memory.Needs[waiting.Id] = task.Id;
            if (!Remember()) return new("Could not save this. The queue stays paused.", true);
            // Everything is saved in the order in which a restart may find it.
            var entry = task.Development!;
            task.Development = entry with { Released = true };
            if (!Save())
            {
                task.Development = entry;
                foreach (var waiting in needing) Memory.Needs.Remove(waiting.Id);
                Remember();
                return new("Could not save this. The queue stays paused.", true);
            }
            needing.AddRange(_tasks.Where(t => t.Ended == null && t.After == task.Id && !needing.Contains(t)));
            Handled(task, "You set it aside, and the queue went on." + (needing.Count > 0 ? $" Still waiting for it: {string.Join(", ", needing.Select(t => $"\"{t.Label}\""))}." : ""));
        }
        Log.Info($"Task {task.Id} was set aside by the chat, waiting={needing.Count}");
        Changed?.Invoke();
        return new($"Task {task.Id} is set aside. It is neither done nor sent again, and what is open stays on the user's list. The other tasks go on." + (needing.Count > 0 ? $" These wait until it is done: {string.Join(", ", needing.Select(t => t.Id))}." : ""));
    }

    private ToolResult Reorder(string id, string relative, bool after)
    {
        lock (_gate) if (NotReviewed(Current(id)) is { } no) return no;
        return MoveTask(Current(id), Current(relative), after, optimize: true) ? Status(Current(id))
            : new("Not moved. Only pending tasks of one project can move, prerequisites stay first, and positions that the user chose stay as they are.", true);
    }

    /// <summary>What has started, also a moment ago, is left alone.</summary>
    private ToolResult? NotReviewed(string id) => _tasks.FirstOrDefault(t => t.Id == id) is not { Development: not null } task || _scope?.Projects.Contains(task.Folder) != true ? new("Nothing was changed. This report is not about the queue of that task.", true)
        : EditableProposal(task) ? new(OnlyReport, true)
        : !Pending(task) || !Unstarted(task) ? new($"Nothing was changed. Task {id} has started or ended, so it is left alone.", true) : null;

    /// <summary>Adds to a waiting request, or puts it on another card. What the user asked for stays word for word.</summary>
    private async Task<ToolResult> UpdateWaitingAsync(string id, string message, string acceptance, string requirement, string files, string into, string reason, CancellationToken token)
    {
        AgentTask task;
        Task<ToolResult?> update;
        lock (_gate)
        {
            if (Holder(id) is { } holder) (id, requirement) = (holder.Id, FirstText(requirement, id));
            if (NotReviewed(id) is { } no) return no;
            task = _tasks.First(t => t.Id == id);
            if (into.Length > 0)
                return message.Length + acceptance.Length + files.Length > 0 ? new("Nothing was changed. Update the task first, then attach it in a call of its own.", true)
                    : NotReviewed(Current(into)) ?? Attach(id, Current(into), reason, "", approved: false, byUser: false);
            if (message.Length + acceptance.Length + files.Length == 0) return new("Nothing was changed. Give what to add to the message or the acceptance criteria.", true);
            var requests = task.Development!.Requests ?? [];
            var part = requests.FirstOrDefault(r => r.Id == requirement);
            var old = part != null && part != requests[0] ? part.Message : task.Message;
            if (message.Length > 0) message = old.Contains(message, StringComparison.Ordinal) ? "" : old + "\n\n" + message;
            if (acceptance.Length > 0 && (part ?? requests.FirstOrDefault())?.Acceptance is { Length: > 0 } criteria) acceptance = criteria.Contains(acceptance, StringComparison.Ordinal) ? "" : criteria + " " + acceptance;
            if (message.Length + acceptance.Length + files.Length == 0) return new("Nothing was changed. The task says that already.");
            // It changes the task before it waits for anything, so nothing comes between.
            update = TryAmendAsync(task, message, "", "", "", "", new(), acceptance, requirement, files, token, byReview: true);
        }
        return await update ?? new($"Nothing was changed. Task {id} has just started, so it is left alone.", true);
    }

    // Unfinished changes

    /// <summary>What an ended task means for the ones that wait. It holds back only its own report.</summary>
    private async Task LookAtRestAsync(AgentTask task)
    {
        try
        {
            bool paused, review;
            lock (_gate) (paused, review) = (Paused(task), Memory.Reviews.Contains(task.Id));
            if (paused)
            {
                var (left, _) = await LeftAsync(task, _shutdown.Token);
                lock (_gate)
                {
                    Keep(task, left);
                    Remember();
                }
            }
            if (review && task is { Read: false, Place: { Plain: false, Base: { } start } place })
                task.Committed = (await RepoWorktrees.MustAsync(place.Top, _shutdown.Token, "diff", "--name-only", "-z", "--no-renames", start + "^", "HEAD")).Split('\0', StringSplitOptions.RemoveEmptyEntries).Take(30).ToList();
        }
        catch (Exception error) when (error is AgentError or OperationCanceledException or ObjectDisposedException or IOException or System.ComponentModel.Win32Exception) { Log.Warning($"Could not look at what task {task.Id} left ({error.GetType().Name})."); }
        finally { lock (_gate) task.Settling = false; }
    }

    private void Keep(AgentTask task, IReadOnlyList<string>? left)
    {
        if (left == null) Memory.Left.Remove(task.Id);
        else Memory.Left[task.Id] = [.. left];
    }

    /// <summary>Why the queue waits, for the user.</summary>
    private string PauseReason(AgentTask task) => (task.Attention ?? task.Problem ?? "") + (Memory.Left.GetValueOrDefault(task.Id) is { Length: > 0 } left ? " " + Localizer.T("Unfinished changes: {0}", BranchMerges.List(left)) : "");

    /// <summary>The files with changes of this work that are not committed. Null with the reason when nobody can tell them from others.</summary>
    private async Task<(IReadOnlyList<string>? Files, string Why)> LeftAsync(AgentTask task, CancellationToken token)
    {
        // Attempts before this one may have left something too.
        AgentTask? first = null;
        lock (_gate)
            foreach (var part in Chain(task))
            {
                if (part != task && Memory.Left.GetValueOrDefault(part.Id) is { Length: 0 }) break;
                if (part.Delivery != Delivery.NotSent || part.ResumeDelivered) first = part;
            }
        if (first == null) return ([], "");
        if (first.Place is not { } place) return (null, "Skyreach does not know where the task worked.");
        if (place.IsOwn) return ([], "");
        if (place.Plain) return (null, "The project has no Git repository, so nobody can tell what the task left unfinished.");
        try
        {
            var dirty = await BranchMerges.DirtyAsync(place.Top, token);
            if (dirty.Count == 0) return ([], "");
            if (place.Base is not { } start) return (null, "The project has uncommitted changes, and nobody can tell whose they are.");
            string now;
            var gate = _worktrees.Gate(place.Repo);
            await gate.WaitAsync(token);
            try { now = (await RepoWorktrees.SnapshotAsync(place.Top, "left/" + HashOf(place.Top.ToUpperInvariant()), token)).Commit; }
            finally { gate.Release(); }
            var changed = (await RepoWorktrees.MustAsync(place.Top, token, "diff", "--name-only", "-z", "--no-renames", start, now)).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            List<string> left = [];
            foreach (var file in dirty.Where(changed.Contains))
                // The task may have committed only its own part of a file that had other changes before.
                if (left.Count >= 20 || await LinesAsync(start, file) != await LinesAsync(now, file)) left.Add(file);
            return (left, "");
        }
        catch (Exception error) when (error is AgentError or IOException or System.ComponentModel.Win32Exception) { return (null, "Skyreach could not check the project for unfinished changes. " + (error is AgentError ? error.Message : "")); }

        // What was not committed then, without the places, which move.
        async Task<string> LinesAsync(string snapshot, string file)
        {
            var diff = await RepoWorktrees.MustAsync(place.Top, token, "diff", "-U0", "--no-color", "--no-ext-diff", "--no-renames", "--binary", snapshot + "^", snapshot, "--", ":(top,literal)" + file);
            var from = diff.IndexOf("\n@@", StringComparison.Ordinal);
            return from < 0 ? diff : string.Join('\n', diff[from..].Split('\n').Where(l => !l.StartsWith("@@", StringComparison.Ordinal)));
        }
    }

    // Waiting for what was set aside

    /// <summary>The task whose result this one still waits for since that was set aside, or null.</summary>
    private AgentTask? Needed(AgentTask task) => Memory.Needs.Count > 0 && Pending(task) && Memory.Needs.TryGetValue(task.Id, out var id) && Newest(id) is { } needed
        && !(needed is { Ended: "completed", IsOpen: false } || needed.ResolvedBy != null) ? needed : null;

    /// <summary>The user no longer wants the waiting tasks to wait for this one, or this one to wait. The agent decided that they do.</summary>
    private bool LetGo(string id)
    {
        lock (_gate)
        {
            if (_closing || _tasks.FirstOrDefault(t => t.Id == id) is not { } task || Paused(task)) return false;
            var waiting = Memory.Needs.Where(n => n.Key == id || Newest(n.Value) == task).ToList();
            if (waiting.Count == 0) return false;
            foreach (var need in waiting) Memory.Needs.Remove(need.Key);
            if (!Remember())
            {
                foreach (var need in waiting) Memory.Needs[need.Key] = need.Value;
                return false;
            }
            // This lets the queue look again.
            Save();
        }
        Changed?.Invoke();
        return true;
    }

    private bool IsNeeded(AgentTask task) => Memory.Needs.Count > 0 && Memory.Needs.Any(n => n.Value == task.Id && _tasks.Any(t => t.Id == n.Key && t.Ended == null));
}

using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>
/// What the agent of Skyreach's chat learns about the tasks it sent. Only what needs a decision now starts a reply: a result that is not simple, a hold that
/// Skyreach does not solve itself, a blocked merge, or a queue that is worth a review. Everything else goes along with the next message.
/// </summary>
public sealed partial class AgentTasks
{
    /// <summary>A change that needs nobody now. A later one of the same task replaces it.</summary>
    internal sealed record StatusLine(string Task, string Text);
    /// <summary>A problem that the agent handled while the user was away.</summary>
    internal sealed record HandledProblem(string Task, string Problem, List<string> Steps);
    /// <summary>It is a file of its own, so that nothing is told or tried again after a restart.</summary>
    internal sealed record StatusMemory
    {
        public List<StatusLine> News { get; init; } = [];
        /// <summary>Results that Skyreach told the user itself.</summary>
        public List<string> Results { get; init; } = [];
        public List<HandledProblem> Away { get; init; } = [];
        /// <summary>Holds and blocked merges that the agent knows of.</summary>
        public List<string> Told { get; init; } = [];
        /// <summary>Ended tasks whose report asks for a review of the queue.</summary>
        public List<string> Reviews { get; init; } = [];
        /// <summary>How often the agent has gone on by itself, by task.</summary>
        public Dictionary<string, int> Attempts { get; init; } = [];
        /// <summary>Waiting tasks that need one that was set aside.</summary>
        public Dictionary<string, string> Needs { get; init; } = [];
        /// <summary>What a task left uncommitted. Without an entry nobody knows.</summary>
        public Dictionary<string, string[]> Left { get; init; } = [];
        /// <summary>Open points of ended tasks that the agent has judged once, by task. Whether one is worth a reminder is not asked again.</summary>
        public Dictionary<string, int[]> Points { get; init; } = [];
    }
    /// <summary>Open points that go along with the next message.</summary>
    private sealed record OfferedPoints(AgentTask Task, WorkCriterion[] Open);

    private const string UpdatesId = "updates:", HeldKey = "held:", MergeKey = "merge:";
    private const int MostTogether = 5, MostNews = 12, MostResults = 8, MostTold = 300, MostFollowUps = 5;

    private StatusMemory? _memory;
    private List<object> _offered = [];
    /// <summary>Skyreach told the user these results itself, so its agent has not judged what they left open.</summary>
    private readonly HashSet<string> _keptResults = [];
    private string MemoryPath => Path.Combine(Path.GetDirectoryName(_path)!, "task-status.json");

    // Call these inside _gate.

    private StatusMemory Memory => _memory ??= SavedFile.Read<StatusMemory>(MemoryPath) ?? new();

    private bool Remember()
    {
        if (_closing) return false;
        var memory = Memory;
        if (memory.Told.Count > MostTold) memory.Told.RemoveRange(0, memory.Told.Count - MostTold);
        if (memory.News.Count > MostNews) memory.News.RemoveRange(0, memory.News.Count - MostNews);
        if (memory.Results.Count > MostResults) memory.Results.RemoveRange(0, memory.Results.Count - MostResults);
        if (memory.Away.Count > MostNews) memory.Away.RemoveRange(0, memory.Away.Count - MostNews);
        // Before Start, the tasks from the last time are not here yet.
        if (_started != 0)
        {
            var known = _tasks.Select(t => t.Id).ToHashSet();
            memory.Reviews.RemoveAll(id => _tasks.All(t => t.Id != id || t.Reported));
            foreach (var id in memory.Attempts.Keys.Where(id => !known.Contains(id)).ToList()) memory.Attempts.Remove(id);
            foreach (var id in memory.Left.Keys.Where(id => !known.Contains(id)).ToList()) memory.Left.Remove(id);
            foreach (var id in memory.Points.Keys.Where(id => !known.Contains(id)).ToList()) memory.Points.Remove(id);
            foreach (var id in memory.Needs.Keys.Where(id => _tasks.All(t => t.Id != id || t.Ended != null)).ToList()) memory.Needs.Remove(id);
        }
        return SavedFile.Write(MemoryPath, memory);
    }

    /// <summary>What was blocked before Skyreach could tell this is no news.</summary>
    private void BeginStatus()
    {
        lock (_gate)
        {
            if (File.Exists(MemoryPath)) return;
            Memory.Told.AddRange(_merges.All.Where(m => m.NeedsUser).Select(KeyOf));
            Remember();
        }
    }

    private void Learn(AgentTask task, string text)
    {
        Memory.News.RemoveAll(n => n.Task == task.Id || Before(task).Any(t => t.Id == n.Task));
        Memory.News.Add(new(task.Id, $"- Task {task.Id}, \"{task.Label.ReplaceLineEndings(" ")}\", {text}"));
        Remember();
    }

    private void LearnStart(AgentTask task)
    {
        if (task is { Followed: true } or { SentBefore: true } or { Answering: true } or { Scheduled: not null } or { Here: not null }) return;
        Learn(task, (task.ResumeCount > 0 ? "goes on after its usage limit was reset, in " : "has started in ") + AppName(task.App) + "." + (task.Selection.Length > 0 ? " " + ShownSelection(task) : ""));
    }

    // Holds and merges

    /// <summary>Its account is chosen again when it starts, so there is nothing to decide. The same goes for a limit that is only slow to reset.</summary>
    private bool SolvesHold(AgentTask task) => task.IsPostResetRetry || task.Scheduled != null || ClaudeApps().Count > 1 && ChoosesAccount(task);

    /// <param name="answering">The answer to the call that sent it tells the hold.</param>
    private void LearnHold(AgentTask task, bool answering)
    {
        if (answering) Memory.Told.Add(HeldKey + task.Id);
        if (answering) Remember();
        else if (SolvesHold(task)) Learn(task, $"waits for the usage limit of {AppName(task.App)} and goes on by itself{(task.ResumeAt is { } at ? " at " + Time(new DateTimeOffset(at, TimeSpan.Zero)) : "")}.");
    }

    private List<AgentTask> UntoldHolds() => _tasks.Where(t => t is { Ended: null, ResumeAt: not null, Followed: false, Answering: false } && !SolvesHold(t) && !Memory.Told.Contains(HeldKey + t.Id)).ToList();

    private static string KeyOf(BranchMerge merge) => $"{MergeKey}{merge.Id}:{merge.Need}:{merge.Commit}";

    /// <summary>The report of its task tells an unclear outcome, and whoever holds a merge knows that.</summary>
    private List<BranchMerge> UntoldMerges() => _merges.All.Where(m => m is { NeedsUser: true, Dismissed: false, Need: not (MergeNeed.None or MergeNeed.Hold or MergeNeed.Task) } && IsAuto(m)
        && !Memory.Told.Contains(KeyOf(m)) && _tasks.All(t => t.Reported || t.Ended == null || MergeOf(t)?.Id != m.Id)).ToList();

    private AgentTask? WorkerOf(BranchMerge merge) => _tasks.LastOrDefault(t => !t.Read && MergeOf(t)?.Id == merge.Id);

    // Reports

    /// <summary>The agent has to do something about it. What the user stopped is no problem.</summary>
    private static bool HasProblem(AgentTask task) => task is { Followed: false, Here: null, Integrates: "", Scheduled: null }
        && (task.Ended is "failed" or Unverified || task.IsOpen && Criteria(task).Any(c => c.Owner != "optional"));

    /// <summary>A task has just ended. Decides whether the agent has to look at the queue, and whether it has to hear of a result that the user knows already.</summary>
    private bool Wakes(AgentTask task)
    {
        if (task is { Followed: false, Here: null, Integrates: "", ForSummary: false } && task.Problem != BecameBusy
            && (task.Development?.Claimed ?? task.Delivery != Delivery.NotSent) && WaitingBeside(task).Count >= 2)
        {
            // The answer to stop_task has the review as well.
            if (task is { Ended: "stopped", StoppedInList: true }) task.Reported = false;
            if (task.Reported) return false;
            Memory.Reviews.Add(task.Id);
            Remember();
            return true;
        }
        return Paused(task) || HasProblem(task) && task.IsOpen && Criteria(task).Any(c => c.Owner == "agent");
    }

    /// <summary>What has not started in the project of a task, in its order.</summary>
    private List<AgentTask> WaitingBeside(AgentTask task) => _tasks
        .Where(t => t != task && t is { Dismissed: false, Development: { } entry } && Pending(t) && Unstarted(t)
            && (task.Development is { } own ? SameProject(own, entry) : SameProject(task, t)))
        .OrderBy(t => t.Development!.Order).ToList();

    private object? ReviewOf(AgentTask task) => Memory.Reviews.Contains(task.Id) ? QueueOf(task) : null;

    /// <summary>The agent stopped a task that had begun, so its answer asks for the review.</summary>
    private ToolResult ReviewedAfter(ToolResult result, string id)
    {
        lock (_gate)
            return !result.Error && _tasks.FirstOrDefault(t => t.Id == id) is { Ended: "stopped", Development.Claimed: true } task && WaitingBeside(task).Count >= 2
                ? new(result.Text + "\n" + AgentReport.ReviewRules + "\nqueue_review: " + System.Text.Json.JsonSerializer.Serialize(QueueOf(task), Compact), false) : result;
    }

    private object? QueueOf(AgentTask task)
    {
        if (WaitingBeside(task) is not { Count: > 0 } waiting) return null;
        return new
        {
            changed_files = task.Committed is { Count: > 0 } changed ? changed : null,
            unstarted = waiting.Select(t => new
            {
                id = t.Id, position = Line(t.Development!).ToList().IndexOf(t) + 1, summary = t.Label, state = t.IsDraft ? t.State : "queued", app = ShownApp(t), user_position = t.Development!.Manual ? true : (bool?)null,
                needs = Needed(t)?.Id ?? t.After, request = Short(t.Message), acceptance = t.Development.Requests?.Select(r => $"{r.Id}: {Short(r.Acceptance)}"),
                files = FilesOf(t) is { Count: > 0 } files ? files.Take(8) : null, parallel = AdviceOf(t)?.Reason,
                can_join = waiting.Where(o => o != t && CannotJoin(t, o, approved: false) == null).Select(o => o.Id).ToList() is { Count: > 0 } joins ? joins : null
            }),
            quota = QuotaRows(waiting.Select(t => t.App))
        };
    }

    /// <summary>The last readings. Nothing is asked for this.</summary>
    private object? QuotaRows(IEnumerable<string> apps) => apps.Distinct().Select(app => (App: app, Read: UsageLimits?.Known(app))).Where(q => q.Read is { Limits.Count: > 0 })
        .Select(q => new { app = q.App, left_percent = Math.Round(q.Read!.Limits.Min(l => l.Left)), resets = q.Read.Limits.MinBy(l => l.Left)!.Resets is { } at ? Time(new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc))) : null }).ToList() is { Count: > 0 } rows ? rows : null;

    private object? CareOf(AgentTask task)
    {
        if (!HasProblem(task)) return null;
        var no = CannotGoOn(task);
        Memory.Left.TryGetValue(task.Id, out var left);
        return new
        {
            may_continue = no == null, why_not = no, automatic_attempts_left = Math.Max(0, MostAttempts - AttemptsOf(task)),
            queue_paused = Paused(task) ? true : (bool?)null, unfinished_files = left is { Length: > 0 } ? left.Take(20) : null,
            unfinished_files_unknown = left == null && Paused(task) ? true : (bool?)null,
            waiting_tasks = WaitingRows(task), progress = task.Result.Length == 0 ? Optional(End(task.Written ?? "", 3000)) : null
        };
    }

    private object? WaitingRows(AgentTask task) => WaitingBeside(task).Select(t => new { id = t.Id, summary = t.Label, needs_it = t.After == task.Id || Memory.Needs.GetValueOrDefault(t.Id) == task.Id ? true : (bool?)null }).ToList() is { Count: > 0 } rows ? rows : null;

    private static string End(string text, int length) => text.Length > length ? "…" + text[^length..] : text;

    /// <summary>Skyreach can tell it to the user in one sentence, without its agent.</summary>
    private bool IsSimple(AgentTask task) => OpenedMeanwhile(task).Count == 0 && task is { Ended: "completed", Followed: false, Problem: null, Next: null, ModelNote: "", Say: not null, Rejoined: false } && !IsApart(task)
        && task.Added.All(a => a.State == Delivery.Active) && (task.MovedFrom == null || task.MoveTold)
        && (task.Scheduled is not { } scheduled || Schedules.FindRun(scheduled.Run) is { Schedule.Paused: false }) && ReviewOf(task) == null;

    /// <summary>Everything that waits for the agent, in one message. Null when the oldest result is told by Skyreach itself or stands alone.</summary>
    /// <param name="waits">Scheduled tasks from before the last start come in a summary of their own.</param>
    private AgentReport? NextUpdates(bool waits)
    {
        lock (_gate)
        {
            var ended = _tasks.Where(t => t is { Ended: not null, Reported: false, Answering: false, Settling: false } && !(waits && t.ForSummary)).ToList();
            if (ended.Count > 0 && IsSimple(ended[0])) return null;
            ended = ended.Where(t => !IsSimple(t)).Take(MostTogether).ToList();
            var held = UntoldHolds();
            var merges = UntoldMerges();
            if (held.Count + merges.Count == 0 && ended.Count < 2) return null;

            var share = AgentReport.ResultLimit / Math.Max(1, ended.Count);
            string Cut(string text) => text.Length > share ? text[..share] + "…" : text;
            var labels = ended.Select(t => t.Label).Concat(held.Select(t => t.Label)).Concat(merges.Select(m => m.Label)).Select(l => l.ReplaceLineEndings(" ")).ToList();
            var heading = labels.Count > 1 ? Localizer.T("{0} task updates: {1}", labels.Count, string.Join(", ", labels))
                : Localizer.T(held.Count > 0 ? "Task waits for its usage limit: {0}" : "Merge needs a decision: {0}", labels[0]);
            var updates = ended.Select(object (t) => new
            {
                task_id = t.Id, app = AppName(t.App), chat = Optional(t.Chat), project = t.Folder, request = t.Label, state = t.Ended, problem = t.Problem, attention = t.IsOpen ? t.Attention : null, work = WorkOf(t),
                followed = t.Followed ? true : (bool?)null, schedule = About(t.Scheduled), follow_up = t.Next, model_note = Optional(t.ModelNote), moved = Moved(t), worktree = Apart(t), user_heard = t.Heard,
                task = Short(t.Message), result = Cut(t.Result), result_was_cut = t.Result.Length > share ? true : (bool?)null, care = CareOf(t)
            }).Concat(held.Select(object (t) => new
            {
                task_id = t.Id, app = AppName(t.App), account = t.App, chat = Optional(t.Chat), project = t.Folder, request = t.Label, state = "held for a usage limit", reason = t.Problem, resets = Time(new DateTimeOffset(t.ResumeAt!.Value, TimeSpan.Zero)),
                may_move = CannotGoOn(t) == null && AccountsBeside(t) is { Count: > 0 } others ? others : null, quota = QuotaRows(AccountsBeside(t)), automatic_attempts_left = Math.Max(0, MostAttempts - AttemptsOf(t)), waiting_tasks = WaitingRows(t)
            })).Concat(merges.Select(object (m) => new
            {
                task_id = WorkerOf(m)?.Id, app = WorkerOf(m) is { } worker ? AppName(worker.App) : null, project = m.Project, request = m.Label, state = "merge is blocked", reason = m.Text, needs = m.Need.ToString().ToLowerInvariant(), branch = m.Branch, into = m.Target,
                output = Optional(End(m.Output, 2000)), may_continue = CannotMend(m) == null, automatic_attempts_left = WorkerOf(m) is { } mender ? Math.Max(0, MostAttempts - AttemptsOf(mender)) : 0
            })).ToList();
            var reviews = ended.Select(t => (t.Id, Review: ReviewOf(t))).Where(r => r.Review != null)
                // The later one has everything that the project's queue has.
                .GroupBy(r => _tasks.First(t => t.Id == r.Id).Folder, StringComparer.OrdinalIgnoreCase).Select(g => new { project = g.Key, queue = g.Last().Review }).ToList();
            var ids = ended.Select(t => t.Id).Concat(held.Select(t => HeldKey + t.Id)).Concat(merges.Select(KeyOf));
            return AgentReport.About(UpdatesId + string.Join(',', ids), heading, AgentReport.Updates(reviews.Count > 0, held.Count > 0), new { updates, queue_reviews = reviews.Count > 0 ? reviews : null });
        }
    }

    /// <summary>The agent has this message. Returns the ended tasks that it was about.</summary>
    private string[] TellUpdates(string id)
    {
        lock (_gate)
        {
            var parts = id[UpdatesId.Length..].Split(',');
            foreach (var key in parts.Where(IsStatus)) if (!Memory.Told.Contains(key)) Memory.Told.Add(key);
            Remember();
            return parts.Where(p => !IsStatus(p)).ToArray();
        }
    }

    private static bool IsStatus(string key) => key.StartsWith(HeldKey, StringComparison.Ordinal) || key.StartsWith(MergeKey, StringComparison.Ordinal);

    // For the next message

    private bool IsJudged(AgentTask task, WorkCriterion point) => Memory.Points.TryGetValue(task.Id, out var judged) && judged.Contains(point.Number);

    private void Judged(AgentTask task, IEnumerable<WorkCriterion> points) => Memory.Points[task.Id] = [.. Memory.Points.GetValueOrDefault(task.Id, []).Union(points.Select(c => c.Number))];

    /// <summary>What ended tasks left open and the list does not show, because the user has nothing to decide. The agent has not looked at it yet. Work comes before what is optional.</summary>
    private List<OfferedPoints> Unjudged() => _tasks.Where(t => t is { IsOpen: true, Dismissed: false, Reported: true } && WorkOf(t) is { Handling: null })
        .Select(t => new OfferedPoints(t, [.. Criteria(t).Where(c => c.Owner != "user" && !IsJudged(t, c) && !(c.Owner == "optional" && UtcNow - t.EndedAt >= ArchiveAfter))]))
        .Where(p => p.Open.Length > 0).OrderBy(p => p.Open.Min(c => c.Owner switch { "agent" or "review" => 0, "external" => 1, _ => 2 })).ThenByDescending(p => p.Task.EndedAt).Take(MostFollowUps).ToList();

    /// <summary>What the agent has to know with its next message, or null. It stays until <see cref="NewsTold"/>, also after a restart.</summary>
    /// <param name="fromUser">The user wrote that message, so they are back.</param>
    public string? News(bool fromUser)
    {
        lock (_gate)
        {
            List<string> parts = [];
            _offered = [.. Memory.Results, .. Memory.News];
            if (Memory.Results.Count > 0) parts.Add(AgentReport.Told(Memory.Results));
            if (Memory.News.Count > 0) parts.Add(AgentReport.Changed(Memory.News.Select(n => n.Text)));
            if (fromUser && Memory.Away.Count > 0)
            {
                _offered.AddRange(Memory.Away);
                parts.Add(AgentReport.Handled(Memory.Away.Select(a => $"- {a.Problem} {string.Join(" ", a.Steps)}".TrimEnd() + (Newest(a.Task) is { } now ? $" Now: task {now.Id} is {now.State}{(Paused(now) ? " and pauses the queue" : "")}{(now.IsOpen ? ", open: " + now.Attention!.ReplaceLineEndings(" ") : "")}." : ""))));
            }
            // Only the user's own message allows the work that some of them need, and only the user can be reminded.
            if (fromUser && Unjudged() is { Count: > 0 } open)
            {
                _offered.AddRange(open);
                parts.Add(AgentReport.FollowUps(open.Select(object (p) => new
                {
                    task_id = p.Task.Id, request = p.Task.Label.ReplaceLineEndings(" "), project = p.Task.Folder, chat = Optional(p.Task.Chat), ended = p.Task.EndedAt is { } at ? Ago(at) : null,
                    revision = WorkOf(p.Task)!.Revision.ToString(), open = p.Open.Select(c => new { number = c.Number, owner = c.Owner, check = c.Text })
                }).ToList()));
            }
            return parts.Count == 0 ? null : string.Join("\n\n", parts);
        }
    }

    public void NewsTold()
    {
        lock (_gate)
        {
            if (_offered.Count == 0) return;
            Memory.Results.RemoveAll(_offered.Contains);
            Memory.News.RemoveAll(_offered.Contains);
            Memory.Away.RemoveAll(a => _offered.Any(o => ReferenceEquals(o, a)));
            foreach (var points in _offered.OfType<OfferedPoints>()) Judged(points.Task, points.Open);
            _offered = [];
            Remember();
        }
    }

    /// <summary>Skyreach told the user this itself, or could not bring it to its chat.</summary>
    public void Keep(AgentReport report)
    {
        lock (_gate)
        {
            Memory.News.RemoveAll(n => n.Task == report.Id);
            _keptResults.Add(report.Id);
            var text = report.News.Length > 0 ? report.News : report.Say == null && report.CommandReview == null
                ? "- Not told to the user yet: " + AgentReport.Visible(report.Text).ReplaceLineEndings(" ") + ". task_status has the details." : "";
            if (text.Length > 0) Memory.Results.Add(text);
            Remember();
        }
    }
}

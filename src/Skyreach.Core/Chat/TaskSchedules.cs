using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

public enum ScheduleKind { Daily, Weekly, Interval, AfterStart }
/// <summary>What happens to a run that is later than its grace time.</summary>
public enum LatePolicy { Run, Ask, Skip }
/// <summary>When a schedule of the kind <see cref="ScheduleKind.AfterStart"/> runs on the next day if Skyreach was left open.</summary>
public enum LeftOpen { FirstUse, Midnight, NextStart }

public enum ScheduleRunState
{
    /// <summary>It is late, and the user decides.</summary>
    Asking,
    /// <summary>It is to run and was never sent, so a restart can send it.</summary>
    Queued,
    /// <summary>Saved before it is sent. When Skyreach closes now, nobody knows whether it was, so it is never sent again.</summary>
    Starting,
    Running, Completed, Failed, Stopped, Skipped, Uncertain
}

/// <summary>One time that a schedule was due, or that the user ran it.</summary>
public sealed record ScheduleRun(string Id, DateTimeOffset Due, ScheduleRunState State)
{
    public QueuedRequest? EditedRequest { get; init; }
    internal QueuedRequest Request(TaskSchedule schedule) => EditedRequest ?? new(Id, schedule.Name, schedule.Instructions, null);
    public ModelChoice? Overrides { get; init; }
    /// <summary>The user asked for it, so it is never too late.</summary>
    public bool ByUser { get; init; }
    public DateTimeOffset? Started { get; init; }
    public DateTimeOffset? Ended { get; init; }
    /// <summary>The entry in the task list.</summary>
    public string Task { get; init; } = "";
    public string Problem { get; init; } = "";
    /// <summary>What the agent of a completed run left open, or null.</summary>
    public string? Attention { get; init; }
    /// <summary>That is only something outside that still runs.</summary>
    public bool Waiting { get; init; }
    public WorkLog? Work { get; init; }
    /// <summary>In full until Skyreach's chat has it, and then only the start.</summary>
    public string Result { get; init; } = "";
    /// <summary>The chat has asked the user about it.</summary>
    public bool Asked { get; init; }
    /// <summary>How many times in a row were skipped for the same reason.</summary>
    public int Count { get; init; } = 1;
    [JsonIgnore] public bool IsActive => State is ScheduleRunState.Queued or ScheduleRunState.Starting or ScheduleRunState.Running;
}

/// <summary>
/// A task that Skyreach starts by itself. What it should do is in a Markdown file of its own, <see cref="File"/>, which the user can edit.
/// Everything else is in schedules.json.
/// </summary>
public sealed record TaskSchedule
{
    /// <summary>Skyreach's own chat does it, instead of a chat with another agent.</summary>
    public const string Main = "main";

    public string Id { get; init; } = "";
    /// <summary>The first heading of the file.</summary>
    public string Name { get; init; } = "";
    public string File { get; init; } = "";
    /// <summary>The text of the file when Skyreach last read it. It only replaces a file that is gone.</summary>
    public string Instructions { get; init; } = "";

    public ScheduleKind Kind { get; init; }
    public TimeOnly Time { get; init; }
    public IReadOnlyList<DayOfWeek> Days { get; init; } = [];
    public int EveryMinutes { get; init; }
    public LeftOpen LeftOpen { get; init; }

    /// <summary><see cref="Main"/>, "side", or the folder of a project.</summary>
    public string Project { get; init; } = "";
    /// <summary>Goes on in this chat. Empty for a new one each time.</summary>
    public string Chat { get; init; } = "";
    public string ChatTitle { get; init; } = "";
    public const string Automatic = "auto";
    [JsonIgnore] public bool IsAutomatic => App == Automatic;
    public string App { get; init; } = "";

    /// <summary>A run that is not later than this starts without a question.</summary>
    public int GraceMinutes { get; init; }
    public LatePolicy Late { get; init; }
    /// <summary>Later than this, a run is skipped whatever <see cref="Late"/> says. 0 for no limit.</summary>
    public int CatchUpMinutes { get; init; }

    public bool Paused { get; init; }
    public string PausedBecause { get; init; } = "";
    /// <summary>Failed runs in a row.</summary>
    public int Failures { get; init; }
    /// <summary>Nothing before this counts: when it was created, resumed or got other times.</summary>
    public DateTimeOffset Since { get; init; }
    /// <summary>The last day or time that was decided, whatever came of it.</summary>
    public DateOnly? HandledDay { get; init; }
    public DateTimeOffset? HandledAt { get; init; }
    /// <summary>Oldest first.</summary>
    public IReadOnlyList<ScheduleRun> Runs { get; init; } = [];

    [JsonIgnore] public bool IsMain => Project == Main;
    [JsonIgnore] public bool IsTimed => Kind != ScheduleKind.AfterStart;
    [JsonIgnore] public ScheduleRun? Asking => Runs.LastOrDefault(r => r.State == ScheduleRunState.Asking);
    [JsonIgnore] public ScheduleRun? Active => Runs.LastOrDefault(r => r.IsActive);

    internal bool SameTimes(TaskSchedule other) => (Kind, Time, EveryMinutes, LeftOpen) == (other.Kind, other.Time, other.EveryMinutes, other.LeftOpen) && Days.SequenceEqual(other.Days);
}

/// <summary>What <see cref="TaskSchedules.Check"/> has to know about the moment.</summary>
/// <param name="Allowed">Giving work to other chats is turned on.</param>
/// <param name="HasRoom">Another task may start.</param>
/// <param name="ChatIsFree">Skyreach's own chat is open, and nobody speaks or writes.</param>
public sealed record ScheduleMoment(bool UserIsActive, bool Allowed = true, bool HasRoom = true, bool ChatIsFree = true);

/// <summary>A run that was claimed and has to be sent now, once.</summary>
public sealed record DueRun(TaskSchedule Schedule, ScheduleRun Run, string Message);

/// <summary>
/// The tasks that Skyreach starts by itself, only while it is open. Nothing here waits for a time: <see cref="Check"/> compares the schedules with
/// the clock, at the start and every few seconds, so waking from sleep is only a late check. Each run is saved before it is sent.
/// </summary>
public sealed class TaskSchedules
{
    public const int Most = 50, ShortestInterval = 15, FailuresToPause = 3, NameLimit = 60;
    private const int KeptRuns = 30, KeptResult = 600;
    /// <summary>The network may need a moment after a start or after sleep, and the user may want to say something first.</summary>
    internal static readonly TimeSpan Calm = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Slept = TimeSpan.FromMinutes(1);

    // The user sees these, translated.
    public const string TooLate = "It was missed by too much.", NotAnswered = "Nobody answered before the next run.", StillRunning = "The run before it was still going on.",
        NotAllowed = "Giving work to other chats was turned off.", ByTheUser = "You skipped it.", WasPaused = "The schedule was paused.", SameTask = "The same task was already running.",
        NoText = "The file with its instructions is empty.", TooLong = "The instructions are longer than 8000 characters.",
        ClosedBetween = "Skyreach was closed during this run, so it is not certain how it ended. It was not started again.",
        FailedTooOften = "It was paused because it failed three times in a row.";
    public const string Unreadable = "Skyreach could not read schedules.json, so no scheduled task runs. Check whether another program has it open.",
        NotSaved = "Skyreach could not save the schedule. Nothing was changed.", Unknown = "There is no such schedule.";

    private sealed record Saved(int Version, List<TaskSchedule> Schedules);
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _path;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private List<TaskSchedule> _all = [];
    private readonly Dictionary<string, (DateTime Written, long Length)> _read = [];
    private bool _loaded, _unsaved, _started;
    private DateOnly _startDay;
    private DateTimeOffset _calmUntil;
    private DateTimeOffset? _checked;

    /// <summary>The folder with one Markdown file for each schedule.</summary>
    public string Folder { get; }
    /// <summary>schedules.json exists but cannot be read. It is left as it is.</summary>
    public bool Failed { get; private set; }
    /// <summary>Can come from any thread.</summary>
    public event Action? Changed;

    public TaskSchedules(string directory, TimeProvider? clock = null)
    {
        _path = Path.Combine(directory, "schedules.json");
        Folder = Path.Combine(directory, "schedules");
        _clock = clock ?? TimeProvider.System;
    }

    private DateTimeOffset Now => _clock.GetUtcNow();
    private DateOnly DayOf(DateTimeOffset time) => DateOnly.FromDateTime(Local(time).DateTime);
    public DateTimeOffset Local(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, _clock.LocalTimeZone);

    // Reading

    public IReadOnlyList<TaskSchedule> All
    {
        get
        {
            bool changed;
            IReadOnlyList<TaskSchedule> all;
            lock (_gate)
            {
                changed = Load() && ReadFiles();
                all = _all.ToList();
            }
            if (changed) Changed?.Invoke();
            return all;
        }
    }

    /// <summary>What Skyreach knows without looking at the files again.</summary>
    internal IReadOnlyList<TaskSchedule> Known { get { lock (_gate) return Load() ? _all.ToList() : []; } }
    public TaskSchedule? Find(string id) => All.FirstOrDefault(s => s.Id == id);
    public string PathOf(TaskSchedule schedule) => Path.Combine(Folder, schedule.File);

    /// <summary>A run is about to be sent. Closing Skyreach now would leave it open whether it was.</summary>
    public bool IsStarting => Known.Any(s => s.Runs.Any(r => r.State is ScheduleRunState.Queued or ScheduleRunState.Starting));

    /// <summary>When it is due next. Null while it is paused, and when that is not a matter of time.</summary>
    public DateTimeOffset? Next(TaskSchedule schedule)
    {
        if (schedule.Paused) return null;
        var now = Now;
        if (schedule.Kind == ScheduleKind.Interval) return schedule.Since + (Math.Max(0, Passed(schedule, now)) + 1) * TimeSpan.FromMinutes(schedule.EveryMinutes);
        if (schedule.Kind == ScheduleKind.AfterStart) return null;
        for (var (day, i) = (DayOf(now), 0); i <= 8; i++, day = day.AddDays(1))
            if (IsOn(schedule, day) && !(schedule.HandledDay >= day) && At(day, schedule.Time) is var time && time > now) return time;
        return null;
    }

    // The clock

    private static bool IsOn(TaskSchedule schedule, DateOnly day) => schedule.Kind == ScheduleKind.Daily || schedule.Days.Contains(day.DayOfWeek);
    private static long Passed(TaskSchedule schedule, DateTimeOffset now) => (long)Math.Floor((now - schedule.Since) / TimeSpan.FromMinutes(schedule.EveryMinutes));

    /// <summary>A time that the clocks jump over is as much later. One that comes twice counts once, the first time.</summary>
    private DateTimeOffset At(DateOnly day, TimeOnly time)
    {
        var (zone, local) = (_clock.LocalTimeZone, day.ToDateTime(time));
        var offset = zone.IsInvalidTime(local) ? zone.GetUtcOffset(local.AddHours(-3)) : zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    /// <summary>The latest time it was due and that nothing was decided about yet. Those before it are not made up for.</summary>
    private DateTimeOffset? Due(TaskSchedule schedule, DateTimeOffset now, bool userIsActive)
    {
        var today = DayOf(now);
        switch (schedule.Kind)
        {
            case ScheduleKind.Interval:
                var passed = Passed(schedule, now);
                var tick = schedule.Since + passed * TimeSpan.FromMinutes(schedule.EveryMinutes);
                return passed < 1 || schedule.HandledAt >= tick ? null : tick;
            case ScheduleKind.AfterStart:
                if (schedule.HandledDay >= today) return null;
                return today == _startDay || schedule.LeftOpen == LeftOpen.Midnight || schedule.LeftOpen == LeftOpen.FirstUse && userIsActive ? now : null;
            default:
                for (var (day, i) = (today, 0); i <= 8; i++, day = day.AddDays(-1))
                {
                    if (!IsOn(schedule, day) || At(day, schedule.Time) is var time && time > now) continue;
                    return time <= schedule.Since || schedule.HandledDay >= day ? null : time;
                }
                return null;
        }
    }

    private static (ScheduleRunState State, string Problem) Decide(TaskSchedule schedule, TimeSpan late) =>
        late <= TimeSpan.FromMinutes(schedule.GraceMinutes) ? (ScheduleRunState.Queued, "")
        : schedule.CatchUpMinutes > 0 && late > TimeSpan.FromMinutes(schedule.CatchUpMinutes) || schedule.Late == LatePolicy.Skip ? (ScheduleRunState.Skipped, TooLate)
        : (schedule.Late == LatePolicy.Run ? ScheduleRunState.Queued : ScheduleRunState.Asking, "");

    // Running

    /// <summary>Skyreach has started. What was going on when it closed is only taken up again when its task is still there.</summary>
    /// <param name="taskOf">The task of a run, or null when nobody knows it any more.</param>
    public void Start(Func<string, string?> taskOf)
    {
        lock (_gate)
        {
            var now = Now;
            (_started, _startDay, _calmUntil, _checked) = (true, DayOf(now), now + Calm, now);
            if (!Load()) return;
            Commit(_all.Select(s => s with
            {
                Runs = s.Runs.Select(r => r.State switch
                {
                    ScheduleRunState.Starting or ScheduleRunState.Running when !s.IsMain && taskOf(r.Id) is { } task => r with { State = ScheduleRunState.Running, Task = task },
                    ScheduleRunState.Starting or ScheduleRunState.Running => r with { State = ScheduleRunState.Uncertain, Ended = now, Problem = ClosedBetween },
                    ScheduleRunState.Queued when !r.ByUser => Again(s, r, now),
                    _ => r
                }).ToList()
            }).ToList(), always: true);
        }
        Changed?.Invoke();

        ScheduleRun Again(TaskSchedule schedule, ScheduleRun run, DateTimeOffset now)
        {
            var (state, problem) = schedule.IsTimed ? Decide(schedule, now - run.Due) : DayOf(run.Due) == DayOf(now) ? (ScheduleRunState.Queued, "") : (ScheduleRunState.Skipped, TooLate);
            return run with { State = state, Problem = problem };
        }
    }

    /// <summary>
    /// Look what is due, and claim at most one run. The caller sends it and tells <see cref="Began"/> and <see cref="End"/>. Nothing is returned
    /// unless the claim is on the disk.
    /// </summary>
    public DueRun? Check(ScheduleMoment moment)
    {
        DueRun? due;
        bool changed;
        lock (_gate)
        {
            if (!_started || !Load()) return null;
            var now = Now;
            if (_checked is { } last && (now - last).Duration() > Slept) _calmUntil = now + Calm;
            _checked = now;
            changed = ReadFiles();
            var next = _all.Select(s => Advance(s, now, moment)).ToList();
            if (_unsaved || !next.SequenceEqual(_all))
            {
                if (!Commit(next)) return null;
                changed = true;
            }
            due = now < _calmUntil || !moment.Allowed ? null : Claim(now, moment);
        }
        if (changed || due != null) Changed?.Invoke();
        return due;
    }

    private TaskSchedule Advance(TaskSchedule schedule, DateTimeOffset now, ScheduleMoment moment)
    {
        if (schedule.Paused) return schedule;
        // A clock that was wrong for a while must not hold a schedule back for years.
        if (schedule.HandledDay > DayOf(now).AddDays(1)) schedule = schedule with { HandledDay = DayOf(now) };
        if (schedule.HandledAt > now.AddDays(1)) schedule = schedule with { HandledAt = now };
        if (schedule.Since > now.AddDays(1)) schedule = schedule with { Since = now };
        var due = Due(schedule, now, moment.UserIsActive);
        if (schedule.Asking is { } asking && (due != null || schedule.CatchUpMinutes > 0 && now - asking.Due > TimeSpan.FromMinutes(schedule.CatchUpMinutes)))
            schedule = Change(schedule, asking.Id, r => r with { State = ScheduleRunState.Skipped, Ended = now, Problem = due != null ? NotAnswered : TooLate });
        if (due is not { } time) return schedule;
        schedule = schedule.Kind == ScheduleKind.Interval ? schedule with { HandledAt = time } : schedule with { HandledDay = DayOf(time) };
        var (state, problem) = !moment.Allowed ? (ScheduleRunState.Skipped, NotAllowed)
            : schedule.Active != null ? (ScheduleRunState.Skipped, StillRunning)
            : Decide(schedule, now - time);
        Log.Info($"Schedule {schedule.Id} is due late_minutes={(now - time).TotalMinutes:F0} decision={state}");
        return Add(schedule, new ScheduleRun(NewId(), time, state) { Problem = problem, Ended = state == ScheduleRunState.Skipped ? now : null });
    }

    private DueRun? Claim(DateTimeOffset now, ScheduleMoment moment)
    {
        // One after the other, so that a start does not begin everything at once.
        if (_all.Any(s => s.Runs.Any(r => r.State == ScheduleRunState.Starting))) return null;
        foreach (var (schedule, run) in _all.SelectMany(s => s.Runs.Where(r => r.State == ScheduleRunState.Queued).Select(r => (s, r))).OrderBy(p => p.r.Due))
        {
            if (!(schedule.IsMain ? moment.ChatIsFree : moment.HasRoom)) continue;
            // The old text must not run when the user may have changed it.
            if (ReadFile(schedule, force: true) is not { } text) continue;
            var claimed = run with { State = ScheduleRunState.Starting, Started = now };
            var current = Change(schedule with { Name = text.Name, Instructions = text.Text }, run.Id, _ => claimed);
            if (!Commit(_all.Select(s => s.Id == schedule.Id ? current : s).ToList())) return null;
            var request = claimed.Request(current);
            return new(current with { Name = request.Summary }, claimed, request.Message);
        }
        return null;
    }

    /// <summary>It is a task now.</summary>
    public void Began(string run, string task) => Update(run, (s, r) => Change(s, r.Id, _ => r with { State = ScheduleRunState.Running, Task = task }));

    /// <summary>The first end counts. True when the schedule was paused because of it.</summary>
    /// <param name="counts">False for a failure that says nothing about the task, such as that Skyreach was closed.</param>
    public bool End(string run, ScheduleRunState state, string problem = "", string result = "", bool counts = true, string? attention = null, bool waiting = false, WorkLog? work = null)
    {
        var paused = false;
        Update(run, (s, r) =>
        {
            s = Change(s, r.Id, _ => r with { State = state, Ended = Now, Problem = problem, Attention = attention, Waiting = waiting, Work = work, Result = result.Length > AgentReport.ResultLimit ? result[..AgentReport.ResultLimit] : result });
            if (state == ScheduleRunState.Completed) return s with { Failures = 0 };
            if (state != ScheduleRunState.Failed || !counts) return s;
            s = s with { Failures = s.Failures + 1 };
            if (s.Failures < FailuresToPause || s.Paused) return s;
            paused = true;
            Log.Warning($"Schedule {s.Id} is paused after {s.Failures} failures");
            return Pause(s, FailedTooOften);
        });
        return paused;
    }

    private void Update(string run, Func<TaskSchedule, ScheduleRun, TaskSchedule> change)
    {
        lock (_gate)
        {
            if (!Load()) return;
            var schedule = _all.FirstOrDefault(s => s.Runs.Any(r => r.Id == run && r.State is (ScheduleRunState.Starting or ScheduleRunState.Running)));
            if (schedule == null) return;
            var changed = change(schedule, schedule.Runs.First(r => r.Id == run));
            // It has happened, whether it can be saved or not. The next check tries again.
            Commit(_all.Select(s => s.Id == schedule.Id ? changed : s).ToList(), always: true);
        }
        Changed?.Invoke();
    }

    /// <summary>A task went to a new chat, because this one was long and had rested. The next runs go there too.</summary>
    internal void ChatMoved(string from, string to)
    {
        lock (_gate)
        {
            if (to.Length == 0 || !Load() || _all.All(s => s.Chat != from)) return;
            Commit(_all.Select(s => s.Chat == from ? s with { Chat = to } : s).ToList(), always: true);
        }
        Changed?.Invoke();
    }

    internal (TaskSchedule Schedule, ScheduleRun Run)? FindRun(string run)
    {
        foreach (var schedule in Known)
            if (schedule.Runs.FirstOrDefault(r => r.Id == run) is { } found) return (schedule, found);
        return null;
    }

    /// <summary>Late runs that the chat has not asked about yet.</summary>
    internal IReadOnlyList<(TaskSchedule Schedule, ScheduleRun Run)> Questions =>
        Known.SelectMany(s => s.Runs.Where(r => r is { State: ScheduleRunState.Asking, Asked: false }).Select(r => (s, r))).ToList();

    /// <summary>The chat has these: questions that it asked, and results.</summary>
    internal void Told(IReadOnlyCollection<string> runs)
    {
        lock (_gate)
        {
            if (!Load()) return;
            Commit(_all.Select(s => !s.Runs.Any(r => runs.Contains(r.Id)) ? s : s with
            {
                Runs = s.Runs.Select(r => !runs.Contains(r.Id) ? r : r.State == ScheduleRunState.Asking ? r with { Asked = true }
                    : r.Result.Length > KeptResult ? r with { Result = r.Result[..KeptResult] + "…" } : r).ToList()
            }).ToList(), always: true);
        }
    }

    // What the user decides. Each returns what went wrong, or null.

    /// <summary>Run it once now, also while it is paused, or the late run that the user was asked about.</summary>
    public string? RunNow(string id, ModelChoice? overrides = null) => Edit(id, s =>
        s.IsMain && overrides != null ? (null, "This schedule runs in the main chat and uses its model and thinking level.")
        : s.Active != null ? (null, StillRunning)
        : s.Asking is { } asking ? (Change(s, asking.Id, r => r with { State = ScheduleRunState.Queued, ByUser = true, Overrides = overrides }), null)
        : (Add(s, new ScheduleRun(NewId(), Now, ScheduleRunState.Queued) { ByUser = true, Overrides = overrides }), null));

    internal string? AssignQueuedRun(string schedule, string id, ModelChoice before, ModelChoice after) => Edit(schedule, s =>
        !s.IsMain && !s.IsAutomatic && s.Runs.FirstOrDefault(r => r.Id == id) is { State: ScheduleRunState.Queued } run &&
        (run.Overrides ?? new()) == before
            ? (Change(s, id, r => r with { Overrides = after }), null)
            : (null, Localization.Localizer.T("It has already started or ended.")));

    // A one-off edit must never rewrite the recurring schedule or a claimed run.
    internal string? EditQueuedRun(string schedule, QueuedRequest before, QueuedRequest after) => Edit(schedule, s =>
        s.Runs.FirstOrDefault(r => r.Id == before.Id) is { State: ScheduleRunState.Queued } run && run.Request(s) == before
            ? (Change(s, run.Id, r => r with { EditedRequest = after }), null)
            : (null, Localization.Localizer.T("The queue changed. Reopen the editor to see the current request.")));

    /// <summary>Drop a late run that waits for an answer, or one that has not been sent yet.</summary>
    public string? Skip(string id) => Edit(id, s => s.Runs.LastOrDefault(r => r.State is ScheduleRunState.Asking or ScheduleRunState.Queued) is { } waiting
        ? (Change(s, waiting.Id, r => r with { State = ScheduleRunState.Skipped, Ended = Now, Problem = ByTheUser }), null) : (null, "No run of this schedule waits."));

    public string? SetPaused(string id, bool paused) => Edit(id, s => (paused == s.Paused ? s : paused ? Pause(s, "") : Resume(s), null));

    private TaskSchedule Pause(TaskSchedule schedule, string because) => schedule with
    {
        Paused = true, PausedBecause = because,
        Runs = schedule.Runs.Select(r => r.State is ScheduleRunState.Asking or ScheduleRunState.Queued ? r with { State = ScheduleRunState.Skipped, Ended = Now, Problem = WasPaused } : r).ToList()
    };

    /// <summary>What was due while it was paused is not made up for.</summary>
    private TaskSchedule Resume(TaskSchedule schedule) => Fresh(schedule with { Paused = false, PausedBecause = "", Failures = 0 });

    /// <summary>It counts from now on. One that runs after the start begins with the next day.</summary>
    private TaskSchedule Fresh(TaskSchedule schedule) => schedule with { Since = Now, HandledAt = null, HandledDay = schedule.Kind == ScheduleKind.AfterStart ? DayOf(Now) : null };

    /// <summary>The file moves to the folder "deleted", because the user may have written it.</summary>
    public string? Delete(string id)
    {
        lock (_gate)
        {
            if (!Load()) return Unreadable;
            if (_all.FirstOrDefault(s => s.Id == id) is not { } schedule) return Unknown;
            if (!Commit(_all.Where(s => s.Id != id).ToList())) return NotSaved;
            _read.Remove(id);
            try
            {
                if (File.Exists(PathOf(schedule)))
                {
                    var bin = Directory.CreateDirectory(Path.Combine(Folder, "deleted")).FullName;
                    File.Move(PathOf(schedule), Path.Combine(bin, schedule.File), overwrite: true);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log.Warning($"Could not move {schedule.File} ({error.GetType().Name})."); }
            Log.Info($"Schedule {id} deleted");
        }
        Changed?.Invoke();
        return null;
    }

    /// <summary>Create a schedule, or change one with a known ID. Its runs and state stay as they are now.</summary>
    /// <param name="text">What it should do. Null leaves the file alone.</param>
    /// <param name="basedOn">The text that was edited. When the file says something else by now, nothing is changed.</param>
    public string? Save(TaskSchedule schedule, string? text, out TaskSchedule saved, string? basedOn = null)
    {
        lock (_gate)
        {
            saved = schedule;
            if (!Load()) return Unreadable;
            ReadFiles();
            var old = _all.FirstOrDefault(s => s.Id == schedule.Id);
            if (old == null && _all.Count >= Most) return $"There are {Most} schedules already. Delete one first.";
            if (old == null) schedule = Fresh(schedule with { Id = NewId(), File = NewFile(schedule.Name), Runs = [], Instructions = "" });
            else
            {
                if (ReadFile(old, force: true) is not { } current)
                    return $"Skyreach could not read {old.File}. Check whether another program has it open.";
                old = old with { Name = current.Name, Instructions = current.Text };
                if (basedOn != null && text != null && current.Text != basedOn) return ChangedMeanwhile;
                text ??= current.Text;
                schedule = schedule with
                {
                    File = old.File, Runs = old.Runs, Failures = old.Failures, Since = old.Since, HandledDay = old.HandledDay, HandledAt = old.HandledAt, Paused = old.Paused, PausedBecause = old.PausedBecause
                };
                if (!schedule.SameTimes(old))
                {
                    schedule = Fresh(schedule);
                    // The question was about the old times.
                    if (schedule.Asking is { } asking) schedule = Change(schedule, asking.Id, r => r with { State = ScheduleRunState.Skipped, Ended = Now, Problem = NotAnswered });
                }
            }
            schedule = schedule with { Name = OneLine(schedule.Name), Instructions = Normal(text ?? "") };
            var before = old == null ? null : Render(old.Name, old.Instructions);
            var after = Render(schedule.Name, schedule.Instructions);
            if (before != after && !Write(PathOf(schedule), after)) return NotSaved;
            if (!Commit(old == null ? [.. _all, schedule] : _all.Select(s => s.Id == schedule.Id ? schedule : s).ToList()))
            {
                // Both belong together.
                if (before != null) Write(PathOf(schedule), before);
                else try { File.Delete(PathOf(schedule)); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                return NotSaved;
            }
            Remember(schedule);
            saved = schedule;
            Log.Info($"Schedule {schedule.Id} saved kind={schedule.Kind} new={old == null} late={schedule.Late} grace_minutes={schedule.GraceMinutes}");
        }
        Changed?.Invoke();
        return null;
    }
    public const string ChangedMeanwhile = "The file was changed meanwhile, so nothing was saved. Copy your text, cancel, and edit the new version.";

    private string? Edit(string id, Func<TaskSchedule, (TaskSchedule? Changed, string? Problem)> change)
    {
        lock (_gate)
        {
            if (!Load()) return Unreadable;
            if (_all.FirstOrDefault(s => s.Id == id) is not { } schedule) return Unknown;
            var (changed, problem) = change(schedule);
            if (changed == null) return problem;
            if (!Commit(_all.Select(s => s.Id == id ? changed : s).ToList())) return NotSaved;
        }
        Changed?.Invoke();
        return null;
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..8];

    private static TaskSchedule Change(TaskSchedule schedule, string run, Func<ScheduleRun, ScheduleRun> change) =>
        schedule with { Runs = schedule.Runs.Select(r => r.Id == run ? change(r) : r).ToList() };

    private static TaskSchedule Add(TaskSchedule schedule, ScheduleRun run)
    {
        var runs = schedule.Runs.ToList();
        // A long run makes a short interval skip many times. One line is enough for that.
        if (run.State == ScheduleRunState.Skipped && runs.LastOrDefault() is { State: ScheduleRunState.Skipped } last && last.Problem == run.Problem)
        {
            runs.Remove(last);
            run = run with { Count = last.Count + 1 };
        }
        runs.Add(run);
        while (runs.Count > KeptRuns && runs.FindIndex(r => !r.IsActive && r.State != ScheduleRunState.Asking) is >= 0 and var oldest) runs.RemoveAt(oldest);
        return schedule with { Runs = runs };
    }

    // schedules.json

    private bool Load()
    {
        if (_loaded) return true;
        try
        {
            if (File.Exists(_path))
                _all = (JsonSerializer.Deserialize<Saved>(File.ReadAllText(_path), Json)?.Schedules ?? throw new JsonException())
                    // Never a file elsewhere, whatever the JSON says.
                    .Select(s => s with { File = Path.GetFileName(s.File) is { Length: > 0 } name ? name : s.Id + ".md" }).ToList();
            (_loaded, Failed) = (true, false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            if (!Failed) Log.Warning($"Could not read schedules.json ({error.GetType().Name}).");
            Failed = true;
        }
        return _loaded;
    }

    /// <summary>Nothing changes when it cannot be saved, unless it has happened already.</summary>
    private bool Commit(List<TaskSchedule> all, bool always = false)
    {
        var written = all.Count == 0 && !File.Exists(_path) || Write(_path, JsonSerializer.Serialize(new Saved(1, all), Json));
        if (written || always) _all = all;
        _unsaved = !written && (always || _unsaved);
        return written;
    }

    private static bool Write(string path, string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
                // A claim has to survive a power failure too.
                stream.Flush(flushToDisk: true);
            }
            File.Move(path + ".tmp", path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not save {Path.GetFileName(path)} ({error.GetType().Name}).");
            return false;
        }
    }

    // The Markdown files

    private static string Normal(string text) => text.ReplaceLineEndings("\n").Trim();
    private static string OneLine(string name) => name.ReplaceLineEndings(" ").Trim().TrimStart('#').Trim();
    private static string Render(string name, string text) => $"# {name}\n\n{text}\n";

    /// <summary>The first heading is the name. Everything below it is sent as it is.</summary>
    internal static (string Name, string Text) Parse(string file, string name)
    {
        var text = Normal(file.TrimStart('\uFEFF'));
        if (!text.StartsWith("# ", StringComparison.Ordinal)) return (name, text);
        var end = text.IndexOf('\n');
        var heading = OneLine(end < 0 ? text : text[..end]);
        return (heading.Length == 0 ? name : heading.Length > NameLimit ? heading[..NameLimit] : heading, end < 0 ? "" : text[end..].Trim());
    }

    private void Remember(TaskSchedule schedule)
    {
        var file = new FileInfo(PathOf(schedule));
        if (file.Exists) _read[schedule.Id] = (file.LastWriteTimeUtc, file.Length);
    }

    /// <summary>Null when the file is there and cannot be read now. One that is gone is written again.</summary>
    private (string Name, string Text)? ReadFile(TaskSchedule schedule, bool force)
    {
        try
        {
            var file = new FileInfo(PathOf(schedule));
            if (!file.Exists)
            {
                if (!Write(file.FullName, Render(schedule.Name, schedule.Instructions))) return null;
                Remember(schedule);
                return (schedule.Name, schedule.Instructions);
            }
            var state = (file.LastWriteTimeUtc, file.Length);
            if (!force && _read.TryGetValue(schedule.Id, out var known) && known == state) return (schedule.Name, schedule.Instructions);
            using var reader = new StreamReader(new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            var read = Parse(reader.ReadToEnd(), schedule.Name);
            _read[schedule.Id] = state;
            return read;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not read {schedule.File} ({error.GetType().Name}).");
            return null;
        }
    }

    /// <summary>Take over what the user edited. True when something is different.</summary>
    private bool ReadFiles()
    {
        var next = _all.Select(s => ReadFile(s, force: false) is { } text && (text.Name != s.Name || text.Text != s.Instructions) ? s with { Name = text.Name, Instructions = text.Text } : s).ToList();
        if (next.SequenceEqual(_all)) return false;
        Commit(next, always: true);
        return true;
    }

    /// <summary>A file name that tells the user what is in it. It stays when the schedule is renamed.</summary>
    private string NewFile(string name)
    {
        var letters = string.Concat(OneLine(name).Select(c => char.IsLetterOrDigit(c) ? c : '-'));
        var slug = string.Join('-', letters.Split('-', StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        if (slug.Length > 50) slug = slug[..(char.IsHighSurrogate(slug[49]) ? 49 : 50)].TrimEnd('-');
        // Windows keeps names such as CON for itself.
        if (slug.Length == 0 || slug is "con" or "prn" or "aux" or "nul" || slug.Length == 4 && slug[..3] is ("com" or "lpt")) slug = ("task-" + slug).TrimEnd('-');
        for (var i = 1; ; i++)
            if ((i == 1 ? slug : $"{slug}-{i}") + ".md" is var file && !File.Exists(Path.Combine(Folder, file)) && _all.All(s => !s.File.Equals(file, StringComparison.OrdinalIgnoreCase))) return file;
    }
}

using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>The real time in a zone where it is about 4 pm. A limit that “resets 3pm” is then always too far away to wait for.</summary>
internal sealed class AfternoonClock : TimeProvider
{
    public override TimeZoneInfo LocalTimeZone { get; } = Zone(DateTime.UtcNow);
    private static TimeZoneInfo Zone(DateTime now)
    {
        var ahead = 16 * 60 - (int)now.TimeOfDay.TotalMinutes;
        return TimeZoneInfo.CreateCustomTimeZone("Afternoon", TimeSpan.FromMinutes(ahead < -12 * 60 ? ahead + 24 * 60 : ahead > 12 * 60 ? ahead - 24 * 60 : ahead), "Afternoon", "Afternoon");
    }
}

/// <summary>A clock that a test sets, in a time zone of its own.</summary>
internal sealed class TestClock(DateTimeOffset now, TimeZoneInfo? zone = null) : TimeProvider
{
    public DateTimeOffset Now = now.ToUniversalTime();
    public override DateTimeOffset GetUtcNow() => Now;
    public override TimeZoneInfo LocalTimeZone { get; } = zone ?? TimeZoneInfo.Utc;
}

public sealed class TaskSchedulesTests : IDisposable
{
    // A Monday.
    private static readonly DateTimeOffset Monday = new(2026, 3, 2, 8, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-schedules-");
    private readonly TestClock _clock = new(Monday);
    private TaskSchedules _schedules;

    public TaskSchedulesTests() => _schedules = Restart();
    public void Dispose() => _root.Delete(recursive: true);

    private TaskSchedules Restart(Func<string, string?>? taskOf = null, TestClock? clock = null)
    {
        _schedules = new TaskSchedules(_root.FullName, clock ?? _clock);
        _schedules.Start(taskOf ?? (_ => null));
        return _schedules;
    }

    private static TaskSchedule Daily(int hour = 9, LatePolicy late = LatePolicy.Ask, int grace = 30, int catchUp = 0) =>
        new() { Name = "Review", Kind = ScheduleKind.Daily, Time = new(hour, 0), Project = @"C:\Sample", App = "codex", GraceMinutes = grace, Late = late, CatchUpMinutes = catchUp };

    private string Add(TaskSchedule schedule, string text = "Do it")
    {
        Assert.Null(_schedules.Save(schedule, text, out var saved));
        return saved.Id;
    }

    /// <summary>As the overlay does it: a check every few seconds. The time before is a gap, such as sleep.</summary>
    private DueRun? After(TimeSpan time, bool active = true, bool allowed = true, bool room = true, bool free = true)
    {
        _clock.Now += time;
        return Look(active, allowed, room, free);
    }

    private DueRun? Look(bool active = true, bool allowed = true, bool room = true, bool free = true)
    {
        for (var i = 0; i < 5; i++, _clock.Now += TimeSpan.FromSeconds(5))
            if (_schedules.Check(new(active, allowed, room, free)) is { } due) return due;
        return null;
    }

    private DueRun? At(int day, int hour, int minute = 0, bool active = true)
    {
        _clock.Now = Monday.Date.AddDays(day).AddHours(hour).AddMinutes(minute) is var time ? new DateTimeOffset(time, TimeSpan.Zero) : default;
        return Look(active);
    }

    private ScheduleRun Last(string id) => _schedules.Find(id)!.Runs[^1];

    [Fact]
    public void ARunStartsAtItsTimeOnceAndIsOnTheDiskBefore()
    {
        var id = Add(Daily());
        Assert.Null(At(0, 8, 59));
        var due = At(0, 9)!;
        Assert.Equal(("Do it", id, ScheduleRunState.Starting), (due.Message, due.Schedule.Id, due.Run.State));
        Assert.Contains(due.Run.Id, File.ReadAllText(Path.Combine(_root.FullName, "schedules.json")));
        Assert.True(_schedules.IsStarting);
        Assert.Null(Look());
        _schedules.Began(due.Run.Id, "t1");
        _schedules.End(due.Run.Id, ScheduleRunState.Completed, "", "Fine");
        Assert.Null(At(0, 23));
        Assert.Equal((ScheduleRunState.Completed, "Fine", "t1"), (Last(id).State, Last(id).Result, Last(id).Task));
        Assert.NotNull(At(1, 9));
    }

    [Theory]
    [InlineData(LatePolicy.Run, 20, 0, ScheduleRunState.Starting)]
    [InlineData(LatePolicy.Skip, 20, 0, ScheduleRunState.Starting)] // Within the grace time, the policy does not matter.
    [InlineData(LatePolicy.Run, 480, 0, ScheduleRunState.Starting)]
    [InlineData(LatePolicy.Ask, 480, 0, ScheduleRunState.Asking)]
    [InlineData(LatePolicy.Skip, 480, 0, ScheduleRunState.Skipped)]
    [InlineData(LatePolicy.Run, 480, 240, ScheduleRunState.Skipped)] // Past the horizon.
    [InlineData(LatePolicy.Ask, 480, 240, ScheduleRunState.Skipped)]
    [InlineData(LatePolicy.Ask, 480, 600, ScheduleRunState.Asking)]
    public void ALateRunFollowsItsPolicyAfterAStartAndAfterSleep(LatePolicy late, int minutes, int catchUp, ScheduleRunState state)
    {
        foreach (var restarts in new[] { true, false })
        {
            var id = Add(Daily(late: late, catchUp: catchUp));
            _clock.Now = Monday.AddHours(1).AddMinutes(minutes);
            if (restarts) Restart();
            var due = Look();
            Assert.Equal(state == ScheduleRunState.Starting, due != null);
            Assert.Equal(state, Last(id).State);
            if (state == ScheduleRunState.Skipped) Assert.Equal(TaskSchedules.TooLate, Last(id).Problem);
            Assert.Null(_schedules.Delete(id));
            _clock.Now = Monday;
            Restart();
        }
    }

    [Fact]
    public void AfterAStartAndAfterSleepItWaitsAMomentForTheNetwork()
    {
        Add(Daily(late: LatePolicy.Run));
        _clock.Now = Monday.AddHours(3);
        Assert.Null(_schedules.Check(new(true)));
        _clock.Now += TaskSchedules.Calm - TimeSpan.FromSeconds(1);
        Assert.Null(_schedules.Check(new(true)));
        _clock.Now += TimeSpan.FromSeconds(1);
        var due = _schedules.Check(new(true))!;
        _schedules.End(due.Run.Id, ScheduleRunState.Completed);
        _clock.Now = Monday.AddDays(1).AddHours(5);
        Restart();
        Assert.Null(_schedules.Check(new(true)));
        _clock.Now += TaskSchedules.Calm;
        Assert.NotNull(_schedules.Check(new(true)));
    }

    [Fact]
    public void SeveralMissedRunsAreMadeUpForOnce()
    {
        var id = Add(Daily(late: LatePolicy.Run));
        var due = At(4, 10)!;
        Assert.Equal(new DateTimeOffset(2026, 3, 6, 9, 0, 0, TimeSpan.Zero), due.Run.Due);
        _schedules.End(due.Run.Id, ScheduleRunState.Completed);
        Assert.Null(Look());
        Assert.Single(_schedules.Find(id)!.Runs);
    }

    [Fact]
    public void AnUnansweredQuestionEndsWithTheNextRunOrTheLimit()
    {
        var id = Add(Daily());
        Assert.Null(At(0, 15));
        Assert.Single(_schedules.Questions);
        _schedules.Told([Last(id).Id]);
        Assert.Empty(_schedules.Questions);
        // The question survives a restart, and is not asked again.
        Restart();
        Assert.Equal((ScheduleRunState.Asking, true), (Last(id).State, Last(id).Asked));
        Assert.NotNull(At(1, 9));
        Assert.Equal((ScheduleRunState.Skipped, TaskSchedules.NotAnswered), (_schedules.Find(id)!.Runs[0].State, _schedules.Find(id)!.Runs[0].Problem));

        var limited = Add(Daily(20, catchUp: 180));
        At(1, 21);
        Assert.Equal(ScheduleRunState.Asking, Last(limited).State);
        At(1, 23, 1);
        Assert.Equal((ScheduleRunState.Skipped, TaskSchedules.TooLate), (Last(limited).State, Last(limited).Problem));
    }

    [Fact]
    public void TheUserAnswersALateRun()
    {
        var id = Add(Daily());
        At(0, 15);
        Assert.Null(_schedules.RunNow(id));
        var due = Look()!;
        Assert.True(due.Run.ByUser);
        Assert.Equal(TaskSchedules.StillRunning, _schedules.RunNow(id));
        _schedules.End(due.Run.Id, ScheduleRunState.Completed);
        At(1, 15);
        Assert.Null(_schedules.Skip(id));
        Assert.Equal(TaskSchedules.ByTheUser, Last(id).Problem);
        Assert.NotNull(_schedules.Skip(id));
        Assert.Null(Look());
    }

    [Fact]
    public void ACrashBetweenTheClaimAndTheEndNeverSendsTwice()
    {
        var id = Add(Daily(late: LatePolicy.Run));
        At(0, 9);
        Restart();
        Assert.Equal((ScheduleRunState.Uncertain, TaskSchedules.ClosedBetween), (Last(id).State, Last(id).Problem));
        Assert.Null(Look());
        // It is known when its task is still there.
        var due = At(1, 9)!;
        _schedules.Began(due.Run.Id, "t1");
        Restart(run => run == due.Run.Id ? "t1" : null);
        Assert.Equal(ScheduleRunState.Running, Last(id).State);
        Assert.Equal(0, _schedules.Find(id)!.Failures);
    }

    [Fact]
    public void ARunThatWasNotSentYetSurvivesARestart()
    {
        var id = Add(Daily());
        _clock.Now = Monday.AddHours(1);
        Assert.Null(Look(room: false));
        Assert.Equal(ScheduleRunState.Queued, Last(id).State);
        Restart();
        Assert.Equal(id, Look()!.Schedule.Id);
        // One that is too late by then is judged again.
        _schedules.End(Last(id).Id, ScheduleRunState.Completed);
        _clock.Now = Monday.AddDays(1).AddHours(1);
        Assert.Null(Look(room: false));
        _clock.Now += TimeSpan.FromHours(5);
        Restart();
        Assert.Null(Look());
        Assert.Equal(ScheduleRunState.Asking, Last(id).State);
    }

    [Fact]
    public void NothingIsSentThatCouldNotBeSaved()
    {
        Add(Daily());
        _clock.Now = Monday.AddHours(1);
        using (new FileStream(Path.Combine(_root.FullName, "schedules.json"), FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.Null(Look());
        Assert.NotNull(Look());
    }

    [Fact]
    public void AnOverlapIsSkippedAndCountedInOneLine()
    {
        var id = Add(new() { Name = "Often", Kind = ScheduleKind.Interval, EveryMinutes = 15, GraceMinutes = 5, Late = LatePolicy.Skip, Project = "side" });
        var due = After(TimeSpan.FromMinutes(15))!;
        _schedules.Began(due.Run.Id, "t1");
        for (var i = 0; i < 3; i++) Assert.Null(After(TimeSpan.FromMinutes(15)));
        Assert.Equal((2, 3, TaskSchedules.StillRunning), (_schedules.Find(id)!.Runs.Count, Last(id).Count, Last(id).Problem));
        _schedules.End(due.Run.Id, ScheduleRunState.Completed);
        Assert.NotNull(After(TimeSpan.FromMinutes(15)));
    }

    [Fact]
    public void AnIntervalKeepsItsRhythmAndMakesUpForOneRunOnly()
    {
        var id = Add(new() { Name = "Often", Kind = ScheduleKind.Interval, EveryMinutes = 60, GraceMinutes = 10, Late = LatePolicy.Run, Project = "side" });
        Assert.Null(After(TimeSpan.FromMinutes(59)));
        var due = After(TimeSpan.FromMinutes(5 * 60 + 20))!;
        Assert.Equal(Monday.AddHours(6), due.Run.Due);
        _schedules.End(due.Run.Id, ScheduleRunState.Completed);
        Assert.Null(Look());
        Assert.Equal(Monday.AddHours(7), _schedules.Next(_schedules.Find(id)!));
    }

    [Fact]
    public void TasksStartOneAfterTheOther()
    {
        Add(Daily());
        Add(Daily() with { Name = "Second" });
        var first = At(0, 9)!;
        Assert.Null(Look());
        _schedules.Began(first.Run.Id, "t1");
        Assert.NotEqual(first.Schedule.Id, Look()!.Schedule.Id);
    }

    [Fact]
    public void EditingAQueuedOccurrenceLeavesTheScheduleUnchanged()
    {
        var id = Add(Daily());
        Assert.Null(_schedules.RunNow(id));
        var run = Last(id);
        var original = new QueuedRequest(run.Id, "Review", "Do it", null);
        var edited = original with { Message = "Only this time" };
        Assert.Null(_schedules.EditQueuedRun(id, original, edited));
        var choice = new ModelChoice("model", "high");
        Assert.Null(_schedules.AssignQueuedRun(id, run.Id, new(), choice));
        Restart();
        var due = Look()!;
        Assert.Equal((run.Id, "Only this time"), (due.Run.Id, due.Message));
        Assert.Equal(choice, due.Run.Overrides);
        Assert.NotNull(_schedules.AssignQueuedRun(id, run.Id, choice, new()));
        Assert.NotNull(_schedules.EditQueuedRun(id, edited, original));
        Assert.Equal("Do it", Assert.Single(_schedules.Known).Instructions);
    }

    [Fact]
    public void ARunInTheMainChatWaitsForItWithoutHoldingBackOthers()
    {
        var main = Add(Daily() with { Project = TaskSchedule.Main });
        var other = Add(Daily() with { Name = "Other" });
        _clock.Now = Monday.AddHours(1);
        var due = Look(free: false)!;
        Assert.Equal(other, due.Schedule.Id);
        _schedules.Began(due.Run.Id, "t1");
        Assert.Null(Look(free: false));
        Assert.Equal(main, Look(room: false)!.Schedule.Id);
    }

    [Theory]
    [InlineData(LeftOpen.FirstUse, false, false, true)]
    [InlineData(LeftOpen.Midnight, false, true, true)]
    [InlineData(LeftOpen.NextStart, false, false, false)]
    public void ARunAfterTheStartCrossesMidnightAsChosen(LeftOpen open, bool today, bool idle, bool used)
    {
        var id = Add(new() { Name = "Morning", Kind = ScheduleKind.AfterStart, LeftOpen = open, Project = "side" });
        // The day it was made does not count.
        Assert.Equal(today, Look() != null);
        Assert.Null(At(0, 23, 58));
        var due = At(1, 0, 0, active: false);
        Assert.Equal(idle, due != null);
        due ??= At(1, 7);
        Assert.Equal(used, due != null);
        if (due != null) _schedules.End(due.Run.Id, ScheduleRunState.Completed);
        // A second start on a day changes nothing, and the first one on another day runs it, also when nobody is there.
        if (due != null)
        {
            Restart();
            Assert.Null(Look());
        }
        _clock.Now = Monday.AddDays(2);
        Restart();
        Assert.Equal(id, Look(active: false)!.Schedule.Id);
    }

    [Fact]
    public void WeeklyRunsOnlyOnItsDays()
    {
        var id = Add(Daily() with { Kind = ScheduleKind.Weekly, Days = [DayOfWeek.Wednesday, DayOfWeek.Friday] });
        Assert.Equal(Monday.AddDays(2).AddHours(1), _schedules.Next(_schedules.Find(id)!));
        Assert.Null(At(0, 9));
        Assert.Null(At(1, 9));
        _schedules.End(At(2, 9)!.Run.Id, ScheduleRunState.Completed);
        Assert.Null(At(3, 9));
        Assert.NotNull(At(4, 9));
    }

    [Fact]
    public void ClockChangesNeitherLoseNorRepeatARun()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        // 02:30 does not exist on 29 March 2026 and comes twice on 25 October.
        foreach (var (start, expected) in new[] { (new DateTimeOffset(2026, 3, 28, 12, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 3, 29, 1, 30, 0, TimeSpan.Zero)),
            (new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero)) })
        {
            var clock = new TestClock(start, berlin);
            Restart(clock: clock);
            var id = Add(Daily() with { Time = new(2, 30) });
            Assert.Equal(expected, _schedules.Next(_schedules.Find(id)!));
            var runs = new List<DateTimeOffset>();
            for (; clock.Now < start.AddHours(20); clock.Now += TimeSpan.FromSeconds(30))
                if (_schedules.Check(new(true)) is { } due)
                {
                    runs.Add(due.Run.Due);
                    _schedules.End(due.Run.Id, ScheduleRunState.Completed);
                }
            Assert.Equal([expected], runs);
            _schedules.Delete(id);
        }
    }

    [Fact]
    public void AClockThatWasFarAheadDoesNotHoldItBack()
    {
        var id = Add(Daily(late: LatePolicy.Run));
        _clock.Now = Monday.AddYears(3).AddHours(2);
        _schedules.End(Look()!.Run.Id, ScheduleRunState.Completed);
        At(0, 10);
        Assert.NotNull(At(1, 9));
        Assert.NotNull(_schedules.Find(id));
    }

    [Fact]
    public void WhatWasDueDuringAPauseOrBeforeANewTimeIsNotMadeUpFor()
    {
        var id = Add(Daily(late: LatePolicy.Run));
        _schedules.SetPaused(id, true);
        Assert.Null(_schedules.Next(_schedules.Find(id)!));
        Assert.Null(At(1, 10));
        _schedules.SetPaused(id, false);
        Assert.Null(Look());
        Assert.Empty(_schedules.Find(id)!.Runs);
        // Moved to a time that has passed today.
        Assert.Null(_schedules.Save(_schedules.Find(id)! with { Time = new(8, 0) }, null, out _));
        Assert.Null(Look());
        // A paused one still runs when the user says so.
        _schedules.SetPaused(id, true);
        Assert.Null(_schedules.RunNow(id));
        Assert.NotNull(Look());
    }

    [Fact]
    public void ThreeFailuresInARowPauseIt()
    {
        var id = Add(Daily());
        bool Fail(int day, bool counts = true) => _schedules.End(At(day, 9)!.Run.Id, ScheduleRunState.Failed, "No", counts: counts);
        Assert.False(Fail(0) || Fail(1));
        _schedules.End(At(2, 9)!.Run.Id, ScheduleRunState.Completed);
        Assert.False(Fail(3) || Fail(4) || Fail(5, counts: false));
        Assert.True(Fail(6));
        Assert.Equal((true, TaskSchedules.FailedTooOften), (_schedules.Find(id)!.Paused, _schedules.Find(id)!.PausedBecause));
        Assert.Null(At(7, 9));
        _schedules.SetPaused(id, false);
        Assert.Equal((0, ""), (_schedules.Find(id)!.Failures, _schedules.Find(id)!.PausedBecause));
        Assert.NotNull(At(8, 9));
    }

    [Fact]
    public void NothingStartsWhileTasksAreTurnedOff()
    {
        var id = Add(Daily());
        _clock.Now = Monday.AddHours(1);
        Assert.Null(Look(allowed: false));
        Assert.Equal((ScheduleRunState.Skipped, TaskSchedules.NotAllowed), (Last(id).State, Last(id).Problem));
        Assert.Null(Look());
    }

    [Fact]
    public void TheMarkdownFileIsWhatRuns()
    {
        var id = Add(Daily() with { Name = "每天审查 PR: a/b" }, "Old text");
        var path = _schedules.PathOf(_schedules.Find(id)!);
        Assert.Equal("每天审查-pr-a-b.md", Path.GetFileName(path));
        Assert.Equal("# 每天审查 PR: a/b\n\nOld text\n", File.ReadAllText(path));
        // An editor of the user, with its own line endings. A heading further down belongs to the text.
        File.WriteAllText(path, "# New name\r\n\r\nNew text\r\n## Part\r\n", new System.Text.UTF8Encoding(true));
        var due = At(0, 9)!;
        Assert.Equal(("New text\n## Part", "New name"), (due.Message, due.Schedule.Name));
        _schedules.End(due.Run.Id, ScheduleRunState.Completed);
        // Without a heading, the name stays.
        File.WriteAllText(path, "Only text");
        Assert.Equal(("New name", "Only text"), (_schedules.Find(id)!.Name, _schedules.Find(id)!.Instructions));
        // A new name in Skyreach leaves the file where it is.
        Assert.Null(_schedules.Save(_schedules.Find(id)! with { Name = "Third" }, null, out var saved));
        Assert.Equal(path, _schedules.PathOf(saved));
        Assert.StartsWith("# Third\n\nOnly text", File.ReadAllText(path));
        // One that is gone comes back.
        File.Delete(path);
        Assert.Equal("Only text", At(1, 9)!.Message);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void AFileThatIsOpenElsewhereDelaysTheRunInsteadOfUsingOldText()
    {
        var id = Add(Daily());
        using (new FileStream(_schedules.PathOf(_schedules.Find(id)!), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(At(0, 9));
            Assert.Equal(ScheduleRunState.Queued, Last(id).State);
        }
        Assert.NotNull(Look());
    }

    [Fact]
    public void AnEditInSkyreachDoesNotOverwriteANewerFile()
    {
        var id = Add(Daily());
        var before = _schedules.Find(id)!;
        var path = _schedules.PathOf(before);
        File.WriteAllText(path, "# Review\n\nEdited elsewhere");
        Assert.Equal(TaskSchedules.ChangedMeanwhile, _schedules.Save(before, "Edited here", out _, basedOn: "Do it"));
        Assert.Contains("Edited elsewhere", File.ReadAllText(path));
        Assert.Null(_schedules.Save(before, "Edited here", out _, basedOn: "Edited elsewhere"));
        Assert.Equal("Edited here", _schedules.Find(id)!.Instructions);
    }

    [Fact]
    public void DeletingKeepsTheTextAndNamesNeverCollide()
    {
        var (first, second) = (Add(Daily(), "One"), Add(Daily(), "Two"));
        Assert.Equal(["review.md", "review-2.md"], _schedules.All.Select(s => s.File));
        Assert.Null(_schedules.Delete(first));
        Assert.Equal("# Review\n\nOne\n", File.ReadAllText(Path.Combine(_schedules.Folder, "deleted", "review.md")));
        Assert.Equal(second, Assert.Single(_schedules.All).Id);
        Assert.Equal(TaskSchedules.Unknown, _schedules.Delete(first));
        foreach (var name in new[] { "CON", @"..\..\x", "///" })
        {
            var file = _schedules.Find(Add(Daily() with { Name = name }))!.File;
            Assert.Equal(file, Path.GetFileName(file));
            Assert.NotEqual("con.md", file);
        }
    }

    [Fact]
    public void ADamagedFileIsLeftAloneAndNothingRuns()
    {
        Add(Daily());
        var path = Path.Combine(_root.FullName, "schedules.json");
        var good = File.ReadAllText(path);
        File.WriteAllText(path, "{ broken");
        Restart();
        Assert.Null(At(0, 9));
        Assert.True(_schedules.Failed);
        Assert.Equal(TaskSchedules.Unreadable, _schedules.Save(Daily(), "New", out _));
        Assert.Equal("{ broken", File.ReadAllText(path));
        // It goes on as soon as the file is right again, and a path in it cannot lead elsewhere.
        File.WriteAllText(path, good.Replace("review.md", "../../review.md"));
        Assert.Equal("review.md", Assert.Single(_schedules.All).File);
        Assert.NotNull(Look());
    }

    [Fact]
    public void TheHistoryStaysShortAndResultsAreCutOnceTheChatHasThem()
    {
        var id = Add(Daily());
        for (var day = 0; day < 40; day++)
        {
            var due = At(day, 9)!;
            _schedules.End(due.Run.Id, ScheduleRunState.Completed, "", new string('x', 3000));
            if (day == 39) Assert.Equal(3000, Last(id).Result.Length);
            _schedules.Told([due.Run.Id]);
        }
        Assert.Equal(30, _schedules.Find(id)!.Runs.Count);
        Assert.Equal(601, Last(id).Result.Length);
    }
}

using System.Collections.Concurrent;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;

namespace Skyreach.Tests;

[Collection("Language")]
public sealed class QuotaResumeTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private static readonly TimeZoneInfo Singapore = TimeZoneInfo.CreateCustomTimeZone("SGT", TimeSpan.FromHours(8), "SGT", "SGT");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-quota-");
    private readonly string _project;
    private readonly string _state;

    public QuotaResumeTests()
    {
        _project = _root.CreateSubdirectory("repo").FullName;
        _state = _root.CreateSubdirectory("state").FullName;
    }

    public void Dispose() => _root.Delete(recursive: true);

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    private static Task<ToolResult> Call(AgentTasks tasks, string tool, object args, bool maySend = true) => tasks.CallAsync(tool, Json(args), maySend, default);
    private static string Id(ToolResult result) => JsonSerializer.Deserialize<JsonElement>(result.Text[(result.Text.LastIndexOf('\n') + 1)..]).Str("id");

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var until = DateTime.UtcNow + Timeout; !condition(); await Task.Delay(15))
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for condition.");
    }

    // ------------------------------------------------------------------
    // 1. Reset time parsing & UsageLimits resolution

    [Fact]
    public void ParsesClaudeCodexAntigravityAndRelativeResetMessages()
    {
        // 2026-12-25 18:54:00 +08:00 (10:54:00 UTC)
        var now = new DateTimeOffset(2026, 12, 25, 18, 54, 0, TimeSpan.FromHours(8));

        // Claude Code: explicit IANA timezone (Asia/Singapore = UTC+8)
        var claude = LimitReset.TryParseResetTime("You've hit your 5-hour limit · resets 7:20pm (Asia/Singapore)", now, TimeZoneInfo.Utc);
        Assert.Equal(new DateTime(2026, 12, 25, 11, 20, 0, DateTimeKind.Utc), claude);

        // Claude Code: rolls over past midnight to next day
        var claudeMidnight = LimitReset.TryParseResetTime("You've hit your 5-hour limit · resets 12:10am (Asia/Singapore)", now, TimeZoneInfo.Utc);
        Assert.Equal(new DateTime(2026, 12, 25, 16, 10, 0, DateTimeKind.Utc), claudeMidnight);

        // Codex: local clock without timezone -> uses localZone (Singapore UTC+8), next day 01:01 SGT = 17:01 UTC
        var codex = LimitReset.TryParseResetTime("You’ve hit your usage limit. Upgrade to Pro (https://chatgpt.com/explore/pro) or try again at 1:01 AM.", now, Singapore);
        Assert.Equal(new DateTime(2026, 12, 25, 17, 1, 0, DateTimeKind.Utc), codex);

        // Antigravity: resets at 3pm -> next day 15:00 SGT = 07:00 UTC
        var agy = LimitReset.TryParseResetTime("RESOURCE_EXHAUSTED (code 429): Your quota resets at 3pm.", now, Singapore);
        Assert.Equal(new DateTime(2026, 12, 26, 7, 0, 0, DateTimeKind.Utc), agy);

        // Relative duration
        var relative = LimitReset.TryParseResetTime("Rate limit exceeded. Try again in 1 hour 30 minutes.", now, Singapore);
        Assert.Equal(now.UtcDateTime.AddMinutes(90), relative);

        var compact = LimitReset.TryParseResetTime("Your quota will reset after 2h 15m 30s", now, Singapore);
        Assert.Equal(now.UtcDateTime + new TimeSpan(2, 15, 30), compact);

        // ISO-8601
        var iso = LimitReset.TryParseResetTime("Quota resets at 2026-12-25T14:30:00Z", now, Singapore);
        Assert.Equal(new DateTime(2026, 12, 25, 14, 30, 0, DateTimeKind.Utc), iso);

        // Explicit month + day + clock + tz
        var monthDay = LimitReset.TryParseResetTime("You've hit your limit · resets Dec 26 at 3:00pm (Asia/Singapore)", now, TimeZoneInfo.Utc);
        Assert.Equal(new DateTime(2026, 12, 26, 7, 0, 0, DateTimeKind.Utc), monthDay);

        // Weekday (2026-12-25 is Friday -> Mon is Dec 28)
        var weekday = LimitReset.TryParseResetTime("You've hit your weekly limit · resets Mon", now, Singapore);
        Assert.Equal(new DateTime(2026, 12, 27, 16, 0, 0, DateTimeKind.Utc), weekday);

        // Clock boundary grace: at 19:20:45 SGT, "resets 7:20pm (Asia/Singapore)" means right now (not tomorrow!)
        var rightAfter = new DateTimeOffset(2026, 12, 25, 19, 20, 45, TimeSpan.FromHours(8));
        var boundary = LimitReset.TryParseResetTime("You've hit your 5-hour limit · resets 7:20pm (Asia/Singapore)", rightAfter, TimeZoneInfo.Utc);
        Assert.Equal(rightAfter.UtcDateTime, boundary);

        // Unknown timezone -> null (never guess wrong zone)
        Assert.Null(LimitReset.TryParseResetTime("resets 3pm (Mars/Olympus)", now, Singapore));
        // No reset time -> null
        Assert.Null(LimitReset.TryParseResetTime("You have reached your usage limit.", now, Singapore));
    }

    [Fact]
    public void PlanCombinesUsageLimitsAddsTwoMinuteBufferAndEnforcesGuards()
    {
        var now = new DateTimeOffset(2026, 12, 25, 18, 54, 0, TimeSpan.FromHours(8));

        // Message only: exact 2-minute safety buffer (7:20pm + 2m = 7:22pm SGT = 11:22 UTC)
        var parsed = LimitReset.Plan("You've hit your 5-hour limit · resets 7:20pm (Asia/Singapore)", null, null, 0, 0, now, Singapore);
        Assert.True(parsed.ShouldWait);
        Assert.False(parsed.IsPostResetRetry);
        Assert.Equal(new DateTime(2026, 12, 25, 11, 22, 0, DateTimeKind.Utc), parsed.ResumeAtUtc);

        // UsageLimits only (error has no timestamp): uses exhausted window + 2m safety buffer
        var fromLimits = LimitReset.Plan("You have reached your usage limit.",
            [new("", 300, 0.4, now.UtcDateTime.AddMinutes(40)), new("", 10080, 55, now.UtcDateTime.AddDays(4))],
            null, 0, 0, now, Singapore);
        Assert.True(fromLimits.ShouldWait);
        Assert.Equal(now.UtcDateTime.AddMinutes(42), fromLimits.ResumeAtUtc);

        // Both 5h and 7d exhausted -> takes the later (7d) reset -> exceeds 12h MaxWait -> skips auto-wait!
        var bothExhausted = LimitReset.Plan("You've hit your 5-hour limit · resets 7:20pm (Asia/Singapore)",
            [new("", 300, 0, now.UtcDateTime.AddMinutes(26)), new("", 10080, 0, now.UtcDateTime.AddDays(3))],
            null, 0, 0, now, Singapore);
        Assert.False(bothExhausted.ShouldWait);
        Assert.Equal("too_far", bothExhausted.SkipReason);

        // Scoped model group matching
        var scoped = LimitReset.Plan("You've hit your Opus limit",
            [new("", 300, 80, now.UtcDateTime.AddHours(2)), new("Opus", 10080, 0, now.UtcDateTime.AddHours(3))],
            "claude-opus", 0, 0, now, Singapore);
        Assert.True(scoped.ShouldWait);
        Assert.Equal(now.UtcDateTime.AddHours(3).AddMinutes(2), scoped.ResumeAtUtc);

        // Unknown reset on initial failure -> skip (never loop blindly)
        var unknown = LimitReset.Plan("You have reached your usage limit.", null, null, 0, 0, now, Singapore);
        Assert.False(unknown.ShouldWait);
        Assert.Equal("unknown_reset", unknown.SkipReason);

        // Weekly limit > 12h away -> skip
        var weekly = LimitReset.Plan("You've hit your weekly limit · resets Mon", null, null, 0, 0, now, Singapore);
        Assert.False(weekly.ShouldWait);
        Assert.Equal("too_far", weekly.SkipReason);

        // Post-reset retries: 3m -> 5m -> 5m -> cap!
        var retry1 = LimitReset.Plan("You've hit your usage limit.", null, null, resumeCount: 1, immediateLimitRetries: 0, now, Singapore);
        Assert.True(retry1.ShouldWait && retry1.IsPostResetRetry);
        Assert.Equal(now.UtcDateTime.AddMinutes(3), retry1.ResumeAtUtc);

        var retry2 = LimitReset.Plan("You've hit your usage limit.", null, null, resumeCount: 2, immediateLimitRetries: 1, now, Singapore);
        Assert.True(retry2.ShouldWait && retry2.IsPostResetRetry);
        Assert.Equal(now.UtcDateTime.AddMinutes(5), retry2.ResumeAtUtc);

        var retry3 = LimitReset.Plan("You've hit your usage limit.", null, null, resumeCount: 3, immediateLimitRetries: 2, now, Singapore);
        Assert.True(retry3.ShouldWait && retry3.IsPostResetRetry);
        Assert.Equal(now.UtcDateTime.AddMinutes(5), retry3.ResumeAtUtc);

        var capped = LimitReset.Plan("You've hit your usage limit.", null, null, resumeCount: 4, immediateLimitRetries: 3, now, Singapore);
        Assert.False(capped.ShouldWait);
        Assert.Equal("retry_limit", capped.SkipReason);

        // Post-reset attempt that explicitly hits a weekly limit (>12h) -> stops immediately, never retries 3m!
        var weeklyAfterReset = LimitReset.Plan("You've hit your weekly limit · resets Mon", null, null, resumeCount: 1, immediateLimitRetries: 0, now, Singapore);
        Assert.False(weeklyAfterReset.ShouldWait);
        Assert.Equal("too_far", weeklyAfterReset.SkipReason);
    }

    // ------------------------------------------------------------------
    // 2. End-to-end AgentTasks auto-resume harness

    private sealed class FakeAgent(string app, string name, string folder, string chatId = "chat-1") : IOtherAgent
    {
        public string App => app;
        public string Name => name;
        /// <summary>Without the note that Skyreach adds.</summary>
        public readonly ConcurrentQueue<string> ReceivedMessages = new();
        public ChatRest? Rest;
        public IReadOnlyList<ChatMessage> History = [];
        public readonly ConcurrentQueue<string> Chats = new();
        public Task<ChatRest?> RestAsync(OtherChat chat, CancellationToken token) => Task.FromResult(Rest);
        public readonly ConcurrentQueue<Func<CancellationToken, Task<RelayResult>>> Outcomes = new();
        public string? WrittenOnNext = "";
        public int Sends;
        /// <summary>How many of them are known to be in the chat. Their time counts from then on, which is a little after they are shown as working.</summary>
        public int Arrived;
        /// <summary>The chat is busy until this is done.</summary>
        public Task? Free;
        public Task<RelayResult>? Rejoined;
        /// <summary>What the running turn says about itself, such as that it waits for an approval.</summary>
        public Action<string>? Notes;
        public string? CannotStart(string f) => null;
        public Task<List<OtherChat>> ChatsAsync(CancellationToken token) => Task.FromResult<List<OtherChat>>([new(app, chatId, "Feature branch", folder, DateTime.UtcNow)]);
        public Task<IReadOnlyList<ChatMessage>> HistoryAsync(OtherChat chat, CancellationToken token) => Task.FromResult(History);
        public Task<AgentModels> ModelsAsync(CancellationToken token) => Task.FromResult(new AgentModels([], new Dictionary<string, AgentModel>(), []));
        public bool Busy(string id) => false;
        public bool CanSteer(string id) => false;
        public Task<ChatTurn?> LatestAsync(OtherChat chat, CancellationToken token) => Task.FromResult<ChatTurn?>(null);
        public IOtherRelay NewRelay() => new FakeRelay(this);

        private sealed class FakeRelay(FakeAgent owner) : IOtherRelay
        {
            public bool OwnsRunningTask { get; private set; }
            public bool RunsElsewhere => false;
            public bool CanSteer => false;
            public string Written { get; private set; } = "";
            public TokenUse? Tokens => new(100, 0, 50);
            public ModelRun? Run { get; set; }
            public event Action? RunsHere;
            public event Action<string>? Note;
            public event Action<string, string>? Placed;
            public event Action<Delivery>? Delivered;
            public event Action<ModelUse>? Used { add { } remove { } }

            public async Task<RelayResult> SendAsync(OtherChat chat, string task, string message, bool now, CancellationToken token)
            {
                Interlocked.Increment(ref owner.Sends);
                owner.Notes = note => Note?.Invoke(note);
                owner.ReceivedMessages.Enqueue(HandoverNote.Remove(message));
                owner.Chats.Enqueue(chat.Id);
                Written = owner.WrittenOnNext ?? "";
                OwnsRunningTask = true;
                RunsHere?.Invoke();
                if (owner.Free is { } free)
                {
                    Delivered?.Invoke(Delivery.Queued);
                    await free.WaitAsync(token);
                }
                try
                {
                    var outcome = owner.Outcomes.TryDequeue(out var next)
                        ? next(token) : Task.FromResult(new RelayResult(true, null, "Completed."));
                    // Pending turns are running. An immediate rejection never reached the chat,
                    // so advertising it as active would let the send settle before quota handling.
                    if (!outcome.IsCompleted || outcome.IsCompletedSuccessfully && outcome.Result.Sent)
                    {
                        Delivered?.Invoke(Delivery.Active);
                        Interlocked.Increment(ref owner.Arrived);
                    }
                    return await outcome;
                }
                finally { OwnsRunningTask = false; }
            }

            public Task<RelayResult> StartAsync(string folder, string title, string task, string message, CancellationToken token)
            {
                Placed?.Invoke("new-chat-1", "0");
                return SendAsync(new(owner.App, "new-chat-1", title, folder, DateTime.UtcNow), task, message, true, token);
            }

            public Task<RelayResult> RejoinAsync(OtherChat chat, string task, string place, bool ranHere, CancellationToken token)
            {
                if (owner.Rejoined is not { } rejoined) return Task.FromResult(new RelayResult(true, AgentTasks.ClosedEarly, ""));
                Delivered?.Invoke(Delivery.Active);
                return rejoined;
            }
            public Task<RelayResult> FollowAsync(OtherChat chat, string place, CancellationToken token) =>
                Task.FromResult(new RelayResult(false, AgentTasks.TurnGone, ""));
            public Task SteerAsync(string message, Action<Delivery> report, CancellationToken token) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class DummyCodex : ICodexAppServer
    {
        public event Action<string, JsonElement>? Notified { add { } remove { } }
        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token) => Task.FromResult(Json(new { data = Array.Empty<object>() }));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private AgentTasks CreateTasks(FakeAgent agent, TestClock clock, UsageLimits? limits = null)
    {
        var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new DummyCodex()), _state, clock, agent)
        {
            UsageLimits = limits
        };
        return tasks;
    }

    [Fact]
    public async Task AutoResumesAfterResetPlusTwoMinutesAndKeepsOneTaskEntry()
    {
        // 18:54:00 SGT -> limit resets at 7:20pm SGT -> auto-resume scheduled at 7:22pm SGT (11:22 UTC)
        var clock = new TestClock(new DateTimeOffset(2026, 12, 25, 18, 54, 0, TimeSpan.FromHours(8)), Singapore);
        var claude = new FakeAgent("claude", "Claude Code", _project) { WrittenOnNext = "Inspected files and started edits." };
        var failNow = new TaskCompletionSource<RelayResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishResumed = new TaskCompletionSource<RelayResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        claude.Outcomes.Enqueue(_ => failNow.Task);
        claude.Outcomes.Enqueue(_ => finishResumed.Task);

        await using var tasks = CreateTasks(claude, clock);
        var notices = new ConcurrentQueue<TaskNotice>();
        tasks.TaskNotice += n => notices.Enqueue(n);

        var send = await Call(tasks, AgentTools.Send, new { chat = "chat-1", message = "Implement auto-resume", when = "now", summary = "实现自动恢复" });
        Assert.False(send.Error, send.Text);
        var firstId = Id(send);

        // Mid-turn limit error (after send_task already settled)
        failNow.SetResult(new RelayResult(true, "You've hit your 5-hour limit · resets 7:20pm (Asia/Singapore)", ""));

        var expectedResume = new DateTime(2026, 12, 25, 11, 22, 0, DateTimeKind.Utc);
        await UntilAsync(() => tasks.Snapshot().SingleOrDefault()?.Stage == AgentTaskStage.WaitsForReset);

        // The main chat hears of the hold once, because it could move the task. The user gets the local notice.
        var held = tasks.NextReport()!;
        Assert.Equal("updates:held:" + firstId, held.Id);
        Assert.Null(held.Say);
        tasks.Reported(held.Id);
        Assert.Null(tasks.NextReport());
        var waiting = Assert.Single(tasks.Snapshot());
        Assert.Equal((firstId, AgentTaskStage.WaitsForReset, true, expectedResume), (waiting.Id, waiting.Stage, waiting.CanStop, waiting.ResumeAt));
        Assert.True(notices.TryDequeue(out var waitNotice));
        Assert.Equal((TaskNoticeKind.WaitingForReset, expectedResume, 0), (waitNotice.Kind, waitNotice.ResumeAt, waitNotice.Retry));

        // MCP task_status exposes waiting state, can_stop=true, and resume_at
        var status = (await Call(tasks, AgentTools.Status, new { })).Text;
        Assert.Contains("waiting for usage limit reset", status);
        Assert.Contains("\"can_stop\":true", status);
        Assert.Contains("\"resume_at\":", status);

        // Advance past 7:20pm reset, BEFORE +2m safety buffer -> MUST NOT resume yet!
        clock.Now = new DateTimeOffset(2026, 12, 25, 19, 20, 30, TimeSpan.FromHours(8)).ToUniversalTime();
        tasks.CheckResumes();
        clock.Now += TimeSpan.FromSeconds(20); // clear calm window
        tasks.CheckResumes();
        Assert.Equal(1, claude.Sends);
        Assert.Equal(AgentTaskStage.WaitsForReset, Assert.Single(tasks.Snapshot()).Stage);

        // Advance to 7:22pm (reset + 2m buffer) -> automatically continues in the same chat!
        clock.Now = new DateTimeOffset(2026, 12, 25, 19, 22, 0, TimeSpan.FromHours(8)).ToUniversalTime();
        tasks.CheckResumes();
        clock.Now += TimeSpan.FromSeconds(16); // clear sleep/wake calm window after >1m clock jump
        tasks.CheckResumes();
        await UntilAsync(() => claude.Sends == 2 && tasks.Snapshot().Single().Stage == AgentTaskStage.Working);

        var resumed = Assert.Single(tasks.Snapshot());
        Assert.NotEqual(firstId, resumed.Id);
        Assert.Equal([firstId], resumed.Continues);
        Assert.Equal("实现自动恢复", resumed.Summary);
        Assert.Equal(AgentTasks.ResumePrompt, claude.ReceivedMessages.Last());

        // Resumed notice fired locally, still no main-chat report for intermediate state
        Assert.Null(tasks.NextReport());
        await UntilAsync(() => notices.TryDequeue(out var r) && r.Kind == TaskNoticeKind.Resumed);

        // Details preserve earlier progress before the limit
        var details = tasks.Read(resumed.Id)!;
        var earlier = Assert.Single(details.Earlier);
        Assert.Equal("Implement auto-resume", earlier.Request);
        Assert.Contains("Inspected files", earlier.Text);

        // Complete resumed task -> single final completion report
        finishResumed.SetResult(new RelayResult(true, null, "All done and verified."));
        await UntilAsync(() => tasks.NextReport() != null);
        var report = tasks.NextReport()!;
        Assert.Contains("Task finished", report.Text);
        Assert.Contains("All done and verified.", report.Text);
        Assert.Equal(AgentTaskStage.Completed, Assert.Single(tasks.Snapshot()).Stage);
    }

    [Fact]
    public async Task ATaskRanFromWhenItsAgentBeganUntilItEnded()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var (free, done) = (new TaskCompletionSource(), new TaskCompletionSource<RelayResult>());
        var claude = new FakeAgent("claude", "Claude Code", _project) { Free = free.Task };
        claude.Outcomes.Enqueue(_ => done.Task);
        await using var tasks = CreateTasks(claude, clock);
        await Call(tasks, AgentTools.Send, new { chat = "chat-1", message = "Go on", when = "queue", summary = "Go on" });
        await UntilAsync(() => tasks.Snapshot().SingleOrDefault()?.Stage is AgentTaskStage.Queued or AgentTaskStage.Working);
        clock.Now += TimeSpan.FromMinutes(40);
        var notices = 0;
        tasks.Changed += () => Interlocked.Increment(ref notices);
        free.SetResult();
        await UntilAsync(() => Volatile.Read(ref notices) > 0);
        clock.Now += TimeSpan.FromMinutes(12);
        Assert.Null(tasks.Snapshot().Single().Ran);
        done.SetResult(new(true, null, "All good."));
        await UntilAsync(() => tasks.Snapshot().Single().Ended != null);
        clock.Now += TimeSpan.FromMinutes(20);
        Assert.Equal((AgentTaskStage.Completed, TimeSpan.FromMinutes(12)), (tasks.Snapshot().Single().Stage, tasks.Snapshot().Single().Ran));
    }

    [Fact]
    public async Task NeitherTheQueueNorTheWaitForAnApprovalIsWorkAlsoAfterARestart()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var (free, done) = (new TaskCompletionSource(), new TaskCompletionSource<RelayResult>());
        var claude = new FakeAgent("claude", "Claude Code", _project) { Free = free.Task };
        claude.Outcomes.Enqueue(_ => done.Task);
        AgentTaskView Now(AgentTasks from) => from.Snapshot().Single();
        TimeSpan? Time(AgentTasks from) => Now(from).Clock?.At(clock.Now.UtcDateTime);
        void Pass(int minutes) => clock.Now += TimeSpan.FromMinutes(minutes);
        await using (var tasks = CreateTasks(claude, clock))
        {
            await Call(tasks, AgentTools.Send, new { chat = "chat-1", message = "Go on", when = "queue", summary = "Go on" });
            await UntilAsync(() => tasks.Snapshot().SingleOrDefault()?.Stage is AgentTaskStage.Queued or AgentTaskStage.Working);
            Pass(50);
            Assert.Null(Time(tasks));
            free.SetResult();
            await UntilAsync(() => Volatile.Read(ref claude.Arrived) == 1);
            Pass(6);
            Assert.Equal((TimeSpan.FromMinutes(6), TimeSpan.FromMinutes(50)), (Time(tasks), Now(tasks).InQueue));

            // It stands still until the approval, and then goes on from there.
            claude.Notes!(ClaudeTasks.Waits);
            Pass(30);
            Assert.Equal((AgentTaskStage.NeedsUser, TimeSpan.FromMinutes(6)), (Now(tasks).Stage, Time(tasks)));
            claude.Notes("");
            Assert.Equal(TimeSpan.FromMinutes(6), Time(tasks));
            Pass(4);
            Assert.Equal((AgentTaskStage.Working, TimeSpan.FromMinutes(10)), (Now(tasks).Stage, Time(tasks)));
            // A long command that says nothing is work.
            claude.Notes(CodexAppServerBackend.NoProgress);
            Pass(2);
            Assert.Equal((AgentTaskStage.Quiet, TimeSpan.FromMinutes(12)), (Now(tasks).Stage, Time(tasks)));
            // A second wait adds to the first.
            claude.Notes(ClaudeTasks.Waits);
            Pass(5);
            claude.Notes("");
            Pass(1);
            Assert.Equal(TimeSpan.FromMinutes(13), Time(tasks));

            // What the next start finds saved.
            var saved = File.ReadAllText(Path.Combine(_state, "agent-tasks.json"));
            done.SetResult(new(true, null, "All good."));
            await UntilAsync(() => Now(tasks).Ended != null);
            Pass(20);
            Assert.Equal((AgentTaskStage.Completed, TimeSpan.FromMinutes(13), TimeSpan.FromMinutes(50)), (Now(tasks).Stage, Now(tasks).Ran, Now(tasks).InQueue));
            await tasks.DisposeAsync();
            File.WriteAllText(Path.Combine(_state, "agent-tasks.json"), saved);
        }
        claude.Rejoined = new TaskCompletionSource<RelayResult>().Task;
        await using var later = CreateTasks(claude, clock);
        later.Start();
        Assert.Equal((TimeSpan.FromMinutes(33), TimeSpan.FromMinutes(50)), (Time(later), Now(later).InQueue));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheWaitForALimitIsNoWork(bool resumes)
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var (limit, done) = (new TaskCompletionSource<RelayResult>(), new TaskCompletionSource<RelayResult>());
        var claude = new FakeAgent("claude", "Claude Code", _project);
        claude.Outcomes.Enqueue(_ => limit.Task);
        claude.Outcomes.Enqueue(_ => done.Task);
        await using var tasks = CreateTasks(claude, clock);
        await Call(tasks, AgentTools.Send, new { chat = "chat-1", message = "Go on", when = "now", summary = "Go on" });
        clock.Now += TimeSpan.FromMinutes(10);
        limit.SetResult(new(true, "You've hit your 5-hour limit · resets 10:30am (UTC)", ""));
        await UntilAsync(() => tasks.Snapshot().Single().Stage == AgentTaskStage.WaitsForReset);
        clock.Now += TimeSpan.FromMinutes(23);
        if (resumes)
        {
            tasks.CheckResumes();
            clock.Now += TimeSpan.FromSeconds(16);
            tasks.CheckResumes();
            await UntilAsync(() => Volatile.Read(ref claude.Arrived) == 2 && tasks.Snapshot().Single().Stage == AgentTaskStage.Working);
            clock.Now += TimeSpan.FromMinutes(5);
            done.SetResult(new(true, null, "All good."));
        }
        else await tasks.StopTaskAsync(tasks.Snapshot().Single().Id);
        await UntilAsync(() => tasks.Snapshot().Single().Ended != null);
        Assert.Equal(TimeSpan.FromMinutes(resumes ? 15 : 10), tasks.Snapshot().Single().Ran);
    }

    [Fact]
    public async Task ATaskFromBeforeARestartHasNoMadeUpTime()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var claude = new FakeAgent("claude", "Claude Code", _project) { Rejoined = Task.FromResult(new RelayResult(true, null, "All good.")) };
        Directory.CreateDirectory(_state);
        File.WriteAllText(Path.Combine(_state, "agent-tasks.json"), JsonSerializer.Serialize(new[] { new AgentTasks.Saved("abc12345", "chat-1", "0", clock.Now.UtcDateTime.AddHours(-3), false, "claude", Summary: "Go on") }));
        await using var tasks = CreateTasks(claude, clock);
        tasks.Start();
        await UntilAsync(() => tasks.Snapshot().Single().Ended != null);
        Assert.Equal((AgentTaskStage.Completed, null), (tasks.Snapshot().Single().Stage, tasks.Snapshot().Single().Ran));
    }

    /// <summary>A long chat that has rested is left, but not when a limit cut its work off: the new chat would not know what was half done.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedWorkStaysInItsChatAndUnsentWorkMayMove(bool delivered)
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var claude = new FakeAgent("claude", "Claude Code", _project) { History = [new("user", "Before"), new("assistant", "Done before.")] };
        claude.Outcomes.Enqueue(_ => Task.FromResult(new RelayResult(delivered, "You've hit your 5-hour limit · resets 10:30am (UTC)", "")));
        claude.Outcomes.Enqueue(_ => Task.FromResult(new RelayResult(true, null, "All good.\nSKYREACH: done | It works.")));
        await using var tasks = CreateTasks(claude, clock);
        await Call(tasks, AgentTools.Send, new { chat = "chat-1", message = "Go on", when = "now", summary = "Go on" });
        await UntilAsync(() => tasks.Snapshot().SingleOrDefault()?.Stage == AgentTaskStage.WaitsForReset);
        claude.Rest = new(150_000, DateTime.UtcNow.AddHours(-5), CacheLife.Claude);
        clock.Now += TimeSpan.FromMinutes(33);
        tasks.CheckResumes();
        clock.Now += TimeSpan.FromSeconds(16);
        tasks.CheckResumes();
        await UntilAsync(() => tasks.NextReport() != null);
        Assert.Equal(["chat-1", delivered ? "chat-1" : "new-chat-1"], claude.Chats);
        Assert.Equal(delivered ? AgentTasks.ResumePrompt : "Go on", claude.ReceivedMessages.Last());
        var report = tasks.NextReport()!;
        // The user has not heard of the new chat yet, so the agent tells it.
        Assert.Equal((delivered ? "It works." : null, !delivered), (report.Say, report.Text.Contains("\"moved\":")));
        Assert.DoesNotContain("SKYREACH:", report.Text);
    }

    [Fact]
    public async Task ResendsOriginalMessageWhenLimitHitBeforeDeliveryAndUsesUsageLimits()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var claude = new FakeAgent("claude", "Claude Code", _project);
        // Error message has NO timestamp, and message was NOT delivered (Sent = false)
        claude.Outcomes.Enqueue(_ => Task.FromResult(new RelayResult(false, "You have reached your usage limit.", "")));
        claude.Outcomes.Enqueue(_ => Task.FromResult(new RelayResult(true, null, "Succeeded after reset.")));

        var limits = new UsageLimits(new Dictionary<string, Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>>
        {
            ["claude"] = _ => Task.FromResult<IReadOnlyList<UsageLimit>>([new("", 300, 0, clock.Now.UtcDateTime.AddMinutes(30))])
        }) { Now = () => clock.Now.UtcDateTime };

        await using var tasks = CreateTasks(claude, clock, limits);
        var send = await Call(tasks, AgentTools.Send, new { chat = "chat-1", message = "Original untouched request", when = "now", summary = "原始任务" });
        // Settled immediately in WaitingForReset without error!
        Assert.False(send.Error, send.Text);
        Assert.Contains("resume it automatically", send.Text);

        var waiting = Assert.Single(tasks.Snapshot());
        Assert.Equal(AgentTaskStage.WaitsForReset, waiting.Stage);
        Assert.Equal(clock.Now.UtcDateTime.AddMinutes(32), waiting.ResumeAt); // 30m + 2m buffer

        clock.Now += TimeSpan.FromMinutes(32);
        tasks.CheckResumes();
        clock.Now += TimeSpan.FromSeconds(16);
        tasks.CheckResumes();

        await UntilAsync(() => claude.Sends == 2 && tasks.NextReport() != null);
        Assert.Equal(["Original untouched request", "Original untouched request"], claude.ReceivedMessages.ToArray());
        Assert.Contains("Succeeded after reset.", tasks.NextReport()!.Text);
    }

    [Theory]
    [InlineData(true)]  // UI StopTaskAsync
    [InlineData(false)] // MCP stop_task
    public async Task UserCancellationStopsWaitingTaskAndPreventsAutoResume(bool viaUi)
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 25, 18, 54, 0, TimeSpan.FromHours(8)), Singapore);
        var claude = new FakeAgent("claude", "Claude Code", _project);
        var failNow = new TaskCompletionSource<RelayResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        claude.Outcomes.Enqueue(_ => failNow.Task);

        await using var tasks = CreateTasks(claude, clock);
        var firstId = Id(await Call(tasks, AgentTools.Send, new { chat = "chat-1", message = "Do work", when = "now", summary = "做任务" }));
        // Also attach an 'after' follow-up task to verify cancellation drops it cleanly
        var followId = Id(await Call(tasks, AgentTools.Send, new { project = _project, app = "claude", message = "Review", when = "now", summary = "审查", after = firstId }));

        failNow.SetResult(new RelayResult(true, "You've hit your 5-hour limit · resets 7:20pm (Asia/Singapore)", ""));
        await UntilAsync(() => tasks.Snapshot().Any(t => t.Id == firstId && t.Stage == AgentTaskStage.WaitsForReset));
        // Follow-up is still waiting while firstId waits for quota reset
        Assert.Equal(AgentTaskStage.WaitsForTask, tasks.Snapshot().Single(t => t.Id == followId).Stage);

        if (viaUi)
            Assert.True(await tasks.StopTaskAsync(firstId));
        else
        {
            var stop = await Call(tasks, AgentTools.Stop, new { id = firstId });
            Assert.False(stop.Error, stop.Text);
            Assert.Contains("Cancelled auto-resume", stop.Text);
        }

        Assert.Equal(AgentTaskStage.Stopped, tasks.Snapshot().Single(t => t.Id == firstId).Stage);
        Assert.Equal(AgentTaskStage.Failed, tasks.Snapshot().Single(t => t.Id == followId).Stage);

        // Advance well past reset time -> MUST NEVER resume!
        clock.Now = new DateTimeOffset(2026, 12, 25, 20, 0, 0, TimeSpan.FromHours(8)).ToUniversalTime();
        tasks.CheckResumes();
        clock.Now += TimeSpan.FromSeconds(20);
        tasks.CheckResumes();
        await Task.Delay(100);
        Assert.Equal(1, claude.Sends);
        Assert.Null(tasks.NextReport());
    }

    [Fact]
    public async Task RetriesWithBackoffOnPostResetLimitThenStopsAtRetryCap()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var claude = new FakeAgent("claude", "Claude Code", _project);
        // Attempt 0: hits limit resetting in 10m -> waits 12m (10:12)
        // Attempt 1..4: provider reset still delayed -> retries after +3m (10:15), +5m (10:20), +5m (10:25), then gives up!
        claude.Outcomes.Enqueue(_ => Task.FromResult(new RelayResult(true, "Rate limit exceeded. Try again in 10 minutes.", "")));
        for (var i = 0; i < 4; i++)
            claude.Outcomes.Enqueue(_ => Task.FromResult(new RelayResult(false, "You have reached your usage limit.", "")));

        await using var tasks = CreateTasks(claude, clock);
        var notices = new ConcurrentQueue<TaskNotice>();
        tasks.TaskNotice += n => notices.Enqueue(n);

        await Call(tasks, AgentTools.Send, new { chat = "chat-1", message = "Work", when = "now", summary = "重试测试" });
        await UntilAsync(() => tasks.Snapshot().Single().Stage == AgentTaskStage.WaitsForReset);
        Assert.Equal(clock.Now.UtcDateTime.AddMinutes(12), tasks.Snapshot().Single().ResumeAt);

        void Advance(TimeSpan delta)
        {
            clock.Now += delta;
            tasks.CheckResumes();
            clock.Now += TimeSpan.FromSeconds(16);
            tasks.CheckResumes();
        }

        // Resume #1 at +12m -> still hits limit -> retry #1 scheduled at +3m
        Advance(TimeSpan.FromMinutes(12));
        await UntilAsync(() => claude.Sends == 2 && tasks.Snapshot().Single().Stage == AgentTaskStage.WaitsForReset);
        Assert.Equal((1, clock.Now.UtcDateTime.AddMinutes(3)), (tasks.Snapshot().Single().ResumeRetry, tasks.Snapshot().Single().ResumeAt));

        // Resume #2 at +3m -> still hits limit -> retry #2 scheduled at +5m
        Advance(TimeSpan.FromMinutes(3));
        await UntilAsync(() => claude.Sends == 3 && tasks.Snapshot().Single().Stage == AgentTaskStage.WaitsForReset);
        Assert.Equal((2, clock.Now.UtcDateTime.AddMinutes(5)), (tasks.Snapshot().Single().ResumeRetry, tasks.Snapshot().Single().ResumeAt));

        // Resume #3 at +5m -> still hits limit -> retry #3 scheduled at +5m
        Advance(TimeSpan.FromMinutes(5));
        await UntilAsync(() => claude.Sends == 4 && tasks.Snapshot().Single().Stage == AgentTaskStage.WaitsForReset);
        Assert.Equal((3, clock.Now.UtcDateTime.AddMinutes(5)), (tasks.Snapshot().Single().ResumeRetry, tasks.Snapshot().Single().ResumeAt));

        // Resume #4 at +5m -> still hits limit -> retry cap reached -> fails and reports!
        Advance(TimeSpan.FromMinutes(5));
        await UntilAsync(() => claude.Sends == 5 && tasks.Snapshot().Single().Stage == AgentTaskStage.Failed);
        var failed = Assert.Single(tasks.Snapshot());
        Assert.StartsWith(AgentTasks.ResumeGaveUp, failed.Problem);
        Assert.NotNull(tasks.NextReport());
    }

    [Fact]
    public async Task NonLimitErrorOnResumeFailsImmediatelyWithoutRetrying()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var claude = new FakeAgent("claude", "Claude Code", _project);
        claude.Outcomes.Enqueue(_ => Task.FromResult(new RelayResult(true, "Rate limit exceeded. Try again in 10 minutes.", "")));
        claude.Outcomes.Enqueue(_ => Task.FromResult(new RelayResult(false, "stream disconnected before completion", "")));

        await using var tasks = CreateTasks(claude, clock);
        await Call(tasks, AgentTools.Send, new { chat = "chat-1", message = "Work", when = "now", summary = "网络错误" });
        await UntilAsync(() => tasks.Snapshot().Single().Stage == AgentTaskStage.WaitsForReset);

        clock.Now += TimeSpan.FromMinutes(12);
        tasks.CheckResumes();
        clock.Now += TimeSpan.FromSeconds(16);
        tasks.CheckResumes();

        await UntilAsync(() => tasks.Snapshot().Single().Stage == AgentTaskStage.Failed);
        Assert.Equal(2, claude.Sends);
        Assert.Contains("stream disconnected", tasks.Snapshot().Single().Problem);
        Assert.NotNull(tasks.NextReport());
    }

    [Fact]
    public async Task WeeklyLimitAndUnknownResetFailImmediately()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 25, 18, 54, 0, TimeSpan.FromHours(8)), Singapore);
        var claude = new FakeAgent("claude", "Claude Code", _project);
        claude.Outcomes.Enqueue(_ => Task.FromResult(new RelayResult(true, "You've hit your weekly limit · resets Mon", "")));
        claude.Outcomes.Enqueue(_ => Task.FromResult(new RelayResult(true, "You have reached your usage limit.", "")));

        await using var tasks = CreateTasks(claude, clock);
        await Call(tasks, AgentTools.Send, new { chat = "chat-1", message = "Weekly test", when = "now", summary = "周限额" });
        await UntilAsync(() => tasks.Snapshot().Single().Stage == AgentTaskStage.Failed);
        tasks.Reported(tasks.NextReport()!.Id);

        await Call(tasks, AgentTools.Send, new { chat = "chat-1", message = "Unknown test", when = "now", summary = "未知重置" });
        await UntilAsync(() => tasks.Snapshot().Count(t => t.Stage == AgentTaskStage.Failed) == 2);
        Assert.NotNull(tasks.NextReport());
    }

    [Fact]
    public async Task WaitingTaskSurvivesRestartAndSleepWakeAndAfterFollowUpFires()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 25, 18, 54, 0, TimeSpan.FromHours(8)), Singapore);
        var claude = new FakeAgent("claude", "Claude Code", _project) { WrittenOnNext = "Saved progress." };
        var failNow = new TaskCompletionSource<RelayResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        claude.Outcomes.Enqueue(_ => failNow.Task);
        string firstId, followId;

        await using (var before = CreateTasks(claude, clock))
        {
            firstId = Id(await Call(before, AgentTools.Send, new { chat = "chat-1", message = "Build feature", when = "now", summary = "构建功能" }));
            followId = Id(await Call(before, AgentTools.Send, new { project = _project, app = "claude", message = "Review build", when = "now", summary = "审查构建", after = firstId }));
            failNow.SetResult(new RelayResult(true, "You've hit your 5-hour limit · resets 7:20pm (Asia/Singapore)", ""));
            await UntilAsync(() => before.Snapshot().Any(t => t.Id == firstId && t.Stage == AgentTaskStage.WaitsForReset));
        }

        // Restart Skyreach 2 hours later (past reset, simulates sleeping / closed app)
        clock.Now = new DateTimeOffset(2026, 12, 25, 21, 0, 0, TimeSpan.FromHours(8)).ToUniversalTime();
        var afterClaude = new FakeAgent("claude", "Claude Code", _project);
        afterClaude.Outcomes.Enqueue(_ => Task.FromResult(new RelayResult(true, null, "Feature built.")));
        afterClaude.Outcomes.Enqueue(_ => Task.FromResult(new RelayResult(true, null, "Review passed.")));

        await using var after = CreateTasks(afterClaude, clock);
        after.Start();

        // Immediately after restart: waiting task is restored (not rejoining!) and held during 15s calm window
        var restored = after.Snapshot().Single(t => t.Id == firstId);
        Assert.Equal((AgentTaskStage.WaitsForReset, true), (restored.Stage, restored.CanStop));
        Assert.Contains("Saved progress.", after.Read(firstId)!.Text);
        after.CheckResumes();
        Assert.Equal(0, afterClaude.Sends);

        // After 15s calm window passes -> resumes and then triggers the 'after' follow-up!
        clock.Now += TimeSpan.FromSeconds(16);
        after.CheckResumes();
        await UntilAsync(() => afterClaude.Sends == 2);
        await UntilAsync(() => after.Snapshot().All(t => t.Stage == AgentTaskStage.Completed));
        Assert.Contains(after.Snapshot(), t => t.Id == followId && t.Stage == AgentTaskStage.Completed);
    }

    [Fact]
    public async Task StaleWaitingTaskOver24HoursAfterResetFailsCleanly()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var claude = new FakeAgent("claude", "Claude Code", _project);
        claude.Outcomes.Enqueue(_ => Task.FromResult(new RelayResult(true, "Rate limit exceeded. Try again in 10 minutes.", "")));

        await using (var before = CreateTasks(claude, clock))
        {
            await Call(before, AgentTools.Send, new { chat = "chat-1", message = "Work", when = "now", summary = "过期任务" });
            await UntilAsync(() => before.Snapshot().Single().Stage == AgentTaskStage.WaitsForReset);
        }

        // Restart 30 hours later
        clock.Now += TimeSpan.FromHours(30);
        await using var after = CreateTasks(new FakeAgent("claude", "Claude Code", _project), clock);
        after.Start();
        clock.Now += TimeSpan.FromSeconds(16);
        after.CheckResumes();

        var failed = Assert.Single(after.Snapshot());
        Assert.Equal((AgentTaskStage.Failed, AgentTasks.ResumeExpired), (failed.Stage, failed.Problem));
        Assert.NotNull(after.NextReport());
    }

    [Fact]
    public void AutoResumeErrorsAndNoticesAreLocalizedInEnglishAndChinese()
    {
        try
        {
            var gaveUp = AgentTasks.ResumeGaveUp + " You've hit your usage limit.";
            Assert.Contains("Skyreach tried to resume after the usage limit reset", UserErrors.Explain(gaveUp, "Claude Code"));
            Assert.Contains("Claude Code has reached its usage limit.", UserErrors.Explain(gaveUp, "Claude Code"));

            Localizer.Instance.SetLanguage("zh");
            Assert.Contains("Skyreach 在用量额度重置后尝试自动继续", UserErrors.Explain(gaveUp, "Claude Code"));
            Assert.Contains("Claude Code 的用量额度已用完。", UserErrors.Explain(gaveUp, "Claude Code"));
            Assert.Equal("用量额度重置后 Skyreach 关闭时间过长，因此未自动继续此任务。", UserErrors.Explain(AgentTasks.ResumeExpired, "Claude Code"));
        }
        finally { Localizer.Instance.SetLanguage("en"); }
    }
}

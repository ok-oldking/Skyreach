using System.Collections.Concurrent;
using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>A clock with timers that only move when a test moves them.</summary>
internal sealed class HandClock(DateTimeOffset start) : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<Timer> _timers = [];
    private DateTimeOffset _now = start;
    public DateTime Utc { get { lock (_gate) return _now.UtcDateTime; } }
    public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    /// <summary>Something waits for exactly this long from now.</summary>
    public bool WaitsFor(TimeSpan time) { lock (_gate) return _timers.Any(t => t.Due == _now + time); }

    public void Advance(TimeSpan by)
    {
        List<Timer> due;
        lock (_gate)
        {
            _now += by;
            due = _timers.Where(t => t.Due <= _now).ToList();
            foreach (var timer in due) timer.Due = null;
        }
        foreach (var timer in due) timer.Fire();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, () => callback(state));
        lock (_gate) _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class Timer(HandClock clock, Action fire) : ITimer
    {
        public DateTimeOffset? Due;
        public void Fire() => fire();
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate) Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
            return true;
        }
        public void Dispose() { lock (clock._gate) clock._timers.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }
}

/// <summary>Project tasks on several made-up accounts, whose turns and quotas a test decides.</summary>
public abstract class QueuedAgents : IDisposable
{
    internal const string Work = "claude@work";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-queued-");
    protected readonly string _project, _state;
    internal readonly HandClock _clock = new(new(2026, 12, 31, 13, 0, 0, TimeSpan.Zero));
    /// <summary>Every message that an agent got, in order.</summary>
    internal readonly ConcurrentQueue<Run> _runs = new();
    internal readonly ConcurrentDictionary<string, IReadOnlyList<UsageLimit>> _quota = new();
    internal readonly ConcurrentQueue<string> _asked = new();

    protected QueuedAgents()
    {
        _project = _root.CreateSubdirectory("repo").FullName;
        _state = _root.CreateSubdirectory("state").FullName;
    }

    public virtual void Dispose()
    {
        GC.SuppressFinalize(this);
        _root.Delete(recursive: true);
    }

    protected string Folder(string name) => _root.CreateSubdirectory(name).FullName;
    protected static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    internal static Task<ToolResult> Call(AgentTasks tasks, string tool, object args) => tasks.AskAsync(tool, Json(args), true, default);

    internal static async Task<string> SendAsync(AgentTasks tasks, object args)
    {
        var result = await Call(tasks, AgentTools.Send, args);
        Assert.False(result.Error, result.Text);
        var details = result.Text[(result.Text.LastIndexOf('\n') + 1)..];
        Assert.True(details.StartsWith('{'), result.Text);
        return JsonSerializer.Deserialize<JsonElement>(details).Str("id");
    }

    protected static async Task UntilAsync(Func<bool> condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? what = null)
    {
        for (var until = DateTime.UtcNow.AddSeconds(15); !condition(); await Task.Delay(10))
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for {what}");
    }

    internal static AgentTaskView View(AgentTasks tasks, string id) => tasks.Snapshot().Single(t => t.Id == id);
    internal async Task<Run> RunAsync(int number)
    {
        await UntilAsync(() => _runs.Count >= number, $"message {number}");
        return _runs.ElementAt(number - 1);
    }

    /// <summary>Five hours and a week, with what is left of the first one.</summary>
    internal void Left(string app, double left, int minutes = 120) =>
        _quota[app] = [new("", 300, left, _clock.Utc.AddMinutes(minutes)), new("", 10080, 90, _clock.Utc.AddDays(5))];

    internal UsageLimits Limits() => new(_quota.Keys.ToDictionary(app => app, app => (Func<CancellationToken, Task<IReadOnlyList<UsageLimit>>>)(_ =>
    {
        _asked.Enqueue(app);
        return _quota[app] is { Count: > 0 } read ? Task.FromResult(read) : throw new IOException("No reading.");
    }))) { Now = () => _clock.Utc };

    internal Agent Account(string app) => new(this, app);
    internal AgentTasks Tasks(params Agent[] agents) => new(_ => Task.FromResult<ICodexAppServer>(new NoCodex()), _state, _clock, agents) { UsageLimits = _quota.IsEmpty ? null : Limits() };

    internal sealed record Run(string App, bool New, string Chat, string Message, string Model, CancellationToken Stopped)
    {
        public string FullMessage { get; init; } = "";
        public readonly TaskCompletionSource<RelayResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Finish(string answer = "Done.") => Result.SetResult(new(true, null, answer));
        public void Fail(string error, TurnFailure? failure = null, bool sent = true) => Result.SetResult(new(sent, error, "", Failure: failure));
    }

    internal sealed class Agent(QueuedAgents owner, string app) : IOtherAgent
    {
        // An older chat, which makes the folder a known project.
        private readonly ConcurrentQueue<OtherChat> _chats = new([new(app, app + "-0", "Older", owner._project, new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc))]);
        public string App => app;
        public string Name => ClaudeAccounts.IsSecondary(app) ? "Claude Code (work)" : app == "claude" ? "Claude Code" : app;
        public string? Problem;
        public string Model = "model-a";
        public TokenUse Usage = new(100, 0, 10);
        public string? CannotStart(string folder) => Problem;
        public Task<List<OtherChat>> ChatsAsync(CancellationToken token) => Task.FromResult(_chats.ToList());
        public Task<IReadOnlyList<ChatMessage>> HistoryAsync(OtherChat chat, CancellationToken token) => Task.FromResult<IReadOnlyList<ChatMessage>>([]);
        public Task<ChatRest?> RestAsync(OtherChat chat, CancellationToken token) => Task.FromResult<ChatRest?>(null);
        public Task<ChatTurn?> LatestAsync(OtherChat chat, CancellationToken token) => Task.FromResult<ChatTurn?>(null);
        public Task<AgentModels> ModelsAsync(CancellationToken token) => Task.FromResult(AgentModels.Claude(new[] { "model-a", Model }.Distinct()
            .Select(m => Json(new { value = m, resolvedModel = m, displayName = m, supportsEffort = true, supportedEffortLevels = new[] { "low", "high" } }))));
        public bool Busy(string id) => false;
        public bool CanSteer(string id) => false;
        public IOtherRelay NewRelay() => new Relay(owner, this);

        private sealed class Relay(QueuedAgents owner, Agent agent) : IOtherRelay
        {
            public bool OwnsRunningTask { get; private set; }
            public bool RunsElsewhere => false;
            public bool CanSteer => false;
            public string Written { get; private set; } = "";
            public TokenUse? Tokens { get; private set; }
            public ModelRun? Run { get; set; }
            public event Action? RunsHere;
            public event Action<string>? Note { add { } remove { } }
            public event Action<string, string>? Placed;
            public event Action<Delivery>? Delivered;
            public event Action<ModelUse>? Used { add { } remove { } }

            private async Task<RelayResult> WorkAsync(OtherChat chat, bool isNew, string message, CancellationToken token)
            {
                var run = new Run(agent.App, isNew, chat.Id, HandoverNote.Remove(message), Run is { } model ? $"{model.Model}/{model.Effort}" : "", token) { FullMessage = message };
                OwnsRunningTask = true;
                RunsHere?.Invoke();
                Tokens = agent.Usage;
                Written = $"Wrote {owner._runs.Count + 1}";
                owner._runs.Enqueue(run);
                try
                {
                    // A refusal before the message arrived must not look like a start.
                    if (run.Result.Task is { IsCompletedSuccessfully: true, Result.Sent: false }) return run.Result.Task.Result;
                    Delivered?.Invoke(Delivery.Active);
                    return await run.Result.Task.WaitAsync(token);
                }
                catch (OperationCanceledException) { return new(true, "Stopped", ""); }
                finally { OwnsRunningTask = false; }
            }

            public Task<RelayResult> SendAsync(OtherChat chat, string task, string message, bool now, CancellationToken token) => WorkAsync(chat, false, message, token);
            public Task<RelayResult> StartAsync(string folder, string title, string task, string message, CancellationToken token)
            {
                var chat = new OtherChat(agent.App, $"{agent.App}-{agent._chats.Count}", title, folder, DateTime.UtcNow);
                agent._chats.Enqueue(chat);
                Placed?.Invoke(chat.Id, "0");
                return WorkAsync(chat, true, message, token);
            }
            public Task<RelayResult> RejoinAsync(OtherChat chat, string task, string place, bool ranHere, CancellationToken token) => Task.FromResult(new RelayResult(true, AgentTasks.ClosedEarly, ""));
            public Task<RelayResult> FollowAsync(OtherChat chat, string place, CancellationToken token) => Task.FromResult(new RelayResult(false, AgentTasks.TurnGone, ""));
            public Task SteerAsync(string message, Action<Delivery> report, CancellationToken token) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    internal sealed class NoCodex : ICodexAppServer
    {
        public event Action<string, JsonElement>? Notified { add { } remove { } }
        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token) => Task.FromResult(Json(new { data = Array.Empty<object>() }));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

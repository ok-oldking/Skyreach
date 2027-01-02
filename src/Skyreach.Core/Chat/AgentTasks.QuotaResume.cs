using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>What Skyreach tells the user locally about a task waiting for or resuming after a usage limit reset.</summary>
public enum TaskNoticeKind { WaitingForReset, Resumed, Dispatched, CleanupApproved, LimitReached }

/// <summary>A local notification for the overlay, shown without invoking the main chat model.</summary>
public sealed record TaskNotice(string TaskId, string App, string AppName, string Label, TaskNoticeKind Kind, DateTime? ResumeAt = null, int Retry = 0, string Selection = "")
{
    /// <summary>The names of the agents and accounts that can take it over, when the user has not been asked about this limit yet.</summary>
    public IReadOnlyList<string> Alternatives { get; init; } = [];
    /// <summary>For an approved cleanup: the name of the project, what was made and may go now, and which approval it was.</summary>
    public (string Project, string Item, string Key) Cleanup { get; init; } = ("", "", "");
}

/// <summary>Automatic hold-and-resume when a delegated task hits a provider usage/quota limit.</summary>
public sealed partial class AgentTasks
{
    /// <summary>Prompt sent to the same chat when the original request already arrived before hitting a usage limit.</summary>
    internal const string ResumePrompt =
        "The previous turn stopped because your usage limit was reached. The limit has now reset. " +
        "First check what was already done without redoing completed changes, then finish the rest of the original request in the language of this chat.";

    internal const string ResumeExpired = "Skyreach was closed for too long after the usage limit reset, so this task was not resumed automatically.";
    internal const string ResumeGaveUp = "Skyreach tried to resume after the usage limit reset, but it was still reached.";

    /// <summary>Brief settle delay after startup or waking from sleep before auto-resuming so the network is ready.</summary>
    internal static TimeSpan ResumeCalm = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ResumeSlept = TimeSpan.FromMinutes(1);
    /// <summary>After this much time past the planned resume time (e.g. Skyreach stayed closed for days), do not resume silently.</summary>
    internal static readonly TimeSpan MaxLateResume = TimeSpan.FromHours(24);
    /// <summary>How long to wait when querying <see cref="UsageLimits"/> for a fresh reset timestamp.</summary>
    internal static TimeSpan LimitsLookupTimeout = TimeSpan.FromSeconds(15);

    private DateTimeOffset _resumeCalmUntil;
    private DateTimeOffset? _lastResumeCheck;

    /// <summary>Subscription usage limits reader, used to look up exact reset timestamps when a task hits a limit.</summary>
    public UsageLimits? UsageLimits { get; set; }

    /// <summary>Local user notification when a task is scheduled to auto-resume or has just auto-resumed. Can come from any thread.</summary>
    public event Action<TaskNotice>? TaskNotice;

    private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;
    private DateTimeOffset NowOffset => _clock.GetUtcNow();

    private void StartQuotaResumes()
    {
        var now = NowOffset;
        _resumeCalmUntil = now + ResumeCalm;
        _lastResumeCheck = now;
    }

    /// <summary>
    /// If <paramref name="task"/> failed because its agent hit a usage/quota limit and a valid auto-resume time can be planned,
    /// holds the task in <see cref="AgentTaskStage.WaitsForReset"/> and returns true. Otherwise returns false so normal failure handling runs.
    /// </summary>
    private async Task<bool> TryHoldForLimitResetAsync(AgentTask task, RelayResult result)
    {
        if (result.Error == null || result.Unsure || task.Followed || task.Integrates.Length > 0 || task.Here != null || task.Stop.IsCancellationRequested || _denied) return false;
        var errorText = task.Problem ?? result.Error;
        // A server that refuses a fetch says nothing about the agent's usage.
        if (!UserErrors.IsLimit(errorText) || WasHeld(errorText)) return false;
        if (task.Message.Length == 0 && task.Chat.Length == 0) return false;

        IReadOnlyList<UsageLimit>? limits = null;
        if (UsageLimits is { } reader)
        {
            try
            {
                using var lookup = CancellationTokenSource.CreateLinkedTokenSource(task.Stop.Token, _shutdown.Token);
                lookup.CancelAfter(LimitsLookupTimeout);
                var read = await reader.ReadAsync(task.App, again: true).WaitAsync(lookup.Token);
                if (read.Limits.Count > 0) limits = read.ForModel(task.Run?.Model ?? task.Run?.Label).Limits;
            }
            catch (Exception error) when (error is OperationCanceledException or TimeoutException)
            {
                if (_closing || task.Stop.IsCancellationRequested) return false;
            }
            catch (Exception error)
            {
                Log.Warning($"Could not read usage limits for auto-resume of {task.Id} ({error.GetType().Name}).");
            }
        }

        var plan = LimitReset.Plan(result.Error, limits, task.Run?.Label ?? task.Run?.Model, task.ResumeCount, task.ImmediateLimitRetries, NowOffset, _clock.LocalTimeZone);
        // Read before the task is held, so that the one notice about this limit has everything.
        var others = await AlternativesAsync(task, result);
        if (!plan.ShouldWait)
        {
            if (plan.SkipReason == "retry_limit" && task.ResumeCount > 0)
                task.Problem = ResumeGaveUp + " " + (task.Problem ?? result.Error);
            Log.Info($"Task {task.Id} hit usage limit; not auto-resuming reason={plan.SkipReason}");
            // After the tries that follow a reset, the user has been asked already.
            if (others.Length > 0 && task.Offer == null && !_closing && !task.Stop.IsCancellationRequested)
                TaskNotice?.Invoke(new(task.Id, task.App, AppName(task.App), task.Label, TaskNoticeKind.LimitReached) { Alternatives = [.. others.Select(AppName)] });
            return false;
        }

        IAgentRelay? relay;
        bool answering;
        int retry;
        string[] offered = [];
        lock (_gate)
        {
            if (_closing || task.Stop.IsCancellationRequested || _denied) return false;
            task.Delivery = result.Sent ? Delivery.Active : Delivery.NotSent;
            task.ResumeDelivered = task.ResumeDelivered || result.Sent;
            task.ResumeAt = plan.ResumeAtUtc;
            task.OfferTurn = _userTurn;
            task.LimitLocked = result.Failure is { Settled: false } || task.PendingCommand != null || task.AccessRequest != null;
            task.Written = Written(task.Written ?? "", task.Result);
            task.IsPostResetRetry = plan.IsPostResetRetry;
            task.ImmediateLimitRetries = plan.IsPostResetRetry ? task.ImmediateLimitRetries + 1 : 0;
            task.Rejoined = false;
            task.Switched = false;
            if (OfferSwitch(task, others)) offered = OffersOf(task);
            (task.Worked, task.Began, task.Waited) = (UtcNow - task.Began - task.Waited, null, TimeSpan.Zero);
            answering = task.Answering;
            retry = task.IsPostResetRetry ? task.ImmediateLimitRetries : 0;
            relay = task.Relay;
            task.Relay = null;
            // A snapshot can lead straight to shutdown. Persist the wait before either can see it.
            Save();
        }
        Log.Info($"Task {task.Id} hit usage limit; auto-resume scheduled at {plan.ResumeAtUtc:O} retry={plan.IsPostResetRetry} attempt={task.ResumeCount + 1}");
        Changed?.Invoke();
        if (relay != null) await relay.DisposeAsync();
        if (!answering && task.Ended == null && task.LimitChange == null)
            TaskNotice?.Invoke(new(task.Id, task.App, AppName(task.App), task.Label, TaskNoticeKind.WaitingForReset, plan.ResumeAtUtc, retry) { Alternatives = [.. offered.Select(AppName)] });
        ReportReady?.Invoke();
        return true;
    }

    /// <summary>
    /// Checks tasks waiting for a usage limit reset and automatically continues any whose reset + buffer time has passed.
    /// Pure C# — never invokes the main chat model.
    /// </summary>
    public void CheckResumes()
    {
        List<AgentTask> toStart = [];
        List<AgentTask> dropped = [];
        lock (_gate)
        {
            if (_closing) return;
            var now = NowOffset;
            if (_lastResumeCheck is { } last && (now - last).Duration() > ResumeSlept)
                _resumeCalmUntil = now + ResumeCalm;
            _lastResumeCheck = now;

            var waiting = _tasks.Where(t => t is { Ended: null, ResumeAt: not null }).ToList();
            if (waiting.Count == 0) return;

            if (_denied)
            {
                foreach (var task in waiting)
                {
                    FailWaitingResumeLocked(task, NotAllowed, now.UtcDateTime);
                    dropped.Add(task);
                }
            }
            else if (now >= _resumeCalmUntil)
            {
                var running = _tasks.Count(t => t is { Ended: null, Followed: false, ResumeAt: null, IsDraft: false, Checkout: null } && !RunsApart(t));
                foreach (var task in waiting.OrderBy(t => t.ResumeAt))
                {
                    var resumeAt = task.ResumeAt!.Value;
                    if (now.UtcDateTime < resumeAt) continue;
                    if (task.LimitChange != null && ManuallyPaused(task)) continue;
                    if (now.UtcDateTime - resumeAt > MaxLateResume)
                    {
                        FailWaitingResumeLocked(task, ResumeExpired, now.UtcDateTime);
                        dropped.Add(task);
                        continue;
                    }
                    if (running >= MostRunning) break;
                    running++;
                    toStart.Add(ClaimResumeLocked(task, now.UtcDateTime));
                }
            }
        }

        if (dropped.Count > 0)
        {
            foreach (var task in dropped)
            {
                EndRun(task);
                if (NeedsInspection(task)) Track(LookAtRestAsync(task));
                else lock (_gate) task.Settling = false;
            }
            Save();
            PumpMerges();
            Changed?.Invoke();
            ReportReady?.Invoke();
        }

        foreach (var next in toStart)
        {
            if (next.Scheduled is { } scheduled) Schedules.Began(scheduled.Run, next.Id);
            Save();
            Changed?.Invoke();
            Log.Info($"Task {next.Id} auto-resumes {next.Earlier!.Id} in {next.App} attempt={next.ResumeCount}");
            TaskNotice?.Invoke(next.Switched ? new(next.Id, next.App, AppName(next.App), next.Label, TaskNoticeKind.Dispatched, Selection: ShownSelection(next))
                : new(next.Id, next.App, AppName(next.App), next.Label, TaskNoticeKind.Resumed, null, next.ResumeCount));
            _ = RunAsync(next, stop => DeliverAsync(next, stop));
        }
    }

    /// <summary>Call inside <see cref="_gate"/>.</summary>
    private void FailWaitingResumeLocked(AgentTask task, string problem, DateTime nowUtc)
    {
        (task.ResumeAt, task.IsPostResetRetry, task.Problem, task.EndedAt, task.Reported) = (null, false, problem, nowUtc, false);
        task.Ended = "failed";
        task.Settling = task.Scheduled != null;
        SettleFollowUps(task);
    }

    /// <summary>Call inside <see cref="_gate"/>.</summary>
    private AgentTask ClaimResumeLocked(AgentTask task, DateTime nowUtc)
    {
        var change = task.LimitChange;
        task.LimitChange = null;
        task.ResumeAt = null;
        task.IsPostResetRetry = false;
        task.Ended = "failed";
        task.EndedAt = nowUtc;
        task.Reported = true;
        var next = new AgentTask(task.App, Guid.NewGuid().ToString("N")[..8], task.Chat, IsCodex(task.App) ? Guid.NewGuid().ToString() : "", nowUtc)
        {
            Conversation = task.Conversation,
            QueueKey = task.QueueKey, Development = task.Development is { } d ? d with { Sending = false } : null, Read = task.Read, Place = task.Place, Shares = task.Shares, HoldMerge = task.HoldMerge, Awaited = task.Awaited, Title = task.Title,
            Folder = task.Folder,
            Summary = task.Summary,
            Message = task.ResumeDelivered ? ResumePrompt : task.Message,
            Now = task.Chat.Length == 0,
            Delivery = Delivery.Sending,
            StartedAt = nowUtc,
            Run = task.Run, Overrides = task.Overrides,
            Earlier = task,
            Selection = task.Selection, Recoveries = task.Recoveries, PickedAgent = task.PickedAgent, PickedTurn = task.PickedTurn, NewSession = task.NewSession, Left = task.Left,
            // An attempt that never arrived carries nothing on, so what it was for belongs to the next one.
            ResumesAction = task.ResumeDelivered ? null : task.ResumesAction, Handed = task.Handed, Offer = task.Offer, Switched = task.Switched,
            ResumeCount = task.ResumeCount + 1,
            ImmediateLimitRetries = task.ImmediateLimitRetries,
            ResumeDelivered = task.ResumeDelivered,
            Sync = task.Sync,
            MovedFrom = task.MovedFrom,
            OldChat = task.OldChat,
            MoveTold = task.MoveTold,
            Repairs = task.Repairs,
            InvestigationId = task.InvestigationId,
            OptimizationKey = task.OptimizationKey
        }.With(task.Added, task.Decisions);
        if (change != null)
        {
            // Leave the original attempt and its permissions with the original provider.
            next.LimitChange = change;
            next.Handed = task.Handed ?? ActionOf(task);
            next.ResumesAction = null;
            next.Message = LimitRequest(task);
            next.Chat = "";
            next.Title = ClaudeSessions.Preview(next.Message);
            next.OldChat = next.MovedFrom = null;
            next.Left = null;
            next.NewSession = next.Now = next.PickedAgent = next.Switched = true;
            next.Rechecking = true;
            next.PickedTurn = _userTurn;
            next.ResumeDelivered = false;
            next.ImmediateLimitRetries = 0;
            next.Run = null;
            SetAgent(next, change.App);
            next.Overrides = change.Overrides;
        }
        TransferSlot(task, next);
        Add(next);
        return next;
    }

    private bool CancelWaitingResume(AgentTask task)
    {
        lock (_gate)
        {
            if (task is not { ResumeAt: not null, Ended: null }) return false;
            (task.ResumeAt, task.IsPostResetRetry, task.Problem, task.EndedAt, task.Reported) = (null, false, "Stopped", UtcNow, true);
            task.Ended = "stopped";
            SettleFollowUps(task);
        }
        EndRun(task);
        Save();
        if (NeedsInspection(task)) Track(LookAtRestAsync(task));
        else PumpMerges();
        Changed?.Invoke();
        Log.Info($"Task {task.Id} auto-resume cancelled by user");
        return true;
    }
}

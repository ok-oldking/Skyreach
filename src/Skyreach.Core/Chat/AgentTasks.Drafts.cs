using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>Why no countdown runs now.</summary>
public enum CountdownHold
{
    None,
    /// <summary>The chat still answers, or its answer is read aloud.</summary>
    Reply,
    /// <summary>The user speaks, or what they said is not with the chat yet.</summary>
    Speech
}

/// <summary>Pre-dispatch confirmation drafts and countdown buffers before launching sub-agents.</summary>
public sealed partial class AgentTasks
{
    /// <summary>What the agent has to know about the countdown to tell the user the truth.</summary>
    private const string CountdownRule = "The countdown starts when your reply has ended and was read aloud, and it pauses while the user speaks. ";
    /// <summary>What a countdown has at least when it goes on, so that nothing is sent right after the user has spoken.</summary>
    internal static readonly TimeSpan LeastLeft = TimeSpan.FromSeconds(5);

    private volatile int _countdownSeconds = TaskConfirmation.DefaultCountdown;
    /// <summary>The length of a countdown, from Settings. One that has begun keeps its own.</summary>
    public int CountdownSeconds
    {
        get => _countdownSeconds;
        set => _countdownSeconds = Math.Clamp(value, TaskConfirmation.ShortestCountdown, TaskConfirmation.LongestCountdown);
    }

    // Guarded by _gate, like the countdowns, so that nothing is sent between the first word and the pause.
    private CountdownHold _countdownHold;

    /// <summary>Hold every countdown, or let them go on. The caller says it again at each check, so that no single missed event can leave them held.</summary>
    public void HoldCountdowns(CountdownHold hold)
    {
        var affected = false;
        lock (_gate)
        {
            if (_countdownHold == hold) return;
            _countdownHold = hold;
            var now = UtcNow;
            foreach (var task in _tasks.Where(t => t is { Ended: null, IsDraft: true, Countdown: not null }))
            {
                affected = true;
                if (hold == CountdownHold.None)
                {
                    if (task.CountdownBegun && task.Countdown < LeastLeft) task.Countdown = LeastLeft;
                    RunCountdown(task, now);
                }
                else if (task.DispatchAt is { } at)
                {
                    task.Countdown = at > now ? at - now : TimeSpan.Zero;
                    task.DispatchAt = null;
                }
            }
        }
        if (!affected) return;
        Log.Info(hold == CountdownHold.None ? "Task countdowns run" : $"Task countdowns held ({hold})");
        Changed?.Invoke();
    }

    /// <summary>Set the full length. It runs at once unless countdowns are held. Called under the gate.</summary>
    private void SetCountdown(AgentTask task)
    {
        (task.Countdown, task.DispatchAt, task.CountdownBegun) = (TimeSpan.FromSeconds(CountdownSeconds), null, false);
        if (_countdownHold == CountdownHold.None) RunCountdown(task, UtcNow);
    }

    private static void RunCountdown(AgentTask task, DateTime now) => (task.DispatchAt, task.CountdownBegun) = (now + task.Countdown, true);

    private static void EndCountdown(AgentTask task) => (task.Countdown, task.DispatchAt, task.CountdownBegun) = (null, null, false);

    private volatile string _confirmationMode = TaskConfirmation.Smart;

    /// <summary>Active confirmation policy from Settings ("smart", "immediate" or "always").</summary>
    public string ConfirmationMode
    {
        get => _confirmationMode;
        set => _confirmationMode = TaskConfirmation.Normalize(value);
    }

    private string ResolveDispatch(string requested, bool side, string after, string continues, RunOf? scheduled, bool bypassDraft)
    {
        if (bypassDraft || side || after.Length > 0 || continues.Length > 0 || scheduled != null) return AgentTools.DispatchImmediate;
        return _confirmationMode switch
        {
            TaskConfirmation.Immediate => AgentTools.DispatchImmediate,
            TaskConfirmation.Always => AgentTools.DispatchConfirm,
            _ => requested is AgentTools.DispatchConfirm or AgentTools.DispatchBuffered ? requested : AgentTools.DispatchImmediate
        };
    }

    /// <summary>True when at least one task counts down to automatic dispatch, also while that is held.</summary>
    public bool HasPendingDispatch
    {
        get { lock (_gate) return _tasks.Any(t => t is { Ended: null, IsDraft: true, Countdown: not null }); }
    }

    /// <summary>
    /// User clicked Send / Send now on a draft card. Launches the sub-agent directly in C# with zero extra main-chat LLM turn.
    /// Returns false if the draft was already dispatched, cancelled, or tasks are disabled.
    /// </summary>
    public Task<bool> SendDraftAsync(string id, CancellationToken token = default)
    {
        AgentTask? task;
        lock (_gate)
        {
            if (_closing || _denied) return Task.FromResult(false);
            task = _tasks.FirstOrDefault(t => t.Id == id && t is { Ended: null, IsDraft: true });
            if (task == null) return Task.FromResult(false);
            task.IsDraft = false;
            EndCountdown(task);
            task.Delivery = Delivery.Sending;
            task.StartedAt = UtcNow;
        }
        Save();
        Changed?.Invoke();
        Sending?.Invoke(task.Label);
        Log.Info($"Task {task.Id} dispatched from draft by user app={task.App}");
        _ = RunAsync(task, stop => DeliverAsync(task, stop));
        return Task.FromResult(true);
    }

    /// <summary>
    /// Checks buffered drafts whose countdown has reached 0 and launches them automatically in C#.
    /// Pure C# — never invokes the main chat model.
    /// </summary>
    public void CheckPendingDispatches()
    {
        List<AgentTask> toStart = [];
        List<AgentTask> dropped = [];
        lock (_gate)
        {
            if (_closing) return;
            var nowUtc = UtcNow;
            var pending = _tasks.Where(t => t is { Ended: null, IsDraft: true, Countdown: not null }).ToList();
            if (pending.Count == 0) return;

            if (_denied)
            {
                foreach (var task in pending)
                {
                    EndCountdown(task);
                    (task.IsDraft, task.Problem, task.Delivery, task.EndedAt, task.Reported) =
                        (false, NotAllowed, Delivery.NotSent, nowUtc, false);
                    task.Ended = "failed";
                    SettleFollowUps(task);
                    dropped.Add(task);
                }
            }
            else
            {
                var running = _tasks.Count(t => t is { Ended: null, Followed: false, ResumeAt: null, IsDraft: false });
                foreach (var task in pending.Where(t => t.DispatchAt <= nowUtc).OrderBy(t => t.DispatchAt))
                {
                    if (running >= MostRunning) break;
                    running++;
                    task.IsDraft = false;
                    EndCountdown(task);
                    task.Delivery = Delivery.Sending;
                    task.StartedAt = nowUtc;
                    toStart.Add(task);
                }
            }
        }

        if (dropped.Count > 0)
        {
            Save();
            Changed?.Invoke();
            ReportReady?.Invoke();
        }

        foreach (var task in toStart)
        {
            Save();
            Changed?.Invoke();
            Sending?.Invoke(task.Label);
            Log.Info($"Task {task.Id} auto-dispatched after countdown app={task.App}");
            _ = RunAsync(task, stop => DeliverAsync(task, stop));
        }
    }

    private bool CancelDraft(AgentTask task)
    {
        lock (_gate)
        {
            if (task is not { IsDraft: true, Ended: null }) return false;
            EndCountdown(task);
            (task.IsDraft, task.Problem, task.Delivery, task.EndedAt, task.Reported, task.Dismissed) =
                (false, "Stopped", Delivery.NotSent, UtcNow, true, true);
            task.Ended = "stopped";
            SettleFollowUps(task);
        }
        Save();
        Changed?.Invoke();
        Log.Info($"Draft task {task.Id} cancelled before dispatch");
        return true;
    }

    /// <summary>Override the proposal before a confirmation or countdown claims the draft.</summary>
    public bool ChangeDraftAgent(string id, string app)
    {
        lock (_gate)
        {
            if (_closing || _denied || _tasks.FirstOrDefault(t => t.Id == id) is not { Ended: null, IsDraft: true } task ||
                ChangeAgent(task, app) != null) return false;
            if (task.Countdown != null) SetCountdown(task);
        }
        Save();
        Changed?.Invoke();
        return true;
    }

    public bool ChangeDraftModel(string id, string app, ModelChoice overrides)
    {
        lock (_gate)
        {
            if (_closing || _denied || _tasks.FirstOrDefault(t => t.Id == id) is not { Ended: null, IsDraft: true } task ||
                task.App != app) return false;
            task.Overrides = Merge(task.Overrides, overrides);
            if (task.Countdown != null) SetCountdown(task);
        }
        Save();
        Changed?.Invoke();
        return true;
    }

    private ToolResult? ChangeAgent(AgentTask task, string app)
    {
        if (task.Chat.Length > 0 || IsOwn(task.Folder) || app.Length == 0)
            return new("Only a new project draft can change agent.", true);
        if (WrongApp(app) is { } wrong) return wrong;
        if (_others.FirstOrDefault(o => o.App == app)?.CannotStart(task.Folder) is { } reason) return new(reason, true);
        if (task.Pc && !IsCodex(app)) return new("Desktop verification requires Codex.", true);
        if (task.App != app) task.Overrides = new();
        task.App = app;
        task.ClientId = IsCodex(app) ? Guid.NewGuid().ToString() : "";
        task.Selection = Localizer.T("Your choice");
        return null;
    }

    private async Task<ToolResult?> TrySteerDraftAsync(AgentTask task, string message, string summary, string notes, string dispatch, string app, ModelChoice overrides, CancellationToken token)
    {
        if (dispatch is not ("" or AgentTools.DispatchImmediate or AgentTools.DispatchConfirm or AgentTools.DispatchBuffered))
            return new($"dispatch has to be \"{AgentTools.DispatchImmediate}\", \"{AgentTools.DispatchConfirm}\" or \"{AgentTools.DispatchBuffered}\".", true);
        if (message.Length > AgentTools.MessageLimit) return new($"Write a message of at most {AgentTools.MessageLimit} characters.", true);
        if (notes.Length > AgentTools.NotesLimit) return new($"Write notes of at most {AgentTools.NotesLimit} characters.", true);
        if (message.Length == 0 && summary.Length == 0 && notes.Length == 0 && dispatch.Length == 0 && app.Length == 0 && overrides.IsDefault)
            return new("Provide updated message, summary, notes, or dispatch for this draft.", true);

        bool launch = false;
        bool buffered = false;
        lock (_gate)
        {
            if (_closing) return new("Skyreach is closing.", true);
            if (task.Ended != null || !task.IsDraft) return null;
            if (app.Length > 0 && ChangeAgent(task, app) is { } error) return error;
            task.Overrides = Merge(task.Overrides, overrides);
            if (message.Length > 0)
            {
                if (task.Chat.Length == 0 && (task.Title.Length == 0 || task.Title == ClaudeSessions.Preview(task.Message)))
                    task.Title = ClaudeSessions.Preview(message);
                task.Message = message;
            }
            if (summary.Length > 0) task.Summary = ClaudeSessions.Preview(summary);
            if (notes.Length > 0) task.DraftNotes = notes;
            if (task.Development is { Requests: { Length: > 0 } requests } entry)
                task.Development = entry with { Requests = [requests[0] with { Summary = task.Label }, .. requests.Skip(1)] };

            if (dispatch == AgentTools.DispatchImmediate)
            {
                if (_denied) return new(NotAllowed, true);
                task.IsDraft = false;
                EndCountdown(task);
                task.Delivery = Delivery.Sending;
                task.StartedAt = UtcNow;
                task.Answering = true;
                launch = true;
            }
            else if (dispatch == AgentTools.DispatchConfirm)
            {
                EndCountdown(task);
            }
            else if (dispatch == AgentTools.DispatchBuffered)
            {
                if (_confirmationMode == TaskConfirmation.Always) EndCountdown(task);
                else SetCountdown(task);
            }
            else if (task.Countdown != null)
            {
                // Amending a buffered draft resets the countdown without spawning a sub-agent.
                SetCountdown(task);
            }
            buffered = task.Countdown != null;
        }

        Save();
        Changed?.Invoke();

        if (launch)
        {
            Log.Info($"Draft task {task.Id} dispatched via steer_task app={task.App}");
            var other = _others.FirstOrDefault(o => o.App == task.App);
            return await LaunchAndSettleAsync(task, side: IsOwn(task.Folder), other, token);
        }

        Log.Info($"Draft task {task.Id} updated in place buffered={buffered}");
        if (buffered)
        {
            return new($"Updated pending draft {task.Id}. Countdown reset to {CountdownSeconds}s. {CountdownRule}Skyreach will launch it automatically unless cancelled or updated again.\n" + Details(task));
        }
        return new($"Updated draft {task.Id}. It is awaiting the user's confirmation. They can click Send on the task card or confirm in chat.\n" + Details(task));
    }

    private async Task<ToolResult> LaunchAndSettleAsync(AgentTask task, bool side, IOtherAgent? other, CancellationToken token)
    {
        Sending?.Invoke(task.Label);
        _ = RunAsync(task, stop => DeliverAsync(task, stop));
        if (await SettleAsync(task, () => task.Delivery == Delivery.Active || !task.Now && task.Delivery == Delivery.Queued || task.ResumeAt != null || task.Ticket != null || Pending(task) && task.Delivery == Delivery.Queued, token) is { } failed)
            return failed == BecameBusy ? Busy(At(task.App, task.Chat, other), task.Title, task.Folder)
                : new($"Task {task.Id} for \"{task.Title}\" ({AppName(task.App)}) failed. {failed}\n" + Details(task), true);

        if (task.ResumeAt is { } resumeAt)
            return new($"Task {task.Id} hit {AppName(task.App)}'s usage limit. Skyreach will resume it automatically at {Time(new DateTimeOffset(resumeAt, TimeSpan.Zero))} unless the user cancels it with stop_task. " +
                "Do not send it again. Tell the user in one sentence, then end your turn.\n" + Details(task));

        var where = side ? "" : $" \"{task.Title}\" ({AppName(task.App)}) in {task.Folder}";
        var delivery = task.Delivery;
        var text = $"Task {task.Id} " + (side ? "runs in a side chat. " : "") + (WaitsFor(task) is { } waits ? $"for{where} is {waits}. It has not started. Skyreach starts it by itself, also after a restart." : delivery switch
        {
            Delivery.Active => side ? "" : $"was delivered to{where}, and that chat has started on it.",
            Delivery.Queued when !task.Now => $"is queued in{where}. It has not started and changes nothing yet. It starts after that chat's current work.",
            Delivery.Queued => side ? "" : $"is in the queue of{where}. That chat has not started on it yet.",
            _ => side ? "" : $"is on its way to{where}. Its delivery is not confirmed yet."
        });
        if (MergeOf(task) is { } merge && IsApart(task) && IsAuto(merge)) text += $" It works in its own worktree on branch {merge.Branch}, from the last commit and without uncommitted changes. Skyreach merges its commits into the local {merge.Target} by itself when it is done and checked.";
        else if (IsApart(task)) text += $" It works in its own worktree on branch {task.Place!.Branch}, because other work goes on in this repository. The project's folder stays as it is until integrate_task.";
        if (Moved(task) is { } moved)
        {
            task.MoveTold = true;
            text += " " + moved + " Tell the user that in a few words. For what follows on this work, use the new chat.";
        }
        if (task.Selection.Length > 0) text += $" Tell the user why {AppName(task.App)} was selected ({task.Selection}).";
        return new(text.TrimEnd() + " Skyreach brings the result to this chat later. " + (side
            ? "Tell the user in a few words that you are looking into it, then end your turn, so they can go on talking."
            : "Tell the user where it went, what you asked for and whether it has started or waits, then end your turn.") + "\n" + Details(task));
    }
}

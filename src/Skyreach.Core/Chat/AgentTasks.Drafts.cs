using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>Pre-dispatch confirmation drafts and 15-second countdown buffers before launching sub-agents.</summary>
public sealed partial class AgentTasks
{
    /// <summary>Default countdown window for clear medium-sized tasks in Smart mode.</summary>
    internal static TimeSpan DispatchBuffer = TimeSpan.FromSeconds(15);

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

    /// <summary>True when at least one task is currently counting down to automatic dispatch.</summary>
    public bool HasPendingDispatch
    {
        get { lock (_gate) return _tasks.Any(t => t is { Ended: null, IsDraft: true, DispatchAt: not null }); }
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
            task.DispatchAt = null;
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
    /// Checks buffered drafts whose 15-second countdown has reached 0 and launches them automatically in C#.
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
            var pending = _tasks.Where(t => t is { Ended: null, IsDraft: true, DispatchAt: not null }).ToList();
            if (pending.Count == 0) return;

            if (_denied)
            {
                foreach (var task in pending)
                {
                    (task.IsDraft, task.DispatchAt, task.Problem, task.Delivery, task.EndedAt, task.Reported) =
                        (false, null, NotAllowed, Delivery.NotSent, nowUtc, false);
                    task.Ended = "failed";
                    SettleFollowUps(task);
                    dropped.Add(task);
                }
            }
            else
            {
                var running = _tasks.Count(t => t is { Ended: null, Followed: false, ResumeAt: null, IsDraft: false });
                foreach (var task in pending.OrderBy(t => t.DispatchAt))
                {
                    if (nowUtc < task.DispatchAt!.Value) continue;
                    if (running >= MostRunning) break;
                    running++;
                    task.IsDraft = false;
                    task.DispatchAt = null;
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
            (task.IsDraft, task.DispatchAt, task.Problem, task.Delivery, task.EndedAt, task.Reported, task.Dismissed) =
                (false, null, "Stopped", Delivery.NotSent, UtcNow, true, true);
            task.Ended = "stopped";
            SettleFollowUps(task);
        }
        Save();
        Changed?.Invoke();
        Log.Info($"Draft task {task.Id} cancelled before dispatch");
        return true;
    }

    /// <summary>
    /// Updates or dispatches a pre-dispatch draft in place without spawning or interrupting a sub-agent.
    /// Returns null if the task is no longer a draft (e.g. launched concurrently) so normal steering can handle it.
    /// </summary>
    private async Task<ToolResult?> TrySteerDraftAsync(AgentTask task, string message, string summary, string notes, string dispatch, CancellationToken token)
    {
        if (dispatch is not ("" or AgentTools.DispatchImmediate or AgentTools.DispatchConfirm or AgentTools.DispatchBuffered))
            return new($"dispatch has to be \"{AgentTools.DispatchImmediate}\", \"{AgentTools.DispatchConfirm}\" or \"{AgentTools.DispatchBuffered}\".", true);
        if (message.Length > AgentTools.MessageLimit) return new($"Write a message of at most {AgentTools.MessageLimit} characters.", true);
        if (notes.Length > AgentTools.NotesLimit) return new($"Write notes of at most {AgentTools.NotesLimit} characters.", true);
        if (message.Length == 0 && summary.Length == 0 && notes.Length == 0 && dispatch.Length == 0)
            return new("Provide updated message, summary, notes, or dispatch for this draft.", true);

        bool launch = false;
        bool buffered = false;
        lock (_gate)
        {
            if (_closing) return new("Skyreach is closing.", true);
            if (task.Ended != null || !task.IsDraft) return null;
            if (message.Length > 0)
            {
                if (task.Chat.Length == 0 && (task.Title.Length == 0 || task.Title == ClaudeSessions.Preview(task.Message)))
                    task.Title = ClaudeSessions.Preview(message);
                task.Message = message;
            }
            if (summary.Length > 0) task.Summary = ClaudeSessions.Preview(summary);
            if (notes.Length > 0) task.DraftNotes = notes;

            if (dispatch == AgentTools.DispatchImmediate)
            {
                if (_denied) return new(NotAllowed, true);
                task.IsDraft = false;
                task.DispatchAt = null;
                task.Delivery = Delivery.Sending;
                task.StartedAt = UtcNow;
                task.Answering = true;
                launch = true;
            }
            else if (dispatch == AgentTools.DispatchConfirm)
            {
                task.DispatchAt = null;
            }
            else if (dispatch == AgentTools.DispatchBuffered)
            {
                task.DispatchAt = _confirmationMode == TaskConfirmation.Always ? null : UtcNow + DispatchBuffer;
            }
            else if (task.DispatchAt != null)
            {
                // Amending a buffered draft resets the 15-second countdown without spawning a sub-agent.
                task.DispatchAt = UtcNow + DispatchBuffer;
            }
            buffered = task.DispatchAt != null;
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
            var seconds = Math.Max(1, (int)Math.Ceiling(DispatchBuffer.TotalSeconds));
            return new($"Updated pending draft {task.Id}. Countdown reset to {seconds}s. Skyreach will launch it automatically unless cancelled or updated again.\n" + Details(task));
        }
        return new($"Updated draft {task.Id}. It is awaiting the user's confirmation. They can click Send on the task card or confirm in chat.\n" + Details(task));
    }

    private async Task<ToolResult> LaunchAndSettleAsync(AgentTask task, bool side, IOtherAgent? other, CancellationToken token)
    {
        Sending?.Invoke(task.Label);
        _ = RunAsync(task, stop => DeliverAsync(task, stop));
        if (await SettleAsync(task, () => task.Delivery == Delivery.Active || !task.Now && task.Delivery == Delivery.Queued || task.ResumeAt != null, token) is { } failed)
            return failed == BecameBusy ? Busy(At(task.App, task.Chat, other), task.Title, task.Folder)
                : new($"Task {task.Id} for \"{task.Title}\" ({AppName(task.App)}) failed. {failed}\n" + Details(task), true);

        if (task.ResumeAt is { } resumeAt)
            return new($"Task {task.Id} hit {AppName(task.App)}'s usage limit. Skyreach will resume it automatically at {Time(new DateTimeOffset(resumeAt, TimeSpan.Zero))} unless the user cancels it with stop_task. " +
                "Do not send it again. Tell the user in one sentence, then end your turn.\n" + Details(task));

        var where = side ? "" : $" \"{task.Title}\" ({AppName(task.App)}) in {task.Folder}";
        var delivery = task.Delivery;
        var text = $"Task {task.Id} " + (side ? "runs in a side chat. " : "") + delivery switch
        {
            Delivery.Active => side ? "" : $"was delivered to{where}, and that chat has started on it.",
            Delivery.Queued when !task.Now => $"is queued in{where}. It has not started and changes nothing yet. It starts after that chat's current work.",
            Delivery.Queued => side ? "" : $"is in the queue of{where}. That chat has not started on it yet.",
            _ => side ? "" : $"is on its way to{where}. Its delivery is not confirmed yet."
        };
        if (Moved(task) is { } moved)
        {
            task.MoveTold = true;
            text += " " + moved + " Tell the user that in a few words. For what follows on this work, use the new chat.";
        }
        return new(text.TrimEnd() + " Skyreach brings the result to this chat later. " + (side
            ? "Tell the user in a few words that you are looking into it, then end your turn, so they can go on talking."
            : "Tell the user where it went, what you asked for and whether it has started or waits, then end your turn.") + "\n" + Details(task));
    }
}

using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

/// <summary>What the user sees about a task. Each value is only used when LiveAI knows it.</summary>
public enum AgentTaskStage
{
    /// <summary>It is sent when another task is completed.</summary>
    WaitsForTask,
    /// <summary>LiveAI was restarted and looks for its turn again.</summary>
    Reconnecting,
    Sending, Queued, Working,
    /// <summary>Nothing shows whether a long command runs or the user is needed.</summary>
    Quiet,
    NeedsUser, Unconfirmed, Completed, Failed, Stopped, NoLongerFollowed
}

/// <summary>A message that was added to a task while it ran, such as a correction.</summary>
public sealed record AgentTaskChange(string Text, Delivery State);

/// <summary>One task as the overlay lists it.</summary>
public sealed record AgentTaskView(string Id, string App, string AppName, string ChatId, string Title, string Project, string Summary, AgentTaskStage Stage,
    string Note, string Problem, string WaitsFor, DateTime Since, DateTime? Ended, bool Followed, bool CanStop, bool CanRetry, IReadOnlyList<AgentTaskChange> Changes);

/// <summary>What the overlay shows of the tasks and what the user can do with them, and the tasks that wait for another one.</summary>
public sealed partial class AgentTasks
{
    private const int ShownEnded = 10;
    internal const string FirstUnknown = "LiveAI no longer knows the task this one waited for, so it was not sent.",
        FirstNotCompleted = "It was not sent, because the task before it was not completed.",
        NotAllowed = "It was not sent, because giving work to other chats is turned off in Settings.";

    /// <summary>Something in <see cref="Snapshot"/> may be different. Can come from any thread.</summary>
    public event Action? Changed;

    /// <summary>What still runs first, then what ended last. A task that a busy chat did not take is left out: the agent sent it another way.</summary>
    public IReadOnlyList<AgentTaskView> Snapshot()
    {
        lock (_gate)
        {
            var shown = _tasks.Where(t => !t.Dismissed && t.Problem != BecameBusy).ToList();
            return shown.Where(t => t.Ended == null).Reverse().Concat(shown.Where(t => t.Ended != null).OrderByDescending(t => t.EndedAt).Take(ShownEnded)).Select(View).ToList();
        }
    }

    private AgentTaskView View(AgentTask task) => new(task.Id, task.App, AppName(task.App), task.Chat, task.Title, IsOwn(task.Folder) ? "" : Path.GetFileName(task.Folder), task.Label,
        Stage(task), task.Note, task.Problem ?? "", task.After is { } first ? _tasks.FirstOrDefault(t => t.Id == first)?.Label ?? first : "",
        task.StartedAt ?? task.Created, task.EndedAt, task.Followed, task.CanStop, CanRetry(task),
        task.Added.Select(a => new AgentTaskChange(FirstText(a.Summary, ClaudeSessions.Preview(a.Text)), a.State)).ToList());

    private static AgentTaskStage Stage(AgentTask task) => task switch
    {
        { Ended: "completed" } => AgentTaskStage.Completed,
        { Ended: "stopped" } => AgentTaskStage.Stopped,
        { Ended: "no longer followed" } => AgentTaskStage.NoLongerFollowed,
        { Ended: not null, Delivery: Delivery.Unconfirmed } => AgentTaskStage.Unconfirmed,
        { Ended: not null } => AgentTaskStage.Failed,
        { After: not null } => AgentTaskStage.WaitsForTask,
        { Note: CodexAppServerBackend.NoProgress } => AgentTaskStage.Quiet,
        { Note.Length: > 0 } => AgentTaskStage.NeedsUser,
        { Works: true } or { Delivery: Delivery.Active } => AgentTaskStage.Working,
        { Rejoined: true } => AgentTaskStage.Reconnecting,
        { Followed: true } => AgentTaskStage.Working,
        { Delivery: Delivery.Queued } => AgentTaskStage.Queued,
        { Delivery: Delivery.Unconfirmed } => AgentTaskStage.Unconfirmed,
        _ => AgentTaskStage.Sending
    };

    /// <summary>Only what certainly never arrived can be sent again, or the other agent would get it twice.</summary>
    private bool CanRetry(AgentTask task) => !_denied && task is { Ended: "failed", Delivery: Delivery.NotSent, Followed: false, Message.Length: > 0 };

    /// <summary>The user clicked Stop. False when LiveAI could not stop it.</summary>
    public async Task<bool> StopTaskAsync(string id, CancellationToken token = default)
    {
        var stopped = !(await StopAsync(id, token)).Error;
        Changed?.Invoke();
        return stopped;
    }

    /// <summary>The user clicked Retry on a task that never arrived. False when it still could not be sent.</summary>
    public async Task<bool> RetryAsync(string id, CancellationToken token = default)
    {
        AgentTask? task;
        lock (_gate)
        {
            task = _tasks.FirstOrDefault(t => t.Id == id && !t.Dismissed);
            if (task == null || !CanRetry(task)) return false;
            // A second click finds nothing to send.
            task.Dismissed = true;
        }
        var isNew = task.Chat.Length == 0;
        ToolResult? result = null;
        try
        {
            result = await SendAsync(isNew && !IsOwn(task.Folder) ? task.App : "", task.Chat, !isNew ? "" : IsOwn(task.Folder) ? AgentTools.Side : task.Folder,
                task.Message, isNew || task.Now ? AgentTools.Now : AgentTools.Queue, task.Summary, "", token);
        }
        catch (Exception error) when (error is CodexAppServerException or OperationCanceledException or IOException or AgentError or ClaudeError)
        {
            Log.Warning($"Task {id} could not be sent again ({error.GetType().Name}).");
        }
        finally
        {
            // Without another line for it, the old one stays.
            lock (_gate)
                if (result is not { Error: false } && !_tasks.Any(t => t != task && t.Message == task.Message && t.Created > task.EndedAt && t.Problem != BecameBusy)) task.Dismissed = false;
            Changed?.Invoke();
        }
        return result is { Error: false };
    }

    /// <summary>Take a task that has ended off the list. Its result still comes.</summary>
    public void Dismiss(string id)
    {
        lock (_gate)
            if (_tasks.FirstOrDefault(t => t.Id == id && t.Ended != null) is { } task) task.Dismissed = true;
        Changed?.Invoke();
    }

    // Tasks that wait for another one

    /// <summary>
    /// The user asked for these together with the task that has just ended, so no report decides about them. Call it inside the lock. The returned
    /// tasks have to be started after this is saved, or a restart would send them again.
    /// </summary>
    private List<AgentTask> SettleFollowUps(AgentTask first)
    {
        var waiting = _tasks.Where(t => t.Ended == null && t.After == first.Id).ToList();
        if (waiting.Count == 0) return [];
        if (first.Ended == "completed" && !_denied)
        {
            foreach (var task in waiting) (task.After, task.Delivery, task.StartedAt) = (null, Delivery.Sending, DateTime.UtcNow);
            first.Next = "LiveAI now sends what the user had asked for to follow this task. Do not send it again: " + Names(waiting);
            return waiting;
        }
        var problem = first.Ended == "completed" ? NotAllowed : FirstNotCompleted;
        foreach (var task in waiting) DropFollowUp(task, problem, report: false);
        first.Next = "What was to follow this task was not sent" + (first.Ended == "completed" ? ", because giving work to other chats is turned off in Settings: " : ": ") + Names(waiting);
        return [];

        static string Names(List<AgentTask> tasks) => string.Join("; ", tasks.Select(t => $"{t.Label} (task {t.Id})"));
    }

    private void StartFollowUps(List<AgentTask> tasks)
    {
        foreach (var task in tasks)
        {
            Log.Info($"Task {task.Id} starts, because the task before it is completed");
            _ = RunAsync(task, stop => DeliverAsync(task, stop));
        }
    }

    /// <summary>A task that waits for another one will not be sent, and neither will what waits for it.</summary>
    private void DropFollowUp(AgentTask task, string problem, bool report, string ending = "failed")
    {
        lock (_gate)
        {
            if (task.Ended != null) return;
            (task.After, task.Problem, task.Delivery, task.EndedAt, task.Reported) = (null, problem, Delivery.NotSent, DateTime.UtcNow, !report);
            task.Ended = ending;
            SettleFollowUps(task);
        }
    }

    private bool CancelFollowUp(AgentTask task)
    {
        lock (_gate)
        {
            if (task is not { After: not null, Ended: null }) return false;
            DropFollowUp(task, "Stopped", report: false, "stopped");
        }
        Save();
        Changed?.Invoke();
        return true;
    }
}

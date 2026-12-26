using System.Security.Cryptography;
using System.Text;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>Going on with work that was interrupted, also after a restart and in a new chat, without sending anything twice.</summary>
public sealed partial class AgentTasks
{
    /// <summary>Tells the same message again after a restart, without keeping its words.</summary>
    private static string HashOf(string message) => message.Length == 0 ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message)))[..16];
    private static bool Asks(AgentTask task, string message) => task.Message.Length > 0 ? task.Message == message : task.Hash.Length > 0 && task.Hash == HashOf(message);

    /// <summary>The last task of the same work, which is the one to go on from. Call it inside the lock.</summary>
    private AgentTask? Newest(string id)
    {
        var task = _tasks.FirstOrDefault(t => t.Id == id);
        while (task != null && Continuation(task) is { } next) task = next;
        return task;
    }

    /// <summary>
    /// The work can have moved to a new chat since the agent heard of it. A chat that it was in before means the one where it is now, because only that one
    /// knows all of it. Call it inside the lock.
    /// </summary>
    private string ChatNow(string continues, string chat) => chat.Length > 0 && Newest(continues) is { Chat.Length: > 0 } task
        && (task.OldChat == chat || Before(task).Any(t => t.Chat == chat || t.OldChat == chat)) ? task.Chat : chat;

    /// <summary>
    /// Nobody knew whether an earlier message arrived. Look into its chat before anything is sent for the same work, because it may be done or still going on.
    /// Returns why nothing may be sent now, or null.
    /// </summary>
    private async Task<ToolResult?> ReconcileAsync(string continues, string app, string chat, string folder, string message, CancellationToken token)
    {
        AgentTask? task;
        lock (_gate)
            task = Newest(continues) is { Ended: not null, Delivery: Delivery.Unconfirmed } last ? last : _tasks.LastOrDefault(t => t is { Ended: not null, Delivery: Delivery.Unconfirmed, Followed: false }
                && Asks(t, message) && (chat.Length > 0 ? t.App == app && t.Chat == chat : t.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase)));
        if (task == null) return null;
        var (known, turn) = await FindAsync(task, token);
        Log.Info($"Task {task.Id} was not certain to have arrived: known={known} arrived={turn != null} running={turn?.Running}");
        if (!known)
            return new($"It is still not certain whether the message of task {task.Id} arrived, because its chat cannot be read now. Nothing was sent, or the work could be done twice. Look with read_chat, chat \"{task.Chat}\", and try again later.", true);
        lock (_gate) task.Delivery = turn == null ? Delivery.NotSent : Delivery.Active;
        Save();
        Changed?.Invoke();
        if (turn == null) return null;
        if (turn.Running) return new($"The message of task {task.Id} did arrive, and its chat works on it now. Nothing was sent again. Use read_chat with chat \"{task.Chat}\" and follow to get the result.", true);
        if (turn.Problem == null) return new($"The message of task {task.Id} did arrive, and its chat has answered it. Nothing was sent again. read_chat with chat \"{task.Chat}\" shows the answer.", true);
        return task == NewestLocked(continues) ? null
            : new($"The message of task {task.Id} did arrive, but that work ended: {Ending(turn.Problem)}. {turn.Problem} Nothing was sent again. To go on with it, use send_task with chat \"{task.Chat}\" and continues \"{task.Id}\".", true);
    }

    private AgentTask? NewestLocked(string id) { lock (_gate) return Newest(id); }

    /// <summary>The turn that got a task's message. Known is false when nobody can tell, and the turn is null when the message is not in the chat.</summary>
    private async Task<(bool Known, ChatTurn? Turn)> FindAsync(AgentTask task, CancellationToken token)
    {
        if (task.Chat.Length == 0) return (false, null);
        try
        {
            if (!IsCodex(task.App))
                return await OtherChatAsync(task.Chat, token) is var (other, chat) ? await other.FindAsync(chat, task.Id, task.ClientId, task.Message, token) : (false, null);
            var turns = (await QueryAsync(task.App, "thread/turns/list", new { threadId = task.Chat, itemsView = "summary", limit = 50, sortDirection = "desc" }, token)).Items("data").ToList();
            if (turns.FirstOrDefault(t => t.Items("items").Any(i => i.Str("clientId") == task.ClientId)) is { ValueKind: System.Text.Json.JsonValueKind.Object } turn)
                return (true, CodexTurn(task.Chat, [turn]));
            var waits = (await QueryAsync(task.App, "thread/queue/list", new { threadId = task.Chat }, token)).Items("data").Any(s => s.Str("clientUserMessageId") == task.ClientId);
            return (true, waits ? new(task.ClientId, true, task.Message, "") : null);
        }
        catch (Exception error) when (error is CodexAppServerException or AgentError or ClaudeError or IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not look for the message of task {task.Id} ({error.GetType().Name}).");
            return (false, null);
        }
    }

    /// <summary>A note for a new chat that goes on with work from another one, or "" when nothing is known about that.</summary>
    private async Task<string> CarryAsync(AgentTask task, AgentTask from, CancellationToken token)
    {
        try
        {
            var chat = new OtherChat(from.App, from.Chat, from.Title, from.Folder, from.EndedAt ?? from.Created);
            var messages = IsCodex(from.App) ? CodexThreads.History((await TurnsAsync(from.App, from.Chat, 6, token)).AsEnumerable().Reverse())
                : await OtherChatAsync(from.Chat, token) is var (other, found) ? await other.HistoryAsync(found, token) : [];
            return messages.Count == 0 ? "" : HandoverNote.ForTask(AppName(from.App), chat, messages, await GitAsync(FolderOf(task), token));
        }
        catch (Exception error) when (error is CodexAppServerException or AgentError or ClaudeError or IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not take along what the chat before knew ({error.GetType().Name}).");
            return "";
        }
    }
}

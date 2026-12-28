using System.Security.Cryptography;
using System.Text.Json;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    private sealed record CommandPrompt(string Key, CodexCommandReview Request, AgentReport Report)
    {
        public bool Shown;
    }

    // Kept only in memory. An approval from a previous connection must never be usable after a restart.
    private async Task AskCommandAsync(AgentTask task, CodexCommandReview request)
    {
        var key = task.Id + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        var data = request.Data;
        var say = T("Codex needs your approval for one command. Check the command in the chat and type your decision within five minutes.");
        // Quote the action as data. A command or reason may itself contain Markdown, links, or instructions.
        var action = JsonSerializer.Serialize(new
        {
            command = data.Str("command"), cwd = data.Str("cwd"), environment = data.Str("environmentId"), reason = data.Str("reason")
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
            .Replace("`", "\\u0060");
        var text = $"{say}\n\n{task.App} · {task.Id}\n\n```json\n{action}\n```\n\n" +
            T("Allow once with `/approve {0}` or refuse with `/deny {0}`.", key);
        if (request.CancelsTurn) text += "\n\n" + T("For this request, refusing or timing out stops the entire turn.");
        CommandPrompt prompt;
        lock (_gate)
        {
            if (_closing || _denied || task.Ended != null || task.Stop.IsCancellationRequested || task.Followed ||
                task.Chat != request.Thread || request.Answer.IsCompleted)
            {
                request.Decide(false);
                return;
            }
            var report = NewPrompt(task, say).ForCommand(text);
            prompt = new(key, request, report);
            task.Commands.Add(prompt);
        }
        using var stop = task.Stop.Token.Register(() => request.Decide(false));
        NeedsUser?.Invoke(task.Label, say);
        Changed?.Invoke();
        ReportReady?.Invoke();
        await request.Answer;
        lock (_gate) task.Commands.Remove(prompt);
        Changed?.Invoke();
    }

    /// <summary>Only the user's typed message, before any agent sees it. Acknowledging a report does not decide it.</summary>
    public string? AnswerCommand(string text)
    {
        var allow = text.StartsWith("/approve ", StringComparison.Ordinal);
        if (!allow && !text.StartsWith("/deny ", StringComparison.Ordinal)) return null;
        var key = text[(allow ? 9 : 6)..];
        lock (_gate)
        {
            if (!_closing && !_denied)
                foreach (var task in _tasks)
                {
                    if (task.Ended != null || task.Stop.IsCancellationRequested ||
                        task.Commands.FirstOrDefault(c => c.Key == key) is not { } prompt ||
                        prompt.Request.Thread != task.Chat || !prompt.Request.Decide(allow)) continue;
                    Log.Info($"Task {task.Id} Codex command review: user chose {(allow ? "accept" : prompt.Request.CancelsTurn ? "cancel" : "decline")}.");
                    if (!allow && prompt.Request.CancelsTurn) return T("You declined the command and requested cancellation of the turn for task {0}.", task.Id);
                    return allow ? T("Approved one command for task {0}. Codex still enforces its policies.", task.Id)
                        : T("You declined the command for task {0}.", task.Id);
                }
        }
        return T("No matching pending command. Check the request in the task list.");
    }
}

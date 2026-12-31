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
        var say = request.IsMcp
            ? T("Codex needs approval for one MCP tool call. Check the server, tool and arguments within five minutes.")
            : T("Codex needs your approval for one command. Check the command in the chat and decide within five minutes.");
        // Quote the action as data. A command or reason may itself contain Markdown, links, or instructions.
        var meta = data.Prop("_meta");
        object details = request.IsMcp ? new
        {
            server = data.Str("serverName"), environment = data.Str("environmentId"), connector = meta.Str("connector_id"),
            tool = meta.Str("tool_name"), arguments = meta.Prop("tool_params"), message = data.Str("message")
        } : new
        {
            command = data.Str("command"), cwd = data.Str("cwd"), environment = data.Str("environmentId"), reason = data.Str("reason")
        };
        var action = JsonSerializer.Serialize(details, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
            .Replace("`", "\\u0060");
        var text = $"{say}\n\n{task.App} · {task.Id}\n\n```json\n{action}\n```";
        if (request.CancelsTurn) text += "\n\n" + T("For this request, refusing or timing out stops the entire turn.");
        text += "\n\n" + T("Use the buttons or, for a single request, say “Approve once” or “Deny approval”.") +
            "\n\n" + T("Allow once with `/approve {0}` or refuse with `/deny {0}`.", key);
        CommandPrompt prompt;
        TestGrant? grant;
        lock (_gate)
        {
            if (_closing || _denied || task.Ended != null || task.Stop.IsCancellationRequested || task.Followed ||
                task.Chat != request.Thread || request.Answer.IsCompleted)
            {
                request.Cancel();
                return;
            }
            var report = NewPrompt(task, say).ForCommand(text, request.Answer, request.CancelsTurn, assess: !request.IsMcp);
            prompt = new(key, request, report);
            task.Commands.Add(prompt);
            grant = !request.IsMcp && task.Grant is { Reserved: null } available ? available : null;
            if (grant != null) grant.Reserved = request;
            else task.Grant = null;
        }
        using var stop = task.Stop.Token.Register(request.Cancel);
        NeedsUser?.Invoke(task.Label, say);
        Changed?.Invoke();
        ReportReady?.Invoke();
        // MCP arguments stay in the local prompt. Never pass them to the command reviewer or a test grant.
        if (!request.IsMcp) _ = AssessCommandAsync(task, prompt, grant);
        await request.Answer;
        lock (_gate) task.Commands.Remove(prompt);
        Changed?.Invoke();
    }

    // Called under _gate. Include requests not yet displayed when checking for ambiguity.
    private IEnumerable<(AgentTask Task, CommandPrompt Prompt)> PendingCommands()
    {
        if (_closing || _denied) yield break;
        foreach (var task in _tasks)
        {
            if (task.Ended != null || task.Stop.IsCancellationRequested || task.Followed) continue;
            foreach (var prompt in task.Commands)
                if (!prompt.Request.Answer.IsCompleted && prompt.Request.Thread == task.Chat)
                    yield return (task, prompt);
        }
    }

    internal readonly record struct CommandFocus(AgentReport? Only, bool Multiple);

    /// <summary>Capture at the start of speech. A later request cannot inherit an earlier utterance.</summary>
    internal CommandFocus CaptureCommand()
    {
        lock (_gate)
        {
            var choices = PendingCommands().Take(2).ToArray();
            return new(choices.Length == 1 && choices[0].Prompt.Shown ? choices[0].Prompt.Report : null, choices.Length > 1);
        }
    }

    internal string AnswerSpokenCommand(CommandFocus start, bool allow)
    {
        lock (_gate)
        {
            var now = CaptureCommand();
            if (start.Multiple || now.Multiple)
                return T("Several commands need approval. Choose the buttons on the intended message.");
            return start.Only != null && ReferenceEquals(start.Only, now.Only) ? AnswerCommand(start.Only, allow) : NoCommand;
        }
    }

    // Only the original in-memory report can act. Its text, task id and saved copies cannot.
    internal string AnswerCommand(AgentReport report, bool allow) =>
        DecideCommand(p => p.Shown && ReferenceEquals(p.Report, report), allow);

    /// <summary>The user's typed fallback. Acknowledging a report does not decide it.</summary>
    public string? AnswerCommand(string text)
    {
        var allow = text.StartsWith("/approve ", StringComparison.Ordinal);
        if (!allow && !text.StartsWith("/deny ", StringComparison.Ordinal)) return null;
        var key = text[(allow ? 9 : 6)..];
        return DecideCommand(p => p.Key == key, allow);
    }

    private static string NoCommand => T("No matching pending command. Check the request in the task list.");

    private string DecideCommand(Func<CommandPrompt, bool> matches, bool allow)
    {
        lock (_gate)
            foreach (var (task, prompt) in PendingCommands())
            {
                if (!matches(prompt) || !prompt.Request.Decide(allow)) continue;
                task.Grant = null;
                if (prompt.Request.IsMcp)
                    return allow ? T("Approved one MCP tool call for task {0}.", task.Id)
                        : T("Declined the MCP tool call for task {0}.", task.Id);
                Log.Info($"Task {task.Id} Codex command review: manual {(allow ? "accept" : prompt.Request.CancelsTurn ? "cancel" : "decline")}.");
                if (!allow && prompt.Request.CancelsTurn) return T("You declined the command and requested cancellation of the turn for task {0}.", task.Id);
                return allow ? T("Approved one command for task {0}. Codex still enforces its policies.", task.Id)
                    : T("You declined the command for task {0}.", task.Id);
            }
        return NoCommand;
    }
}

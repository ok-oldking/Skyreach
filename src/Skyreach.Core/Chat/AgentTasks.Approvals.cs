using System.Security.Cryptography;
using System.Text.Json;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    private sealed record CommandPrompt(string Key, CodexCommandReview Request, AgentReport Report, bool Admin = false)
    {
        public bool Shown;
    }

    // Kept only in memory. An approval from a previous connection must never be usable after a restart.
    private async Task AskCommandAsync(AgentTask task, CodexCommandReview request)
    {
        var key = task.Id + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        var data = request.Data;
        var say = T("Codex needs your approval for one command. Check the command in the chat and decide within five minutes.");
        // Quote the action as data. A command or reason may itself contain Markdown, links, or instructions.
        var action = JsonSerializer.Serialize(new
        {
            command = data.Str("command"), cwd = data.Str("cwd"), environment = data.Str("environmentId"), reason = data.Str("reason")
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
            .Replace("`", "\\u0060");
        var text = $"{say}\n\n{task.App} · {task.Id}\n\n```json\n{action}\n```";
        if (request.CancelsTurn) text += "\n\n" + T("For this request, refusing or timing out stops the entire turn.");
        text += "\n\n" + T("Use the buttons or, for a single request, say “Approve once” or “Deny approval”.") +
            "\n\n" + T("Allow once with `/approve {0}` or refuse with `/deny {0}`.", key);
        using var stop = task.Stop.Token.Register(() => request.Decide(false));
        CommandAssessment? assessment = null;
        var assessed = false;
        bool automatic;
        lock (_gate) automatic = _approveSafe && task.Grant is not { Reserved: null };
        if (automatic)
        {
            // The user hears of a command only when it needs them.
            (var concern, assessment) = await ApproveSafeAsync(task, request);
            Changed?.Invoke();
            if (request.Answer.IsCompleted) return;
            assessed = assessment != null;
            text += "\n\n" + T("Not approved automatically: {0}", SafeCommand.Explain(concern));
            Log.Info($"Task {task.Id} Codex command review: left to the user ({concern}).");
            lock (_gate) if (task.Ended == null) Decided(task, T("Left to you: a command. {0}", SafeCommand.Explain(concern)));
        }
        CommandPrompt prompt;
        TestGrant? grant;
        lock (_gate)
        {
            if (_closing || _denied || task.Ended != null || task.Stop.IsCancellationRequested || task.Followed ||
                task.Chat != request.Thread || request.Answer.IsCompleted)
            {
                request.Decide(false);
                return;
            }
            var report = NewPrompt(task, say).ForCommand(text, request.Answer, request.CancelsTurn);
            prompt = new(key, request, report);
            task.Commands.Add(prompt);
            CountWait(task);
            grant = task.Grant is { Reserved: null } available ? available : null;
            if (grant != null) grant.Reserved = request;
            else task.Grant = null;
        }
        NeedsUser?.Invoke(task.Label, say);
        Changed?.Invoke();
        ReportReady?.Invoke();
        if (assessed && grant == null) prompt.Report.Check!.TrySetResult((assessment, false));
        else _ = AssessCommandAsync(task, prompt, grant);
        await request.Answer;
        lock (_gate)
        {
            task.Commands.Remove(prompt);
            CountWait(task);
        }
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
                if (!prompt.Request.Answer.IsCompleted && (prompt.Admin || prompt.Request.Thread == task.Chat))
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
            // A misheard word must not give administrator rights.
            if (allow && start.Only != null && PendingCommands().Any(p => p.Prompt.Admin && ReferenceEquals(p.Prompt.Report, start.Only)))
                return T("Administrator rights cannot be approved by voice. Use the button on the message.");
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
                if (prompt.Admin)
                {
                    Log.Info($"Task {task.Id} administrator MCP start: user {(allow ? "approved" : "declined")}.");
                    return allow ? T("Approved one start as administrator for task {0}.", task.Id) : T("You declined the start as administrator for task {0}.", task.Id);
                }
                task.Grant = null;
                if (!allow) RememberRefusal(task, prompt.Request, SafeCommand.Mentioned(prompt.Request.Data.Str("command")), byUser: true);
                Log.Info($"Task {task.Id} Codex command review: manual {(allow ? "accept" : prompt.Request.CancelsTurn ? "cancel" : "decline")}.");
                if (!allow && prompt.Request.CancelsTurn) return T("You declined the command and requested cancellation of the turn for task {0}.", task.Id);
                return allow ? T("Approved one command for task {0}. Codex still enforces its policies.", task.Id)
                    : T("You declined the command for task {0}.", task.Id);
            }
        return NoCommand;
    }
}

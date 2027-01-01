using System.Diagnostics;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    internal Func<CommandReviewer?>? MainReviewer { get; set; }
    internal TimeSpan AssessmentTimeout { get; init; } = TimeSpan.FromSeconds(15);

    // This lives on the original task instance only. It never goes to an agent, saved state or a continuation.
    private sealed record TestGrant(string Session, string MainThread, ICodexAppServer Server, long Inputs, string Client, string Chat, string App, string Message,
        LocalTestOperation Operation, long Granted)
    {
        // Reserved by the first callback even if it is later withdrawn, refused or times out.
        public CodexCommandReview? Reserved;

        public bool Covers(AgentTask task, CommandReviewer main, CodexCommandReview request) =>
            ReferenceEquals(Reserved, request) && main.Session == Session && main.Thread == MainThread &&
            ReferenceEquals(main.Server, Server) && main.Inputs == Inputs && request.Received > Granted &&
            Stopwatch.GetElapsedTime(Granted) < TimeSpan.FromMinutes(5) &&
            task.ClientId == Client && task.App == App && task.Message == Message && task.Added.Count == 0 &&
            task.Folder == Operation.Folder && task.Place is not { IsOwn: true } && task.Chat == Chat && Chat == request.Thread &&
            task.RanHere && !task.Dismissed && !task.Followed && !task.Stop.IsCancellationRequested && task.Ended == null;
    }

    // Called only by the local composer with the task the user opened. No agent tool can issue a grant.
    internal string AuthorizeTest(string session, string? id, string scope)
    {
        var main = MainReviewer?.Invoke();
        lock (_gate)
        {
            if (_closing || _denied || _tasks.FirstOrDefault(t => t.Id == id) is not { Ended: null } task
                || !IsCodex(task.App) || task.Followed || task.Scheduled != null || task.Stop.IsCancellationRequested)
                return T("Open the intended Codex task first.");
            task.Grant = null;
            if (scope == "off") return T("Automatic approval is off for this task.");
            if (main == null || main.Session != session || task.Added.Count != 0 || task.Read || task.Place is { IsOwn: true } ||
                task.Pc || task.Dismissed || task.Rejoined || !task.RanHere || task.Chat.Length == 0 ||
                task.Checking.Count != 0 || task.Commands.Count != 0 || task.ClientId.Length == 0)
                return T("No authorization saved. Use an idle Codex main chat before a command requests approval.");
            if (LocalTestOperation.Parse(task.Folder, scope) is not { } operation)
                return T("Use /authorize-test tcp PORT or /authorize-test rust FILE SHA256 TEST in a local project.");
            task.Grant = new(session, main.Thread, main.Server, main.Inputs, task.ClientId, task.Chat, task.App, task.Message, operation, Stopwatch.GetTimestamp());
            Log.Info($"Task {task.Id} received one local test authorization.");
            return T("Task {0} may run this once within five minutes after a low-risk review: {1}", task.Id, operation.Script);
        }
    }

    private async Task AssessCommandAsync(AgentTask task, CommandPrompt prompt, TestGrant? grant)
    {
        var request = prompt.Request;
        var check = prompt.Report.Check!;
        CommandAssessment? assessment = null;
        var automatic = false;
        using var timeout = new CancellationTokenSource(AssessmentTimeout, _clock);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(task.Stop.Token, _shutdown.Token, timeout.Token);
        try
        {
            (var concern, assessment, var main) = await ReviewAsync(request, CommandConcern.None, limit.Token, wait: false);
            if (concern != CommandConcern.None || main == null || grant == null ||
                request.Answer.IsCompleted || limit.IsCancellationRequested) return;

            // Here the guardian can veto an action, never authorize one. Only ApproveSafeAsync goes further, when the user turned that on. Recheck the whole command locally,
            // including the file on disk, and consume the grant and callback together under the task lock.
            if (!await Task.Run(() => grant.Operation.Matches(request), limit.Token).WaitAsync(limit.Token)) return;
            if (!main.Current() || MainReviewer?.Invoke() is not { } latest || latest.Session != main.Session ||
                latest.Thread != main.Thread || latest.Server != main.Server || latest.Inputs != main.Inputs) return;
            lock (_gate)
            {
                if (_closing || _denied || limit.IsCancellationRequested || !ReferenceEquals(task.Grant, grant) ||
                    !grant.Covers(task, main, request) || !task.Commands.Contains(prompt) ||
                    RefusalOf(task, request, SafeCommand.Mentioned(request.Data.Str("command"))) != CommandConcern.None ||
                    !request.Decide(true)) return;
                task.Grant = null;
                automatic = true;
                Decided(task, T("Approved once automatically, as you allowed with /authorize-test."));
                Log.Info($"Task {task.Id} Codex command review: automatic accept once after local and main chat checks.");
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A review failure never answers the pending RPC. Do not log request content or server error messages.
            Log.Info($"Task {task.Id} command assessment unavailable ({error.GetType().Name}).");
        }
        finally
        {
            lock (_gate)
                if (grant != null && ReferenceEquals(task.Grant, grant)) task.Grant = null;
            limit.Cancel();
            check.TrySetResult((assessment, automatic));
        }
    }
}

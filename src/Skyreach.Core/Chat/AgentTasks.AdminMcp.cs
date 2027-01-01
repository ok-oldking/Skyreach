using System.Security.Cryptography;
using System.Text.Json;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    internal AdminMcp AdminMcp { get; init; } = new();
    internal static readonly TimeSpan AdminDecision = TimeSpan.FromMinutes(5);
    /// <summary>One call answers before its client gives up on it. The next one goes on waiting for the same start.</summary>
    internal static readonly TimeSpan AdminCall = TimeSpan.FromSeconds(90);

    /// <summary>The starts of one dispatch, one at a time. Only in memory, so an approval never outlives it. Disposing ends the server too.</summary>
    private sealed class AdminStarts : IDisposable
    {
        public readonly Lock Gate = new();
        public readonly CancellationTokenSource Stop = new();
        public AdminMcp.Request? Request;
        public Task<ToolResult>? Work;
        public AdminMcp.Server? Server;
        /// <summary>A call has returned the result of <see cref="Work"/>.</summary>
        public bool Told = true;
        /// <summary>The user said no or did not answer. Asking again must not wear them down.</summary>
        public bool Refused;

        public void End()
        {
            AdminMcp.Server? server;
            lock (Gate) (server, Server) = (Server, null);
            server?.Dispose();
        }

        /// <summary>Takes over a new server, or ends it when nobody may use it any more.</summary>
        public bool Keep(AdminMcp.Server server)
        {
            lock (Gate)
                if (!Stop.IsCancellationRequested)
                {
                    Server = server;
                    return true;
                }
            server.Dispose();
            return false;
        }

        public void Dispose()
        {
            // Outside of the lock, because what waits can go on right here.
            Stop.Cancel();
            End();
        }
    }

    // Under _gate, when the task is handed over. Every other task never hears of it.
    private void OfferAdminMcp(AgentTask task, CodexMcpHost host)
    {
        if (!IsCodex(task.App) && !IsClaude(task.App) || IsOwn(task.Folder) || !AdminMcp.Offers(FolderOf(task))) return;
        var starts = new AdminStarts();
        host.Admin = starts;
        host.StartAdmin = (args, token) => StartAdminMcpAsync(task, starts, args, token);
    }

    private async Task<ToolResult> StartAdminMcpAsync(AgentTask task, AdminStarts starts, JsonElement args, CancellationToken token)
    {
        if (AdminMcp.Request.Parse(args) is not { } request)
            return new("Nothing was started. Give game_pid, a reason in one short line, and if needed project and config as module:attribute.", true);
        Task<ToolResult> work;
        lock (starts.Gate)
        {
            if (starts.Stop.IsCancellationRequested) return new("This task's access has ended.", true);
            if (starts.Work is { IsCompleted: false } running)
            {
                if (starts.Request != request) return new("Another start of this task is still open. Call again with its arguments.", true);
                work = running;
            }
            // It ended between two calls.
            else if (!starts.Told && starts.Request == request) work = starts.Work!;
            else if (starts.Refused) return new("The user did not approve this. Nothing was started. Do not ask again in this task.", true);
            else if (starts.Server is { Runs: true } server && !args.Bool("restart"))
                return starts.Request! with { Reason = "" } == request with { Reason = "" } ? new(Ready(server, request))
                    : new("This task already has a server for other arguments. Use restart to end it and ask for a new one.", true);
            else
            {
                (starts.Request, starts.Told) = (request, false);
                work = starts.Work = Task.Run(() => RunAdminMcpAsync(task, starts, request));
            }
        }
        try
        {
            var result = await work.WaitAsync(AdminCall, _clock, token);
            lock (starts.Gate) if (starts.Work == work) starts.Told = true;
            return result;
        }
        catch (TimeoutException) { return new($"Still waiting for the user or the server. Call {AdminMcp.Tool} again with the same arguments. Do not start it another way."); }
        catch (OperationCanceledException) { return new("This call was stopped.", true); }
    }

    private static string Ready(AdminMcp.Server server, AdminMcp.Request request) =>
        $"The MCP server runs as administrator. Skyreach checked the rights of its process {server.Id}. Address: {server.Url}, game: {request.Game}, config: {request.Config}. " +
        $"Connect as the project describes, for example by running {AdminMcp.Launcher} with the same arguments, which now finds it. " +
        (server.IsOwn ? "Skyreach ends it with this task." : "It already ran, so Skyreach did not start one and will not end it.");

    private async Task<ToolResult> RunAdminMcpAsync(AgentTask task, AdminStarts starts, AdminMcp.Request request)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(starts.Stop.Token, task.Stop.Token, _shutdown.Token);
        try
        {
            var (plan, problem) = AdminMcp.Prepare(FolderOf(task), request);
            if (plan == null) return new("Nothing was started. " + problem, true);
            using (plan)
            {
                if (!await AskAdminAsync(task, plan, stop.Token))
                {
                    lock (starts.Gate) starts.Refused = true;
                    return new("The user did not approve this. Nothing was started. Do not ask again in this task.", true);
                }
                // Only now: a refused restart leaves the server as it was.
                starts.End();
                var (server, failed) = await AdminMcp.LaunchAsync(plan, stop.Token);
                if (server == null)
                {
                    Log.Warning($"Task {task.Id} administrator MCP start failed.");
                    return new(failed, true);
                }
                var text = Ready(server, request);
                Log.Info($"Task {task.Id} administrator MCP server: pid={server.Id} elevated=True own={server.IsOwn}.");
                return starts.Keep(server) ? new(text) : new("This task's access has ended, and so has the server.", true);
            }
        }
        catch (OperationCanceledException) { return new("This was stopped. No server of it is left.", true); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log.Warning($"Task {task.Id} administrator MCP start failed ({error.GetType().Name}).");
            return new("Skyreach could not start the server.", true);
        }
    }

    /// <summary>Only the user's button or typed answer approves. Neither the main chat, the automatic approval of harmless commands nor a voice can.</summary>
    private async Task<bool> AskAdminAsync(AgentTask task, AdminMcp.Plan plan, CancellationToken token)
    {
        var key = task.Id + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        var command = plan.Command;
        var review = new CodexCommandReview(default, JsonSerializer.SerializeToElement(new { threadId = task.Chat, command, cwd = plan.Folder }));
        using var timeout = new CancellationTokenSource(AdminDecision, _clock);
        using var late = timeout.Token.Register(() => review.Decide(false));
        using var stopped = token.Register(() => review.Decide(false));
        var say = T("A task wants to start its game MCP server as administrator. Check the details in the chat and decide within five minutes.");
        var text = new CommandReviewText().Say($"{say}\n\n{task.App} · {task.Id}")
            .Code(T("Command"), command).Code(T("Working folder"), plan.Folder).Code(T("Game"), plan.Game)
            .Quote(T("Reason given by the agent"), plan.Request.Reason).ExplainMarks()
            .Say(T("While this server runs, the task can run any code as administrator through it. The task can also change the code in this folder. Approve only if you trust this task with the whole PC."))
            .Say(T("The approval covers this one start. Skyreach ends the server with the task. Voice can only refuse."))
            .Say(T("Allow once with `/approve {0}` or refuse with `/deny {0}`.", key));
        if (_approveSafe)
        {
            // The guardian can assess the launch command, but even an allow cannot authorize elevation.
            using var deadline = new CancellationTokenSource(AssessmentTimeout, _clock);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token, deadline.Token);
            try { await ReviewAsync(review, CommandConcern.AdminConsent, limit.Token); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Log.Info($"Administrator command assessment unavailable ({error.GetType().Name}).");
            }
            finally { limit.Cancel(); }
            text.Say(ApprovalPolicy.Required(true, CommandConcern.AdminConsent));
        }
        CommandPrompt prompt;
        lock (_gate)
        {
            if (_closing || _denied || task.Ended != null || token.IsCancellationRequested || task.Followed) throw new OperationCanceledException();
            if (review.Answer.IsCompleted || task.Chat != review.Thread || Path.TrimEndingDirectorySeparator(Path.GetFullPath(FolderOf(task))) != plan.Folder) return false;
            prompt = new(key, review, NewPrompt(task, say).ForCommand(text, review.Answer, assessed: false), Admin: true);
            task.Commands.Add(prompt);
            CountWait(task);
        }
        Log.Info($"Task {task.Id} administrator MCP start: the user has to decide.");
        NeedsUser?.Invoke(task.Label, say);
        Changed?.Invoke();
        ReportReady?.Invoke();
        try { return await review.Answer == "accept" && !token.IsCancellationRequested ? true : token.IsCancellationRequested ? throw new OperationCanceledException() : false; }
        finally
        {
            lock (_gate)
            {
                task.Commands.Remove(prompt);
                CountWait(task);
            }
            Changed?.Invoke();
        }
    }
}

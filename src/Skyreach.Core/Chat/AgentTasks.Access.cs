using System.Text.Json;
using Skyreach.Core.Platform;

namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    private static bool SupportsAccess(string app) => IsCodex(app) || IsClaude(app) || app == "antigravity";

    // Never serialize a grant or re-resolve a window by name. The saved Pc flag still protects stale queues on recovery.
    private sealed record PreparedAccess(TaskScope Scope, IDesktopControl Driver)
    {
        internal ToolResult? Attach(CodexMcpHost host)
        {
            var exclusive = Scope.Interactive || Scope.Tab.Length != 0;
            var lease = exclusive ? ControlLease.Acquire(Scope.Key) : null;
            if (exclusive && lease == null) return new("Another controller owns this target. Wait for it to finish.", true);
            host.Desktop = new TaskAccess(Scope, Driver, lease);
            return null;
        }
    }

    private ToolResult? PrepareAccess(AgentTask task, TaskScope scope, out PreparedAccess? access)
    {
        access = null;
        if (_closing || _denied || Desktop is not ITaskControlSource source) return new(NoPc, true);
        if (!SupportsAccess(task.App) || IsCodex(task.App) && ConnectPc == null)
            return new("This provider has no private Skyreach task controls.", true);
        if (IsOwn(task.Folder) && !AllowSideChats) return new(SideDisabled, true);
        if (source.BindTarget(scope) is not { } target)
            return new("Skyreach cannot isolate that window. Choose one enabled, unprivileged app window. Browser windows, dialogs and Skyreach are unavailable.", true);
        access = new(scope, target);
        return null;
    }

    private sealed record AccessRequest(AgentReport Report, CancellationToken Stop)
    {
        internal readonly TaskCompletionSource<ToolResult> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Told;
    }

    private async Task<ToolResult> RequestAccessAsync(AgentTask task, CodexMcpHost host, string reason, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 300 || reason.Any(char.IsControl))
            return new("Explain the need and intended target in one short line.", true);
        AccessRequest request;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90), _clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token, task.Stop.Token);
        lock (_gate)
        {
            if (host != task.PcHost || host.RequestAccess == null || task.Pc || task.Ended != null || task.AccessRequest != null ||
                stop.IsCancellationRequested || _denied || _closing || Desktop == null) return new("Access request unavailable.", true);
            var fallback = ApprovalPolicy.Required(_approveSafe, CommandConcern.AccessConsent);
            var say = $"Task {task.Id} requests local access. {reason} Allow it?";
            task.AccessRequest = request = new(NewPrompt(task, fallback.Length == 0 ? say : say + " " + fallback) with { IsAccessRequest = true }, stop.Token);
            // One request per dispatch. A denial or timeout cannot turn into a stream of prompts.
            host.RequestAccess = null;
        }
        try
        {
            Changed?.Invoke();
            ReportReady?.Invoke();
            return await request.Answer.Task.WaitAsync(stop.Token);
        }
        catch (OperationCanceledException) { return new("No access granted. The request ended or timed out.", true); }
        finally
        {
            lock (_gate) task.AccessRequest = null;
            Changed?.Invoke();
        }
    }

    // Only main chat on a user turn. Worker text (including the suggested target) is never authorization.
    private ToolResult GrantAccess(string id, JsonElement args)
    {
        lock (_gate)
        {
            if (_tasks.FirstOrDefault(t => t.Id == id) is not { Ended: null, Pc: false, AccessRequest: { } request,
                PcHost: { } host } task || request.Stop.IsCancellationRequested || request.Answer.Task.IsCompleted)
                return new("No pending access request for this task.", true);
            if (args.Bool("deny"))
            {
                request.Answer.TrySetResult(new("Main chat declined access. Continue without controls.", true));
                return new("Access declined.");
            }
            if (TaskScope.Parse(args.Prop("pc")) is not { } scope) return new(TaskScope.Invalid, true);
            if (PrepareAccess(task, scope, out var access) is { } invalid) return invalid;
            if (request.Stop.IsCancellationRequested || host.Expiry.IsCancellationRequested) return new("The access request ended.", true);
            if (access!.Attach(host) is { } busy) return busy;
            task.Pc = true;
            // Some clients cache the initial more_tools enum, which listed only the request group.
            request.Answer.TrySetResult(new("Access granted for this dispatch only.\n" + host.Groups().Single(g => g.Name != HistoryTools.Group).Manual));
            return new("Granted only the selected target for this task.");
        }
    }
}

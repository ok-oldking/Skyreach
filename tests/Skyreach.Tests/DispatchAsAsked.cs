using System.Text.Json;
using System.Text.Json.Nodes;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>
/// Most tests are about what happens before or after a task is sent, and not about <see cref="DispatchPolicy"/>. For them this turns "dispatch" into
/// what gives that result in Smart mode, as if the user had just spoken. The tests of the policy call AgentTasks itself.
/// </summary>
internal static class DispatchAsAsked
{
    internal static readonly object Clear = new { risk = "safe", intent = "clear", requirements = "complete" };

    internal static Task<ToolResult> AskAsync(this AgentTasks tasks, string tool, JsonElement args, bool maySend, CancellationToken token)
    {
        if (!maySend || tasks.ConfirmationMode != TaskConfirmation.Smart || tool is not (AgentTools.Send or AgentTools.Steer or AgentTools.Order)) return tasks.CallAsync(tool, args, maySend, token);
        tasks.UserSaid("");
        return tool == AgentTools.Send ? OneReplyAsync(tasks, args, token) : AskNowAsync(tasks, tool, args, maySend, token);
    }

    /// <summary>The reply ends with the call, so a draft is never left waiting to be compared with the queue. TaskFitTests is about that.</summary>
    private static async Task<ToolResult> OneReplyAsync(AgentTasks tasks, JsonElement args, CancellationToken token)
    {
        var result = await AskNowAsync(tasks, AgentTools.Send, args, true, token);
        tasks.ShowUndecided();
        return result;
    }

    private static Task<ToolResult> AskNowAsync(AgentTasks tasks, string tool, JsonElement args, bool maySend, CancellationToken token)
    {
        if (tool == AgentTools.Order) return tasks.CallAsync(tool, args, maySend, token);
        if (tool == AgentTools.Send && args.Str("dispatch") is not ("confirm" or "buffered"))
        {
            // The mode is read before the first wait of the call.
            tasks.ConfirmationMode = TaskConfirmation.Immediate;
            try { return tasks.CallAsync(tool, args, maySend, token); }
            finally { tasks.ConfirmationMode = TaskConfirmation.Smart; }
        }
        var node = JsonNode.Parse(args.GetRawText())!.AsObject();
        if (tool == AgentTools.Send || args.Str("group_into").Length == 0 && args.Str("message").Length + args.Str("dispatch").Length > 0)
            node["assessment"] ??= JsonSerializer.SerializeToNode(Clear);
        return tasks.CallAsync(tool, JsonSerializer.SerializeToElement(node), maySend, token);
    }
}

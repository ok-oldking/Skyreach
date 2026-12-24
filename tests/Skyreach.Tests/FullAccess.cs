using System.Text.Json;
using System.Text.Json.Nodes;

namespace Skyreach.Tests;

/// <summary>A Codex that opens every chat with full access, as Skyreach asks. A test that says something else in its answer keeps that.</summary>
internal static class FullAccess
{
    public static JsonElement Grant(string method, JsonElement answer)
    {
        if (method is not ("thread/start" or "thread/resume" or "thread/fork") || JsonNode.Parse(answer.GetRawText()) is not JsonObject opened) return answer;
        opened.TryAdd("approvalPolicy", "never");
        opened.TryAdd("sandbox", new JsonObject { ["type"] = "dangerFullAccess" });
        return JsonSerializer.SerializeToElement(opened);
    }

    /// <summary>Whether a call asks for a chat without approvals.</summary>
    public static bool Asked(JsonElement call) => call.GetProperty("approvalPolicy").GetString() == "never" && call.GetProperty("sandbox").GetString() == "danger-full-access";
}

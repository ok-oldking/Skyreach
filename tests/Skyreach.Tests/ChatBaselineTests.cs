using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;
using Xunit.Abstractions;

namespace Skyreach.Tests;

/// <summary>What every message of Skyreach's own chat costs before anyone says a word: the tools and the instructions.</summary>
public class ChatBaselineTests(ITestOutputHelper output)
{
    private sealed class Everything : IDesktopControl, IAgentTools, ISnapshotTools, IAppTools, IHistoryTools
    {
        public string ConfirmationMode => TaskConfirmation.Smart;
        private static Task<ToolResult> No => Task.FromResult(new ToolResult("no", true));
        Task<ToolResult> IDesktopControl.CallAsync(string tool, JsonElement args, Action<string> acting, CancellationToken token) => No;
        Task<ToolResult> IAgentTools.CallAsync(string tool, JsonElement args, bool maySend, CancellationToken token) => No;
        Task<ToolResult> ISnapshotTools.CallAsync(string tool, JsonElement args, CancellationToken token) => No;
        Task<ToolResult> IHistoryTools.CallAsync(string tool, JsonElement args, CancellationToken token) => No;
        Task<ToolResult> IAppTools.CallAsync(string tool, JsonElement args, bool mayChange, CancellationToken token) => No;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheToolsAndInstructionsOfEveryMessageStaySmall(bool pcControl)
    {
        var all = new Everything();
        await using var host = new CodexMcpHost(presentation: true) { Desktop = pcControl ? all : null, Agents = all, Snapshots = all, App = all, History = all };
        await host.StartAsync();
        var process = new ProcessStartInfo();
        host.ConfigureProcess(process);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", process.Environment["SKYREACH_MCP_KEY"]);
        using var response = await client.PostAsJsonAsync(host.Url, new { jsonrpc = "2.0", id = 1, method = "tools/list", @params = new { } });
        var listed = (await response.Content.ReadFromJsonAsync<JsonElement>()).Prop("result").Items("tools").ToList();
        // The server escapes quotes as \u0022. The model reads the plain text.
        var tools = listed.Sum(t => JsonSerializer.Serialize(t, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Length);
        Assert.Equal(16, listed.Count);
        // A little more than there is now. What only some messages need belongs in OnDemandTools.
        Assert.InRange(tools + host.Instructions(null).Length, 1, 30900);
        foreach (var group in host.Groups()) output.WriteLine($"pc={pcControl} group {group.Name}: {group.Manual.Length}");
        foreach (var agent in new[] { "Codex", "Claude Code", "Antigravity" })
            output.WriteLine($"pc={pcControl} {agent}: {listed.Count} tools {tools}, instructions {host.Instructions(null, agent).Length}, total {tools + host.Instructions(null, agent).Length}");
    }
}

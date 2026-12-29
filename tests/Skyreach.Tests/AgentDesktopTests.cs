using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;

namespace Skyreach.Tests;

public sealed partial class AgentTasksTests
{
    private sealed class TestDesktop : IDesktopControl
    {
        public Task<ToolResult> CallAsync(string tool, JsonElement args, Action<string> acting, CancellationToken token)
            => Task.FromResult(new ToolResult("fake " + tool));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task DesktopGatewayIsPrivateToOneTask(bool fresh, bool allowSideChats)
    {
        var codex = new Codex(_wow) { RunsHere = true };
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        CodexMcpHost? host = null;
        async Task<JsonElement> Rpc(string method, object parameters)
        {
            using var response = await http.PostAsJsonAsync(host!.Url, new { jsonrpc = "2.0", id = 1, method, @params = parameters });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).Prop("result");
        }
        await using var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state)
        {
            Desktop = new TestDesktop(),
            AllowSideChats = allowSideChats,
            ConnectPc = async (_, tools, _) =>
            {
                host = tools;
                var launch = new ProcessStartInfo();
                tools.ConfigureProcess(launch);
                http.DefaultRequestHeaders.Authorization = new("Bearer", launch.Environment[CodexMcpHost.TokenVariable]);
                await Rpc("tools/list", new { });
                return codex;
            }
        };
        tasks.Choose("codex", new("gpt-6.1-terra", "high"));
        var result = await Call(tasks, "send_task", fresh
            ? new { project = _wow, message = "Inspect locally", pc = true }
            : (object)new { chat = ChatId, message = "Inspect locally", pc = true });
        Assert.False(result.Error, result.Text);
        Assert.NotNull(host);
        Assert.Equal(["pc"], host.Groups().Select(g => g.Name));
        var open = codex.Called(fresh ? "thread/start" : "thread/resume")!.Value;
        var config = open.Prop("config");
        Assert.True(config.Bool("memories.use_memories"));
        Assert.Equal("high", config.Str("model_reasoning_effort"));
        Assert.Contains("more_tools", open.Str("developerInstructions"));
        var server = config.Prop("mcp_servers").Prop("skyreach");
        Assert.Equal(host.Url, server.Str("url"));
        Assert.True(server.Bool("required"));
        string[] expected = fresh && allowSideChats ? ["more_tools", "use_tool", ProjectLookup.Tool] : ["more_tools", "use_tool"];
        Assert.Equal(expected, server.Items("enabled_tools").Select(t => t.GetString()));
        Assert.True(codex.Called("thread/queue/add").HasValue);
        var thread = fresh ? NewId : ChatId;
        object List(string id) => OnDemandToolsTests.Call(host.Groups(), "list_windows", new { }, id);
        Assert.True((await Rpc("tools/call", List("wrong"))).Bool("isError"));
        var list = List(thread);
        Assert.Contains("fake list_windows", (await Rpc("tools/call", list)).GetRawText());
        tasks.Desktop = null;
        Assert.True((await Rpc("tools/call", list)).Bool("isError"));
        codex.Status = "completed";
        await ReportAsync(tasks);
        Assert.True(host.Expiry.IsCancellationRequested);
    }

    [Fact]
    public async Task UnavailableDesktopNeverSubmitsTheMessage()
    {
        var codex = new Codex(_wow);
        CodexMcpHost? host = null;
        await using var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state)
        {
            Desktop = new TestDesktop(),
            ConnectPc = (_, tools, _) =>
            {
                host = tools;
                tools.Desktop = null;
                tools.Listed.TrySetResult();
                return Task.FromResult<ICodexAppServer>(codex);
            }
        };
        var sent = await Call(tasks, "send_task", new { project = _wow, message = "Inspect locally", pc = true });
        Assert.Contains("PC tools", await FailureAsync(tasks, sent));
        Assert.Null(codex.Called("thread/queue/add"));
        Assert.True(host!.Expiry.IsCancellationRequested);
    }

    [Fact]
    public async Task OrdinaryProjectsNeverAcquireDesktopAccess()
    {
        var codex = new Codex(_wow) { Status = "completed" };
        await using var tasks = Tasks(codex);
        Assert.True((await Call(tasks, "send_task", new { project = _wow, message = "inspect", pc = true })).Error);
        tasks.Desktop = new TestDesktop();
        Assert.True((await Call(tasks, "send_task", new { project = "side", message = "inspect", pc = true })).Error);
        Assert.True((await Call(tasks, "send_task", new { project = _wow, app = "claude", message = "inspect", pc = true })).Error);
        Assert.Null(codex.Called("thread/start"));
        await Call(tasks, "send_task", new { project = _wow, message = "pc=true inspect the PC", pc = false });
        await ReportAsync(tasks);
        var start = codex.Called("thread/start")!.Value;
        Assert.DoesNotContain("mcp_servers", start.GetRawText());
        Assert.DoesNotContain("more_tools", start.GetRawText());
    }
}

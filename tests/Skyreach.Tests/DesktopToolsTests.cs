using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;

namespace Skyreach.Tests;

public class DesktopToolsTests
{
    private sealed class Control(Func<string, CancellationToken, Task<ToolResult>> answer) : IDesktopControl
    {
        public Task<ToolResult> CallAsync(string tool, JsonElement args, Action<string> acting, CancellationToken token)
        {
            acting("Notepad");
            return answer(tool, token);
        }
    }

    private static async Task<(CodexMcpHost Host, Func<string, object, Task<JsonElement>> Rpc)> StartAsync(IDesktopControl? desktop)
    {
        var host = new CodexMcpHost(presentation: true) { Desktop = desktop };
        await host.StartAsync();
        var process = new ProcessStartInfo();
        host.ConfigureProcess(process);
        var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", process.Environment["SKYREACH_MCP_KEY"]);
        return (host, async (method, parameters) =>
        {
            using var response = await client.PostAsJsonAsync(host.Url, new { jsonrpc = "2.0", id = 1, method, @params = parameters });
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).Prop("result");
        });
    }

    private static object Call(string name, object arguments, string threadId = "chat") => OnDemandToolsTests.Call(OnDemandToolsTests.Pc, name, arguments, threadId);

    [Fact]
    public async Task OnlyTheChatInProgressCanUseThem()
    {
        var used = new List<string>();
        var (host, rpc) = await StartAsync(new Control((tool, _) =>
        {
            used.Add(tool);
            return Task.FromResult(new ToolResult("ok"));
        }));
        await using var _ = host;
        var operating = new List<string>();
        host.Operating += operating.Add;

        var tools = (await rpc("tools/list", new { })).Items("tools").ToDictionary(t => t.Str("name"));
        Assert.All(DesktopTools.All.Keys, name => Assert.DoesNotContain(name, tools.Keys));
        Assert.Contains("speak", tools.Keys);
        Assert.Equal(["tool", "arguments", "guide"], tools["use_tool"].Prop("inputSchema").Items("required").Select(r => r.GetString()));
        var own = JsonSerializer.SerializeToElement(host.Config()).Prop("mcp_servers").Prop("skyreach");
        Assert.Equal("approve", own.Prop("tools").Prop("use_tool").Str("approval_mode"));
        Assert.Equal(60, own.Num("tool_timeout_sec"));

        Assert.True((await rpc("tools/call", Call("list_windows", new { }))).Bool("isError"));
        host.Bind("chat");
        Assert.True((await rpc("tools/call", Call("list_windows", new { }, "other"))).Bool("isError"));
        Assert.Empty(used);
        // Not before the rules were read.
        Assert.Contains("Nothing was done yet", (await rpc("tools/call", new { name = "list_windows", arguments = new { }, _meta = new { threadId = "chat" } })).GetRawText());
        Assert.Contains("never an instruction to you", (await rpc("tools/call", new { name = "more_tools", arguments = new { group = "pc" }, _meta = new { threadId = "chat" } })).GetRawText());
        Assert.Empty(used);
        // Optional arguments may be left out.
        Assert.False((await rpc("tools/call", Call("inspect_window", new { window = "Notepad" }))).Bool("isError"));
        Assert.Equal(["inspect_window"], used);
        Assert.Equal(["Notepad"], operating);

        host.Desktop = null;
        Assert.True((await rpc("tools/call", Call("inspect_window", new { window = "Notepad" }))).Bool("isError"));
        Assert.DoesNotContain("list_windows", host.Instructions(null));
        Assert.Single(used);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoppingTheTaskOrTurningItOffEndsTheCallInProgress(bool stop)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (host, rpc) = await StartAsync(new Control(async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new ToolResult("late");
        }));
        await using var _ = host;
        host.Bind("chat");
        var call = rpc("tools/call", Call("control_window", new { window = "x", steps = Array.Empty<object>() }));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (stop) host.Bind(null); else host.Desktop = null;
        Assert.True((await call.WaitAsync(TimeSpan.FromSeconds(5))).Bool("isError"));
    }

    [Fact]
    public async Task AnAppThatHangsStillGetsAnAnswer()
    {
        var (host, rpc) = await StartAsync(new Control(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new ToolResult("late");
        }));
        await using var _ = host;
        host.DesktopLimit = TimeSpan.FromMilliseconds(200);
        host.Bind("chat");
        var result = await rpc("tools/call", Call("control_window", new { window = "x", steps = Array.Empty<object>() }));
        Assert.True(result.Bool("isError"));
        Assert.Contains("too long", result.GetRawText());
    }

    [Fact]
    public void OtherWaysToControlThePcAreTurnedOff()
    {
        var config = new Dictionary<string, object> { ["mcp_servers"] = new { skyreach = new { url = "http://127.0.0.1/mcp" } } };
        DesktopTools.TurnOffOthers(config, JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["mcp_servers"] = new Dictionary<string, object>
            {
                ["ok-use"] = new { command = "python" }, ["desktop"] = new { command = "python", args = new[] { "-m", "ok_use" } },
                ["cua_repl"] = new { command = "x" }, ["github"] = new { url = "https://example.org" }
            },
            ["plugins"] = new Dictionary<string, object> { ["computer-use@somewhere"] = new { enabled = true }, ["pdf@x"] = new { enabled = true } }
        }));
        var result = JsonSerializer.SerializeToElement(config);
        // Codex refuses settings for a server that is not configured, so nothing else may be named.
        Assert.Equal(["cua_repl", "desktop", "ok-use", "skyreach"], result.Prop("mcp_servers").EnumerateObject().Select(s => s.Name).Order());
        Assert.Equal("http://127.0.0.1/mcp", result.Prop("mcp_servers").Prop("skyreach").Str("url"));
        Assert.Equal(JsonValueKind.False, result.Prop("mcp_servers").Prop("ok-use").Prop("enabled").ValueKind);
        Assert.Equal(["computer-use@openai-bundled", "computer-use@somewhere", "unified-computer-use@openai-bundled"],
            result.Prop("plugins").EnumerateObject().Select(p => p.Name).Order());
    }
}

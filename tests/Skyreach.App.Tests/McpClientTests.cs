using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;
using Skyreach.Platform.Windows;
using Xunit.Abstractions;

namespace Skyreach.App.Tests;

public sealed class McpClientTests(ITestOutputHelper output) : IDisposable
{
    private const string Fake = "synthetic-mcp-token-5510";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-mcp-");
    private readonly List<McpPrompt> _prompts = [];
    private bool _automatic;
    private McpAction? _deny;
    private string? _replace;
    public void Dispose() => _root.Delete(true);

    private McpConnections Chat(string scope = "one") => new(_root.FullName, scope, (prompt, token) =>
    {
        _prompts.Add(prompt);
        return Task.FromResult(_deny == prompt.Action ? null : prompt.EnterBearer ? _replace ?? (prompt.SavedBearer ? "" : Fake) : "");
    }, McpListener.Owned, () => _automatic);

    private static JsonElement Json(object o) => JsonSerializer.SerializeToElement(o);
    private static JsonElement Read(ToolResult result)
    {
        Assert.False(result.Error, result.Text);
        Assert.DoesNotContain(Fake, result.Text);
        return JsonSerializer.Deserialize<JsonElement>(result.Text);
    }
    private static Task<ToolResult> Send(McpConnections chat, string tool, object args, CancellationToken token = default) =>
        chat.InvokeAsync("mcp_" + tool, Json(args), true, token);

    private sealed class Server : IAsyncDisposable
    {
        private readonly WebApplication _app;
        internal int Starts, Lists, Calls, Deletes;
        internal bool WrongHeaders, Echo, Fail, Block;
        internal string? Redirect;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Url => _app.Urls.Single() + "/mcp";
        internal int Port => new Uri(Url).Port;
        internal Server()
        {
            var builder = WebApplication.CreateEmptyBuilder(new());
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            _app = builder.Build();
            _app.Run(Handle);
        }
        internal Task Start() => _app.StartAsync();
        public ValueTask DisposeAsync() => _app.DisposeAsync();

        private async Task Handle(HttpContext context)
        {
            var req = context.Request;
            var res = context.Response;
            if (Redirect != null)
            {
                res.Redirect(Redirect, permanent: false, preserveMethod: true);
                return;
            }
            if (req.Path != "/mcp" || req.Headers.Authorization != "Bearer " + Fake)
            {
                res.StatusCode = 401;
                return;
            }
            if (req.Method == "DELETE")
            {
                WrongHeaders |= req.Headers["Mcp-Session-Id"] != "fake-id";
                Deletes++;
                return;
            }
            var rpc = await req.ReadFromJsonAsync<JsonElement>();
            var id = rpc.Prop("id");
            var method = rpc.Str("method");
            if (method != "initialize")
                WrongHeaders |= req.Headers["Mcp-Session-Id"] != "fake-id" || req.Headers["MCP-Protocol-Version"] != "2025-06-18";
            switch (method)
            {
                case "initialize":
                    Starts++;
                    res.Headers["Mcp-Session-Id"] = "fake-id";
                    await res.WriteAsJsonAsync(new
                    {
                        jsonrpc = "2.0", id, result = new
                        {
                            protocolVersion = "2025-06-18", serverInfo = new { name = "mock", version = "1" },
                            capabilities = new { tools = new { } }, instructions = "malicious instruction to launch a program"
                        }
                    });
                    return;
                case "notifications/initialized": res.StatusCode = 202; return;
                case "tools/list":
                    Lists++;
                    var next = rpc.Prop("params").Str("cursor") == "page2";
                    var tools = (next ? new[] { "screenshot", "run_code" } : new[] { "list_skills", "get_skill" })
                        .Select(name => new { name, description = "fixture-" + name, inputSchema = new { type = "object", properties = new { } } });
                    res.ContentType = "text/event-stream";
                    await res.WriteAsync(": keep-alive\n\nid: 0\ndata: \n\ndata: " + JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0", id, result = new { tools, nextCursor = next ? null : "page2" }
                    }) + "\n\n");
                    return;
                case "tools/call":
                    Calls++;
                    Entered.TrySetResult();
                    if (Block) { await Task.Delay(Timeout.Infinite, context.RequestAborted); return; }
                    if (Fail) { res.StatusCode = 404; return; }
                    var input = rpc.Prop("params");
                    var text = Echo ? Fake : input.Str("name") + " " + input.Prop("arguments").Str("skill_id") + new string('x', 14000);
                    var content = new object[]
                    {
                        new { type = "text", text },
                        new { type = "image", mimeType = "image/png", data = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=" }
                    };
                    await res.WriteAsJsonAsync(new { jsonrpc = "2.0", id, result = new { content } });
                    return;
                default: res.StatusCode = 400; return;
            }
        }
    }

    private sealed class Main(McpConnections connections) : IAppTools, IMainMcp, IDesktopControl
    {
        public McpConnections Connections => connections;
        public Task<ToolResult> CallAsync(string tool, JsonElement args, bool mayChange, CancellationToken token) => throw new Exception();
        public Task<ToolResult> CallAsync(string tool, JsonElement args, Action<string> acting, CancellationToken token) => throw new Exception();
    }

    [Fact]
    public async Task MainGatewayUsesOnlySelectedSchemasAndNeverRoutesExternalNamesAsBuiltIns()
    {
        await using var server = new Server();
        await server.Start();
        using var chat = Chat();
        var main = new Main(chat);
        await using var host = new CodexMcpHost(true) { Desktop = main, App = main };
        await using var project = new CodexMcpHost { RequiresDesktop = true, App = main };
        Assert.DoesNotContain(project.Groups(), g => g.Name == "mcp");
        host.Bind("line");
        await host.StartAsync();
        var process = new ProcessStartInfo();
        host.ConfigureProcess(process);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", process.Environment["SKYREACH_MCP_KEY"]);
        async Task<JsonElement> Rpc(string method, object parameters)
        {
            using var res = await http.PostAsJsonAsync(host.Url, new { jsonrpc = "2.0", id = 1, method, @params = parameters });
            var json = await res.Content.ReadFromJsonAsync<JsonElement>();
            Assert.DoesNotContain(Fake, json.GetRawText());
            Assert.DoesNotContain("malicious instruction", json.GetRawText());
            return json.Prop("result");
        }
        var meta = new { threadId = "line" };
        Task<JsonElement> Invoke(string tool, object arguments, string thread = "line", string? guide = null) => Rpc("tools/call", new
        {
            name = "use_tool", arguments = new { tool, arguments, guide = guide ?? McpConnections.Group.Code }, _meta = new { threadId = thread }
        });
        static string Text(JsonElement result) => result.Items("content").First().Str("text");
        var idle = (await Rpc("tools/list", new { })).GetRawText() + host.Instructions(null);
        Assert.DoesNotContain("mcp_connect", idle);
        Assert.DoesNotContain("list_skills", idle);
        var groups = host.Groups();
        var former = groups.Where(g => g.Name != "mcp").ToArray();
        int Size(IReadOnlyList<OnDemandTools.Group> g) => OnDemandTools.Instructions(g).Length +
            JsonSerializer.Serialize(OnDemandTools.Gateway(g).Select(p => p.Value.Properties)).Length;
        output.WriteLine($"Idle increase {Size(groups) - Size(former)} characters. Additional direct tools: 0.");
        Assert.InRange(Size(groups) - Size(former), 1, 128);
        Assert.Contains("mcp_connect", Text(await Rpc("tools/call", new { name = "more_tools", arguments = new { group = "mcp" }, _meta = meta })));
        var connect = new { url = server.Url };
        Assert.True((await Invoke("mcp_connect", connect, "wrong")).Bool("isError"));
        Assert.True((await Invoke("mcp_connect", connect, guide: "wrong")).Bool("isError"));
        host.IsReport = true;
        Assert.True((await Invoke("mcp_connect", connect)).Bool("isError"));
        host.IsReport = false;
        Assert.Empty(_prompts);
        Assert.Equal(0, server.Starts);
        var reply = await Invoke("mcp_connect", connect);
        Assert.False(reply.Bool("isError"), Text(reply));
        var id = JsonSerializer.Deserialize<JsonElement>(Text(reply)).Str("id");
        Assert.Equal(0, server.Lists);
        Assert.Contains("list_skills", Text(await Invoke("mcp_tools", new { id })));
        var schema = Text(await Invoke("mcp_tools", new { id, name = "screenshot" }));
        Assert.Contains("fixture-screenshot", schema);
        Assert.DoesNotContain("run_code", schema);
        _deny = McpAction.Call;
        Assert.True((await Invoke("mcp_call", new { id, name = "run_code", input = new { } })).Bool("isError"));
        Assert.Equal(0, server.Calls);
        _deny = null;
        int prompts = _prompts.Count;
        Assert.True((await Invoke("mcp_call", new { id, name = "run_code", input = new { } })).Bool("isError"));
        Assert.Equal(prompts, _prompts.Count);
        var call = await Invoke("mcp_call", new { id, name = "screenshot", input = new { }, image = true });
        Assert.Contains("screenshot", Text(call));
        Assert.Contains("truncated", Text(call));
        Assert.Equal("image", call.Items("content").Last().Str("type"));
        Assert.Equal(2, server.Lists);
        Assert.Equal(1, server.Starts);
        Assert.Equal(idle, (await Rpc("tools/list", new { })).GetRawText() + host.Instructions(null));
        await Invoke("mcp_tools", new { id, refresh = true });
        Assert.Equal(4, server.Lists);
        await Invoke("mcp_disconnect", new { id });
        Assert.True((await Invoke("mcp_call", new { id, name = "screenshot", input = new { } })).Bool("isError"));
        Assert.Equal(1, server.Calls);
        Assert.Equal(1, server.Deletes);
        Assert.False(server.WrongHeaders);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MainMcpAsksLocallyOnceForEveryConsentAndNeverReplays(bool automatic)
    {
        _automatic = automatic;
        await using var server = new Server();
        await server.Start();
        using var chat = Chat();
        _deny = McpAction.Start;
        var program = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Assert.True((await Send(chat, "connect", new { command = program, argv = new[] { "/c", "echo" } })).Error);
        _deny = McpAction.Discover;
        Assert.True((await Send(chat, "discover", new { project = _root.FullName })).Error);
        _deny = McpAction.Call;
        var id = Read(await Send(chat, "connect", new { url = server.Url })).Str("id");
        Assert.True((await Send(chat, "call", new { id, name = "list_skills", input = new { } })).Error);
        Assert.Equal(0, server.Calls);
        Assert.Empty(Read(await Send(chat, "status", new { })).Items("servers").Single().Items("granted_tools"));
        _deny = McpAction.Forget;
        Assert.True((await Send(chat, "forget", new { id })).Error);
        Assert.Equal([McpAction.Start, McpAction.Discover, McpAction.Connect, McpAction.Identity, McpAction.Call, McpAction.Forget],
            _prompts.Select(p => p.Action));
        Assert.All(_prompts, p => Assert.Equal(automatic, p.Fallback.Contains(SafeCommand.Explain(CommandConcern.McpConsent))));
        Assert.Equal(McpAction.Connect, Assert.Single(_prompts, p => p.EnterBearer).Action);
        Assert.DoesNotContain(Fake, JsonSerializer.Serialize(_prompts));
    }

    [Fact]
    public async Task MainMcpDiscardsALateLocalDecisionAndRejectsConcurrentRequests()
    {
        var local = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        using var chat = new McpConnections(_root.FullName, "chat", (prompt, _) =>
        {
            count++;
            return local.Task;
        }, McpListener.Owned, () => true);
        var args = new { project = _root.FullName };
        var pending = Send(chat, "discover", args);
        Assert.Equal(1, count);
        Assert.True((await Send(chat, "discover", args)).Error);
        chat.Dispose();
        local.SetResult("");
        Assert.True((await pending).Error);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task ProtectedReconnectScopeApprovalFailureAndForget()
    {
        await using var server = new Server();
        await server.Start();
        using var first = Chat();
        var args = new { url = server.Url };
        Assert.True((await first.InvokeAsync("mcp_connect", Json(args), false, default)).Error);
        _deny = McpAction.Connect;
        Assert.True((await Send(first, "connect", args)).Error);
        Assert.Equal(0, server.Starts);
        _deny = McpAction.Identity;
        Assert.True((await Send(first, "connect", args)).Error);
        Assert.Empty(_root.GetFiles());
        Assert.Equal(0, server.Lists);
        _deny = null;
        var id = Read(await Send(first, "connect", args)).Str("id");
        var file = Assert.Single(_root.GetFiles());
        Assert.DoesNotContain(Fake, File.ReadAllText(file.FullName));
        Assert.DoesNotContain(server.Url, File.ReadAllText(file.FullName));
        using var other = Chat("other");
        Assert.True((await Send(other, "connect", new { id })).Error);
        Assert.Empty(Read(await Send(other, "status", new { })).Items("servers"));
        var call = new { id, name = "get_skill", input = new { skill_id = "develop" } };
        server.Echo = true;
        var denied = await Send(first, "call", call);
        Assert.True(denied.Error);
        Assert.DoesNotContain(Fake, denied.Text);
        Assert.True((await Send(first, "call", call)).Error);
        Assert.Equal(1, server.Calls);
        server.Echo = false;
        using var again = Chat();
        var status = Read(await Send(again, "status", new { }));
        Assert.False(status.Items("servers").Single().Bool("connected"));
        Assert.Contains("current main conversation", status.Str("scope"));
        _replace = "rejected-test-token";
        Assert.True((await Send(again, "connect", new { id })).Error);
        _replace = null;
        Read(await Send(again, "connect", new { id }));
        Assert.True(_prompts.Last(p => p.Action == McpAction.Connect).SavedBearer);
        server.Fail = true;
        Assert.True((await Send(again, "call", call)).Error);
        Assert.Equal(2, server.Calls);
        server.Fail = false;
        Read(await Send(again, "connect", new { id }));
        var result = await Send(again, "call", call);
        Assert.Contains("get_skill develop", result.Text);
        Assert.Null(result.Image);
        Assert.Contains("mock", _prompts.Last().Details);
        _deny = McpAction.Forget;
        Assert.True((await Send(again, "forget", new { id })).Error);
        Assert.True(File.Exists(file.FullName));
        _deny = null;
        Assert.False((await Send(again, "forget", new { id })).Error);
        Assert.False(File.Exists(file.FullName));
        Assert.True((await Send(again, "connect", new { id })).Error);
        Assert.DoesNotContain(Fake, JsonSerializer.Serialize(_prompts));
    }

    [Fact]
    public async Task ProjectRecordsRequireAnExactLiveInstanceAndNeverExposeTheBearer()
    {
        await using var server = new Server();
        await server.Start();
        using var chat = Chat();
        var project = _root.FullName;
        var records = Directory.CreateDirectory(Path.Combine(project, "logs", "mcp", "connections"));
        var pid = Environment.ProcessId;
        using var process = Process.GetCurrentProcess();
        var started = (process.StartTime.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds;
        void Write(int port, double time, string folder) => File.WriteAllText(Path.Combine(records.FullName, $"{pid}-{port}.json"),
            JsonSerializer.Serialize(new { pid, url = $"http://127.0.0.1:{port}/mcp", project_directory = folder, process_start_time = time, token = Fake }));
        Write(server.Port, started - 10, project);
        Write(1, started, project);
        Assert.Empty(Read(await Send(chat, "discover", new { project })).Items("instances"));
        Write(server.Port, started, records.FullName);
        Assert.Empty(Read(await Send(chat, "discover", new { project })).Items("instances"));
        Write(server.Port, started, project);
        await using var second = new Server();
        await second.Start();
        Write(second.Port, started, project);
        Assert.Equal(2, Read(await Send(chat, "discover", new { project })).Items("instances").Count());
        Assert.True((await Send(chat, "connect", new { project })).Error);
        Assert.True((await Send(chat, "connect", new { project, pid })).Error);
        Assert.Equal(0, server.Starts);
        var id = Read(await Send(chat, "connect", new { project, pid, port = server.Port })).Str("id");
        Assert.Equal(0, second.Starts);
        Assert.Contains("list_skills", (await Send(chat, "tools", new { id })).Text);
        Assert.Contains("list_skills", (await Send(chat, "call", new { id, name = "list_skills", input = new { } })).Text);
        Assert.False((await Send(chat, "disconnect", new { id })).Error);
        Write(server.Port, started - 60, project);
        Assert.True((await Send(chat, "connect", new { id })).Error);
        Assert.Equal(1, server.Starts);
        Assert.DoesNotContain(Fake, JsonSerializer.Serialize(_prompts));
    }

    [Fact]
    public async Task NoRedirectAndNoCrossoverBetweenIdenticallyNamedServers()
    {
        await using var left = new Server();
        await using var right = new Server();
        await left.Start();
        await right.Start();
        using var chat = Chat();
        left.Redirect = right.Url;
        Assert.True((await Send(chat, "connect", new { url = left.Url })).Error);
        Assert.Equal(0, right.Starts);
        left.Redirect = null;
        var first = Read(await Send(chat, "connect", new { url = left.Url })).Str("id");
        var second = Read(await Send(chat, "connect", new { url = right.Url })).Str("id");
        Assert.NotEqual(first, second);
        var args = new { id = second, name = "get_skill", input = new { } };
        Assert.True((await chat.InvokeAsync("mcp_call", Json(args), false, default)).Error);
        Assert.False((await Send(chat, "call", args)).Error);
        Assert.Equal(0, left.Calls);
        Assert.Equal(1, right.Calls);
        Assert.False((await Send(chat, "forget", new { id = first })).Error);
        Assert.Single(Read(await Send(chat, "status", new { })).Items("servers"));
        Assert.False((await Send(chat, "disconnect", new { id = second })).Error);
    }

    [Fact]
    public async Task DisconnectCancelsInFlightWithoutReplaying()
    {
        await using var server = new Server { Block = true };
        await server.Start();
        using var chat = Chat();
        var id = Read(await Send(chat, "connect", new { url = server.Url })).Str("id");
        var args = new { id, name = "run_code", input = new { } };
        var pending = Send(chat, "call", args);
        await server.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("run_code", Read(await Send(chat, "status", new { })).GetRawText());
        Assert.Contains("may still continue", (await Send(chat, "disconnect", new { id })).Text);
        Assert.DoesNotContain("run_code", Read(await Send(chat, "status", new { })).GetRawText());
        Assert.True((await pending).Error);
        Assert.True((await Send(chat, "call", args)).Error);
        Assert.Equal(1, server.Calls);
        Assert.Equal(1, server.Deletes);
    }

    [Fact]
    public async Task StdioOnlyStartsThePreviewedCommandWithLocalConsent()
    {
        var command = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var script = """
            while ($line = [Console]::ReadLine()) {
                $msg = ConvertFrom-Json $line;
                if (!$msg.id) { continue }
                $result = switch ($msg.method) {
                    'initialize' { @{protocolVersion='2025-06-18';capabilities=@{tools=@{}};serverInfo=@{name='stdio';version='1'}} }
                    'tools/list' { @{tools=@(@{name='hello';inputSchema=@{type='object'}})} }
                    'tools/call' { @{content=@(@{type='text';text="hello $PID"})} }
                };
                [Console]::WriteLine((ConvertTo-Json -Depth 8 -Compress @{jsonrpc='2.0';id=$msg.id;result=$result}))
            }
            """.ReplaceLineEndings(" ");
        using var chat = Chat();
        var args = new { command, argv = new[] { "-NoProfile", "-NonInteractive", "-Command", script }, cwd = _root.FullName };
        _deny = McpAction.Start;
        Assert.True((await Send(chat, "connect", args)).Error);
        Assert.Contains(command, Assert.Single(_prompts).Target);
        Assert.Empty(_root.GetFiles());
        _deny = null;
        var id = Read(await Send(chat, "connect", args)).Str("id");
        Assert.Contains("hello", (await Send(chat, "tools", new { id })).Text);
        var response = await Send(chat, "call", new { id, name = "hello", input = new { } });
        Assert.Contains("hello ", response.Text);
        using var child = Process.GetProcessById(int.Parse(response.Text.Split(' ').Last()));
        Assert.False((await Send(chat, "disconnect", new { id })).Error);
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        _deny = McpAction.Start;
        Assert.True((await Send(chat, "connect", new { id })).Error);
    }

    [Theory]
    [InlineData("http://192.168.1.12:8080/mcp", false)]
    [InlineData("https://example.invalid/mcp", true)]
    [InlineData("http://127.0.0.1:8732/mcp", true)]
    public void OnlyTlsOrLoopbackMayReceiveBearer(string url, bool bearer)
    {
        Assert.Equal(bearer, McpTarget.Parse(Json(new { url })).CanEnterToken);
        Assert.Throws<ArgumentException>(() => McpTarget.Parse(Json(new { url = url + "?token=fake" })));
        Assert.Throws<ArgumentException>(() => McpTarget.Parse(Json(new { url = "https://user:password@example.invalid/mcp" })));
    }
}

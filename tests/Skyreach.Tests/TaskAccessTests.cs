using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;

namespace Skyreach.Tests;

public sealed class TaskAccessTests
{
    private const string Url = "https://example.test/testflight";
    private static JsonElement Json(object args) => JsonSerializer.SerializeToElement(args);

    [Fact]
    public void ScopeIsExactAndReadOnlyByDefault()
    {
        Assert.Equal(new TaskScope(42, "", false), TaskScope.Parse(Json(new { window = "42" })));
        Assert.Equal(new TaskScope(0, Url, false), TaskScope.Parse(Json(new { tab = Url })));
        foreach (var invalid in new object[] { true, new { }, new { window = "editor" }, new { window = "0" }, new { window = "42", tab = Url },
            new { tab = Url, mode = "interact" }, new { tab = Url, endpoint = "ws://localhost" }, new { tab = "https://user:pw@example.test/" },
            new { window = "42", mode = "admin" }, new { tab = "chrome://settings/" }, new { window = "42", focus = true } })
            Assert.Null(TaskScope.Parse(Json(invalid)));
    }

    internal sealed class Chrome : WebSocket
    {
        internal bool Disposed, Duplicate;
        internal TaskCompletionSource? Block;
        internal string Document = Url;
        internal readonly List<string> Calls = [];
        private byte[] _reply = [];
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var call = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan());
            Calls.Add(call.Str("method"));
            object result = call.Str("method") switch
            {
                "Target.getTargets" => new { targetInfos = new[]
                {
                    new { type = "page", url = Duplicate ? Url : "https://private.test/", targetId = "private" },
                    new { type = "page", url = Document, targetId = "status" }
                } },
                "Target.attachToTarget" when call.Prop("params").Str("targetId") == "status" => new { sessionId = "attached" },
                "DOMSnapshot.captureSnapshot" when call.Str("sessionId") == "attached" => new
                {
                    strings = new[] { Document, "Ready for testing", "secret", "ws://private" },
                    documents = new[]
                    {
                        new { documentURL = 0, layout = new { text = new[] { -1, 1 } } },
                        new { documentURL = 3, layout = new { text = new[] { 2 } } }
                    }
                },
                _ => throw new InvalidOperationException()
            };
            _reply = JsonSerializer.SerializeToUtf8Bytes(new { id = call.Num("id"), sessionId = call.Str("sessionId"), result });
            return Task.CompletedTask;
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (Block != null)
            {
                Block.TrySetResult();
                return new TaskCompletionSource<WebSocketReceiveResult>().Task.WaitAsync(cancellationToken);
            }
            _reply.CopyTo(buffer.AsSpan());
            return Task.FromResult(new WebSocketReceiveResult(_reply.Length, WebSocketMessageType.Text, true));
        }
        public override void Dispose() => Disposed = true;
        public override void Abort() => Dispose();
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => Disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override string? SubProtocol => null;
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token) => throw new NotSupportedException();
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("navigate")]
    [InlineData("duplicate")]
    [InlineData("cancel")]
    [InlineData("timeout")]
    public async Task BrowserReadsOneTabOverOneConnectionAndNeverCreatesOrClosesPages(string ending)
    {
        var scope = new TaskScope(0, Url, false);
        var connects = 0;
        var socket = new Chrome { Duplicate = ending == "duplicate" };
        var browser = new TaskBrowser(Url, _ => { connects++; return Task.FromResult<WebSocket>(socket); });
        using var access = new TaskAccess(scope, browser, ControlLease.Acquire(scope.Key));
        Assert.Null(ControlLease.Acquire(scope.Key));
        Task<ToolResult> Read(CancellationToken token = default) => access.CallAsync("inspect_tab", Json(new { }), _ => { }, token);
        foreach (var action in new[] { "control_window", "screenshot", "list_windows", "navigate", "Runtime.evaluate", "click_window" })
            Assert.True((await access.CallAsync(action, Json(new { }), _ => { }, default)).Error);
        Assert.True((await access.CallAsync("inspect_tab", Json(new { targetId = "private" }), _ => { }, default)).Error);
        Assert.Empty(socket.Calls);
        if (socket.Duplicate)
        {
            Assert.True((await Read()).Error);
            Assert.Equal(["Target.getTargets"], socket.Calls);
        }
        else
        {
            Assert.Equal("Ready for testing", (await Read()).Text.Trim());
            Assert.Equal("Ready for testing", (await Read()).Text.Trim());
            Assert.Equal(["Target.getTargets", "Target.attachToTarget", "DOMSnapshot.captureSnapshot", "DOMSnapshot.captureSnapshot"], socket.Calls);
            Assert.False(socket.Disposed);
            if (ending == "navigate")
            {
                socket.Document = "https://private.test/";
                var result = await Read();
                Assert.True(result.Error);
                Assert.DoesNotContain("private", result.Text);
            }
            else if (ending == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(new CancellationToken(true)));
            else if (ending == "timeout")
            {
                var clock = new HandClock(DateTimeOffset.UtcNow);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(52), clock);
                socket.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var pending = Read(timeout.Token);
                await socket.Block.Task;
                clock.Advance(TimeSpan.FromSeconds(52));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            }
            else access.Dispose();
        }
        Assert.True(socket.Disposed);
        Assert.True((await Read()).Error);
        Assert.Equal(1, connects);
        using var next = ControlLease.Acquire(scope.Key);
        Assert.NotNull(next);
    }

    internal static async Task VerifyProviderAsync(string url, string key)
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        http.DefaultRequestHeaders.Authorization = new("Bearer", key);
        var manual = await InvokeAsync(http, url, new { name = OnDemandTools.More, arguments = new { group = "pc" } });
        Assert.Contains("inspect_window", manual.GetRawText());
        Assert.DoesNotContain("control_window", manual.GetRawText());
        Assert.DoesNotContain("click_window", manual.GetRawText());
        Assert.True((await InvokeAsync(http, url, new { name = AgentTools.Grant, arguments = new { } })).Bool("isError"));
    }

    internal static async Task<JsonElement> InvokeAsync(HttpClient http, string url, object parameters)
    {
        using var response = await http.PostAsJsonAsync(url, new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = parameters });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).Prop("result");
    }
}

public sealed partial class AgentTasksTests
{
    [Theory]
    [InlineData("complete")]
    [InlineData("stop")]
    [InlineData("external")]
    [InlineData("switch")]
    [InlineData("expire")]
    public async Task TaskAccessCodexSideReadsTestFlightAndReleasesConnection(string end)
    {
        var codex = new Codex(_wow) { RunsHere = true, Picked = end != "stop" };
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        const string url = "https://example.test/side";
        var socket = new TaskAccessTests.Chrome { Document = url };
        var browser = new TaskBrowser(url, _ => Task.FromResult<WebSocket>(socket));
        CodexMcpHost? host = null;
        await using var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state)
        {
            Desktop = new TestDesktop(browser),
            ConnectPc = (_, tools, _) =>
            {
                host = tools;
                var launch = new System.Diagnostics.ProcessStartInfo();
                tools.ConfigureProcess(launch);
                http.DefaultRequestHeaders.Authorization = new("Bearer", launch.Environment[CodexMcpHost.TokenVariable]);
                tools.Listed.TrySetResult();
                return Task.FromResult<ICodexAppServer>(codex);
            }
        };
        var sent = await Call(tasks, AgentTools.Send, new { project = "side", message = "TestFlight status", pc = new { tab = url } });
        Assert.False(sent.Error, sent.Text);
        Assert.NotNull(host);
        Assert.Null(host.Lookup);
        Assert.Equal(["inspect_tab"], Assert.Single(host.Groups()).Tools.Keys);
        var read = OnDemandToolsTests.Call(host.Groups(), "inspect_tab", new { }, NewId);
        var wrong = OnDemandToolsTests.Call(host.Groups(), "inspect_tab", new { tab = "private" }, NewId);
        Assert.True((await TaskAccessTests.InvokeAsync(http, host.Url, wrong)).Bool("isError"));
        Assert.Empty(socket.Calls);
        for (var i = 0; i < 2; i++)
            Assert.Contains("Ready for testing", (await TaskAccessTests.InvokeAsync(http, host.Url, read)).GetRawText());
        Assert.Equal(4, socket.Calls.Count);
        if (end == "stop")
        {
            Assert.False((await Call(tasks, AgentTools.Stop, new { id = tasks.Snapshot().Single().Id })).Error);
            Assert.True(codex.EndedAll);
        }
        else
        {
            if (end == "external") Assert.True((await Call(tasks, AgentTools.Stop, new { id = tasks.Snapshot().Single().Id })).Error);
            if (end == "switch") tasks.AllowSideChats = false;
            if (end == "expire") host.Expire();
            if (end != "complete") Assert.True(socket.Disposed);
            codex.Status = "completed";
            await ReportAsync(tasks);
        }
        Assert.True(socket.Disposed);
        using var released = ControlLease.Acquire("tab:" + url);
        Assert.NotNull(released);
    }

    [Theory]
    [InlineData("grant")]
    [InlineData("deny")]
    [InlineData("timeout")]
    public async Task TaskAccessNeedsALiveMainChatDecision(string answer)
    {
        var approve = answer == "grant";
        var automatic = answer != "grant";
        var clock = new HandClock(DateTimeOffset.UtcNow);
        var codex = new Codex(_wow) { RunsHere = true };
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        CodexMcpHost? host = null;
        await using var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state, clock)
        {
            Desktop = new TestDesktop(), ApproveSafeCommands = automatic,
            ConnectPc = (_, tools, _) =>
            {
                host = tools;
                var launch = new System.Diagnostics.ProcessStartInfo();
                tools.ConfigureProcess(launch);
                http.DefaultRequestHeaders.Authorization = new("Bearer", launch.Environment[CodexMcpHost.TokenVariable]);
                tools.Listed.TrySetResult();
                return Task.FromResult<ICodexAppServer>(codex);
            }
        };
        var sent = await Call(tasks, AgentTools.Send, new { project = _wow, app = "codex", message = "Read logs and test" });
        Assert.False(sent.Error, sent.Text);
        var id = tasks.Snapshot().Single().Id;
        Assert.NotNull(host);
        Assert.Null(host.Desktop);
        Assert.Equal("access", Assert.Single(host.Groups()).Name);
        var decision = new { id, pc = new { window = "42", mode = "interact" }, deny = !approve };
        Assert.True((await Call(tasks, AgentTools.Grant, decision)).Error);
        var pending = TaskAccessTests.InvokeAsync(http, host.Url, OnDemandToolsTests.Call(host.Groups(), TaskAccess.Request, new { reason = "Check a UI fixture" }, NewId));
        var report = await ReportAsync(tasks);
        Assert.Contains("Check a UI fixture", report.Say);
        Assert.Equal(automatic, report.Say!.Contains(SafeCommand.Explain(CommandConcern.AccessConsent)));
        tasks.Reported(report.Id);
        Assert.True((await Call(tasks, AgentTools.Grant, decision, maySend: false)).Error);
        Assert.True((await TaskAccessTests.InvokeAsync(http, host.Url, new { name = AgentTools.Grant, arguments = decision, _meta = new { threadId = NewId } })).Bool("isError"));
        Assert.Null(host.Desktop);
        if (answer == "timeout") clock.Advance(TimeSpan.FromSeconds(90));
        else Assert.False((await Call(tasks, AgentTools.Grant, decision)).Error);
        var result = await pending;
        Assert.Equal(!approve, result.Bool("isError"));
        if (approve) Assert.Contains("click_window", result.GetRawText());
        Assert.True((await Call(tasks, AgentTools.Grant, decision)).Error);
        if (approve)
        {
            Assert.Null(ControlLease.Acquire("window:42"));
            using var other = ControlLease.Acquire("window:43");
            Assert.NotNull(other);
            var click = OnDemandToolsTests.Call(host.Groups(), TaskAccess.Click, new { x = 1, y = 2 }, NewId);
            Assert.Contains("fake click_window", (await TaskAccessTests.InvokeAsync(http, host.Url, click)).GetRawText());
        }
        else Assert.Null(host.Desktop);
        codex.Status = "completed";
        await ReportAsync(tasks);
        Assert.True(host.Expiry.IsCancellationRequested);
        using var released = ControlLease.Acquire("window:42");
        Assert.NotNull(released);
    }
}

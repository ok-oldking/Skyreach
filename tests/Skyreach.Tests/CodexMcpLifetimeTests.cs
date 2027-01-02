using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public partial class CodexAppServerTests
{
    private sealed class ExpiringTools : IAgentTools
    {
        public int Calls;
        public CodexMcpHost Host = null!;

        public Task<ToolResult> CallAsync(string tool, JsonElement args, bool maySend, CancellationToken token)
        {
            Calls++;
            Host.Expire(); // Fire the one-hour timer while the HTTP request is in flight.
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new ToolResult(tool));
        }
    }

    private static async Task<(HttpStatusCode Status, bool Accepted)> CallTool(HttpClient http, CodexMcpHost host,
        string? key, string name, string threadId = "t1")
    {
        http.DefaultRequestHeaders.Authorization = key == null ? null : new("Bearer", key);
        object arguments = name == AgentTools.Status ? new { } : new { text = "Test" };
        using var response = await http.PostAsJsonAsync(host.Url, new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments, _meta = new { threadId } }
        });
        return (response.StatusCode, response.IsSuccessStatusCode &&
            (await response.Content.ReadFromJsonAsync<JsonElement>()).Prop("result").Prop("isError").ValueKind == JsonValueKind.False);
    }

    [Fact]
    public async Task MainChatRenewsExpiredToolsBetweenTurnsWithoutInterruptingOrReplayingCalls()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var submissions = 0;
        Server? server = null;
        var tools = new ExpiringTools();
        await using var chat = new CodexAppServerBackend(_ =>
        {
            server = new Server((method, data) =>
            {
                switch (method)
                {
                    case "thread/read": return new { thread = Thread([]) };
                    case "thread/turns/list": return new { data = Array.Empty<object>() };
                    case "thread/loaded/list": return new { data = new[] { "t1" } };
                    case "thread/queue/add":
                        submissions++;
                        return Queued(data.Str("clientUserMessageId"), data);
                    case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                    case "thread/queue/start":
                        started.TrySetResult();
                        return new { turn = new { id = "mine" } };
                    default: return null;
                }
            });
            return Task.FromResult<ICodexAppServer>(server);
        }) { EnablePresentation = true, RestoreChat = "t1", Agents = tools };
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
        chat.Start();
        var session = await opened.Task.WaitAsync(Timeout);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = Timeout };
        Task<(HttpStatusCode Status, bool Accepted)> Call(string? key, string name, string threadId = "t1") =>
            CallTool(http, tools.Host, key, name, threadId);

        var previousKey = "invalid";
        for (var turn = 1; turn <= 2; turn++)
        {
            started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Finished(bool ok, string _) => done.TrySetResult(ok);
            chat.ResponseFinished += Finished;
            chat.RequestSend(new(session.Id, "Test", []));
            await started.Task.WaitAsync(Timeout);
            tools.Host = Assert.IsType<CodexMcpHost>(chat.OutputHost);
            var config = server!.Calls.Last(c => c.Method == "thread/resume").Params.Prop("config");
            Assert.Equal(tools.Host.Url, config.Prop("mcp_servers").Prop("skyreach").Str("url"));
            var launch = new ProcessStartInfo();
            tools.Host.ConfigureProcess(launch);
            var key = launch.Environment[CodexMcpHost.TokenVariable]!;
            Assert.Equal((HttpStatusCode.OK, true), await Call(key, "speak"));
            Assert.Equal((HttpStatusCode.OK, true), await Call(key, AgentTools.Status));
            Assert.Equal((HttpStatusCode.OK, true), await Call(key, "display_message"));
            Assert.Equal((HttpStatusCode.Unauthorized, false), await Call(previousKey, AgentTools.Status));
            Assert.Equal((HttpStatusCode.Unauthorized, false), await Call(null, AgentTools.Status));
            Assert.Equal((HttpStatusCode.OK, false), await Call(key, AgentTools.Status, "other"));
            Assert.Equal(turn, tools.Calls);
            Assert.Equal(turn, submissions);
            server.Notify("item/completed", new { threadId = "t1", turnId = "mine", item = new { type = "agentMessage", id = "f", text = "Done" } });
            var status = turn == 1 ? "completed" : "interrupted";
            server.Notify("turn/completed", new { threadId = "t1", turn = new { id = "mine", status } });
            Assert.Equal(turn == 1, await done.Task.WaitAsync(Timeout));
            chat.ResponseFinished -= Finished;
            Assert.True(tools.Host.Expiry.IsCancellationRequested);
            Assert.Equal((HttpStatusCode.Unauthorized, false), await Call(key, "speak"));
            previousKey = key;
        }
    }

    [Theory]
    [InlineData("t1", "mine", true)]
    [InlineData("other", "mine", false)]
    [InlineData("t1", "other", false)]
    [InlineData("t1", "", false)]
    [InlineData("", "", false)]
    [InlineData("t1", "mine", false, true)]
    [InlineData("t1", "mine", true, false, true)]
    [InlineData("t1", "mine", true, false, false, "item/agentMessage/delta")]
    [InlineData("t1", "other", false, false, false, "item/agentMessage/delta")]
    [InlineData("t1", "mine", false, true, false, "item/agentMessage/delta")]
    [InlineData("t1", "mine", false, false, false, "item/agentMessage/delta", "before")]
    [InlineData("t1", "mine", false, false, false, "item/completed", "before")]
    [InlineData("t1", "mine", true, false, false, "item/agentMessage/delta", "after")]
    public async Task OnlyProgressOnTheActiveTurnKeepsMainChatToolsBound(string threadId, string turnId, bool active,
        bool fixedLimit = false, bool reachCap = false, string method = "item/started", string? steeredItem = null)
    {
        var server = new Server((method, data) => method switch
        {
            "thread/read" => new { thread = Thread([]) },
            "thread/turns/list" => new { data = Array.Empty<object>() },
            "thread/loaded/list" => new { data = new[] { "t1" } },
            "thread/queue/add" => Queued(data.Str("clientUserMessageId"), data),
            "thread/queue/list" => new { data = new[] { new { id = "q1" } } },
            "thread/queue/start" => new { turn = new { id = "mine" } },
            "turn/steer" => new { turnId = "mine" },
            _ => null
        });
        var clock = new HandClock(DateTimeOffset.UnixEpoch);
        var limit = TimeSpan.FromMinutes(20);
        await using var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server))
        {
            EnablePresentation = true, RestoreChat = "t1", ReplyClock = clock, Patience = fixedLimit ? limit : null
        };
        using var processed = new SemaphoreSlim(0);
        chat.ContextCompacted += _ => processed.Release();
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
        chat.ResponseFinished += (_, message) => done.TrySetResult(message);
        chat.Start();
        var session = await opened.Task.WaitAsync(Timeout);
        chat.RequestSend(new(session.Id, "Test", []));
        await UntilAsync(() => chat.OwnsRunningTask && clock.WaitsFor(limit));
        var host = Assert.IsType<CodexMcpHost>(chat.OutputHost);
        var launch = new ProcessStartInfo();
        host.ConfigureProcess(launch);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = Timeout };
        var key = launch.Environment[CodexMcpHost.TokenVariable];
        async Task<bool> CanSpeak() => (await CallTool(http, host, key, "speak")).Accepted;
        Assert.True(await CanSpeak());
        // The non-item marker runs on the same reader, after even an ignored notification.
        async Task Processed()
        {
            server.Notify("thread/compacted", new { threadId = "t1", turnId = "mine" });
            Assert.True(await processed.WaitAsync(Timeout));
        }
        if (steeredItem != null)
        {
            // An item from before an added message belongs to the earlier answer, so its late output is no progress.
            server.Notify("item/started", new { threadId = "t1", turnId = "mine", item = new { id = "before", type = "agentMessage" } });
            await Processed();
            Assert.True(await chat.SteerAsync(new(session.Id, "More", [])));
            await Processed();
        }
        var step = TimeSpan.FromMinutes(15);
        var progress = reachCap ? (int)(TimeSpan.FromHours(12) / step) - 1 : 1;
        for (var i = 0; i < progress; i++)
        {
            clock.Advance(step);
            if (threadId.Length > 0)
            {
                var id = steeredItem ?? $"i{i}";
                server.Notify(method, method == "item/agentMessage/delta"
                    ? new { threadId, turnId, itemId = id, delta = "Word" }
                    : new { threadId, turnId, item = new { id, type = "commandExecution" } });
            }
            await Processed();
            Assert.Equal(active, clock.WaitsFor(limit));
        }
        clock.Advance((reachCap ? step : limit - step) - TimeSpan.FromTicks(1));
        Assert.True(await CanSpeak());
        clock.Advance(TimeSpan.FromTicks(1));
        var stop = active && !reachCap;
        if (stop)
        {
            Assert.True(await CanSpeak());
            chat.RequestStopReply();
        }
        Assert.Equal(stop ? "Stopped" : CodexAppServerBackend.TimedOut, await done.Task.WaitAsync(Timeout));
        Assert.False(await CanSpeak());
    }

    private sealed class SlowToClose(Server inner) : ICodexAppServer
    {
        public readonly TaskCompletionSource Closing = new(TaskCreationOptions.RunContinuationsAsynchronously), Close = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Closed;
        public event Action<string, JsonElement>? Notified { add => inner.Notified += value; remove => inner.Notified -= value; }
        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token) => inner.CallAsync(method, parameters, token);
        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Closed);
            Closing.TrySetResult();
            await Close.Task;
        }
    }

    /// <summary>A task that ends while Skyreach closes is disposed by its own end and by the task list.</summary>
    [Fact]
    public async Task ASecondDisposalWaitsForTheFirstAndClosesNothingTwice()
    {
        var server = new SlowToClose(new Server((method, _) => method switch
        {
            "thread/read" => new { thread = Thread([]) },
            "thread/turns/list" => new { data = Array.Empty<object>() },
            _ => null
        }));
        var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server)) { RestoreChat = "t1" };
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += s => { if (s != null) opened.TrySetResult(); };
        chat.Start();
        await opened.Task.WaitAsync(Timeout);
        var first = chat.DisposeAsync().AsTask();
        await server.Closing.Task.WaitAsync(Timeout);
        var second = chat.DisposeAsync().AsTask();
        Assert.False(first.IsCompleted || second.IsCompleted);
        server.Close.SetResult();
        await Task.WhenAll(first, second).WaitAsync(Timeout);
        await chat.DisposeAsync();
        Assert.Equal(1, server.Closed);
    }

    [Fact]
    public async Task ExpiryRejectsNewTurnsAndDisposalCancelsEvenAnActiveTurn()
    {
        await using var idle = new CodexMcpHost();
        idle.Expire();
        Assert.True(idle.Expiry.IsCancellationRequested);
        Assert.False(idle.TryBeginMainTurn());

        var active = new CodexMcpHost();
        await active.StartAsync();
        Assert.True(active.TryBeginMainTurn());
        active.Expire();
        Assert.False(active.Expiry.IsCancellationRequested);
        await active.DisposeAsync();
        Assert.True(active.Expiry.IsCancellationRequested);
        Assert.False(active.TryBeginMainTurn());
    }
}

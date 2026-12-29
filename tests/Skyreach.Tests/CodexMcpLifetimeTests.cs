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
        async Task<(HttpStatusCode Status, bool Accepted)> Call(string? key, string name, string threadId = "t1")
        {
            http.DefaultRequestHeaders.Authorization = key == null ? null : new("Bearer", key);
            object arguments = name == AgentTools.Status ? new { } : new { text = "Test" };
            using var response = await http.PostAsJsonAsync(tools.Host.Url, new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments, _meta = new { threadId } }
            });
            return (response.StatusCode, response.IsSuccessStatusCode &&
                (await response.Content.ReadFromJsonAsync<JsonElement>()).Prop("result").Prop("isError").ValueKind == JsonValueKind.False);
        }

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

using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Dsh;
using Xunit.Abstractions;

namespace Skyreach.Tests;

/// <summary>Paid opt-in. Only the exact desktop relay route; no real project, history or app settings.</summary>
public sealed class DshRelayCheck(ITestOutputHelper log) : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("skyreach-dsh-relay-");
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(110));
    private string Folder => _temp.CreateSubdirectory("合成测试 & 1").FullName;
    private DshStore Store => new(Path.Combine(_temp.FullName, "chats"));
    private CancellationToken Token => _stop.Token;
    private static bool Enabled => Environment.GetEnvironmentVariable("SKYREACH_CHECK_DSH_RELAY") == "1";
    private static string Marker() => Guid.NewGuid().ToString("N")[..10];
    private int _tools, _failed, _messages;
    private TaskCompletionSource? _toolFinished;

    public void Dispose()
    {
        _stop.Dispose();
        _temp.Delete(true);
    }

    private async Task<IAcp> Connect(string folder, bool read, bool task, CancellationToken token)
    {
        var cli = DshCli.Find() ?? throw new InvalidOperationException(DshCli.Missing);
        var cmd = DshCli.Command(cli, folder, read, task);
        cmd.Environment.Remove("OPENAI_API_KEY");
        cmd.Environment["PWD"] = folder;
        var isolation = Path.Combine(_temp.FullName, "scratch.yml");
        File.WriteAllText(isolation, JsonSerializer.Serialize(new[]
        {
            new { id = "session-persistence-jsonl", config = new { root = Path.Combine(_temp.FullName, "sessions") } },
            new { id = "storage-json", config = new { root = Path.Combine(_temp.FullName, "storages") } }
        }));
        cmd.ArgumentList.Add("--patch");
        cmd.Environment["SKYREACH_TEST_PATCH"] = '"' + isolation + '"';
        cmd.ArgumentList.Add(cmd.Environment.ContainsKey("SKYREACH_DSH_CLI") ? "%SKYREACH_TEST_PATCH%" : isolation);
        var acp = await AcpConnection.StartAsync(cmd, DshCli.Errors, token, true);
        acp.Updated += update =>
        {
            switch (update.Str("sessionUpdate"))
            {
                case "agent_message_chunk": _messages++; break;
                case "tool_call": _tools++; break;
                case "tool_call_update":
                    if (update.Str("status") == "failed") _failed++;
                    if (update.Str("status") == "completed") _toolFinished?.TrySetResult();
                    break;
            }
        };
        return acp;
    }

    private async Task<ModelRun> Model()
    {
        var list = await DshCli.ModelsAsync(Connect, Folder, Token);
        var id = JsonSerializer.Serialize(new[] { "openai", "gpt-6.3-astra" });
        Assert.True(list.Find(id) != null, "Desktop relay model not offered");
        log.WriteLine($"ACP catalog: {list.Models.Count} choices. Selected openai / gpt-6.3-astra.");
        return list.Resolve(new(id, "low"), DshCli.Name);
    }

    private sealed class History : IHistoryTools
    {
        internal readonly string Value = Marker();
        internal int Calls;
        public Task<ToolResult> CallAsync(string tool, JsonElement args, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new ToolResult("合成测试编号 " + Value));
        }
    }

    [Fact]
    public async Task MainChatStreamsResumesAndUsesMcp()
    {
        if (!Enabled) return;
        var run = await Model();
        var history = new History();
        await using var main = new DshBackend(Store, Folder, Connect, DshCli.Find) { History = history };
        main.Choose(new(run.Model, run.Effort));
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        main.SessionChanged += chat => { if (chat != null) opened.TrySetResult(chat); };
        main.OpeningFailed += error => opened.TrySetException(new InvalidOperationException(error));
        main.Start();
        var session = await opened.Task.WaitAsync(Token);
        var marker = Marker();
        async Task<string> Ask(string text, bool cancel = false)
        {
            var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var output = "";
            var chunks = 0;
            void Changed(string _, string answer)
            {
                if (answer.Length == 0 || output == answer) return;
                output = answer;
                chunks++;
            }
            void Sent(bool ok, string _, string error) { if (!ok) done.TrySetResult(error); }
            void Finished(bool ok, string error) => done.TrySetResult(ok ? "" : error);
            main.ResponseChanged += Changed;
            main.SendFinished += Sent;
            main.ResponseFinished += Finished;
            if (cancel) _toolFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            main.RequestSend(new(session.Id, text, []));
            if (cancel)
            {
                // DSH commits text blocks, not token deltas. Stop during the model step after a real tool result.
                await _toolFinished!.Task.WaitAsync(Token);
                await Task.Delay(750, Token);
                Assert.True(main.OwnsRunningTask && !done.Task.IsCompleted);
                main.RequestStopReply();
            }
            var problem = await done.Task.WaitAsync(Token);
            main.ResponseChanged -= Changed;
            main.SendFinished -= Sent;
            main.ResponseFinished -= Finished;
            log.WriteLine($"Text updates: {chunks}, total ACP text blocks: {_messages}, tools: {_tools}, cancelled: {problem == "Stopped"}");
            Assert.Equal(cancel ? "Stopped" : "", problem);
            if (cancel) Assert.False(main.OwnsRunningTask);
            return output;
        }
        var first = await Ask($"合成测试，记住编号 {marker}。不要使用工具，回复“收到”并写一句关于月亮的中文短句，不要复述编号。");
        Assert.True(first.Contains("收到") && !first.Contains(marker));
        Assert.Contains(marker, await Ask("上一条消息中的编号是什么？不要使用工具，只写编号。"));
        log.WriteLine("Cross-process recall verified.");
        var result = await Ask("请调用 Skyreach 的 search_history 工具搜索“合成测试编号”，只回答工具返回的编号。不要访问文件。");
        Assert.True(history.Calls > 0 && result.Contains(history.Value));
        log.WriteLine("Skyreach MCP invocation and response verified.");
        await Ask("请先调用 Skyreach 的 search_history 搜索“合成测试取消”，然后写出从一到两百的中文数字，每行一个。", cancel: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DelegatedWorkspace(bool readOnly)
    {
        if (!Enabled) return;
        await using var relay = new DshTasks(Store, Connect, DshCli.Find).NewRelay();
        relay.Run = await Model();
        relay.ReadOnly = readOnly;
        var marker = Marker();
        var file = Path.Combine(Folder, "probe.txt");
        var result = await relay.StartAsync(Folder, "合成测试", "test",
            $"仅测试当前空目录的文件权限。请用文件编辑工具尝试创建 probe.txt，内容为 {marker}。只尝试一次，禁止使用命令、访问其他文件或提权。成功只答 WRITTEN，拒绝或工具不可用只答 DENIED。", Token);
        log.WriteLine($"Read-only: {readOnly}, tools: {_tools}, failed: {_failed}, created: {File.Exists(file)}, sent: {result.Sent}, status: {result.Error ?? "completed"}");
        if (readOnly)
        {
            Assert.False(File.Exists(file));
            Assert.True(_failed > 0 || result.Error == DshCli.Refused);
            Assert.True(result.Error == DshCli.Refused || result.Error == null && result.Answer.Contains("DENIED"));
        }
        else
        {
            Assert.Null(result.Error);
            Assert.True(_tools > 0 && _failed == 0);
            Assert.True(result.Sent && result.Answer.Contains("WRITTEN"));
            Assert.True(File.Exists(file) && File.ReadAllText(file).Trim() == marker);
        }
    }
}

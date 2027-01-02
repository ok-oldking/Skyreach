using System.Text.Json;
using System.Net.Http.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Dsh;
using Skyreach.Core.Configuration;

namespace Skyreach.Tests;

public sealed class DshTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-dsh-tests-");
    private string Folder => _root.CreateSubdirectory("project 中文 & 1").FullName;
    private DshStore Store => new(Path.Combine(_root.FullName, "history"));
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    public void Dispose() => _root.Delete(true);

    private sealed class Server : IAcp
    {
        public event Action<JsonElement>? Updated;
        public event Action<string>? Refused;
        public bool TakesImages { get; set; }
        public bool SupportsHttp { get; set; } = true;
        public bool Closed, Killed, Disposed;
        public string Id = Guid.NewGuid().ToString();
        public string Model = "m1", Effort = "high";
        public Func<Server, JsonElement>? Catalog;
        public string Reason = "end_turn";
        public JsonElement Open, Prompt;
        public readonly List<string> Calls = [];
        public Func<Server, CancellationToken, Task>? Reply;

        public Task<IAcp> Connect(string folder, bool read, bool task, CancellationToken token) => Task.FromResult<IAcp>(this);
        public void ListenTo(string id) => Assert.Equal(Id, id);
        public void Deny() => Refused?.Invoke("edit");
        public void Say(string text, string kind = "agent_message_chunk") =>
            Updated?.Invoke(Json(new { sessionUpdate = kind, content = new { type = "text", text } }));
        public void Tool(string id, string kind, string status, string? title = null) =>
            Updated?.Invoke(Json(new { sessionUpdate = kind, toolCallId = id, status, title }));
        public void EndAll() => Killed = true;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }

        public Task NotifyAsync(string method, object parameters)
        {
            Assert.Equal(Id, Json(parameters).Str("sessionId"));
            Calls.Add(method);
            return Task.CompletedTask;
        }

        private JsonElement Options() => Catalog?.Invoke(this) ?? Json(new
        {
            sessionId = Id,
            configOptions = new object[]
            {
                new { id = "model", currentValue = Model, options = new[] { new { name = "Account", options = new[]
                    { new { name = "Flash", value = "m1" }, new { name = "Pro", value = "m2" } } } } },
                new { id = "reasoning_effort", currentValue = Effort, options = new[] { new { value = "high" }, new { value = "low" } } }
            }
        });

        public async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            Calls.Add(method);
            var p = Json(parameters);
            switch (method)
            {
                case "session/resume":
                    Id = p.Str("sessionId");
                    goto case "session/new";
                case "session/new":
                    Open = p;
                    return Options();
                case "session/set_config_option":
                    if (p.Str("configId") == "model") Model = p.Str("value");
                    else Effort = p.Str("value");
                    return Options();
                case "session/prompt":
                    Assert.Equal(Id, p.Str("sessionId"));
                    Prompt = p;
                    if (Reply != null) await Reply(this, token);
                    else
                    {
                        Say("private", "agent_thought_chunk");
                        Say("中文");
                        Say("回答");
                    }
                    return Json(new { stopReason = Reason });
                case "session/close":
                    Closed = true;
                    return Json(new { });
                default: throw new InvalidOperationException(method);
            }
        }
    }

    [Fact]
    public async Task DiscoveryConfirmsTheCatalogAndEachModelsOwnLevelsWithoutInference()
    {
        var flash = JsonSerializer.Serialize(new[] { "deepseek-official", "flash" });
        var account = JsonSerializer.Serialize(new[] { "deepseek-account", "account" });
        var relay = JsonSerializer.Serialize(new[] { "openai", "relay" });
        bool signedIn = false, configured = true;
        var probes = new List<Server>();
        Task<IAcp> Connect(string folder, bool read, bool task, CancellationToken token)
        {
            var probe = new Server { Model = flash, Catalog = s =>
            {
                var options = new List<object>();
                // The selected route appears even without credentials.
                if (s.Model == flash || signedIn) options.Add(new { value = flash, name = "flash" });
                if (signedIn) options.Add(new { value = account, name = "Account model" });
                if (configured) options.Add(new { value = relay, name = "Relay model" });
                var levels = s.Model == relay ? new[] { "low", "max" } : s.Model == flash ? ["high"] : [];
                return Json(new
                {
                    sessionId = s.Id,
                    configOptions = new object[]
                    {
                        new { id = "model", currentValue = s.Model, options = new[] { new { name = "Test", options } } },
                        new { id = "reasoning_effort", options = levels.Select(value => new { value }) }
                    }
                });
            }};
            probes.Add(probe);
            return probe.Connect(folder, read, task, token);
        }
        var list = await DshCli.ModelsAsync(Connect, Folder, default);
        Assert.False(list.DefaultAvailable);
        Assert.Equal(relay, Assert.Single(list.Models).Id);
        Assert.Equal("Test · Relay model", list.Find(relay)!.Name);
        Assert.Equal(["low", "max"], list.Efforts(relay));
        Assert.Empty(list.AnyEfforts);
        Assert.Throws<AgentError>(() => list.Resolve(new(account), "dsh"));

        configured = false;
        var none = await Assert.ThrowsAsync<AgentError>(() => DshCli.ModelsAsync(Connect, Folder, default));
        Assert.Equal(DshCli.NoModels, none.Message);
        signedIn = true;
        var refreshed = await DshCli.ModelsAsync(Connect, Folder, default);
        Assert.True(refreshed.DefaultAvailable);
        Assert.Equal(["high"], refreshed.Efforts(flash));
        Assert.Empty(refreshed.Efforts(account)!);
        Assert.Null(refreshed.Find(relay));
        var turn = new DshTurn(Connect);
        var error = await Assert.ThrowsAsync<AgentError>(() => turn.RunAsync(Folder, null, true, true, new("", "test", []),
            new(relay), null, null, default));
        Assert.Equal(DshCli.Model, error.Message);
        Assert.All(probes, p =>
        {
            Assert.DoesNotContain("session/prompt", p.Calls);
            Assert.True(p.Closed && p.Disposed);
        });
    }

    [Fact]
    public async Task MenuRefreshDropsStaleRoutesKeepsTheChoiceAndRecovers()
    {
        var online = true;
        Task<IAcp> Connect(string folder, bool read, bool task, CancellationToken token)
        {
            var server = new Server();
            if (!online) server.Catalog = s => Json(new { sessionId = s.Id, configOptions = Array.Empty<object>() });
            return server.Connect(folder, read, task, token);
        }
        await using var main = new DshBackend(Store, Folder, Connect, () => "dsh");
        var ready = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var states = System.Threading.Channels.Channel.CreateUnbounded<ModelPickerState>();
        main.Choose(new("m2", "low"));
        main.SessionChanged += chat => { if (chat != null) ready.TrySetResult(chat); };
        main.ModelStateChanged += (_, state) =>
        {
            if (state.Models.Count > 0 || state.LoadError.Length > 0) states.Writer.TryWrite(state);
        };
        main.Start();
        using var limit = new CancellationTokenSource(Limit);
        var session = await ready.Task.WaitAsync(limit.Token);
        foreach (var available in new[] { true, false, true })
        {
            online = available;
            main.RequestModelOptions(session.Id);
            var menu = await states.Reader.ReadAsync(limit.Token);
            Assert.Equal(("m2", "low"), (menu.SelectedModelId, menu.SelectedThinkingId));
            if (available)
            {
                Assert.Equal(["", "m1", "m2"], menu.Models.Select(m => m.Id));
                Assert.Equal("Account · Pro", menu.Selected!.Label);
                Assert.Equal(["", "high", "low"], menu.Selected.Levels.Select(e => e.Id));
                Assert.Empty(menu.LoadError);
            }
            else
            {
                Assert.Empty(menu.Models);
                Assert.Equal(DshCli.NoModels, menu.LoadError);
            }
        }
    }

    [Fact]
    public void SettingsRoundTripAndCliDiscoveryAreIndependent()
    {
        var settings = new AppSettings { DefaultProvider = "dsh", CodexChat = "old", ClaudeChat = "other", AntigravityChat = "third" };
        var provider = Assert.IsType<ChatProvider>(ChatProviders.Find("dsh"));
        provider.SaveChat(settings, "ours");
        provider.SaveModel!(settings, new("m1", "low"));
        var restored = Json(settings).Deserialize<AppSettings>()!;
        restored.Normalize();
        Assert.Equal(("dsh", "ours", "old", "other", "third"),
            (restored.DefaultProvider, restored.DshChat, restored.CodexChat, restored.ClaudeChat, restored.AntigravityChat));
        Assert.Equal(new ModelChoice("m1", "low"), provider.SavedModel!(restored));
        var bin = _root.CreateSubdirectory("Programs/DeepSeek Harness/resources/runtime/cli/bin");
        var name = OperatingSystem.IsWindows() ? "dsh.cmd" : "dsh";
        var installed = Path.Combine(bin.FullName, name);
        File.WriteAllText(installed, "");
        Assert.Equal(installed, DshCli.Find(".", _root.FullName));
        var path = Path.Combine(Folder, name);
        File.WriteAllText(path, "");
        Assert.Equal(path, DshCli.Find(Folder, _root.FullName));
        var info = DshCli.Command(path, Folder, true, true, home: _root.FullName);
        Assert.DoesNotContain("--patch", info.ArgumentList);
        var profile = _root.CreateSubdirectory("profiles/desktop");
        File.WriteAllText(Path.Combine(profile.FullName, "cordis.patch.yml"), "[]");
        var overlay = DshCli.Command(path, Folder, true, true, home: _root.FullName);
        Assert.Contains("--patch", overlay.ArgumentList);
        Assert.DoesNotContain(profile.FullName, string.Join(" ", overlay.ArgumentList));
        Assert.Equal("read-only", overlay.Environment["DSH_PERMISSION_MODE"]);
        Assert.Equal("read-only", info.Environment["DSH_PERMISSION_MODE"]);
        Assert.Equal("1", info.Environment[CliProcess.TaskVariable]);
        Assert.Equal("workspace-write", DshCli.Command(path, Folder, false, true).Environment["DSH_PERMISSION_MODE"]);
        Assert.DoesNotContain(Folder, string.Join(" ", info.ArgumentList));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VoiceCorrectionTravelsWithTheFirstToolOrAnswer(bool tool)
    {
        var stamp = new MessageStamp(DateTimeOffset.Now, MessageInput.Voice);
        var server = new Server();
        server.Reply = async (s, token) =>
        {
            if (tool)
            {
                var mcp = Assert.Single(s.Open.Items("mcpServers"));
                using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
                client.DefaultRequestHeaders.Add("Authorization", mcp.Items("headers").Single().Str("value"));
                async Task<JsonElement> Call(string method, object args)
                {
                    using var response = await client.PostAsJsonAsync(mcp.Str("url"), new { jsonrpc = "2.0", id = 1, method, @params = args }, token);
                    return (await response.Content.ReadFromJsonAsync<JsonElement>(token)).Prop("result");
                }
                var list = await Call("tools/list", new { });
                Assert.Equal("string", list.Items("tools").First(t => t.Str("name") == "more_tools").Prop("inputSchema").Prop("properties").Prop("fix").Str("type"));
                var result = await Call("tools/call", new { name = "more_tools", arguments = new { group = "history", fix = "App Store" } });
                Assert.False(result.Bool("isError"));
            }
            s.Say("Answer.");
            if (!tool)
            {
                s.Say("\n\n#");
                s.Say(stamp.VoiceId + " App");
                s.Say(" Store");
                s.Say("\n");
            }
        };
        await using var main = new DshBackend(Store, Folder, server.Connect, () => "dsh")
        {
            History = new ConversationHistory(new ConversationLedger(Path.Combine(_root.FullName, "ledger")), () => throw new InvalidOperationException())
        };
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var edits = new List<(string, string)>();
        var output = new List<string>();
        main.SessionChanged += chat => { if (chat != null) opened.TrySetResult(chat); };
        main.VoiceCorrected += (id, text) => edits.Add((id, text));
        main.LocalVoiceUpdated += (text, _) => output.Add(text);
        main.ResponseChanged += (_, text) => output.Add(text);
        main.SendFinished += (ok, _, error) => { if (!ok) finished.TrySetResult(error); };
        main.ResponseFinished += (_, error) => finished.TrySetResult(error);
        main.Start();
        main.RequestSend(new((await opened.Task.WaitAsync(Limit)).Id, "AB store", []) { Stamp = stamp });
        Assert.Equal("", await finished.Task.WaitAsync(Limit));
        Assert.Single(server.Calls, c => c == "session/prompt");
        Assert.Contains(CodexPresentation.CorrectionRule, server.Prompt.Items("prompt").First().Str("text"));
        Assert.Contains(CodexPresentation.CorrectionRule, CodexPresentation.Instructions);
        // Grammar goes along with a correction and never causes one.
        Assert.Contains("fix grammar (tense, agreement, articles) with the smallest change, but never correct for grammar alone.", CodexPresentation.CorrectionRule);
        Assert.Contains("fillers, repetitions and stutters", CodexPresentation.CorrectionRule);
        Assert.Contains("first verbatim transcript", CodexPresentation.Instructions);
        Assert.Equal((stamp.VoiceId, "App Store"), Assert.Single(edits));
        Assert.All(output, text => Assert.True(text.Trim() is "" or "Answer.", text));
        var messages = Store.Past(server.Id).Messages;
        Assert.Equal("App Store", messages[0].Message.Text);
        Assert.Null(messages[0].Message.OriginalText);
        Assert.True(messages[0].Message.WasCorrected);
        Assert.Equal("Answer.", messages[1].Message.Text);
    }

    [Theory]
    [InlineData("end_turn", "", false)]
    [InlineData("max_tokens", "Partial answer.", false)]
    [InlineData("end_turn", "Answer.", true)]
    public async Task PrivateCorrectionLinesNeverBecomeAnswersAndVisiblePartialRepliesSurvive(string reason, string answer, bool ok)
    {
        var stamp = new MessageStamp(DateTimeOffset.Now, MessageInput.Voice);
        var server = new Server { Reason = reason, Reply = (s, _) =>
        {
            s.Say("#");
            s.Say(stamp.VoiceId + " App Store");
            if (answer.Length > 0) s.Say("\r\n\r\n" + answer);
            return Task.CompletedTask;
        }};
        await using var main = new DshBackend(Store, Folder, server.Connect, () => "dsh");
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new List<string>();
        main.SessionChanged += chat => { if (chat != null) opened.TrySetResult(chat); };
        main.LocalVoiceUpdated += (text, _) => output.Add(text);
        main.ResponseChanged += (_, text) => output.Add(text);
        main.ResponseFinished += (success, _) => finished.TrySetResult(success);
        main.Start();
        main.RequestSend(new((await opened.Task.WaitAsync(Limit)).Id, "AB store", []) { Stamp = stamp });
        Assert.Equal(ok, await finished.Task.WaitAsync(Limit));
        Assert.All(output, text => Assert.True(text.Trim() == "" || text.Trim() == answer, text));
        var entry = Assert.Single(Store.Read(server.Id)!.Entries);
        Assert.Equal(answer, entry.Answer);
        Assert.Equal(ok, entry.Error == null);
        Assert.Single(server.Calls, c => c == "session/prompt");
    }

    [Fact]
    public async Task MainChatRestoresOnlyItsOwnHistoryAndRebindsMcp()
    {
        var servers = new List<Server>();
        Task<IAcp> Connect(string folder, bool read, bool task, CancellationToken token)
        {
            Assert.True(read && !task);
            var server = new Server();
            servers.Add(server);
            return server.Connect(folder, read, task, token);
        }
        var id = "";
        var keys = new HashSet<string>();
        for (var n = 0; n < 2; n++)
        {
            await using var main = new DshBackend(Store, Folder, Connect, () => "dsh") { RestoreChat = id, OpeningPrompt = "test instructions" };
            var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var accepted = 0;
            string speech = "";
            main.Choose(new("m2", "low"));
            main.SessionChanged += chat => { if (chat != null) opened.TrySetResult(chat); };
            main.ChatOpened += chat => id = chat;
            main.SendFinished += (ok, _, error) => { if (ok) accepted++; else finished.TrySetResult(error); };
            main.LocalVoiceUpdated += (text, final) => { if (final) speech = text; };
            main.ResponseFinished += (ok, error) => finished.TrySetResult(ok ? "ok" : error);
            main.Start();
            var session = await opened.Task.WaitAsync(Limit);
            Assert.Equal(n * 2, session.History!.Count);
            main.RequestSend(new(session.Id, "你好 & echo %PATH%", []) { Handover = "old context" });
            Assert.Equal("ok", await finished.Task.WaitAsync(Limit));
            var server = servers[^1];
            Assert.Equal("中文回答", speech);
            Assert.Equal(1, accepted);
            Assert.Equal(id, server.Id);
            Assert.Equal(n == 0 ? "session/new" : "session/resume", server.Calls[0]);
            Assert.Equal(("m2", "low"), (server.Model, server.Effort));
            Assert.True(server.Closed && server.Disposed);
            var mcp = Assert.Single(server.Open.Items("mcpServers"));
            Assert.Equal("http", mcp.Str("type"));
            var header = Assert.Single(mcp.Items("headers"));
            Assert.Equal("Authorization", header.Str("name"));
            Assert.True(keys.Add(header.Str("value")));
            var text = string.Join("", server.Prompt.Items("prompt").Select(p => p.Str("text")));
            Assert.Contains("test instructions", text);
            Assert.Contains("你好 & echo %PATH%", text);
            Assert.Contains("old context", text);
        }
        var history = Store.Past(id);
        Assert.Equal(4, history.Messages.Count);
        Assert.Equal("你好 & echo %PATH%", history.Messages[0].Message.Text);
        Assert.Equal("中文回答", history.Messages[3].Message.Text);
        Assert.Empty(Store.List(false));
        Assert.DoesNotContain("Bearer ", File.ReadAllText(Directory.GetFiles(Path.Combine(_root.FullName, "history")).Single()));
    }

    [Fact]
    public async Task ProjectTurnsKeepTheirFolderAndPermissionsAndRejoinWithoutResending()
    {
        var server = new Server();
        var agent = new DshTasks(Store, server.Connect, () => "dsh");
        await using var first = agent.NewRelay();
        string? place = null;
        first.Placed += (_, p) => place = p;
        var result = await first.StartAsync(Folder, "示例", "task1", "第一轮", default);
        Assert.True(result.Sent);
        Assert.Null(result.Error);
        var chat = Assert.Single(await agent.ChatsAsync(default));
        Assert.Equal(Folder, server.Open.Str("cwd"));
        Assert.Empty(server.Open.Items("mcpServers"));
        Assert.Equal(PastState.Missing, Store.Past(chat.Id).State);
        await using var second = agent.NewRelay();
        var next = await second.SendAsync(chat, "task2", "第二轮", true, default);
        Assert.Null(next.Error);
        Assert.Equal(chat.Id, server.Open.Str("sessionId"));
        Assert.Equal(4, (await agent.HistoryAsync(chat, default)).Count);
        await using var read = agent.NewRelay();
        read.ReadOnly = true;
        Assert.False((await read.SendAsync(chat, "task3", "只读", true, default)).Sent);
        Assert.False((await second.SendAsync(chat, "task4", "重复使用", true, default)).Sent);
        await using var wrong = agent.NewRelay();
        Assert.Equal(DshCli.Gone, (await wrong.SendAsync(chat with { Folder = _root.FullName }, "task5", "错误目录", true, default)).Error);
        var joined = await read.RejoinAsync(chat, "task1", place!, true, default);
        Assert.Equal("中文回答", joined.Answer);
        Assert.Equal(2, server.Calls.Count(s => s == "session/prompt"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BoardPropagatesPermissionsAndReportsConfirmedTurnsWithoutCodex(bool existing)
    {
        var server = new Server();
        bool? readOnly = null;
        var agent = new DshTasks(Store, (folder, read, task, token) =>
        {
            readOnly = read;
            Assert.True(task);
            return server.Connect(folder, read, task, token);
        }, () => "dsh");
        Store.Save(new("existing", Folder, false, true, "Existing", [new("one", "before", DateTime.UtcNow, new("user", "before"), "ok", null, true)]));
        await using var tasks = new AgentTasks(_ => throw new CodexAppServerException("No Codex"), _root.FullName, agent) { ChatApp = "dsh" };
        var found = await tasks.CallAsync("find_chats", Json(new { }), true, default);
        Assert.Contains("existing", found.Text);
        var command = existing ? Json(new { chat = "existing", app = "dsh", work = "read", message = "合成测试" })
            : Json(new { project = Folder, app = "dsh", work = "edit", message = "合成测试" });
        var sent = await tasks.AskAsync("send_task", command, true, default);
        Assert.False(sent.Error, sent.Text);
        using var limit = new CancellationTokenSource(Limit);
        while (tasks.NextReport() == null) await Task.Delay(10, limit.Token);
        Assert.Equal(existing, readOnly);
        Assert.Equal(existing ? "session/resume" : "session/new", server.Calls[0]);
        Assert.Contains("中文回答", tasks.NextReport()!.Text);
        Assert.Contains("completed", tasks.NextReport()!.Text);
    }

    [Fact]
    public async Task ConcurrentSendIsBusyAndCancellationClosesSession()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new Server { Reply = async (_, token) => { started.SetResult(); await Task.Delay(Timeout.Infinite, token); } };
        var agent = new DshTasks(Store, server.Connect, () => "dsh");
        using var stop = new CancellationTokenSource(Limit);
        await using var first = agent.NewRelay();
        var running = first.StartAsync(Folder, "Test", "1", "prompt", stop.Token);
        await started.Task.WaitAsync(Limit);
        var chat = Assert.Single(await agent.ChatsAsync(default));
        Assert.True(agent.Busy(chat.Id));
        await using var second = agent.NewRelay();
        Assert.Equal(AgentTasks.BecameBusy, (await second.SendAsync(chat, "2", "wait", true, default)).Error);
        stop.Cancel();
        Assert.Equal("Stopped", (await running).Error);
        Assert.Equal(["session/new", "session/prompt", "session/cancel", "session/close"], server.Calls);
        Assert.True(server.Killed && server.Disposed);
        Assert.False(agent.Busy(chat.Id));
    }

    [Theory]
    [InlineData("Sign in to DeepSeek to use the account provider.")]
    [InlineData("MISSING_CREDENTIAL: no API key")]
    public async Task AuthenticationFailureIsNotDelivery(string reason)
    {
        var server = new Server { Reply = (_, _) => throw new AcpException(-32603, reason + " private value") };
        await using var relay = new DshTasks(Store, server.Connect, () => "dsh").NewRelay();
        var result = await relay.StartAsync(Folder, "Test", "1", "test", default);
        Assert.False(result.Sent);
        Assert.Equal(DshCli.Auth, result.Error);
        Assert.True(server.Closed && server.Disposed);
        Assert.Empty(relay.Written);
    }

    [Fact]
    public async Task ATaskCanBeDisposedByItsEndAndByTheEndOfSkyreach()
    {
        var relay = new DshTasks(Store, new Server().Connect, () => "dsh").NewRelay();
        Assert.Null((await relay.StartAsync(Folder, "Test", "1", "test", default)).Error);
        await relay.DisposeAsync();
        await relay.DisposeAsync();
    }

    [Fact]
    public async Task StepsAreToldWhileItWorksAndAreNoPartOfTheAnswer()
    {
        IReadOnlyList<AgentTaskStep> during = [];
        IAgentRelay? relay = null;
        var server = new Server { Reply = (s, _) =>
        {
            s.Tool("a", "tool_call", "in_progress", "Run the tests");
            during = relay!.Steps;
            s.Tool("a", "tool_call_update", "completed");
            s.Say("Done.");
            return Task.CompletedTask;
        } };
        await using var own = new DshTasks(Store, server.Connect, () => "dsh").NewRelay();
        relay = own;
        Assert.Empty(relay.Steps);
        var result = await own.StartAsync(Folder, "Test", "1", "test", default);
        Assert.Equal((null, "Done."), (result.Error, result.Answer));
        Assert.True(during.Single() is { Text: "Run the tests", Runs: true, Started: not null });
        Assert.True(relay.Steps.Single() is { Text: "Run the tests", Runs: false, Ended: not null });
        Assert.Equal("Done.", relay.Written);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("max_tokens")]
    [InlineData("refusal")]
    [InlineData("end_turn")]
    public async Task NoSuccessForPartialOrToolOnlyOutput(string reason)
    {
        var server = new Server { Reason = reason, Reply = (s, _) =>
        {
            s.Say("I will check");
            s.Say("not the answer", "tool_call");
            return Task.CompletedTask;
        } };
        await using var relay = new DshTasks(Store, server.Connect, () => "dsh").NewRelay();
        var result = await relay.StartAsync(Folder, "Test", "1", "test", default);
        Assert.True(result.Sent);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task DeniedToolAndUnavailableModelFailClosed()
    {
        var server = new Server { Reply = (s, _) => { s.Deny(); s.Say("done"); return Task.CompletedTask; } };
        var turn = new DshTurn(server.Connect);
        var error = await Assert.ThrowsAsync<AgentError>(() => turn.RunAsync(Folder, null, true, false, new("", "test", []), null, null, null, default));
        Assert.Equal(DshCli.Refused, error.Message);
        var missing = new DshTurn(server.Connect);
        await Assert.ThrowsAsync<AgentError>(() => missing.RunAsync(Folder, null, true, false, new("", "test", []), new("other"), null, null, default));
        Assert.False(missing.Submitted);
        Assert.Single(server.Calls, s => s == "session/prompt");
    }

    [Fact]
    public async Task CleanProcessExitCannotTurnARpcErrorIntoAnAnswer()
    {
        if (!OperatingSystem.IsWindows()) return;
        // A real stdio child in place of dsh. It deliberately exits successfully after refusing the turn.
        const string program = """
            $ErrorActionPreference = 'Stop'
            function Read-Frame { [Console]::In.ReadLine() | ConvertFrom-Json }
            function Send-Frame($frame) { [Console]::Out.WriteLine(($frame | ConvertTo-Json -Compress -Depth 9)) }
            $init = Read-Frame
            Send-Frame @{jsonrpc='2.0';id=$init.id;result=@{protocolVersion=1;agentCapabilities=@{sessionCapabilities=@{resume=@{}}}}}
            $open = Read-Frame
            Send-Frame @{jsonrpc='2.0';id=$open.id;result=@{sessionId='abc';configOptions=@(@{id='model';currentValue='m';options=@(@{name='Test';value='m'})})}}
            $prompt = Read-Frame
            Send-Frame @{jsonrpc='2.0';method='session/update';params=@{sessionId='other';update=@{sessionUpdate='agent_message_chunk';content=@{type='text';text='wrong chat'}}}}
            Send-Frame @{jsonrpc='2.0';method='session/request_permission';id='ask';params=@{sessionId='abc';options=@(@{kind='allow_once';optionId='yes'},@{kind='reject_once';optionId='no'})}}
            $denied = Read-Frame
            if ($denied.result.outcome.optionId -ne 'no') { exit 2 }
            Send-Frame @{jsonrpc='2.0';method='fs/write_text_file';id='write';params=@{}}
            $unknown = Read-Frame
            if ($unknown.error.code -ne -32601) { exit 3 }
            Send-Frame @{jsonrpc='2.0';id=$prompt.id;error=@{code=-32603;message='turn failed: MISSING_CREDENTIAL'}}
            $close = Read-Frame
            Send-Frame @{jsonrpc='2.0';id=$close.id;result=@{}}
            [IO.File]::WriteAllText('finished.txt', $close.method)
            exit 0
            """;
        var command = CliProcess.Command(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            Folder, "-NoProfile", "-NonInteractive", "-Command", program);
        var turn = new DshTurn((_, _, _, token) => AcpConnection.StartAsync(command, DshCli.Errors, token, true));
        using var limit = new CancellationTokenSource(Limit);
        var error = await Assert.ThrowsAsync<AcpException>(() => turn.RunAsync(Folder, null, true, true,
            new("", "你好", []), null, null, null, limit.Token));
        Assert.Equal(DshCli.Auth, DshCli.Error(error));
        Assert.False(turn.Confirmed);
        Assert.Equal("session/close", File.ReadAllText(Path.Combine(Folder, "finished.txt")));
    }

    [Fact]
    public void ImagesAndAudioNeverDisappear()
    {
        var request = new ChatRequest("", "中文", [[137, 80, 78, 71]]);
        Assert.Throws<AgentError>(() => DshTurn.Input(request, "", false));
        var image = Json(DshTurn.Input(request, "", true));
        Assert.Equal("image/png", image[0].Str("mimeType"));
        var audio = new ChatRequest("", "typed", [], [1, 2]);
        Assert.Throws<AgentError>(() => DshTurn.Input(audio, "", true));
        var text = Json(DshTurn.Input(audio with { Transcript = "转写" }, "", false));
        Assert.Equal("转写", text[0].Str("text").Trim());
        Assert.Equal("typed", text[1].Str("text"));
        Assert.All(text.Items(), block => Assert.Equal("text", block.Str("type")));
        var stamp = new MessageStamp(DateTimeOffset.Now, MessageInput.Mic);
        var mixed = Json(DshTurn.Input(audio with { Transcript = "转写", Stamp = stamp }, "", false));
        Assert.Equal(stamp.Add("转写"), mixed[0].Str("text").Trim());
        Assert.Equal("Typed text and attachments:\ntyped", mixed[1].Str("text"));
    }
}

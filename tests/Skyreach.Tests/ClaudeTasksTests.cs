using System.Diagnostics;
using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class ClaudeTasksTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private const string ChatId = "44444444-4444-4444-8444-444444444444", ScriptId = "55555555-5555-4555-8555-555555555555";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-claude-tasks-");
    private readonly string _folder, _state, _config, _file;
    private readonly List<(ProcessStartInfo Info, ChatRequest Request)> _runs = [];
    private readonly List<(string Pipe, string Message)> _delivered = [];
    private TaskCompletionSource<string> _answer = new();
    private bool _arrives = true;

    static ClaudeTasksTests()
    {
        AgentTasks.SettleWait = TimeSpan.FromSeconds(1);
        ClaudeTasks.Relay.ReceiptWithin = TimeSpan.FromMilliseconds(400);
        ClaudeTasks.Relay.TakenWithin = TimeSpan.FromMilliseconds(200);
        ClaudeTasks.Poll = TimeSpan.FromMilliseconds(20);
        ClaudeTasks.GoneAfter = TimeSpan.FromMilliseconds(200);
        ClaudeTasks.ListFor = TimeSpan.Zero;
    }

    public ClaudeTasksTests()
    {
        _folder = _root.CreateSubdirectory("ok-wow").FullName;
        _state = _root.CreateSubdirectory("state").FullName;
        _config = _root.CreateSubdirectory("config").FullName;
        var project = Directory.CreateDirectory(Path.Combine(_config, "projects", "x")).FullName;
        Directory.CreateDirectory(Path.Combine(_config, "sessions"));
        _file = Path.Combine(project, ChatId + ".jsonl");
        Write(new { type = "user", uuid = "1", sessionId = ChatId, cwd = _folder, entrypoint = "claude-desktop", permissionMode = "acceptEdits", message = new { role = "user", content = "修复钓鱼脚本" } });
        File.WriteAllText(Path.Combine(project, ScriptId + ".jsonl"), JsonSerializer.Serialize(
            new { type = "user", uuid = "1", sessionId = ScriptId, cwd = _folder, entrypoint = "sdk-cli", message = new { role = "user", content = "Batch job" } }) + "\n");
    }

    private string _problem = ClaudeTasks.Held;
    public void Dispose() => _root.Delete(recursive: true);

    private void Write(object row)
    {
        // The stand-in for Claude writes on another thread.
        lock (_runs) File.AppendAllText(_file, JsonSerializer.Serialize(row) + "\n");
    }
    private void Says(string text, string stop = "end_turn") => Write(new
    {
        type = "assistant", uuid = Guid.NewGuid().ToString(), parentUuid = "1", sessionId = ChatId,
        message = new { role = "assistant", content = new[] { new { type = "text", text } }, stop_reason = stop }
    });
    private void Open(string status) => Replace(Path.Combine(_config, "sessions", "1.json"), JsonSerializer.Serialize(new
    {
        pid = Environment.ProcessId, sessionId = ChatId, status, messagingSocketPath = @"\\.\pipe\LOCAL\cc-msg-1", startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
    }));
    /// <summary>In one step, because Skyreach reads it all the time and would take half a file for a closed chat.</summary>
    private static void Replace(string path, string text)
    {
        File.WriteAllText(path + ".tmp", text);
        for (var tries = 0; ; tries++)
            try
            {
                File.Move(path + ".tmp", path, overwrite: true);
                return;
            }
            catch (Exception error) when (tries < 100 && error is (IOException or UnauthorizedAccessException)) { Thread.Sleep(5); }
    }
    private void Close() => File.Delete(Path.Combine(_config, "sessions", "1.json"));

    private sealed class NoCodex : ICodexAppServer
    {
        public event Action<string, JsonElement>? Notified { add { } remove { } }
        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token) => method == "thread/read"
            ? throw new CodexAppServerException("not found", refused: true) : Task.FromResult(JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() }));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private AgentModels _catalog = Catalog();

    private AgentTasks Tasks(TimeProvider? clock = null, AdminMcp? admin = null) => new(_ => Task.FromResult<ICodexAppServer>(new NoCodex()), _state, clock ?? new AfternoonClock(), new ClaudeTasks(new ClaudeSessions(_config), () => "claude.exe",
        async (info, request, _, sent, update, token) =>
        {
            lock (_runs) _runs.Add((info, request));
            sent();
            update(await _answer.Task.WaitAsync(token));
        },
        (_, pipe, message, _, _) =>
        {
            _delivered.Add((pipe, message));
            if (!_arrives) return Task.FromResult<string?>(_problem);
            Write(new { type = "queue-operation", operation = "enqueue", content = message });
            var session = Path.Combine(_config, "sessions", "1.json");
            Replace(session, File.ReadAllText(session).Replace("\"idle\"", "\"busy\""));
            return Task.FromResult<string?>(null);
        })
        {
            ReadModels = (_, _) => Task.FromResult(_catalog)
        }) { AdminMcp = admin ?? new() };

    [Theory]
    [InlineData("tier:economy", "medium", "claude-sonnet-5-6", "medium")]
    [InlineData("tier:balanced", "high", "claude-opus-5-6", "high")]
    [InlineData("claude-haiku-4-5-20251001", "medium", "claude-haiku-4-5-20251001", "")]
    public async Task SideChatUsesItsOwnChoiceAndReturnsTheAnswer(string model, string level, string expected, string effort)
    {
        await using var tasks = Tasks();
        tasks.ChatApp = "claude";
        tasks.Choose("claude", new("tier:flagship", "max"));
        tasks.ChooseSide("claude", new(model, level));
        var sent = await Call(tasks, "send_task", new { project = "side", message = "Find it" });
        Assert.False(sent.Error, sent.Text);
        await Until(() => _runs.Count == 1);
        var run = _runs[0];
        Assert.Equal(LocalProjects.DefaultFolder, run.Info.WorkingDirectory);
        Assert.Contains(expected, run.Info.ArgumentList);
        if (effort == "") Assert.DoesNotContain("--effort", run.Info.ArgumentList);
        else Assert.Contains($"--effort {effort}", string.Join(' ', run.Info.ArgumentList));
        run.Request.More!.Model = expected;
        _answer.SetResult("Found it.");
        var report = AgentReport.Task((await ReportAsync(tasks)).Text)!;
        Assert.Equal(("Claude Code", expected, effort), (report.App, report.Model, report.Effort));
        Assert.Contains("Found it.", report.Result);
        Assert.Equal(effort == "", report.ModelNote.Length > 0);
        Assert.Equal(new ModelChoice("tier:flagship", "max"), tasks.Choice("claude"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ProjectLookupIsAttachedOnlyToAnOptedInClaudeParent(bool enabled, bool side)
    {
        await using var tasks = Tasks();
        tasks.ChatApp = "claude";
        tasks.Choose("claude", new("tier:economy", "high"));
        tasks.AllowSideChats = enabled;
        var sent = await Call(tasks, "send_task", new { project = side ? "side" : _folder, app = "claude", message = "Go" });
        Assert.False(sent.Error, sent.Text);
        await Until(() => _runs.Count == 1);
        var info = _runs[0].Info;
        Assert.Equal(enabled && !side, info.ArgumentList.Contains("--mcp-config"));
        Assert.Equal(enabled && !side, info.Environment.ContainsKey(CodexMcpHost.TokenVariable));
        _answer.SetResult("Done.");
        await ReportAsync(tasks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScopedClaudeTaskUsesOnlyTheProcessGateway(bool side)
    {
        await using var tasks = Tasks();
        tasks.Desktop = new AgentTasksTests.TestDesktop();
        tasks.ChatApp = "claude";
        tasks.Choose("claude", new("tier:economy", "high"));
        var sent = await Call(tasks, AgentTools.Send, new { project = side ? "side" : _folder, app = "claude", message = "Inspect", pc = new { window = "42" } });
        Assert.False(sent.Error, sent.Text);
        await Until(() => _runs.Count == 1);
        var info = _runs[0].Info;
        Assert.Contains("--strict-mcp-config", info.ArgumentList);
        var config = JsonSerializer.Deserialize<JsonElement>(info.ArgumentList[info.ArgumentList.IndexOf("--mcp-config") + 1]);
        await TaskAccessTests.VerifyProviderAsync(config.Prop("mcpServers").Prop("skyreach").Str("url"), info.Environment[CodexMcpHost.TokenVariable]!);
        _answer.SetResult("Done.");
        await ReportAsync(tasks);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("deny")]
    [InlineData("expire")]
    [InlineData("controls off")]
    [InlineData("stop")]
    public async Task AClaudeTaskStartsItsServerAsAdministratorOnlyAfterTheUserApproves(string end)
    {
        var project = new AdminProject(_folder);
        var clock = new HandClock(DateTimeOffset.UtcNow);
        await using var tasks = Tasks(clock, project.Host(AdminProject.Starts + AdminProject.Says(), _ => true));
        tasks.Desktop = new AgentTasksTests.TestDesktop();
        tasks.ChatApp = "claude";
        tasks.Choose("claude", new("tier:economy", "high"));
        var sent = await Call(tasks, AgentTools.Send, new { project = _folder, app = "claude", message = "Test the game" });
        Assert.False(sent.Error, sent.Text);
        await Until(() => _runs.Count == 1);
        var info = _runs[0].Info;
        Assert.Contains(AdminMcp.Tool, info.ArgumentList[info.ArgumentList.IndexOf("--append-system-prompt") + 1]);
        var url = JsonSerializer.Deserialize<JsonElement>(info.ArgumentList[info.ArgumentList.IndexOf("--mcp-config") + 1]).Prop("mcpServers").Prop("skyreach").Str("url");
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        http.DefaultRequestHeaders.Authorization = new("Bearer", info.Environment[CodexMcpHost.TokenVariable]);
        await AdminMcpTests.VerifyAsync(end, tasks, project, call => TaskAccessTests.InvokeAsync(http, url, call), clock, async () =>
        {
            if (end == "stop") await Call(tasks, AgentTools.Stop, new { id = tasks.Snapshot().Single().Id });
            else
            {
                _answer.SetResult("Done.");
                await ReportAsync(tasks);
            }
        });
    }

    /// <summary>Nobody can approve anything in a task, whatever the chat's own mode is.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryTaskRunsWithoutApprovals(bool newChat)
    {
        await using var tasks = Tasks();
        await Call(tasks, "send_task", newChat ? new { project = _folder, app = "claude", message = "修复测试" } : (object)new { chat = ChatId, message = "修复测试" });
        await Until(() => _runs.Count == 1);
        Assert.Contains("--permission-mode bypassPermissions --permission-prompts none", string.Join(' ', _runs[0].Info.ArgumentList));
        _answer.SetResult("Done.");
        Assert.Contains("\"completed\"", (await ReportAsync(tasks)).Text);
        Assert.Single(_runs);
    }

    [Theory]
    [InlineData("idle", "claude-desktop", true)] // It reads the chat again, so Skyreach can run the task itself.
    [InlineData("idle", "cli", false)]           // A terminal would not see what is added.
    [InlineData("busy", "claude-desktop", false)]
    public async Task AnIdleChatThatIsReadAgainElsewhereRunsHere(string status, string app, bool runsHere)
    {
        File.WriteAllText(Path.Combine(_config, "sessions", "1.json"), JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId, sessionId = ChatId, status, entrypoint = app, messagingSocketPath = "pipe", startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        }));
        await using var tasks = Tasks();
        var sent = await Call(tasks, "send_task", new { chat = ChatId, message = "修复测试" });
        Assert.Equal(status == "busy", sent.Error);
        if (sent.Error)
        {
            Assert.Equal(0, _runs.Count + _delivered.Count);
            return;
        }
        await Until(() => _runs.Count + _delivered.Count == 1);
        Assert.Equal(runsHere, _runs.Count == 1);
        _answer.TrySetResult("Done.");
    }

    /// <summary>The first thing Claude Code says is how it runs. Nothing has happened by then.</summary>
    [Theory]
    [InlineData("bypassPermissions", false)]
    [InlineData("default", true)]
    public void ATaskThatWouldAskIsStoppedBeforeItStarts(string mode, bool stopped)
    {
        void Begins() => ClaudeCli.RequireFullAccess(JsonSerializer.SerializeToElement(new { type = "system", subtype = "init", session_id = ChatId, permissionMode = mode }));
        if (stopped) Assert.Equal(ClaudeCli.NoFullAccess, Assert.Throws<ClaudeError>(Begins).Message);
        else Begins();
    }

    [Fact]
    public async Task OrdinaryClaudeDenialsAreCountedOnceWithoutGuessingTheReason()
    {
        Write(Rejected("a")); // Earlier turn, even if an ID is reused.
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { chat = ChatId, message = "修复测试" });
        await Until(() => _runs.Count == 1);
        var stream = new ClaudeStream(ChatId, () => { }, _ => { }, joins: true, input: _runs[0].Request.More);
        Write(Rejected("b", session: ScriptId));
        Write(Rejected("b", sidechain: true));
        Write(Rejected("unrelated"));
        object denied = new { tool_name = "PowerShell", tool_use_id = "a", tool_input = new { command = "private dangerousRemoval" } };
        foreach (var refused in new[] { new[] { denied }, [denied, new { tool_name = "PowerShell", tool_use_id = "b" }] })
            stream.Accept(JsonSerializer.SerializeToElement(new { type = "result", subtype = "success", session_id = ChatId, result = "Half", permission_denials = refused }));
        _answer.SetResult("Half.");
        var report = (await ReportAsync(tasks)).Text;
        Assert.Contains("Claude Code refused and did not run 2 action(s)", report);
        Assert.Contains("Skyreach received no approval request", report);
        Assert.Contains("PowerShell ×2 (permission denied, specific reason unavailable)", report);
        Assert.DoesNotContain("safety check", report);
        Assert.DoesNotContain("private", report);
    }

    private static object Rejected(string id, string session = ChatId, bool sidechain = false) => new
    {
        type = "user", sessionId = session, isSidechain = sidechain, toolDenialKind = "permission-rule",
        permissionDecision = new { decision = "reject", reasonCode = "safetyCheck", circuitBreaker = "dangerousRemoval" },
        toolRefusal = new { advice = "private advice" },
        message = new { content = new[] { new { type = "tool_result", tool_use_id = id, is_error = true, content = "private output" } } }
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClaudeDeletionCheckIsReportedOnlyForTheMatchingDeniedCall(bool transcriptOnly)
    {
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { chat = ChatId, message = "修复测试" });
        await Until(() => _runs.Count == 1);
        var stream = new ClaudeStream(ChatId, () => { }, _ => { }, joins: true, input: _runs[0].Request.More);
        var row = Rejected("private-id");
        if (transcriptOnly) Write(row);
        else stream.Accept(JsonSerializer.SerializeToElement(row));
        stream.Accept(JsonSerializer.SerializeToElement(new
        {
            type = "result", subtype = "success", session_id = ChatId, result = "Half",
            permission_denials = new object[]
            {
                new { tool_name = "Bash", tool_use_id = "private-id", tool_input = new { command = "private command" } },
                new { tool_name = "Bash", tool_use_id = "b", reason = "private reason" },
                new { tool_name = "mcp__private", tool_use_id = "c" }
            }
        }));
        _answer.SetResult("Half.");
        var report = (await ReportAsync(tasks)).Text;
        Assert.Contains("Claude Code refused and did not run 3 action(s)", report);
        Assert.Contains("Skyreach received no approval request for these calls and did not review them", report);
        Assert.Contains("Bash ×1 (safety check for potentially dangerous deletion)", report);
        Assert.Contains("Bash ×1 (permission denied, specific reason unavailable)", report);
        Assert.Contains("Other tool ×1", report);
        Assert.DoesNotContain("private", report);
        Assert.DoesNotContain("dangerousRemoval", report);
    }

    [Fact]
    public void ADecisionAloneDoesNotEstablishThatClaudeSkippedAnAction()
    {
        var denials = new ClaudeDenials();
        denials.ObserveDecision(JsonSerializer.SerializeToElement(Rejected("a")));
        Assert.Empty(denials.Note(new ClaudeSessions(_config), ChatId, _file, 0));
    }

    [Fact]
    public void ALongChatKeepsTheNameItWasStartedWith()
    {
        var id = Guid.NewGuid().ToString();
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(_file)!, id + ".jsonl"), new object[]
        {
            new { type = "custom-title", customTitle = "Fix the timer", sessionId = id },
            new { type = "user", uuid = "1", sessionId = id, cwd = _folder, entrypoint = "sdk-cli", message = new { role = "user", content = "<command-name>/rename</command-name> <command-args>Fix the timer</command-args>" } },
            new { type = "user", uuid = "2", parentUuid = "1", sessionId = id, cwd = _folder, entrypoint = "sdk-cli", message = new { role = "user", content = "Go" } },
            new { type = "assistant", uuid = "3", parentUuid = "2", sessionId = id, message = new { role = "assistant", content = new string('x', 20_000) } }
        }.Select(row => JsonSerializer.Serialize(row)));
        var chat = new ClaudeSessions(_config).List(default).Single(s => s.Id == id);
        Assert.Equal(("Fix the timer", false), (chat.Title, chat.Scripted));
        Assert.Equal("Go", ClaudeSessions.History(chat, default)[0].Text);
    }

    [Fact]
    public void TheProcessThatWorksCountsBeforeOneThatOnlyHasTheChatOpen()
    {
        void Process(int number, string status) => File.WriteAllText(Path.Combine(_config, "sessions", number + ".json"), JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId, sessionId = ChatId, status, messagingSocketPath = "pipe" + number, startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        }));
        var sessions = new ClaudeSessions(_config);
        (string, string)[] orders = [("idle", "busy"), ("busy", "idle"), ("", "busy")];
        foreach (var (one, two) in orders)
        {
            Process(1, one);
            Process(2, two);
            Assert.Equal("busy", sessions.Live(ChatId)?.Status);
        }
        Process(2, "idle");
        Process(1, "idle");
        Assert.True(sessions.Live(ChatId)?.Idle);
    }

    private void Deliver() => Write(new
    {
        type = "user", uuid = "9", sessionId = ChatId, isMeta = true, origin = new { kind = "peer", body = _delivered[^1].Message },
        message = new { role = "user", content = "Another Claude session sent a message: " + _delivered[^1].Message }
    });

    private static Task<ToolResult> Call(AgentTasks tasks, string tool, object args) => tasks.AskAsync(tool, JsonSerializer.SerializeToElement(args), true, default);

    private static async Task Until(Func<bool> condition)
    {
        for (var until = DateTime.UtcNow + Timeout; !condition(); await Task.Delay(10))
            if (DateTime.UtcNow > until) throw new TimeoutException();
    }

    private static async Task<AgentReport> ReportAsync(AgentTasks tasks)
    {
        await Until(() => tasks.NextReport() != null);
        return tasks.NextReport()!;
    }

    /// <summary>A task that was not delivered is told in the answer, or in a report when that took longer.</summary>
    private static async Task<string> FailureAsync(AgentTasks tasks, ToolResult sent)
    {
        if (!sent.Error) return (await ReportAsync(tasks)).Text;
        await Task.Delay(100);
        Assert.Null(tasks.NextReport()); // Not both.
        return sent.Text;
    }

    [Fact]
    public async Task FindsAndReadsClaudeChatsButNotScripts()
    {
        await using var tasks = Tasks();
        Says("Which script?");
        var found = JsonSerializer.Deserialize<JsonElement>((await Call(tasks, "find_chats", new { })).Text);
        var chat = Assert.Single(found.Items("latest_chats"));
        Assert.Equal((ChatId, "claude", "修复钓鱼脚本"), (chat.Str("id"), chat.Str("app"), chat.Str("title")));
        Assert.Equal(["claude"], Assert.Single(found.Items("projects")).Items("apps").Select(a => a.GetString()));
        Assert.Empty(JsonSerializer.Deserialize<JsonElement>((await Call(tasks, "find_chats", new { app = "codex" })).Text).Items("latest_chats"));
        Assert.True((await Call(tasks, "find_chats", new { app = "antigravity" })).Error);
        Assert.Contains("Which script?", (await Call(tasks, "read_chat", new { chat = ChatId })).Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunsAClosedOrNewChatItself(bool newChat)
    {
        await using var tasks = Tasks();
        object args = newChat ? new { project = _folder, message = "修复测试" } : new { chat = ChatId, message = "修复测试" };
        var sent = await Call(tasks, "send_task", args);
        Assert.Contains("Claude Code", sent.Text);
        await Until(() => _runs.Count == 1);
        Assert.True(tasks.OwnsRunningTask);
        var (info, request) = _runs[0];
        var arguments = string.Join(' ', info.ArgumentList);
        Assert.Equal((_folder, "修复测试"), (info.WorkingDirectory, HandoverNote.Remove(request.Text)));
        Assert.Equal("1", info.Environment["SKYREACH_TASK"]);
        Assert.DoesNotContain("修复测试", newChat ? "" : arguments);
        Assert.Contains("--permission-prompts none", arguments);
        Assert.Contains(newChat ? "--session-id" : $"--resume {ChatId}", arguments);
        // Without a choice in the settings, Claude Code decides.
        Assert.DoesNotContain("--model", arguments);
        Assert.DoesNotContain("--effort", arguments);
        _answer.SetResult("All tests pass.");
        var report = await ReportAsync(tasks);
        Assert.Contains("All tests pass.", report.Text);
        Assert.Contains("\"completed\"", report.Text);
        Assert.False(tasks.OwnsRunningTask);
    }

    /// <summary>What the last call of the chat read and wrote, and how long ago that was.</summary>
    private void Rested(int tokens, TimeSpan ago, string cache = "ephemeral_1h_input_tokens")
    {
        Write(new
        {
            type = "assistant", uuid = "2", parentUuid = "1", sessionId = ChatId,
            message = new
            {
                role = "assistant", content = new[] { new { type = "text", text = "Fixed in abc1234." } }, stop_reason = "end_turn",
                usage = new { input_tokens = 0, cache_read_input_tokens = tokens - 1_000, cache_creation_input_tokens = 1_000, output_tokens = 0, cache_creation = new Dictionary<string, int> { [cache] = 1_000 } }
            }
        });
        File.SetLastWriteTimeUtc(_file, DateTime.UtcNow - ago);
    }

    [Theory]
    [InlineData(150_000, 61, "ephemeral_1h_input_tokens", true)]
    [InlineData(150_000, 58, "ephemeral_1h_input_tokens", false)] // Still in the cache.
    [InlineData(150_000, 6, "ephemeral_5m_input_tokens", true)]
    [InlineData(90_000, 600, "ephemeral_1h_input_tokens", false)] // Reading it again costs less than a new start.
    public async Task ALongChatThatHasRestedGetsNoMoreTasks(int tokens, int minutes, string cache, bool moves)
    {
        Rested(tokens, TimeSpan.FromMinutes(minutes), cache);
        await using var tasks = Tasks();
        var sent = await Call(tasks, "send_task", new { chat = ChatId, message = "Now the other script" });
        await Until(() => _runs.Count == 1);
        var (info, request) = _runs[0];
        var arguments = string.Join(' ', info.ArgumentList);
        Assert.Equal(moves, arguments.Contains("--session-id"));
        Assert.Equal(!moves, arguments.Contains($"--resume {ChatId}"));
        Assert.Equal("Now the other script", HandoverNote.Remove(request.Text));
        Assert.Equal(moves, request.Text.Contains("You: Fixed in abc1234."));
        Assert.Equal(moves, request.Text.Contains(ChatId));
        _answer.SetResult("Both work.\n\nSKYREACH: done | Both scripts work.");
        var report = await ReportAsync(tasks);
        Assert.Equal(moves, sent.Text.Contains("started a new chat") || report.Text.Contains("\"moved\":"));
        Assert.Contains("\"result\": \"Both work.\"", report.Text);
    }

    [Theory]
    [InlineData("It works.\nSKYREACH: done | All tests pass.", "All tests pass.")]
    [InlineData("It works.\nSKYREACH: attention | One test fails.", null)]
    [InlineData("It works.", null)]
    public async Task OnlyASimpleResultIsToldWithoutTheAgent(string answer, string? say)
    {
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" });
        await Until(() => _runs.Count == 1);
        _answer.SetResult(answer);
        var report = await ReportAsync(tasks);
        Assert.Equal(say, report.Say);
        Assert.Contains("\"result\": \"It works.\"", report.Text);
        Assert.Equal(say != null, report.News.Contains("It works."));
    }

    private static AgentModels Catalog(string opus = "claude-opus-5-6", bool fable = true) => AgentModels.Claude(new object?[]
        {
            new { value = "default", resolvedModel = opus, displayName = "Default", supportedEffortLevels = new[] { "low", "medium", "high", "max" } },
            new { value = "opus", resolvedModel = opus, displayName = "Opus " + opus[^3..].Replace('-', '.'), supportedEffortLevels = new[] { "low", "medium", "high", "xhigh", "max" } },
            new { value = "sonnet", resolvedModel = "claude-sonnet-5-6", displayName = "Sonnet 5.6", supportedEffortLevels = new[] { "low", "medium", "high", "xhigh", "max" } },
            fable ? new { value = "fable", resolvedModel = "claude-fable-5-2", displayName = "Fable 5.2", supportedEffortLevels = new[] { "low", "medium", "high", "xhigh", "max" } } : null,
            new { value = "haiku", resolvedModel = "claude-haiku-5-5", displayName = "Haiku 5.5", supportedEffortLevels = new[] { "low", "medium", "high", "xhigh", "max" } },
            new { value = "claude-opus-5-6", resolvedModel = "claude-opus-5-6", displayName = "Opus 5.6", supportedEffortLevels = new[] { "low", "medium", "high", "xhigh", "max" } },
            new { value = "claude-opus-4-6", resolvedModel = "claude-opus-4-6", displayName = "Opus 4.6", supportedEffortLevels = new[] { "low", "medium", "high", "max" } },
            new { value = "claude-haiku-4-5-20251001", resolvedModel = "claude-haiku-4-5-20251001", displayName = "Haiku 4.5" }
        }.Where(m => m != null).Select(m => JsonSerializer.SerializeToElement(m)));

    [Theory]
    [InlineData("tier:flagship", "", "claude-fable-5-2", true)]
    [InlineData("tier:balanced", "xhigh", "claude-opus-5-6", false)]
    [InlineData("tier:economy", "low", "claude-sonnet-5-6", true)]
    [InlineData("claude-opus-4-6", "max", "claude-opus-4-6", false)]
    [InlineData("", "high", "", false)]
    public async Task ARunGetsTheChosenModelAndLevel(string model, string effort, string passed, bool newChat)
    {
        await using var tasks = Tasks();
        tasks.Choose("claude", new(model, effort));
        await Call(tasks, "send_task", newChat ? new { project = _folder, message = "Go" } : (object)new { chat = ChatId, message = "Go" });
        await Until(() => _runs.Count == 1);
        var arguments = string.Join(' ', _runs[0].Info.ArgumentList) + " ";
        if (passed.Length > 0) Assert.Contains($"--model {passed} ", arguments); else Assert.DoesNotContain("--model", arguments);
        if (effort.Length > 0) Assert.Contains($"--effort {effort} ", arguments); else Assert.DoesNotContain("--effort", arguments);
        _runs[0].Request.More!.Model = passed.Length > 0 ? passed : "claude-opus-5-5";
        _answer.SetResult("Done.");
        Assert.DoesNotContain("\"model_note\":", (await ReportAsync(tasks)).Text);
        // The helper that hands over messages keeps its own.
        Assert.Contains("--model haiku", string.Join(' ', ClaudeCli.DeliverCommand("claude.exe").ArgumentList));
    }

    [Theory]
    [InlineData("tier:flagship", "", "flagship tier")]        // Never another tier instead.
    [InlineData("claude-opus-9", "", "claude-opus-9")]
    [InlineData("claude-opus-4-6", "xhigh", "Opus 4.6")]      // Claude Code would lower it without a word.
    [InlineData("claude-haiku-4-5-20251001", "low", "Haiku 4.5")]
    [InlineData("", "xhigh", "only together with a model")]
    public async Task AChoiceThatDoesNotWorkSendsNothing(string model, string effort, string told)
    {
        _catalog = Catalog(fable: false);
        await using var tasks = Tasks();
        tasks.Choose("claude", new(model, effort));
        var sent = await Call(tasks, "send_task", new { chat = ChatId, message = "Go" });
        Assert.True(sent.Error);
        Assert.Contains(told, sent.Text);
        Assert.Contains("Nothing was sent", sent.Text);
        Assert.Empty(_runs);
        tasks.Choose("claude", new());
        await Call(tasks, "send_task", new { chat = ChatId, message = "Go" });
        await Until(() => _runs.Count == 1);
    }

    [Fact]
    public async Task TaskChoicesNeverChangeTheNextClaudeCommand()
    {
        await using var tasks = Tasks();
        tasks.Choose("claude", new("claude-opus-5-6", "low"));
        await Call(tasks, "send_task", new { project = _folder, app = "claude", message = "First", model = "tier:economy", effort = "high" });
        await Until(() => _runs.Count == 1);
        await Call(tasks, "send_task", new { project = _folder, app = "claude", message = "Next", work = "read" });
        await Until(() => _runs.Count == 2);
        var first = string.Join(' ', _runs[0].Info.ArgumentList);
        var next = string.Join(' ', _runs[1].Info.ArgumentList);
        Assert.Contains("--model claude-sonnet-5-6", first);
        Assert.Contains("--effort high", first);
        Assert.Contains("--model claude-opus-5-6", next);
        Assert.Contains("--effort low", next);
    }

    [Fact]
    public async Task ATierFollowsANewVersionAndAPickedModelStays()
    {
        await using var tasks = Tasks();
        async Task<string> RanAsync(ModelChoice choice)
        {
            tasks.Choose("claude", choice);
            var before = _runs.Count;
            await Call(tasks, "send_task", new { project = _folder, message = "Go " + before, work = "read" });
            await Until(() => _runs.Count > before);
            var arguments = _runs[before].Info.ArgumentList;
            return arguments[arguments.IndexOf("--model") + 1];
        }
        Assert.Equal("claude-opus-5-6", await RanAsync(new("tier:balanced")));
        _catalog = Catalog("claude-opus-5-7");
        var shown = await tasks.ModelsAsync("claude", refresh: true, default);
        Assert.Equal("Opus 5.7", shown.Tiers[AgentModels.Balanced].Name);
        Assert.Equal("claude-opus-5-7", await RanAsync(new("tier:balanced")));
        Assert.Equal("claude-opus-5-6", await RanAsync(new("claude-opus-5-6")));
    }

    [Theory]
    [InlineData("claude-opus-5-6", "", "claude-sonnet-5-6", true)]
    [InlineData("claude-opus-5-6", "", "claude-opus-5-6", false)]
    [InlineData("", "high", "claude-haiku-4-5-20251001", true)] // It has no levels.
    public async Task AnotherModelThanTheChosenOneIsTold(string model, string effort, string used, bool told)
    {
        await using var tasks = Tasks();
        tasks.Choose("claude", new(model, effort));
        await Call(tasks, "send_task", new { chat = ChatId, message = "Go" });
        await Until(() => _runs.Count == 1);
        _runs[0].Request.More!.Model = used;
        _answer.SetResult("Done.");
        Assert.Equal(told, (await ReportAsync(tasks)).Text.Contains("\"model_note\":"));
    }

    [Theory]
    [InlineData("claude-opus-5-5", "medium", true)]
    [InlineData("claude-opus-5-6", "medium", true)]
    [InlineData("claude-opus-5-6", "high", false)]
    public async Task AnOpenChatKeepsItsModelAndSkyreachSaysSo(string has, string level, bool told)
    {
        Open("idle");
        Write(new { type = "assistant", effort = level, message = new { role = "assistant", model = has, stop_reason = "end_turn", content = new[] { new { type = "text", text = "Hi" } } } });
        await using var tasks = Tasks();
        tasks.Choose("claude", new("claude-opus-5-6", "high"));
        var sent = await Call(tasks, "send_task", new { chat = ChatId, message = "Go" });
        Assert.Single(_delivered);
        Assert.Empty(_runs);
        var status = (await Call(tasks, "task_status", new { })).Text;
        Assert.Equal(told, status.Contains("model_note"));
        if (told) Assert.Contains("open in Claude Code", status);
    }

    [Fact]
    public async Task TwoTasksForOneChatRunAfterEachOther()
    {
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { chat = ChatId, message = "one" });
        await Until(() => _runs.Count == 1);
        // Skyreach runs it, so the choices are to add to it, to stop it or to wait.
        var busy = await Call(tasks, "send_task", new { chat = ChatId, message = "two", when = "now" });
        Assert.True(busy.Error);
        var choices = JsonSerializer.Deserialize<JsonElement>(busy.Text);
        Assert.Equal(("not_sent", true, true), (choices.Str("delivery"), choices.Bool("can_steer"), choices.Bool("can_stop")));
        Assert.Contains("starts after that", (await Call(tasks, "send_task", new { chat = ChatId, message = "two", when = "queue" })).Text);
        await Task.Delay(100);
        Assert.Single(_runs);
        _answer.SetResult("ok");
        await Until(() => _runs.Count == 2);
    }

    [Fact]
    public async Task ATaskThatSkyreachRunsTakesMessagesUntilItsAnswer()
    {
        await using var tasks = Tasks();
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" })).Text.Split(' ')[1];
        await Until(() => _runs.Count == 1);
        var more = _runs[0].Request.More!;
        Assert.True(Task1(await Call(tasks, "task_status", new { })).Bool("can_steer"));

        // Claude Code repeats a message when the turn takes it.
        var steering = Call(tasks, "steer_task", new { id, message = "Keep the button" });
        await using var written = more.ReadAllAsync(default).GetAsyncEnumerator();
        async Task<ClaudeInput.Message> WrittenAsync()
        {
            Assert.True(await written.MoveNextAsync());
            written.Current.Written = true;
            return written.Current;
        }
        void Receipt(ClaudeInput.Message message, string state) =>
            more.Accept(JsonSerializer.SerializeToElement(new { type = "command_lifecycle", command_uuid = message.Id, state }));
        var message = await WrittenAsync();
        Assert.Equal("Keep the button", message.Request.Text);
        more.Accept(JsonSerializer.SerializeToElement(new { type = "user", uuid = message.Id, isReplay = true }));
        Assert.Contains("\"message_delivery\":\"active\"", (await steering).Text);

        // It has the message, but the running step does not end yet.
        steering = Call(tasks, "steer_task", new { id, message = "Use blue" });
        message = await WrittenAsync();
        Receipt(message, "queued");
        var queued = await steering;
        Assert.False(queued.Error);
        Assert.Contains("\"message_delivery\":\"queued\"", queued.Text);
        Receipt(message, "started");
        Assert.Equal("active", Task1(await Call(tasks, "task_status", new { })).Items("added").Last().Str("delivery"));

        // Written without a receipt is not delivered.
        steering = Call(tasks, "steer_task", new { id, message = "Use red" });
        await WrittenAsync();
        var unsure = await steering;
        Assert.True(unsure.Error);
        Assert.Contains("\"message_delivery\":\"unconfirmed\"", unsure.Text);
        Assert.Contains("It was not sent again", (await Call(tasks, "steer_task", new { id, message = "Use red" })).Text);

        // Its input is closed, so nothing can be lost without a word.
        more.Close();
        Assert.False(await written.MoveNextAsync());
        Assert.Contains("Nothing was added", (await Call(tasks, "steer_task", new { id, message = "Too late" })).Text);
        _answer.SetResult("Done");
        var report = (await ReportAsync(tasks)).Text;
        Assert.Contains("Added while it ran: Use blue", report);
        Assert.Contains("nothing confirms that it was read: Use red", report);
        Assert.DoesNotContain("Too late", report);
    }

    private static JsonElement Task1(ToolResult status) => JsonSerializer.Deserialize<JsonElement>(status.Text).Items("tasks").Last();

    [Fact]
    public void OnlyAMessageThatWasNeverWrittenCountsAsNotSent()
    {
        var input = new ClaudeInput();
        var states = new Dictionary<string, Delivery>();
        foreach (var text in new[] { "written", "waiting", "taken" }) input.TryAdd(text, state => states[text] = state);
        var messages = input.ReadAllAsync(default).GetAsyncEnumerator();
        input.Close();
        var all = messages;
        for (var i = 0; i < 3; i++)
        {
            Assert.True(all.MoveNextAsync().AsTask().Result);
            all.Current.Written = all.Current.Request.Text != "waiting";
            if (all.Current.Request.Text == "taken") input.Accept(JsonSerializer.SerializeToElement(new { type = "command_lifecycle", command_uuid = all.Current.Id, state = "started" }));
        }
        input.Settle();
        Assert.Equal((Delivery.Unconfirmed, Delivery.NotSent, Delivery.Active), (states["written"], states["waiting"], states["taken"]));
        Assert.Null(input.TryAdd("late", _ => { }));
    }

    [Fact]
    public async Task ABusyOpenChatGetsNothingUntilTheAgentChooses()
    {
        Open("busy");
        await using var tasks = Tasks();
        var busy = await Call(tasks, "send_task", new { chat = ChatId, message = "Use 4.0", when = "now" });
        Assert.True(busy.Error);
        var choices = JsonSerializer.Deserialize<JsonElement>(busy.Text);
        Assert.Equal(("not_sent", true, false), (choices.Str("delivery"), choices.Bool("can_steer"), choices.Bool("can_stop")));
        Assert.Contains("Claude Code", choices.Str("limits"));
        Assert.Empty(_delivered);
        // Skyreach keeps it, because this chat would take it into the turn that is running.
        var queued = await Call(tasks, "send_task", new { chat = ChatId, message = "Use 4.0", when = "queue" });
        Assert.Contains("\"delivery\":\"queued\"", queued.Text);
        await Task.Delay(150);
        Assert.Empty(_delivered);
        Assert.True(Task1(await Call(tasks, "task_status", new { })).Bool("can_stop"));
        Open("idle");
        await Until(() => _delivered.Count == 1);
        Assert.StartsWith("Use 4.0", _delivered[0].Message);
    }

    [Fact]
    public async Task AMessageThatArrivesAfterTheTurnIsNotCountedAsPartOfIt()
    {
        Open("idle");
        await using var tasks = Tasks();
        var sending = Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" });
        await Until(() => _delivered.Count == 1);
        Deliver();
        var id = (await sending).Text.Split(' ')[1];
        Open("busy");
        var steering = Call(tasks, "steer_task", new { id, message = "Keep the button" });
        await Until(() => _delivered.Count == 2);
        Says("Fixed.");
        Asks("Something else", "t9");
        Deliver();
        var steered = (await steering).Text;
        for (var until = DateTime.UtcNow + Timeout; !steered.Contains("new_turn") && DateTime.UtcNow < until; await Task.Delay(20))
            steered = (await Call(tasks, "task_status", new { })).Text;
        Assert.Contains("new_turn", steered);
        Open("idle");
        Assert.DoesNotContain("Added while it ran", (await ReportAsync(tasks)).Text);
    }

    [Fact]
    public async Task DetailsShowWhatAnOpenChatHasWrittenInThisTurn()
    {
        Open("idle");
        await using var tasks = Tasks();
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" })).Text.Split(' ')[1];
        await Until(() => _delivered.Count == 1);
        Says("Answer to an earlier question");
        Open("busy");
        Deliver();
        Says("I'll look", "tool_use");
        Says("Found it", "tool_use");
        await Until(() => tasks.Read(id) is { Ended: false, Text: "I'll look\n\nFound it" });
        Says("Fixed it.");
        Open("idle");
        await Until(() => tasks.Read(id)!.Ended);
        Assert.Equal(new AgentTaskContent("Fix it", "Fixed it.", true, true) { Folder = _folder }, tasks.Read(id));
    }

    [Fact]
    public async Task DetailsShowTheStepsOfAnOpenChatThatWritesNoText()
    {
        Open("idle");
        await using var tasks = Tasks();
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" })).Text.Split(' ')[1];
        await Until(() => _delivered.Count == 1);
        void Tool(string call, string about, string at) => Write(new { type = "assistant", uuid = Guid.NewGuid().ToString(), sessionId = ChatId, timestamp = at,
            message = new { role = "assistant", stop_reason = "tool_use", content = new[] { new { type = "tool_use", id = call, name = "Bash", input = new { command = "dotnet test", description = about } } } } });
        Tool("old", "An earlier turn", "2026-01-01T11:00:00Z");
        Open("busy");
        Deliver();
        Tool("a", "Run the tests", "2026-01-01T12:00:00Z");
        await Until(() => tasks.Read(id)!.Steps.Count == 1);
        var noon = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var content = tasks.Read(id)!;
        Assert.Equal(("", false, false), (content.Text, content.Ended, content.IsResult));
        Assert.Equal([new("a", "Run the tests", noon, null, true)], content.Steps);
        Write(new { type = "user", uuid = Guid.NewGuid().ToString(), sessionId = ChatId, timestamp = "2026-01-01T12:00:07Z",
            message = new { role = "user", content = new[] { new { type = "tool_result", tool_use_id = "a", content = "passed" } } } });
        await Until(() => tasks.Read(id)!.Steps is [{ Runs: false }]);
        Assert.Equal(noon.AddSeconds(7), tasks.Read(id)!.Steps[0].Ended);
        Says("Fixed it.");
        Open("idle");
        await Until(() => tasks.Read(id)!.Ended);
        Assert.Equal(new AgentTaskContent("Fix it", "Fixed it.", true, true) { Folder = _folder }, tasks.Read(id));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("later")]
    [InlineData("stop")]
    [InlineData("race")]
    [InlineData("failure")]
    public async Task AttentionReachesTheChatWhileClaudeStillOwnsTheTask(string exit)
    {
        await using var tasks = Tasks();
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Record" })).Text.Split(' ')[1];
        await Until(() => _runs.Count == 1);
        var input = _runs[0].Request.More!;
        var stream = new ClaudeStream(ChatId, () => { }, _ => { }, joins: true, input: input);
        const string say = "请收起面板，完成四步，再说“S4 好了”。";
        const string answer = "Recording.\nSKYREACH: attention | " + say;
        var ready = 0;
        tasks.ReportReady += () => ready++;
        stream.Accept(JsonSerializer.SerializeToElement(new { type = "result", session_id = ChatId, subtype = "success", result = answer, origin = new { kind = "task-notification" } }));
        stream.Accept(JsonSerializer.SerializeToElement(new { type = "assistant", session_id = ChatId, message = new { content = new[] { new { type = "text", text = answer } } } }));
        stream.Accept(JsonSerializer.SerializeToElement(new { type = "result", session_id = ChatId, subtype = "success", result = answer, parent_tool_use_id = "child" }));
        Assert.True(input.Open);
        Assert.Null(tasks.NextReport());
        var result = JsonSerializer.SerializeToElement(new { type = "result", session_id = ChatId, subtype = "success", result = answer });
        stream.Accept(result);
        Assert.Equal(1, ready);
        var prompt = tasks.NextReport()!;
        Assert.Equal(say, prompt.Say);
        Assert.Equal(id, AgentReport.Task(prompt.Text)!.Id);
        Assert.Contains(ChatId, prompt.News);
        Assert.Same(prompt, tasks.NextReport());
        var status = Task1(await Call(tasks, "task_status", new { }));
        Assert.Equal(("working", false, true), (status.Str("state"), status.Bool("can_steer"), status.Bool("can_stop")));
        Assert.True((await Call(tasks, "send_task", new { chat = ChatId, message = "Next" })).Error);
        if (exit != "race")
        {
            tasks.Reported(prompt.Id);
            stream.Accept(result);
            Assert.Null(tasks.NextReport());
        }
        if (exit == "stop") await Call(tasks, "stop_task", new { id });
        else if (exit == "failure") _answer.SetException(new ClaudeError("Recording failed."));
        else _answer.SetResult(exit == "later" ? "Saved.\nSKYREACH: done | Saved." : answer);
        await Until(() => tasks.Read(id)!.Ended);
        if (exit == "race") tasks.Reported(prompt.Id);
        if (exit == "later") Assert.Contains("Saved.", (await ReportAsync(tasks)).Text);
        else if (exit == "failure") Assert.Contains("Recording failed.", (await ReportAsync(tasks)).Text);
        else Assert.Null(tasks.NextReport());
    }

    [Theory]
    [InlineData("SKYREACH: done | Finished")]
    [InlineData("SKYREACH: waiting | Building")]
    [InlineData("SKYREACH: attention | <sentence>")]
    [InlineData("SKYREACH: attention | Example\nStill working")]
    public void OnlyAnExplicitFinalAttentionLinePromptsEarly(string text) => Assert.Null(TaskOutcome.Prompt(text));

    [Fact]
    public async Task DetailsShowWhatClaudeWritesInATaskThatSkyreachRuns()
    {
        await using var tasks = Tasks();
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" })).Text.Split(' ')[1];
        await Until(() => _runs.Count == 1);
        var stream = new ClaudeStream(ChatId, () => { }, _ => { }, joins: true);
        void Row(string text, string? parent = null) => stream.Accept(JsonSerializer.SerializeToElement(new
        {
            type = "assistant", session_id = ChatId, parent_tool_use_id = parent, message = new { content = new[] { new { type = "text", text } } }
        }));
        Row("I'll look");
        Row("Only for the chat's agent", "tool-1");
        Row("Found it");
        Assert.Equal("I'll look\n\nFound it", stream.Written);
        _runs[0].Request.More!.Written = stream.Written;
        Assert.Equal(new AgentTaskContent("Fix it", "I'll look\n\nFound it", false, false) { Folder = _folder }, tasks.Read(id));
        _runs[0].Request.More!.Steps.Claude(JsonSerializer.SerializeToElement(new { type = "assistant", message = new { content = new[] { new { type = "tool_use", id = "a", name = "Read", input = new { file_path = "a.cs" } } } } }));
        var content = tasks.Read(id)!;
        Assert.Equal(("I'll look\n\nFound it", "Read: a.cs", true), (content.Text, content.Steps.Single().Text, content.Steps.Single().Runs));
        _answer.SetResult("Fixed it.");
        await Until(() => tasks.Read(id)!.Ended);
        Assert.Equal("Fixed it.", tasks.Read(id)!.Text);
        Assert.Empty(tasks.Read(id)!.Steps);
    }

    [Theory]
    [InlineData("You've hit your 5-hour limit · resets 3pm", "You've hit your 5-hour limit · resets 3pm")]
    [InlineData("Something new", "Claude Code usage limit. Something new")]
    public void ATaskThatSkyreachRunsTellsThatTheLimitIsUsedUp(string text, string expected)
    {
        var stream = new ClaudeStream(ChatId, () => { }, _ => { }, joins: true);
        Assert.Equal(expected, Assert.Throws<ClaudeError>(() => stream.Accept(JsonSerializer.SerializeToElement(new
        {
            type = "assistant", session_id = ChatId, error = "rate_limit", message = new { content = new[] { new { type = "text", text } } }
        }))).Message);
        Assert.Equal(ClaudeCli.Failed, Assert.Throws<ClaudeError>(() => stream.Accept(JsonSerializer.SerializeToElement(new
        {
            type = "result", session_id = ChatId, is_error = true, result = "API Error: Connection lost mid-response."
        }))).Message);
    }

    [Theory]
    [InlineData("You've hit your 5-hour limit · resets 3pm", "You've hit your 5-hour limit")]
    [InlineData("API Error: Connection lost mid-response.", ClaudeCli.Failed)]
    public async Task ATaskInAnOpenChatTellsThatTheLimitIsUsedUp(string text, string expected)
    {
        Open("idle");
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" });
        await Until(() => _delivered.Count == 1);
        Deliver();
        Write(new
        {
            type = "assistant", uuid = Guid.NewGuid().ToString(), parentUuid = "1", sessionId = ChatId, isApiErrorMessage = true,
            message = new { role = "assistant", model = "<synthetic>", content = new[] { new { type = "text", text } }, stop_reason = "stop_sequence" }
        });
        Open("idle");
        var report = AgentReport.Task((await ReportAsync(tasks)).Text)!;
        Assert.Equal(("failed", "Claude Code"), (report.State, report.App));
        Assert.Contains(expected, report.Problem);
    }

    [Fact]
    public void EveryAnswerOfASteeredTaskIsKept()
    {
        var answer = "";
        var stream = new ClaudeStream(ChatId, () => { }, text => answer = text, joins: true);
        void Result(string result) => stream.Accept(JsonSerializer.SerializeToElement(new { type = "result", subtype = "success", session_id = ChatId, result }));
        Result("Fixed.");
        Result("Kept the button.");
        Assert.Equal("Fixed.\n\nKept the button.", answer);
    }

    [Theory]
    [InlineData(true, "")]
    [InlineData(false, ClaudeTasks.Unconfirmed)]
    [InlineData(false, ClaudeTasks.NotSent)]
    [InlineData(false, ClaudeTasks.Held)]
    public async Task AnOpenChatTakesAMessageWhileItWorks(bool arrives, string problem)
    {
        _problem = problem;
        Open("idle");
        await using var tasks = Tasks();
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" })).Text.Split(' ')[1];
        await Until(() => _delivered.Count == 1);
        Deliver();
        Open("busy");
        _arrives = arrives;
        var steered = await Call(tasks, "steer_task", new { id, message = "Keep the button" });
        Assert.StartsWith("Keep the button\n\n[Skyreach task ", _delivered[1].Message);
        Assert.Equal(!arrives, steered.Error);
        if (!arrives) Assert.Contains(problem == ClaudeTasks.Unconfirmed ? "Do not send it again" : "Nothing was added", steered.Text);
        if (arrives)
        {
            Deliver();
            // Another loop than the one that ends the task sees that it was read.
            await Until(() => tasks.Snapshot().Single().Changes.Single().State == Delivery.Active);
        }
        Says("Fixed, and the button is still there.");
        Open("idle");
        var report = await ReportAsync(tasks);
        Assert.Contains("the button is still there", report.Text);
        Assert.Equal(arrives, report.Text.Contains("Added while it ran"));
        Assert.Equal(!arrives && problem == ClaudeTasks.Unconfirmed, report.Text.Contains("nothing confirms that it was read"));
    }

    [Fact]
    public async Task AnOpenChatGetsTheMessageAndOnlyItsAnswerIsReported()
    {
        Open("idle");
        await using var tasks = Tasks();
        var needs = "";
        tasks.NeedsUser += (_, note) => needs = note;
        await Call(tasks, "send_task", new { chat = ChatId, message = "Fix “it”" });
        await Until(() => _delivered.Count == 1);
        Assert.Contains("\n\n[Skyreach task ", _delivered[0].Message);
        Assert.Equal("Fix “it”", ClaudeTasks.Unmarked(_delivered[0].Message));
        Assert.Equal(@"\\.\pipe\LOCAL\cc-msg-1", _delivered[0].Pipe);
        Says("Answer to an earlier question");
        Open("busy");
        Deliver();
        Says("I'll look", "tool_use");
        Open("waiting");
        await Until(() => needs == ClaudeTasks.Waits);
        var permission = await ReportAsync(tasks);
        Assert.True(AgentReport.Task(permission.Text) is { App: "Claude Code", IsPrompt: true });
        tasks.Reported(permission.Id);
        Assert.Null(tasks.NextReport());
        Open("busy");
        await Until(() => tasks.Snapshot().Single().Stage != AgentTaskStage.NeedsUser);
        Open("waiting");
        var next = await ReportAsync(tasks);
        Assert.NotEqual(permission.Id, next.Id);
        Open("busy");
        await Until(() => tasks.NextReport() == null);
        Says("Recording.\nSKYREACH: attention | Start the demo.");
        var prompt = await ReportAsync(tasks);
        Assert.Equal("Start the demo.", prompt.Say);
        tasks.Reported(prompt.Id);
        Open("waiting");
        await Task.Delay(150);
        Assert.Null(tasks.NextReport());
        Open("busy");
        Says("Fixed it.");
        await Task.Delay(150);
        Assert.Null(tasks.NextReport()); // The chat is still busy.
        Assert.Empty(_runs);
        Assert.False(tasks.OwnsRunningTask);
        Open("idle");
        var report = await ReportAsync(tasks);
        Assert.Contains("\"result\": \"Fixed it.\"", report.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMessageThatIsHeldFailsUnlessTheChatWasClosed(bool closes)
    {
        Open("idle");
        _arrives = false;
        await using var tasks = Tasks();
        _answer.SetResult("Done here");
        if (closes) _ = Until(() => _delivered.Count > 0).ContinueWith(_ => Close());
        var sent = await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" });
        var outcome = await FailureAsync(tasks, sent);
        if (closes)
        {
            // It is either seen as closed, or reported as held a moment earlier.
            Assert.True(outcome.Contains("Done here") || outcome.Contains("not delivered"));
            return;
        }
        Assert.Contains("not delivered", outcome);
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task AnOpenChatIsFollowedAgainAfterARestart()
    {
        Open("idle");
        await using (var before = Tasks())
        {
            await Call(before, "send_task", new { chat = ChatId, message = "Fix it" });
            await Until(() => _delivered.Count == 1);
            Open("busy");
            Deliver();
        }
        Says("Fixed while Skyreach was away");
        Open("idle");
        await using var after = Tasks();
        after.Start();
        var report = await ReportAsync(after);
        Assert.Contains("Fixed while Skyreach was away", report.Text);
        Assert.Contains("\"task\": \"Fix it\"", report.Text);
        Assert.Single(_delivered);
    }

    /// <summary>The hidden process ends with Skyreach, but the work can have been done just before.</summary>
    [Theory]
    [InlineData("answer", "completed")]
    [InlineData("background", AgentTasks.Unverified)] // What it waits for ended with it.
    [InlineData("tool", "failed")]
    [InlineData("nothing", "failed")]
    public async Task WorkThatWasDoneBeforeSkyreachClosedIsFoundInTheTranscript(string end, string state)
    {
        await using (var tasks = Tasks())
        {
            await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" });
            await Until(() => _runs.Count == 1);
        }
        if (end != "nothing") Write(new { type = "user", uuid = "u9", sessionId = ChatId, message = new { role = "user", content = "Fix it" } });
        if (end == "background") Write(new { type = "assistant", uuid = "b9", sessionId = ChatId, message = new { role = "assistant", stop_reason = "tool_use", content = new[] { new { type = "tool_use", name = "Bash", input = new { command = "build", run_in_background = true } } } } });
        if (end != "nothing") Says("Fixed.", end == "tool" ? "tool_use" : "end_turn");
        await using var after = Tasks();
        after.Start();
        var report = AgentReport.Task((await ReportAsync(after)).Text)!;
        Assert.Equal(state, report.State);
        Assert.Equal(end is "answer" or "background" ? "Fixed." : "", report.Result);
        Assert.Contains(end switch { "tool" => AgentTasks.ClosedEarly, "nothing" => AgentTasks.ClosedFirst, "background" => AgentTasks.NoAnswer, _ => "" }, report.Problem);
        Assert.Single(after.Snapshot());
        Assert.Single(_runs);
    }

    /// <summary>Skyreach is closed during a task, restarted, restarted again, and only then the user wants the work to go on.</summary>
    [Fact]
    public async Task InterruptedWorkStaysOneEntryAcrossRestarts()
    {
        void Asks(string text) => Write(new { type = "user", uuid = Guid.NewGuid().ToString(), sessionId = ChatId, message = new { role = "user", content = text } });
        var history = Path.Combine(_state, "interrupted-tasks.json");
        string first, second;
        await using (var tasks = Tasks())
        {
            first = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it", summary = "修复登录页" })).Text.Split(' ')[1];
            await Until(() => _runs.Count == 1);
            Asks("Fix it");
            Says("Half done.", "tool_use");
        }
        await using (var tasks = Tasks())
        {
            tasks.Start();
            var report = await ReportAsync(tasks);
            Assert.Contains(AgentTasks.ClosedEarly, report.Text);
            Assert.Contains($"continues \"{first}\"", report.Text);
            Assert.Equal(new AgentTaskContent("Fix it", "Half done.", true, false) { Folder = _folder }, tasks.Read(first));
            tasks.Reported(first);
        }
        await using (var tasks = Tasks())
        {
            tasks.Start();
            // It was reported, so it does not come back by itself.
            Assert.Empty(tasks.Snapshot());
            Assert.False(tasks.HasOpenTasks);
            second = (await Call(tasks, "send_task", new { chat = ChatId, message = "Go on", summary = "继续", continues = first })).Text.Split(' ')[1];
            await Until(() => _runs.Count == 2);
            Asks("Go on");
            Says("The rest.", "tool_use");
            CheckMerged(tasks);
        }
        // The second one was interrupted as well, and its result is still missing.
        await using (var tasks = Tasks())
        {
            tasks.Start();
            tasks.Reported((await ReportAsync(tasks)).Id);
            CheckMerged(tasks);
            // The agent may name the first one again.
            var third = (await Call(tasks, "send_task", new { chat = ChatId, message = "And now?", summary = "再继续", continues = first })).Text.Split(' ')[1];
            await Until(() => _runs.Count == 3);
            Assert.Equal((third, "修复登录页"), (tasks.Snapshot().Single().Id, tasks.Snapshot().Single().Summary));
            Assert.Equal([first, second], tasks.Snapshot().Single().Continues.Reverse());
            Assert.Equal([("Fix it", "Half done."), ("Go on", "The rest.")], tasks.Read(third)!.Earlier.Select(e => (e.Request, e.Text)));
            _answer.SetResult("All done.");
            var report = await ReportAsync(tasks);
            Assert.Contains("修复登录页", AgentReport.Visible(report.Text));
            Assert.Contains("Half done.", File.ReadAllText(history));
            tasks.Reported(report.Id);
            // Completed work has nothing left to continue, so its texts go. Its IDs stay.
            Assert.DoesNotContain("Half done.", File.ReadAllText(history));
            Assert.Contains("not interrupted", (await Call(tasks, "send_task", new { chat = ChatId, message = "More", continues = first })).Text);
        }
        await using (var tasks = Tasks())
        {
            tasks.Start();
            Assert.Empty(tasks.Snapshot());
            Assert.Contains($"\"id\":\"{first}\"", (await Call(tasks, "task_status", new { list = "ended" })).Text);
            Assert.Contains("not interrupted", (await Call(tasks, "send_task", new { chat = ChatId, message = "More", continues = first })).Text);
        }

        void CheckMerged(AgentTasks tasks)
        {
            var shown = tasks.Snapshot().Single();
            Assert.Equal((second, "修复登录页"), (shown.Id, shown.Summary));
            Assert.Equal([first], shown.Continues);
            var earlier = tasks.Read(second)!.Earlier.Single();
            Assert.Equal(("Fix it", "Half done.", AgentTasks.ClosedEarly), (earlier.Request, earlier.Text, earlier.Problem));
        }
    }

    [Fact]
    public async Task AChatClosedDuringATaskIsReported()
    {
        Open("idle");
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" });
        await Until(() => _delivered.Count == 1);
        Open("busy");
        Deliver();
        Says("Working", "tool_use");
        Close();
        Assert.Contains(ClaudeTasks.Closed, (await ReportAsync(tasks)).Text);
    }

    [Fact]
    public void TheHelperSendsOnceWithTheExactTextAndNeverSkipsChecks()
    {
        JsonElement Ask(string tool) => JsonSerializer.SerializeToElement(new { type = "control_request", request_id = "r", request = new { subtype = "can_use_tool", tool_name = tool } });
        var (line, sends) = ClaudeCli.Answer(Ask("SendMessage"), false, @"\\.\pipe\x", "修复\n“it”");
        var response = JsonSerializer.Deserialize<JsonElement>(line).Prop("response").Prop("response");
        Assert.True(sends);
        Assert.Equal((@"uds:\\.\pipe\x", "修复\n“it”"), (response.Prop("updatedInput").Str("to"), response.Prop("updatedInput").Str("message")));
        Assert.False(ClaudeCli.Answer(Ask("SendMessage"), true, "", "").Sends);
        Assert.Contains("deny", ClaudeCli.Answer(Ask("Bash"), false, "", "").Line);
        // It has nothing to do but this one call, so it asks for everything.
        var arguments = ClaudeCli.DeliverCommand("claude.exe").ArgumentList;
        Assert.Equal("manual", arguments[arguments.IndexOf("--permission-mode") + 1]);
    }

    private const string AsksToSend = """{"type":"control_request","request_id":"r","request":{"subtype":"can_use_tool","tool_name":"SendMessage"}}""",
        Ends = """{"type":"result","subtype":"success","result":"I sent nothing."}""";

    [Theory]
    [InlineData(new[] { Ends }, false, false, ClaudeTasks.NotSent, true)] // The model did not make the call.
    [InlineData(new string[0], false, false, ClaudeTasks.NotSent, true)]
    [InlineData(new[] { """{"type":"result","is_error":true}""" }, false, false, ClaudeTasks.NotSent, false)]
    [InlineData(new[] { """{"type":"assistant","error":"authentication_failed"}""" }, false, false, ClaudeCli.SignedOut, false)]
    [InlineData(new[] { AsksToSend }, true, true, null, false)]
    [InlineData(new[] { AsksToSend }, false, true, ClaudeTasks.Unconfirmed, false)]
    [InlineData(new[] { AsksToSend, """{"type":"user","text":"{\"success\":false}"}""" }, false, true, ClaudeTasks.Held, false)]
    [InlineData(new[] { AsksToSend, Ends, Ends }, false, true, ClaudeTasks.Held, false)]
    public async Task ADeliveryTellsWhetherTheMessageWasSubmittedAndArrived(string[] output, bool arrives, bool submitted, string? problem, bool again)
    {
        var input = new StringWriter();
        bool Submitted() => input.ToString().Contains("Fix it");
        var result = await ClaudeCli.HandOverAsync(new StringReader(string.Join('\n', output)), input, "pipe", "Fix it", () => arrives && Submitted(), default, default);
        Assert.Equal(new(submitted, problem, again), result);
        Assert.Equal(submitted, Submitted());
    }

    [Fact]
    public async Task OnlyAMessageThatWasNotSubmittedIsTriedAgain()
    {
        async Task<(string?, int)> Deliver(params ClaudeCli.HandOver[] results)
        {
            var tries = 0;
            var problem = await ClaudeCli.DeliverAsync(() => Task.FromResult(results[Math.Min(tries++, results.Length - 1)]));
            return (problem, tries);
        }
        var declined = new ClaudeCli.HandOver(false, ClaudeTasks.NotSent, true);
        Assert.Equal((null, 2), await Deliver(declined, new(true, null)));
        Assert.Equal((ClaudeTasks.NotSent, 3), await Deliver(declined));
        Assert.Equal((ClaudeTasks.Unconfirmed, 1), await Deliver(new ClaudeCli.HandOver(true, ClaudeTasks.Unconfirmed)));
        Assert.Equal((ClaudeTasks.Held, 2), await Deliver(declined, new(true, ClaudeTasks.Held)));
    }

    [Theory]
    [InlineData(ClaudeTasks.NotSent, true)]
    [InlineData(ClaudeTasks.Held, true)]
    [InlineData(ClaudeTasks.Unconfirmed, false)]
    public async Task AReportSaysNotDeliveredOnlyWhenThatIsCertain(string problem, bool certain)
    {
        Open("idle");
        (_arrives, _problem) = (false, problem);
        await using var tasks = Tasks();
        var report = await FailureAsync(tasks, await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" }));
        Assert.Contains($"\"delivery\":\"{(certain ? "not_sent" : "unconfirmed")}\"", report);
        Assert.Contains(problem, report);
        Assert.Equal(certain, report.Contains("The message was not delivered."));
    }

    // Following a turn that Skyreach did not start

    private void Asks(string text, string uuid) => Write(new
    {
        type = "user", uuid, sessionId = ChatId, origin = new { kind = "human" }, message = new { role = "user", content = text }
    });
    private void Result(string text) => Write(new
    {
        type = "user", uuid = Guid.NewGuid().ToString(), sessionId = ChatId, message = new { role = "user", content = new[] { new { type = "tool_result", content = text } } }
    });
    private static async Task<JsonElement> Read(AgentTasks tasks, bool follow = true)
    {
        var result = await Call(tasks, "read_chat", new { chat = ChatId, follow });
        Assert.False(result.Error, result.Text);
        return JsonSerializer.Deserialize<JsonElement>(result.Text);
    }

    /// <summary>One message can have several rows with the same count, and only this turn counts.</summary>
    [Fact]
    public async Task AFollowedTurnTellsItsTokens()
    {
        void Row(string id, string type, int input, int output, string stop) => Write(new
        {
            type = "assistant", uuid = Guid.NewGuid().ToString(), sessionId = ChatId, message = new { id, role = "assistant", content = new object[] { type == "text" ? new { type, text = "Done" } : new { type, id = "agent-call", name = "Agent" } },
                stop_reason = stop, usage = new { input_tokens = input, cache_creation_input_tokens = 100, cache_read_input_tokens = 1000, output_tokens = output } }
        });
        Row("m0", "text", 7, 7, "end_turn");
        Asks("Run the tests", "t1");
        Row("m1", "text", 2, 50, "tool_use");
        Row("m1", "tool_use", 2, 50, "tool_use");
        Open("busy");
        await using var tasks = Tasks();
        await Read(tasks);
        await Until(() => tasks.Snapshot().Single().Tokens?.Total == 1152);
        var agents = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(_file)!, ChatId, "subagents")).FullName;
        File.WriteAllText(Path.Combine(agents, "agent-a.jsonl"), JsonSerializer.Serialize(new { type = "assistant", isSidechain = true, message = new { id = "s1", usage = new { input_tokens = 500, output_tokens = 5 } } }) + "\n");
        File.WriteAllText(Path.Combine(agents, "agent-a.meta.json"), """{"toolUseId":"agent-call","finished":true}""");
        Row("m2", "text", 3, 20, "end_turn");
        Open("idle");
        await ReportAsync(tasks);
        Assert.Equal(new TokenUse(705, 2000, 75), tasks.Snapshot().Single().Tokens);
    }

    [Fact]
    public async Task FollowsOnlyTheTurnThatIsRunning()
    {
        Says("An older answer");
        Asks("Run the tests", "t1");
        Says("Running them", "tool_use");
        Open("waiting");
        await using var tasks = Tasks();
        var needs = new List<string>();
        tasks.NeedsUser += (_, note) => needs.Add(note);
        var plain = await Read(tasks, follow: false);
        Assert.Equal(ClaudeTasks.Waits, plain.Prop("latest_turn").Str("needs_user"));
        var first = await Read(tasks);
        Assert.Equal((true, "Run the tests", ClaudeTasks.Waits), (first.Bool("following"), first.Str("task"), first.Str("needs_user")));
        Assert.Equal(first.Str("id"), (await Read(tasks)).Str("id"));
        Open("busy");
        await Until(() => Call(tasks, "task_status", new { }).Result.Text.Contains("\"working\""));
        Open("waiting");
        await Until(() => needs.Count == 1); // It waits again.
        Open("busy");
        Result("[Request interrupted by user] is only text in a file");
        Says("I started them and wait.");
        // Claude goes on by itself when its background work reports back.
        Write(new { type = "user", uuid = "n", sessionId = ChatId, origin = new { kind = "task-notification" }, message = new { role = "user", content = "<task-notification>done</task-notification>" } });
        // The follower reads the transcript and clears the previous approval alert on its next poll.
        await Until(() => tasks.Read(first.Str("id"))?.Text.Contains("I started them and wait.") == true
            && tasks.Snapshot().Single().Stage == AgentTaskStage.Working);
        Assert.Null(tasks.NextReport());
        Says("12 passed.");
        Asks("Now deploy", "t2");
        Says("Deployed.");
        var report = await ReportAsync(tasks);
        Assert.Contains("\"result\": \"12 passed.\"", report.Text);
        Assert.Contains("\"state\": \"completed\"", report.Text);
        tasks.Reported(report.Id);
        Assert.NotEqual(first.Str("id"), (await Read(tasks)).Str("id"));
        Assert.Empty(_runs);
        Assert.Empty(_delivered);
    }

    [Theory]
    [InlineData("done", "completed", "")]
    [InlineData("interrupted", "stopped", "Stopped")]
    [InlineData("closed", "failed", ClaudeTasks.Closed)]
    [InlineData("quiet", AgentTasks.Unverified, AgentTasks.NoAnswer)]
    public async Task AnEndedTurnIsAnsweredAtOnce(string end, string state, string problem)
    {
        Asks("Run the tests", "t1");
        Says("Running them", end == "done" ? "end_turn" : "tool_use");
        if (end == "interrupted") Write(new { type = "user", uuid = "i", sessionId = ChatId, message = new { role = "user", content = new[] { new { type = "text", text = "[Request interrupted by user for tool use]" } } } });
        if (end != "closed") Open("idle");
        // A command for Claude Code itself is not a turn.
        if (end == "done")
        {
            Asks("<command-name>/model</command-name>", "c");
            Asks("<local-command-stdout>Set model</local-command-stdout>", "o");
        }
        await using var tasks = Tasks();
        var answer = await Read(tasks);
        Assert.Equal((false, state, problem, "Run the tests"), (answer.Bool("following"), answer.Str("state"), answer.Str("problem"), answer.Str("task")));
        Assert.Null(tasks.NextReport());
    }

    [Fact]
    public async Task AFollowedTurnIsFoundAgainAfterARestartAndCanBeLetGo()
    {
        Asks("Run the tests", "t1");
        Open("busy");
        await using (var before = Tasks()) Assert.True((await Read(before)).Bool("following"));
        Says("12 passed.");
        Asks("Now deploy", "t2");
        await using var after = Tasks();
        after.Start();
        var report = await ReportAsync(after);
        Assert.Contains("12 passed.", report.Text);
        Assert.Contains("asked you to follow", report.Text);
        after.Reported(report.Id);
        var next = await Read(after);
        Assert.Contains("goes on", (await Call(after, "stop_task", new { id = next.Str("id") })).Text);
        Says("Deployed.");
        Open("idle");
        await Task.Delay(150);
        Assert.Null(after.NextReport());
        Assert.Empty(_runs);
        Assert.Empty(_delivered);
    }

    [Fact]
    public async Task ATaskThatSkyreachSentToClaudeIsNotFollowedTwice()
    {
        Open("idle");
        await using var tasks = Tasks();
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" })).Text.Split(' ')[1];
        await Until(() => _delivered.Count == 1);
        Says("Answer to an earlier question");
        Open("busy");
        Deliver();
        var followed = await Read(tasks);
        Assert.Equal((id, true), (followed.Str("id"), followed.Bool("already_tracked")));
    }
}

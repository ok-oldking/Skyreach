using System.Diagnostics;
using System.Text.Json;
using LiveAI.Core.Chat;

namespace LiveAI.Tests;

public sealed class ClaudeTasksTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private const string ChatId = "44444444-4444-4444-8444-444444444444", ScriptId = "55555555-5555-4555-8555-555555555555";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("liveai-claude-tasks-");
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
    private void Open(string status) => File.WriteAllText(Path.Combine(_config, "sessions", "1.json"), JsonSerializer.Serialize(new
    {
        pid = Environment.ProcessId, sessionId = ChatId, status, messagingSocketPath = @"\\.\pipe\LOCAL\cc-msg-1", startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
    }));
    private void Close() => File.Delete(Path.Combine(_config, "sessions", "1.json"));

    private sealed class NoCodex : ICodexAppServer
    {
        public event Action<string, JsonElement>? Notified { add { } remove { } }
        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token) => method == "thread/read"
            ? throw new CodexAppServerException("not found", refused: true) : Task.FromResult(JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() }));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private bool _desktop, _desktopOpens;
    private AgentModels _catalog = Catalog();
    private readonly List<string> _shown = [];
    private string DesktopRoot => Path.Combine(_root.FullName, "desktop");

    private AgentTasks Tasks() => new(_ => Task.FromResult<ICodexAppServer>(new NoCodex()), _state, new ClaudeTasks(new ClaudeSessions(_config, [DesktopRoot]), () => "claude.exe",
        async (info, request, _, sent, update, token) =>
        {
            if (request.Opening is { } opening) await opening.Saved(token);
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
            File.WriteAllText(session, File.ReadAllText(session).Replace("\"idle\"", "\"busy\""));
            return Task.FromResult<string?>(null);
        })
        {
            ReadModels = (_, _) => Task.FromResult(_catalog),
            DesktopTakesChats = () => _desktop,
            ShowInDesktop = id =>
            {
                lock (_runs) _shown.Add($"{id} runs={_runs.Count}");
                if (!_desktopOpens) return true;
                var folder = Directory.CreateDirectory(Path.Combine(DesktopRoot, "account", "org")).FullName;
                File.WriteAllText(Path.Combine(folder, $"local_{id}.json"), JsonSerializer.Serialize(new { cliSessionId = id, cwd = _folder, title = "x" }));
                return true;
            }
        });

    [Theory]
    [InlineData(true, true, 1, "runs=0")]   // Before the task, so it is there while the task runs.
    [InlineData(true, false, 2, "runs=0")]  // Desktop did not take it: the task runs, and LiveAI asks once more at the end.
    [InlineData(false, true, 1, "runs=1")]  // Desktop was opened during the task.
    public async Task ANewChatIsShownInClaudeDesktop(bool openAtStart, bool takes, int asked, string first)
    {
        ClaudeTasks.ShownWithin = TimeSpan.FromMilliseconds(200);
        (_desktop, _desktopOpens) = (openAtStart, takes);
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { project = _folder, message = "修复测试" });
        await Until(() => _runs.Count == 1);
        _desktop = true;
        _answer.SetResult("Done.");
        Assert.Contains("\"completed\"", (await ReportAsync(tasks)).Text);
        Assert.Equal(asked, _shown.Count);
        Assert.EndsWith(first, _shown[0]);
        Assert.Single(_runs);
    }

    /// <summary>A chat as Claude Desktop records it. Rows with the entrypoint sdk-cli come from a program.</summary>
    private string DesktopChat(string mode, bool adopted, params (string Entrypoint, string Mode)[] rows)
    {
        var id = Guid.NewGuid().ToString();
        var folder = Directory.CreateDirectory(Path.Combine(DesktopRoot, "account", "org")).FullName;
        if (mode.Length > 0) File.WriteAllText(Path.Combine(folder, $"local_{id}.json"),
            JsonSerializer.Serialize(new { cliSessionId = id, cwd = _folder, title = "Chat", permissionMode = mode, fromCliTranscript = adopted }));
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(_file)!, id + ".jsonl"), rows.Select((row, i) => JsonSerializer.Serialize(new
        {
            type = "user", uuid = "u" + i, sessionId = id, cwd = _folder, entrypoint = row.Entrypoint, permissionMode = row.Mode, message = new { role = "user", content = "Go" }
        })).Prepend(JsonSerializer.Serialize(new { type = "custom-title", customTitle = "Chat", sessionId = id })));
        return id;
    }

    [Theory]
    [InlineData("auto", false, "claude-desktop", "default", "auto")]
    [InlineData("default", false, "claude-desktop", "auto", "manual")]       // The user chose Manual.
    [InlineData("default", true, "sdk-cli", "acceptEdits", "acceptEdits*")]  // Nobody chose: as in the project's latest chat.
    [InlineData("", false, "sdk-cli", "dontAsk", "acceptEdits*")]
    [InlineData("default", true, "claude-desktop", "default", "manual")]     // The user went on in Manual.
    [InlineData("auto", true, "sdk-cli", "default", "auto")]                 // The user changed it in Desktop.
    [InlineData("", false, "cli", "plan", "plan")]                          // In a terminal.
    [InlineData("bypassPermissions", false, "claude-desktop", "bypassPermissions", "auto")]
    public async Task AChatKeepsTheModeThatTheUserChose(string desktop, bool adopted, string entrypoint, string sent, string expected)
    {
        var chat = DesktopChat(desktop, adopted, (entrypoint, sent));
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { chat, message = "修复测试" });
        await Until(() => _runs.Count == 1);
        Assert.Contains("--permission-mode " + expected.TrimEnd('*'), string.Join(' ', _runs[0].Info.ArgumentList));
        _answer.SetResult("Done.");
    }

    [Fact]
    public async Task ANewChatIgnoresModesThatOnlyAProgramUsed()
    {
        File.SetLastWriteTimeUtc(_file, DateTime.UtcNow.AddMinutes(-5)); // acceptEdits, chosen in Desktop.
        DesktopChat("default", true, ("sdk-cli", "default"));
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { project = _folder, message = "修复测试" });
        await Until(() => _runs.Count == 1);
        Assert.Contains("--permission-mode acceptEdits", string.Join(' ', _runs[0].Info.ArgumentList));
        _answer.SetResult("Done.");
    }

    [Theory]
    [InlineData(true, false, "idle", "claude-desktop", true)]
    [InlineData(true, true, "idle", "claude-desktop", true)]
    [InlineData(true, false, "idle", "cli", false)]           // A terminal would not see what is added.
    [InlineData(true, false, "busy", "claude-desktop", false)]
    [InlineData(false, false, "idle", "claude-desktop", false)]
    [InlineData(false, true, "idle", "claude-desktop", true)] // Desktop would ask, though nobody set that for this chat.
    public async Task AnIdleChatInDesktopDoesNotAskWhatTheUserAllowed(bool allowAll, bool adopted, string status, string app, bool runsHere)
    {
        var chat = adopted ? DesktopChat("default", true, ("sdk-cli", "default")) : ChatId;
        File.WriteAllText(Path.Combine(_config, "sessions", "1.json"), JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId, sessionId = chat, status, entrypoint = app, messagingSocketPath = "pipe", startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        }));
        await using var tasks = Tasks();
        tasks.AllowAllInClaude(allowAll);
        var sent = await Call(tasks, "send_task", new { chat, message = "修复测试" });
        Assert.Equal(status == "busy", sent.Error);
        if (sent.Error)
        {
            Assert.Equal(0, _runs.Count + _delivered.Count);
            return;
        }
        await Until(() => _runs.Count + _delivered.Count == 1);
        Assert.Equal(runsHere, _runs.Count == 1);
        if (runsHere) Assert.Contains("--permission-mode " + (allowAll ? "bypassPermissions" : "acceptEdits"), string.Join(' ', _runs[0].Info.ArgumentList));
        _answer.TrySetResult("Done.");
    }

    [Fact]
    public async Task AResultTellsWhatWasNotAllowedAndHowToGoOn()
    {
        var stream = new ClaudeStream(ChatId, () => { }, _ => { }, joins: true);
        object denied = new { tool_name = "PowerShell", tool_use_id = "a" };
        foreach (var refused in new[] { new[] { denied }, [denied, new { tool_name = "PowerShell", tool_use_id = "b" }] })
            stream.Accept(JsonSerializer.SerializeToElement(new { type = "result", subtype = "success", session_id = ChatId, result = "Half", permission_denials = refused }));
        Assert.Equal(["PowerShell", "PowerShell"], stream.Refused);
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { chat = ChatId, message = "修复测试" });
        await Until(() => _runs.Count == 1);
        _runs[0].Request.More!.Refused = stream.Refused;
        _answer.SetResult("Half.");
        var report = (await ReportAsync(tasks)).Text;
        Assert.Contains("did not run 2 action(s)", report);
        Assert.Contains("Claude Desktop", report);
        Assert.Equal("", ClaudeTasks.RefusedNote([], "auto"));
        Assert.Contains("Auto mode", ClaudeTasks.RefusedNote(["Bash"], "auto"));
    }

    [Fact]
    public async Task AnExistingChatIsNotShownAgain()
    {
        (_desktop, _desktopOpens) = (true, true);
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { chat = ChatId, message = "修复测试" });
        await Until(() => _runs.Count == 1);
        _answer.SetResult("Done.");
        await ReportAsync(tasks);
        Assert.Empty(_shown);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ANewChatIsSavedBeforeItsFirstMessage(bool error, bool saved)
    {
        var input = new StringWriter();
        var ran = false;
        var output = new StringReader("{\"type\":\"system\"}\n\n" + JsonSerializer.Serialize(new { type = "result", is_error = error, result = "Session renamed" }) + "\nrest");
        await ClaudeCli.OpenAsync(output, input, new("Fix “it”", _ => { ran = true; return Task.CompletedTask; }), default);
        Assert.Equal(saved, ran);
        Assert.Equal("/rename Fix “it”", JsonSerializer.Deserialize<JsonElement>(input.ToString()).Prop("message").Items("content").Single().Str("text"));
        Assert.Equal("rest", output.ReadToEnd());
        await Assert.ThrowsAsync<ClaudeError>(() => ClaudeCli.OpenAsync(new StringReader(""), input, new("x", _ => Task.CompletedTask), default));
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
        var chat = new ClaudeSessions(_config, []).List(default).Single(s => s.Id == id);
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
        var sessions = new ClaudeSessions(_config, []);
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

    private static Task<ToolResult> Call(AgentTasks tasks, string tool, object args) => tasks.CallAsync(tool, JsonSerializer.SerializeToElement(args), true, default);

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
        Assert.Equal((_folder, "修复测试"), (info.WorkingDirectory, request.Text));
        Assert.DoesNotContain("修复测试", newChat ? "" : arguments);
        Assert.Contains("--permission-prompts none", arguments);
        Assert.Contains(newChat ? "--session-id" : $"--resume {ChatId}", arguments);
        // Without a choice in the settings, Claude Code decides.
        Assert.DoesNotContain("--model", arguments);
        Assert.DoesNotContain("--effort", arguments);
        if (!newChat) Assert.Contains("--permission-mode acceptEdits", arguments);
        _answer.SetResult("All tests pass.");
        var report = await ReportAsync(tasks);
        Assert.Contains("All tests pass.", report.Text);
        Assert.Contains("\"completed\"", report.Text);
        Assert.False(tasks.OwnsRunningTask);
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
    public async Task ATierFollowsANewVersionAndAPickedModelStays()
    {
        await using var tasks = Tasks();
        async Task<string> RanAsync(ModelChoice choice)
        {
            tasks.Choose("claude", choice);
            var before = _runs.Count;
            await Call(tasks, "send_task", new { project = _folder, message = "Go " + before });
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
    public async Task AnOpenChatKeepsItsModelAndLiveAISaysSo(string has, string level, bool told)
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
        // LiveAI runs it, so the choices are to add to it, to stop it or to wait.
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
    public async Task ATaskThatLiveAIRunsTakesMessagesUntilItsAnswer()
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
        Assert.Equal("Keep the button", message.Text);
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
            all.Current.Written = all.Current.Text != "waiting";
            if (all.Current.Text == "taken") input.Accept(JsonSerializer.SerializeToElement(new { type = "command_lifecycle", command_uuid = all.Current.Id, state = "started" }));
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
        // LiveAI keeps it, because this chat would take it into the turn that is running.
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
        Assert.StartsWith("Keep the button\n\n[LiveAI task ", _delivered[1].Message);
        Assert.Equal(!arrives, steered.Error);
        if (!arrives) Assert.Contains(problem == ClaudeTasks.Unconfirmed ? "Do not send it again" : "Nothing was added", steered.Text);
        if (arrives) Deliver();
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
        Assert.StartsWith("Fix “it”\n\n[LiveAI task ", _delivered[0].Message);
        Assert.Equal(@"\\.\pipe\LOCAL\cc-msg-1", _delivered[0].Pipe);
        Says("Answer to an earlier question");
        Open("busy");
        Deliver();
        Says("I'll look", "tool_use");
        Open("waiting");
        await Until(() => needs == ClaudeTasks.Waits);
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
        Says("Fixed while LiveAI was away");
        Open("idle");
        await using var after = Tasks();
        after.Start();
        var report = await ReportAsync(after);
        Assert.Contains("Fixed while LiveAI was away", report.Text);
        Assert.Contains("\"task\": \"Fix it\"", report.Text);
        Assert.Single(_delivered);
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
        var arguments = ClaudeCli.WorkCommand("claude.exe", _folder, ChatId, "bypassPermissions", null).ArgumentList;
        Assert.Equal("auto", arguments[arguments.IndexOf("--permission-mode") + 1]);
    }

    private const string AsksToSend = """{"type":"control_request","request_id":"r","request":{"subtype":"can_use_tool","tool_name":"SendMessage"}}""",
        Ends = """{"type":"result","subtype":"success","result":"I sent nothing."}""";

    [Theory]
    [InlineData(new[] { Ends }, false, false, ClaudeTasks.NotSent, true)] // The model did not make the call.
    [InlineData(new string[0], false, false, ClaudeTasks.NotSent, true)]
    [InlineData(new[] { """{"type":"result","is_error":true}""" }, false, false, ClaudeTasks.NotSent, false)]
    [InlineData(new[] { """{"type":"assistant","error":"authentication_failed"}""" }, false, false, ClaudeCli.Missing, false)]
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

    // Following a turn that LiveAI did not start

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
        await Task.Delay(100);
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
    [InlineData("quiet", "failed", ClaudeTasks.NoAnswer)]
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
    public async Task ATaskThatLiveAISentToClaudeIsNotFollowedTwice()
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

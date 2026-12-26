using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;

namespace Skyreach.Tests;

public sealed class CodexAccountsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-codex-accounts-");
    private readonly string _profile;
    private readonly string _state;
    private readonly string _project;

    public CodexAccountsTests()
    {
        _profile = Directory.CreateDirectory(Path.Combine(_root.FullName, "profile")).FullName;
        _state = Directory.CreateDirectory(Path.Combine(_root.FullName, "state")).FullName;
        _project = Directory.CreateDirectory(Path.Combine(_root.FullName, "project")).FullName;
    }

    public void Dispose() => _root.Delete(recursive: true);

    private void CreateAccount(string id, string configToml, string? syntheticKey = null)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_profile, id.Length == 0 ? ".codex" : $".codex-{id}")).FullName;
        File.WriteAllText(Path.Combine(folder, "config.toml"), configToml);
        if (syntheticKey != null && OperatingSystem.IsWindows())
            File.WriteAllText(Path.Combine(folder, CodexAccounts.KeyFile), ProtectHex(syntheticKey));
    }

    private const string RelayConfig = """
        model = "gpt-test"
        model_provider = "zhongzhuan"
        [model_providers.zhongzhuan]
        name = "zhongzhuan"
        base_url = "https://example.invalid/v1"
        env_key = "ZHONGZHUAN_API_KEY"
        wire_api = "responses"
        """;

    [Fact]
    public void DiscoversAccountsParsesProviderAndIsolatesProcessEnvironment()
    {
        CreateAccount("", "model = \"gpt-5\"");
        CreateAccount("zhongzhuan", RelayConfig, syntheticKey: "synthetic-test-key-42");
        // Missing config.toml and invalid IDs are ignored.
        Directory.CreateDirectory(Path.Combine(_profile, ".codex-empty"));
        var invalid = Directory.CreateDirectory(Path.Combine(_profile, ".codex-bad.id")).FullName;
        File.WriteAllText(Path.Combine(invalid, "config.toml"), "model = \"x\"");

        using var _ = CodexAccounts.UseForTest(_profile, Path.Combine(_profile, ".codex"));
        Assert.Equal(["", "zhongzhuan"], CodexAccounts.All.Select(a => a.Id));
        var def = CodexAccounts.All[0];
        var relay = CodexAccounts.All[1];
        Assert.True(def.IsDefault);
        Assert.True(def.ReportsUsage);
        Assert.Equal("codex", def.App);
        Assert.False(relay.IsDefault);
        Assert.False(relay.ReportsUsage);
        Assert.Equal("codex@zhongzhuan", relay.App);
        Assert.Equal("zhongzhuan", relay.Provider);
        Assert.Equal("ZHONGZHUAN_API_KEY", relay.KeyVariable);

        // Default account leaves environment untouched.
        var defaultStart = new ProcessStartInfo("codex");
        defaultStart.Environment["OPENAI_API_KEY"] = "ambient";
        CodexAccounts.Configure(defaultStart, def);
        Assert.Equal("ambient", defaultStart.Environment["OPENAI_API_KEY"]);
        Assert.False(defaultStart.Environment.ContainsKey("ZHONGZHUAN_API_KEY"));

        // Secondary account sets CODEX_HOME, strips OpenAI keys, and decrypts DPAPI key into process env only.
        var relayStart = new ProcessStartInfo("codex");
        relayStart.Environment["OPENAI_API_KEY"] = "ambient";
        relayStart.Environment["OPENAI_BASE_URL"] = "https://ambient.invalid";
        relayStart.Environment["CODEX_API_KEY"] = "ambient-codex";
        CodexAccounts.Configure(relayStart, relay);
        Assert.Equal(relay.Home, relayStart.Environment["CODEX_HOME"]);
        Assert.False(relayStart.Environment.ContainsKey("OPENAI_API_KEY"));
        Assert.False(relayStart.Environment.ContainsKey("OPENAI_BASE_URL"));
        Assert.False(relayStart.Environment.ContainsKey("CODEX_API_KEY"));
        if (OperatingSystem.IsWindows())
            Assert.Equal("synthetic-test-key-42", relayStart.Environment["ZHONGZHUAN_API_KEY"]);
    }

    [Fact]
    public void ChatProvidersPersistSecondaryAccountChatAndModelSeparatelyFromDefault()
    {
        CreateAccount("", "");
        CreateAccount("zhongzhuan", RelayConfig, syntheticKey: "k");
        using var _ = CodexAccounts.UseForTest(_profile, Path.Combine(_profile, ".codex"));

        var relay = ChatProviders.Find(CodexAppServerBackend.Id, "zhongzhuan");
        Assert.NotNull(relay);
        Assert.Equal("codex@zhongzhuan", relay.App);
        Assert.Equal(CodexAppServerBackend.Id, relay.StorageId);
        Assert.Equal("zhongzhuan", relay.AccountId);

        var settings = new AppSettings();
        ChatProviders.Codex.SaveChat(settings, "default-thread");
        ChatProviders.Codex.SaveModel!(settings, new("gpt-5", "high"));
        relay.SaveChat(settings, "relay-thread");
        relay.SaveModel!(settings, new("gpt-test", "low"));
        settings.DefaultProvider = relay.StorageId;
        settings.CodexAccount = relay.AccountId;
        settings.Normalize();

        Assert.Equal("default-thread", ChatProviders.Codex.SavedChat(settings));
        Assert.Equal("relay-thread", relay.SavedChat(settings));
        Assert.Equal(new ModelChoice("gpt-5", "high"), ChatProviders.Codex.SavedModel!(settings));
        Assert.Equal(new ModelChoice("gpt-test", "low"), relay.SavedModel!(settings));
        Assert.Same(relay, ChatProviders.Find(settings.DefaultProvider, settings.CodexAccount));
    }

    [Fact]
    public async Task UsageLimitsReportsUnknownWithoutQueryingNonUsageProvider()
    {
        CreateAccount("", "");
        CreateAccount("zhongzhuan", RelayConfig, syntheticKey: "k");
        using var _ = CodexAccounts.UseForTest(_profile, Path.Combine(_profile, ".codex"));

        List<string> queried = [];
        var limits = new UsageLimits((app, _) =>
        {
            queried.Add(app);
            return Task.FromResult(Json("""{"rateLimits":{"limitId":"codex","primary":{"usedPercent":25,"windowDurationMins":300}}}"""));
        });

        var relayLimits = await limits.ReadAsync("codex@zhongzhuan");
        Assert.Empty(queried);
        Assert.Empty(relayLimits.Limits);
        Assert.Equal(UsageLimits.NoLimits, relayLimits.Problem);

        var defaultLimits = await limits.ReadAsync("codex");
        Assert.Equal(["codex"], queried);
        Assert.Equal(75d, Assert.Single(defaultLimits.Limits).Left);
        Assert.Equal("", defaultLimits.Problem);
    }

    [Theory]
    [InlineData(false, "codex@secondary")]
    [InlineData(true, "codex@secondary")]
    [InlineData(false, "")]
    [InlineData(true, "")]
    public async Task AnExistingChatMustBelongToTheRequestedAccount(bool schedule, string requested)
    {
        CreateAccount("", "");
        CreateAccount("secondary", "");
        using var _ = CodexAccounts.UseForTest(_profile, Path.Combine(_profile, ".codex"));
        var chat = Guid.NewGuid().ToString();
        var primary = new FakeCodexServer(_project, Guid.NewGuid().ToString(), "Default chat");
        var secondary = new FakeCodexServer(_project, chat, "Secondary chat");
        await using var tasks = new AgentTasks((account, _) => Task.FromResult<ICodexAppServer>(account.IsDefault ? primary : secondary), _state, TimeProvider.System);

        Task<ToolResult> Send(string app) => schedule
            ? Call(tasks, ScheduleTools.Save, new { name = "Review", instructions = "Check", type = "interval", every_minutes = 60, grace_minutes = 30, late_policy = "ask", chat, app })
            : Call(tasks, AgentTools.Send, new { chat, app, message = "Check", when = "now", dispatch = "confirm" });

        var mismatch = await Send("codex");
        Assert.True(mismatch.Error, mismatch.Text);
        Assert.Empty(tasks.Snapshot());
        Assert.Empty(tasks.Schedules.All);

        var matched = await Send(requested);
        Assert.False(matched.Error, matched.Text);
        if (schedule) Assert.Equal("codex@secondary", Assert.Single(tasks.Schedules.All).App);
        else Assert.Equal("codex@secondary", Assert.Single(tasks.Snapshot()).App);
    }

    [Theory]
    [InlineData("confirm", "Check", "codex@secondary", "codex")]
    [InlineData("immediate", "Check", "codex", "codex@secondary")]
    [InlineData("immediate", "Different", "codex", "codex@secondary")]
    [InlineData("immediate", "Check", "codex@secondary", "")]
    public async Task SharedChatIdsDoNotShareDraftsOrBusyState(string dispatch, string message, string first, string second)
    {
        CreateAccount("", "");
        CreateAccount("secondary", "");
        using var _ = CodexAccounts.UseForTest(_profile, Path.Combine(_profile, ".codex"));
        var chat = Guid.NewGuid().ToString();
        var primary = new FakeCodexServer(_project, chat, "Default chat");
        var secondary = new FakeCodexServer(_project, chat, "Secondary chat");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (first == "codex" ? primary : secondary).WaitForCompletion = release.Task;
        await using var tasks = new AgentTasks((account, _) => Task.FromResult<ICodexAppServer>(account.IsDefault ? primary : secondary), _state, TimeProvider.System);
        try
        {
            var a = await Call(tasks, AgentTools.Send, new { chat, app = first, message = "Check", when = "now", dispatch });
            Assert.False(a.Error, a.Text);
            var b = await Call(tasks, AgentTools.Send, new { chat, app = second, message, when = "now", dispatch = "confirm" });
            Assert.False(b.Error, b.Text);
            var expected = second.Length == 0 ? "codex" : second;
            Assert.Contains(tasks.Snapshot(), t => t.App == expected && t.ChatId == chat && t.Stage == AgentTaskStage.Draft);
            var repeat = await Call(tasks, AgentTools.Send, new { chat, app = expected, message, when = "now", dispatch = "confirm" });
            Assert.False(repeat.Error, repeat.Text);
            Assert.Equal(2, tasks.Snapshot().Count);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task IdenticalSchedulesForTwoAccountsAreDistinctAndRepeatable()
    {
        CreateAccount("", "");
        CreateAccount("secondary", "");
        using var _ = CodexAccounts.UseForTest(_profile, Path.Combine(_profile, ".codex"));
        var chat = Guid.NewGuid().ToString();
        var primary = new FakeCodexServer(_project, chat, "Default chat");
        var secondary = new FakeCodexServer(_project, chat, "Secondary chat");
        await using var tasks = new AgentTasks((account, _) => Task.FromResult<ICodexAppServer>(account.IsDefault ? primary : secondary), _state, TimeProvider.System);
        async Task<string> Save(string app)
        {
            var saved = await Call(tasks, ScheduleTools.Save, new { name = "Review", instructions = "Check", type = "interval", every_minutes = 60, grace_minutes = 30, late_policy = "ask", chat, app });
            Assert.False(saved.Error, saved.Text);
            return Json(saved.Text).Prop("schedule").Str("id");
        }
        var a = await Save("codex");
        var b = await Save("codex@secondary");
        Assert.NotEqual(a, b);
        Assert.Equal(b, await Save("codex@secondary"));
        Assert.Equal(2, tasks.Schedules.All.Count);
        Assert.Equal("codex@secondary", tasks.Schedules.Find(b)!.App);
    }

    [Fact]
    public async Task ARunKeepsItsAccountWhenTwoProfilesHaveTheSameChatId()
    {
        CreateAccount("", "");
        CreateAccount("secondary", "");
        using var _ = CodexAccounts.UseForTest(_profile, Path.Combine(_profile, ".codex"));
        var chat = Guid.NewGuid().ToString();
        var primary = new FakeCodexServer(_project, chat, "Default chat");
        var secondary = new FakeCodexServer(_project, chat, "Secondary chat");
        await using var tasks = new AgentTasks((account, _) => Task.FromResult<ICodexAppServer>(account.IsDefault ? primary : secondary), _state, TimeProvider.System);
        var schedule = new TaskSchedule { Id = "review", Name = "Review", Project = _project, App = "codex@secondary", Chat = chat };
        var run = new ScheduleRun("run", DateTimeOffset.UtcNow, ScheduleRunState.Starting);
        await tasks.StartAsync(new DueRun(schedule, run, "Check"), default);
        var task = Assert.Single(tasks.Snapshot());
        Assert.Equal("codex@secondary", task.App);
        Assert.Equal(chat, task.ChatId);
    }

    [Fact]
    public async Task AgentTasksRoutesSessionsAndDispatchesPerCodexAccount()
    {
        CreateAccount("", "");
        CreateAccount("zhongzhuan", RelayConfig, syntheticKey: "k");
        using var _ = CodexAccounts.UseForTest(_profile, Path.Combine(_profile, ".codex"));

        var defaultThread = Guid.NewGuid().ToString();
        var relayThread = Guid.NewGuid().ToString();
        var defaultServer = new FakeCodexServer(_project, defaultThread, "Default chat");
        var relayServer = new FakeCodexServer(_project, relayThread, "Relay chat");
        await using var tasks = new AgentTasks((account, _) => Task.FromResult<ICodexAppServer>(account.IsDefault ? defaultServer : relayServer), _state, TimeProvider.System);

        // find_chats returns both accounts with distinct app tags.
        var all = await Call(tasks, AgentTools.Find, new { });
        Assert.False(all.Error, all.Text);
        Assert.Contains($"\"id\":\"{defaultThread}\",\"app\":\"codex\"", all.Text);
        Assert.Contains($"\"id\":\"{relayThread}\",\"app\":\"codex@zhongzhuan\"", all.Text);

        // Filtering by secondary account returns only that account's chats.
        var onlyRelay = await Call(tasks, AgentTools.Find, new { app = "codex@zhongzhuan" });
        Assert.False(onlyRelay.Error, onlyRelay.Text);
        Assert.DoesNotContain(defaultThread, onlyRelay.Text);
        Assert.Contains(relayThread, onlyRelay.Text);

        // read_chat automatically routes to the owning account.
        var readRelay = await Call(tasks, AgentTools.ReadChat, new { chat = relayThread });
        Assert.False(readRelay.Error, readRelay.Text);
        Assert.Contains("\"app\":\"codex@zhongzhuan\"", readRelay.Text);

        // Explicit send_task to secondary account creates a new chat on the relay server, not default.
        var sent = await Call(tasks, AgentTools.Send, new { project = _project, app = "codex@zhongzhuan", message = "Hello relay", when = "now", summary = "Relay check", dispatch = "immediate" });
        Assert.False(sent.Error, sent.Text);
        Assert.Equal(0, defaultServer.StartedThreads);
        Assert.Equal(1, relayServer.StartedThreads);

        // Missing account fails clearly.
        var missing = await Call(tasks, AgentTools.Send, new { project = _project, app = "codex@missing", message = "Hello", when = "now", summary = "Check", dispatch = "immediate" });
        Assert.True(missing.Error);
        Assert.Contains("missing", missing.Text);
    }

    [Fact]
    public async Task UnknownApiQuotaIsNeverBestChoiceButAllowsFallbackAndManualSelection()
    {
        CreateAccount("", "");
        CreateAccount("zhongzhuan", RelayConfig, syntheticKey: "k");
        using var _ = CodexAccounts.UseForTest(_profile, Path.Combine(_profile, ".codex"));

        var defaultServer = new FakeCodexServer(_project, Guid.NewGuid().ToString(), "Default");
        var relayServer = new FakeCodexServer(_project, Guid.NewGuid().ToString(), "Relay");
        await using var tasks = new AgentTasks((account, _) => Task.FromResult<ICodexAppServer>(account.IsDefault ? defaultServer : relayServer), _state, TimeProvider.System);

        // 1. Default has eligible quota (40%), relay has unknown API quota -> default wins, relay is disclosed as unknown.
        tasks.UsageLimits = new UsageLimits((app, _) => Task.FromResult(Json("""{"rateLimits":{"limitId":"codex","primary":{"usedPercent":60,"windowDurationMins":300}}}""")));
        var first = await Call(tasks, AgentTools.Send, new { project = _project, message = "Normal task", when = "now", summary = "Normal", dispatch = "confirm" });
        Assert.False(first.Error, first.Text);
        var draft1 = Assert.Single(tasks.Snapshot());
        Assert.Equal("codex", draft1.App);
        Assert.Contains("40%", draft1.Selection);
        Assert.Contains("Codex (zhongzhuan)", draft1.Selection);
        Assert.Contains("Quota unknown", draft1.Selection);

        // 2. Default fails 5h eligibility (5% < 15% large demand) -> falls back to unknown-quota relay with explicit disclosure (never treated as 0).
        tasks.UsageLimits = new UsageLimits((app, _) => Task.FromResult(Json("""{"rateLimits":{"limitId":"codex","primary":{"usedPercent":95,"windowDurationMins":300}}}""")));
        var second = await Call(tasks, AgentTools.Send, new { project = _project, message = "Large task", workload = "large", when = "now", summary = "Large", dispatch = "confirm" });
        Assert.False(second.Error, second.Text);
        var draft2 = tasks.Snapshot().First(t => t.Summary == "Large");
        Assert.Equal("codex@zhongzhuan", draft2.App);
        Assert.Contains("Fallback", draft2.Selection);
        Assert.Contains("5%", draft2.Selection);
        Assert.Contains("Quota unknown", draft2.Selection);

        // 3. Manual selection of secondary account works even when default has full quota.
        tasks.UsageLimits = new UsageLimits((app, _) => Task.FromResult(Json("""{"rateLimits":{"limitId":"codex","primary":{"usedPercent":0,"windowDurationMins":300}}}""")));
        var manual = await Call(tasks, AgentTools.Send, new { project = _project, app = "codex@zhongzhuan", message = "Manual relay", when = "now", summary = "Manual", dispatch = "confirm" });
        Assert.False(manual.Error, manual.Text);
        Assert.Contains(tasks.Snapshot(), t => t.Summary == "Manual" && t.App == "codex@zhongzhuan");

        // 4. Scheduled routing accepts explicit secondary account and preserves it.
        var scheduled = await Call(tasks, ScheduleTools.Save, new
        {
            name = "Relay check",
            instructions = "Run a harmless check",
            type = "daily",
            time = "09:00",
            grace_minutes = 60,
            late_policy = "skip",
            project = _project,
            app = "codex@zhongzhuan"
        });
        Assert.False(scheduled.Error, scheduled.Text);
        Assert.Contains("Codex (zhongzhuan)", scheduled.Text);
    }

    [Fact]
    public async Task LiveSmokeTestBothLocalCodexAccounts()
    {
        if (Environment.GetEnvironmentVariable("SKYREACH_LIVE_CODEX_ACCOUNTS") != "1") return;
        using var _ = CodexAccounts.UseForTest(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var def = CodexAccounts.Find("");
        var relay = CodexAccounts.Find("zhongzhuan");
        Assert.NotNull(def);
        Assert.NotNull(relay);
        Assert.True(def.ReportsUsage);
        Assert.False(relay.ReportsUsage);
        Assert.Equal("zhongzhuan", relay.Provider);

        var sandboxDir = Directory.CreateDirectory(Path.Combine(_root.FullName, "live-empty")).FullName;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        // 1. Default Codex ChatGPT account: harmless turn + real usage limits
        await using var defaultBackend = new CodexAppServerBackend { Account = def };
        var defaultThread = await defaultBackend.StartThreadAsync(sandboxDir, null, "Skyreach smoke default", cts.Token);
        var defaultResult = await defaultBackend.RelayAsync(defaultThread, "Reply with exactly: OK-DEFAULT", Guid.NewGuid().ToString(), cts.Token);
        Assert.Null(defaultResult.Error);
        Assert.Contains("OK-DEFAULT", defaultResult.Answer, StringComparison.OrdinalIgnoreCase);

        // 2. Zhongzhuan custom Responses API account: harmless turn via DPAPI key (never logged)
        await using var relayBackend = new CodexAppServerBackend { Account = relay };
        var relayThread = await relayBackend.StartThreadAsync(sandboxDir, null, "Skyreach smoke relay", cts.Token);
        var relayResult = await relayBackend.RelayAsync(relayThread, "Reply with exactly: OK-ZHONGZHUAN", Guid.NewGuid().ToString(), cts.Token);
        Assert.Null(relayResult.Error);
        Assert.Contains("OK-ZHONGZHUAN", relayResult.Answer, StringComparison.OrdinalIgnoreCase);

        // 3. UsageLimits: default reports limits, relay explicitly reports NoLimits (unknown)
        await using var tasks = new AgentTasks(
            async (account, token) => await CodexAppServer.StartAsync(token, forTasks: true, account: account),
            _state, TimeProvider.System);
        var limits = new UsageLimits((app, token) => tasks.CodexLimitsAsync(app, token));
        var defLimits = await limits.ReadAsync("codex", again: true);
        Assert.Equal("", defLimits.Problem);
        Assert.NotEmpty(defLimits.Limits);

        var relayLimits = await limits.ReadAsync("codex@zhongzhuan", again: true);
        Assert.Equal(UsageLimits.NoLimits, relayLimits.Problem);
        Assert.Empty(relayLimits.Limits);
    }

    private static Task<ToolResult> Call(AgentTasks tasks, string tool, object args) =>
        tasks.CallAsync(tool, JsonSerializer.SerializeToElement(args), maySend: true, CancellationToken.None);

    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    private sealed class FakeCodexServer(string project, string threadId, string title) : ICodexAppServer
    {
        public int StartedThreads;
        public Task? WaitForCompletion;
        public event Action<string, JsonElement>? Notified;
        public event Action<string>? Disconnected { add { } remove { } }

        public Task<JsonElement> CallAsync(string method, object? parameters, CancellationToken token)
        {
            if (method == "thread/list")
                return Task.FromResult(Json(JsonSerializer.Serialize(new { data = new[] { new { id = threadId, title, cwd = project, updatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() } } })));
            if (method == "project/list")
                return Task.FromResult(Json(JsonSerializer.Serialize(new { data = new[] { new { id = "p1", name = Path.GetFileName(project), roots = new[] { new { path = project } }, updatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() } } })));
            if (method == "thread/read")
            {
                var requested = JsonSerializer.SerializeToElement(parameters).Str("threadId");
                if (requested != threadId) throw new CodexAppServerException("not found", refused: true);
                return Task.FromResult(Json(JsonSerializer.Serialize(new { thread = new { id = threadId, title, cwd = project, updatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() } })));
            }
            if (method == "thread/turns/list")
                return Task.FromResult(Json("""{"data":[]}"""));
            if (method == "thread/start")
            {
                Interlocked.Increment(ref StartedThreads);
                var started = Guid.NewGuid().ToString();
                return Task.FromResult(Json(JsonSerializer.Serialize(new { thread = new { id = started, cwd = project }, approvalPolicy = "never", sandbox = new { type = "dangerFullAccess" } })));
            }
            if (method == "thread/resume")
            {
                var requested = JsonSerializer.SerializeToElement(parameters).Str("threadId");
                return Task.FromResult(Json(JsonSerializer.Serialize(new { thread = new { id = requested, cwd = project }, approvalPolicy = "never", sandbox = new { type = "dangerFullAccess" } })));
            }
            if (method == "turn/start")
            {
                var p = JsonSerializer.SerializeToElement(parameters);
                var tid = p.Str("threadId");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(10);
                    Notified?.Invoke("turn/started", Json(JsonSerializer.Serialize(new { threadId = tid, turn = new { id = "turn-1" } })));
                    if (WaitForCompletion != null) await WaitForCompletion;
                    Notified?.Invoke("item/completed", Json(JsonSerializer.Serialize(new { threadId = tid, item = new { type = "agentMessage", text = "OK" } })));
                    Notified?.Invoke("turn/completed", Json(JsonSerializer.Serialize(new { threadId = tid, turn = new { id = "turn-1", status = "completed" } })));
                });
                return Task.FromResult(Json("""{"turn":{"id":"turn-1"}}"""));
            }
            return Task.FromResult(Json("{}"));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static string ProtectHex(string plain)
    {
        var bytes = Encoding.Unicode.GetBytes(plain);
        var buffer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            var input = new Blob { Size = bytes.Length, Data = buffer };
            if (!CryptProtectData(ref input, 0, 0, 0, 0, 1, out var output))
                throw new InvalidOperationException("CryptProtectData failed.");
            try
            {
                var protectedBytes = new byte[output.Size];
                Marshal.Copy(output.Data, protectedBytes, 0, output.Size);
                return Convert.ToHexString(protectedBytes);
            }
            finally { LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public nint Data; }

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, nint description, nint entropy, nint reserved, nint prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}

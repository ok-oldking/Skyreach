using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Antigravity;

namespace Skyreach.Tests;

public sealed class AntigravityTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private const string ChatId = "66666666-6666-4666-8666-666666666666", ChildId = "77777777-7777-4777-8777-777777777777", NewId = "88888888-8888-4888-8888-888888888888";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach agy %20 ");
    private readonly string _folder, _state, _gemini, _config, _summaries = "";
    private const string AppChat = "99999999-9999-4999-8999-999999999999";
    /// <summary>The programs that run now, and those that Skyreach started.</summary>
    private volatile bool _open = true, _installed = true;
    private readonly List<Agent> _agents = [];
    private Action<Agent> _setup = _ => { };

    static AntigravityTests()
    {
        AgentTasks.SettleWait = TimeSpan.FromSeconds(1);
        AntigravityTasks.TakenWithin = TimeSpan.FromMilliseconds(400);
        AntigravityTasks.SavesWithin = TimeSpan.FromMilliseconds(300);
        AntigravityTasks.Poll = TimeSpan.FromMilliseconds(20);
        AntigravityQueue.Poll = TimeSpan.FromMilliseconds(20);
        AntigravityTasks.GoneAfter = TimeSpan.FromMilliseconds(200);
        AntigravityTasks.BackgroundWithin = TimeSpan.FromMilliseconds(600);
        AntigravityTasks.StopsWithin = TimeSpan.FromMilliseconds(500);
    }

    public AntigravityTests()
    {
        _folder = _root.CreateSubdirectory("ok wow").FullName;
        _state = _root.CreateSubdirectory("state").FullName;
        _gemini = _root.CreateSubdirectory("gemini").FullName;
        _config = Directory.CreateDirectory(Path.Combine(_gemini, "config")).FullName;
        foreach (var program in new[] { "antigravity", "antigravity-cli" })
        {
            var data = Directory.CreateDirectory(Path.Combine(_gemini, program)).FullName;
            Directory.CreateDirectory(Path.Combine(data, "conversations"));
            Directory.CreateDirectory(Path.Combine(data, "annotations"));
            _summaries = Path.Combine(data, "conversation_summaries.db");
            Execute(_summaries, """
                create table conversation_summaries (conversation_id text primary key, title text, preview text, workspace_uris text,
                last_modified_time text, status text, not_fully_idle numeric, killed numeric, parent_conversation_id text, app_data_dir text)
                """);
        }
        AddChat(ChatId, "修复钓鱼脚本", "");
        AddChat(ChildId, "Subagent", ChatId);
        Step(ChatId, 0, 14, 3, Field(19, Field(2, "Fix the script")));
        Step(ChatId, 1, 15, 3, Field(20, Field(1, "Looking")));
        Step(ChatId, 2, 132, 7, Field(5, Field(4, "tool")));
        Step(ChatId, 3, 15, 3, [.. Field(5, "metadata"), .. Field(20, [.. Field(1, "Which one?"), .. Field(8, "Which one?")])]);
        File.WriteAllText(Path.Combine(_config, "config.json"), """{"plugins":{"swarm":{"enabled":true}},"sidecars":{"theirs":{"enabled":false}},"userSettings":{"name":"“中文”"}}""");
    }

    public void Dispose()
    {
        // A task that was still followed can be reading the database for a moment longer.
        for (var i = 0; ; i++)
            try
            {
                _root.Delete(recursive: true);
                return;
            }
            catch (IOException) when (i < 40) { Thread.Sleep(50); }
    }

    private static string Link(string folder) => new Uri(folder).AbsoluteUri.Replace("file:///C:", "file:///c%3A").Replace("file:///E:", "file:///e%3A");

    [DllImport("winsqlite3")] private static extern int sqlite3_open(byte[] path, out nint db);
    [DllImport("winsqlite3")] private static extern int sqlite3_exec(nint db, byte[] sql, nint callback, nint value, nint error);
    [DllImport("winsqlite3")] private static extern int sqlite3_close(nint db);
    [DllImport("winsqlite3")] private static extern int sqlite3_busy_timeout(nint db, int milliseconds);

    private static void Execute(string path, string sql)
    {
        Assert.Equal(0, sqlite3_open(Encoding.UTF8.GetBytes(path + "\0"), out var db));
        sqlite3_busy_timeout(db, 5000); // Skyreach may be reading.
        try { Assert.Equal(0, sqlite3_exec(db, Encoding.UTF8.GetBytes(sql + "\0"), 0, 0, 0)); }
        finally { sqlite3_close(db); }
    }

    private string Conversation(string id) => Path.Combine(_gemini, "antigravity-cli", "conversations", id + ".db");

    private void AddChat(string id, string title, string parent)
    {
        Execute(_summaries, $"insert into conversation_summaries values ('{id}', '{title}', '', '[\"{Link(_folder)}\"]', '{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fffffff}+00:00', 'CASCADE_RUN_STATUS_IDLE', 0, 0, '{parent}', 'antigravity-cli')");
        Execute(Conversation(id), "create table steps (idx integer primary key, step_type integer, status integer, step_payload blob)");
    }

    private void Step(string id, int index, int type, int state, byte[] payload) =>
        Execute(Conversation(id), $"insert or replace into steps values ({index}, {type}, {state}, x'{Convert.ToHexString(payload)}')");
    private void Status(string id, string status) => Execute(_summaries, $"update conversation_summaries set status = 'CASCADE_RUN_STATUS_{status}' where conversation_id = '{id}'");

    private void Background(bool on) => Execute(_summaries, $"update conversation_summaries set not_fully_idle = {(on ? 1 : 0)} where conversation_id = '{ChatId}'");

    private static byte[] Field(int number, string text) => Field(number, Encoding.UTF8.GetBytes(text));
    private static byte[] Field(int number, byte[] value)
    {
        static IEnumerable<byte> Number(int value)
        {
            for (; value > 127; value >>= 7) yield return (byte)(value & 127 | 128);
            yield return (byte)value;
        }
        return [8, 1, .. Number(number << 3 | 2), .. Number(value.Length), .. value];
    }

    [Fact]
    public async Task AllOfASkyreachChatIsReadWithWhatTheOverlayShowed()
    {
        var id = Guid.NewGuid().ToString();
        AddChat(id, "Main", "");
        Execute(Conversation(id), "alter table steps add column metadata blob");
        void Add(int index, int type, byte[] payload) => Execute(Conversation(id), $"insert into steps values ({index}, {type}, 3, x'{Convert.ToHexString(payload)}', x'{Convert.ToHexString(Field(1, Number(1, 1_800_000_000 + index)))}')");
        byte[] Asked(params string[] parts) => Field(19, [.. Field(2, string.Concat(parts)), .. parts.SelectMany(p => Field(3, Field(1, p)))]);
        byte[] Called(string tool, string input) => Field(7, [.. Field(2, tool), .. Field(3, input)]);
        for (var i = 0; i < 12; i++)
        {
            Add(i * 3, 14, Asked("<skyreach_handover>\nsecret note\n</skyreach_handover>", $"问题 {i}", $"<skyreach_message id=\"m{i}\"/>"));
            Add(i * 3 + 1, 15, Field(20, Called("mcp_skyreach_display_message", $$"""{"text":"完整答案 {{i}}"}""")));
            Add(i * 3 + 2, 15, Field(20, Field(1, "One line.")));
        }
        Add(36, 14, Asked("/compact"));
        Add(37, 15, Field(20, Field(1, "Shortened")));
        Add(38, 14, Asked("Last", "<skyreach_message id=\"z\"/>"));
        var past = await new PastChats((_, _, _, _) => throw new InvalidOperationException(), antigravity: AntigravityStore.OfCli(_gemini)).ReadAsync("antigravity", id, CancellationToken.None);
        Assert.Equal((PastState.Read, 25), (past.State, past.Messages.Count));
        Assert.Equal(["问题 0", "完整答案 0"], past.Messages.Take(2).Select(m => m.Message.Text));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_800_000_002).UtcDateTime, past.Messages[1].At);
        Assert.Equal("Last", past.Messages[^1].Message.Text);
        // A format that this version does not know is no empty history.
        Assert.Equal(PastState.Unreadable, (await new PastChats((_, _, _, _) => throw new InvalidOperationException(), antigravity: AntigravityStore.OfCli(_gemini)).ReadAsync("antigravity", ChatId, CancellationToken.None)).State);
    }

    /// <summary>A conversation of the app. The command line program lists it too, but cannot open it.</summary>
    private void AddAppChat()
    {
        var values = $"('{AppChat}', 'In the app', '', '[\"{Link(_folder)}\"]', '{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fffffff}+00:00', 'CASCADE_RUN_STATUS_IDLE', 0, 0, '', 'antigravity')";
        foreach (var program in new[] { "antigravity", "antigravity-cli" }) Execute(Path.Combine(_gemini, program, "conversation_summaries.db"), "insert into conversation_summaries values " + values);
        var file = Path.Combine(_gemini, "antigravity", "conversations", AppChat + ".db");
        Execute(file, "create table steps (idx integer primary key, step_type integer, status integer, step_payload blob)");
        Execute(file, $"insert into steps values (0, 14, 3, x'{Convert.ToHexString(Field(19, Field(2, "Old question")))}'), (1, 15, 3, x'{Convert.ToHexString(Field(20, Field(1, "Old answer")))}')");
    }

    /// <summary>One process of the command line program. It behaves as version 1.6.2 did.</summary>
    private sealed class Agent(string folder) : IAcp
    {
        public readonly string Folder = folder;
        public readonly List<(string Method, JsonElement Params)> Calls = [];
        private readonly List<TaskCompletionSource<JsonElement>> _open = [];
        public Dictionary<string, AcpException> Refuses = [];
        /// <summary>A message that is added has no effect, and nothing says so.</summary>
        public bool Silent;
        /// <summary>The turn is over by the time the message arrives, so it starts the next one.</summary>
        public bool TellsUsage;
        public bool Disposed, EndedAll;
        public void EndAll() => EndedAll = true;
        public event Action<JsonElement>? Updated;
        public event Action<string>? Refused;
        public JsonElement? Called(string method) { lock (Calls) return Calls.Where(c => c.Method == method).Select(c => (JsonElement?)c.Params).LastOrDefault(); }
        public List<string> Prompts { get { lock (Calls) return Calls.Where(c => c.Method == "session/prompt").Select(c => HandoverNote.Remove(c.Params.Items("prompt").Single().Str("text"))).ToList(); } }

        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            var data = JsonSerializer.SerializeToElement(parameters);
            lock (Calls) Calls.Add((method, data));
            if (Refuses.TryGetValue(method, out var error)) return Task.FromException<JsonElement>(error);
            if (method != "session/prompt") return Task.FromResult(Json(method == "session/new" ? new { sessionId = NewId } : new { }));
            var prompt = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Calls)
            {
                // The request before it ends at once. It tells its usage when a model has answered in it. The turn goes on.
                if (_open.Count > 0 && !Silent) _open[^1].TrySetResult(TellsUsage ? Json(new { stopReason = "end_turn", usage = new { totalTokens = 5 } }) : Json(new { stopReason = "end_turn" }));
                _open.Add(prompt);
            }
            return prompt.Task;
        }

        public Task NotifyAsync(string method, object parameters)
        {
            lock (Calls) Calls.Add((method, JsonSerializer.SerializeToElement(parameters)));
            if (method == "session/cancel") End("cancelled");
            return Task.CompletedTask;
        }

        public void Says(string id, params string[] parts)
        {
            foreach (var text in parts) Updated?.Invoke(Json(new { sessionUpdate = "agent_message_chunk", messageId = id, content = new { type = "text", text } }));
        }
        public void Works(string name = "run_command") => Updated?.Invoke(Json(new { sessionUpdate = "tool_call", toolCallId = "t", kind = "execute", name }));
        public void Uses(int input, int cached, int output) => Updated?.Invoke(Json(new { sessionUpdate = "usage_update", used = 5, size = 9,
            _meta = new { antigravity = new { turnUsage = new { inputTokens = input, cachedReadTokens = cached, outputTokens = output } } } }));
        public void End(object usage) { lock (Calls) _open[^1].TrySetResult(Json(new { stopReason = "end_turn", usage })); }
        public void Denies(string kind) => Refused?.Invoke(kind);
        public void End(string reason = "end_turn") { lock (Calls) _open[^1].TrySetResult(Json(new { stopReason = reason, usage = new { totalTokens = 5 } })); }
        public void Crash() { lock (Calls) foreach (var prompt in _open) prompt.TrySetException(new IOException(AntigravityCli.Ended)); }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
        private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    }

    private int Started { get { lock (_agents) return _agents.Count; } }
    /// <summary>The newest process, once it has a message.</summary>
    private async Task<Agent> AgentAsync(int number = 1)
    {
        Agent? agent = null;
        await Until(() => { lock (_agents) agent = _agents.ElementAtOrDefault(number - 1); return agent?.Prompts.Count > 0; });
        return agent!;
    }

    private sealed class NoCodex : ICodexAppServer
    {
        public event Action<string, JsonElement>? Notified { add { } remove { } }
        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token) => method == "thread/read"
            ? throw new CodexAppServerException("not found", refused: true) : Task.FromResult(JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() }));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static byte[] Number(int field, int value)
    {
        List<byte> bytes = [(byte)(field << 3)];
        for (; value > 127; value >>= 7) bytes.Add((byte)(value & 127 | 128));
        return [.. bytes, (byte)value];
    }

    /// <summary>One model call as version 1.6.4 keeps it, with the steps that it wrote.</summary>
    private void ModelCall(string id, int index, byte[] steps, int input, int cached, int output, string model = "") => Execute(Conversation(id), "create table if not exists gen_metadata (idx integer primary key, data blob);" +
        $"insert or replace into gen_metadata values ({index}, x'{Convert.ToHexString([.. Field(2, steps), .. Field(1, [.. Field(4, [.. Number(2, input), .. Number(3, output), .. Number(5, cached)]), .. model.Length > 0 ? Field(19, Encoding.UTF8.GetBytes(model)) : []])])}')");

    [Fact]
    public void ASavedChatTellsWhenTheAgentWorked()
    {
        var start = new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc);
        byte[] Time(int field, int seconds) => Field(field, Number(1, (int)new DateTimeOffset(start.AddSeconds(seconds)).ToUnixTimeSeconds()));
        void Took(int index, params byte[] metadata) => Execute(Conversation(ChatId), $"update steps set metadata = x'{Convert.ToHexString(metadata)}' where idx = {index}");
        Execute(Conversation(ChatId), "alter table steps add column metadata blob");
        Took(0, [.. Time(1, 0), .. Time(8, 300)]); // How long a message waited is not work.
        Took(1, [.. Time(1, 1), .. Time(8, 5)]);
        Took(2, [.. Time(1, 5), .. Time(8, 65)]);
        Took(3, Time(1, 65)); // Not over yet.
        Assert.Equal([(1, 5), (5, 65), (65, 65)], Store.Active(ChatId).Select(s => ((int)(s.Start - start).TotalSeconds, (int)(s.End - start).TotalSeconds)));
        ModelCall(ChatId, 0, [1, 2], 100, 50, 10);
        var use = new ChatUseReader(_gemini, new ClaudeSessions(_gemini), Store).Read("antigravity", ChatId)!;
        Assert.Equal((160, 3), (use.Tokens!.Total, use.Spans.Count));
    }

    [Fact]
    public async Task ASavedChatTellsItsSizeAndWhenItsCacheIsGone()
    {
        var other = (IOtherAgent)new AntigravityTasks(Store, Store, (_, _) => throw new AgentError("Not needed"), () => null);
        OtherChat Chat(int minutes) => new("antigravity", ChatId, "Chat", _folder, DateTime.UtcNow.AddMinutes(-minutes));
        // An older version kept no sizes. The chat then stays as it is.
        Assert.Null(await other.RestAsync(Chat(600), default));
        ModelCall(ChatId, 0, [1, 2], 90_000, 0, 1_000);
        ModelCall(ChatId, 1, [3], 5_000, 110_000, 500);
        Assert.Equal(115_500, Store.Context(ChatId));
        var rest = (await other.RestAsync(Chat(41), default))!;
        Assert.True(rest.IsWorthLeaving(DateTime.UtcNow));
        Assert.False(rest.IsWorthLeaving(DateTime.UtcNow.AddMinutes(-2)));
    }

    /// <summary>The numbers are from a real turn, which reported 28960 tokens for its two calls.</summary>
    [Fact]
    public void ASavedTurnCountsOnlyItsOwnModelCalls()
    {
        ModelCall(ChatId, 0, [1, 2], 12311, 0, 168);
        ModelCall(ChatId, 1, [22, 23], 14370, 0, 89);
        ModelCall(ChatId, 2, [24], 2324, 12169, 8);
        ModelCall(ChatId, 3, [26], 500, 0, 5);
        Assert.Equal(new TokenUse(16694, 12169, 97), Store.Tokens(ChatId, 20, 25));
        Assert.Equal(28960, Store.Tokens(ChatId, 20, 25)!.Total);
        Assert.Equal(505, Store.Tokens(ChatId, 24, null)!.Total);
        Assert.Null(Store.Tokens(ChatId, 26, null));
        Assert.True(Store.HasAgents(ChatId));
        Assert.False(Store.HasAgents(ChildId));
        // Each call names its model.
        ModelCall(ChatId, 4, [30], 100_000, 200_000, 10_000, "gemini-4-neon");
        ModelCall(ChatId, 5, [31], 100_000, 0, 0, "gemini-4-helium");
        Assert.Equal(new TokenUse(200_000, 200_000, 10_000) { Cost = 0.3m + 0.03m + 0.15m + 0.15m }, Store.Tokens(ChatId, 26, null));
        Assert.Equal((0.63m, true), (Store.Tokens(ChatId, 24, null)!.Cost, Store.Tokens(ChatId, 24, null)!.CostAtLeast));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]  // What the answer to a joined message covers is unknown, so the conversation tells.
    [InlineData(false, true)]
    public async Task ATaskTellsItsTokens(bool joined, bool subagent)
    {
        await using var tasks = Tasks();
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" })).Text.Split(' ')[1];
        var agent = await AgentAsync();
        agent.Says("1", "Fixing.");
        agent.Uses(1000, 200, 30);
        Assert.Equal(new TokenUse(1000, 200, 30), tasks.Snapshot().Single().Tokens);
        if (subagent) agent.Works("invoke_subagent");
        if (joined)
        {
            Assert.False((await Call(tasks, "steer_task", new { id, message = "Keep the button" })).Error);
            ModelCall(ChatId, 0, [2, 3], 9, 9, 9);
            ModelCall(ChatId, 1, [5], 1000, 200, 30);
            ModelCall(ChatId, 2, [7], 50, 1200, 10);
        }
        agent.Says("2", "Done.");
        agent.End(new { inputTokens = 1050, cachedReadTokens = 1400, outputTokens = 40, totalTokens = 2490 });
        await ReportAsync(tasks);
        Assert.Equal(new TokenUse(1050, 1400, 40, subagent), tasks.Snapshot().Single().Tokens);
    }

    /// <summary>The model that the last turn used.</summary>
    private void Used(string id, string used) => Execute(Conversation(id), "create table if not exists gen_metadata (idx integer primary key, data blob);" +
        $"insert or replace into gen_metadata values (0, x'{Convert.ToHexString(Field(3, Field(28, used)))}'), (1, x'{Convert.ToHexString(Field(3, "x"))}')");

    /// <summary>What "agy models" prints.</summary>
    private const string Listed = "Fetching available models...\r\ngemini-4-neon-high\tGemini Neon (High)\r\ngemini-4-neon-low\tGemini Neon (Low)\r\ngemini-4-neon-xhigh\tGemini Neon (XHigh)\r\n" +
        "gemini-carbon-medium\tGemini Carbon (Medium)\r\ngemini-carbon-high\tGemini Carbon (High)\r\ngemini-3-helium-high\tGemini 3 Helium (High)\r\ngemini-4-helium-high\tGemini Helium (High)\r\ngpt-oss\tGPT-OSS\r\n";

    [Fact]
    public void ItsOwnListTellsTiersModelsAndLevels()
    {
        var models = AgentModels.Antigravity(Listed);
        Assert.Equal(["Gemini Neon", "Gemini Carbon", "Gemini 3 Helium", "Gemini Helium", "GPT-OSS"], models.Models.Select(m => m.Name));
        Assert.Equal(["low", "high", "xhigh"], models.Models[0].Efforts);
        Assert.Equal(["gemini-carbon", "gemini-4-neon", "gemini-4-helium"], AgentModels.TierNames.Select(t => models.Tiers[t].Id));
        // The level listed first is the usual one.
        Assert.Equal(["medium", "high", "high"], AgentModels.TierNames.Select(t => models.Tiers[t].DefaultEffort));
        Assert.Empty(models.AnyEfforts);
        Used(ChatId, "gemini-4-neon-low");
        Assert.Equal("gemini-4-neon-low", Store.UsedModel(ChatId));
    }

    [Theory]
    [InlineData("tier:economy", "medium", "gemini-4-helium-high", true)]
    [InlineData("tier:balanced", "low", "gemini-4-neon-low", false)]
    [InlineData("gemini-carbon", "medium", "gemini-carbon-medium", false)]
    public async Task SideChatRunsWithoutCodexAndReportsTheVariant(string model, string level, string variant, bool fallback)
    {
        await using var tasks = Tasks();
        tasks.ChatApp = "antigravity";
        tasks.ChooseSide(tasks.ChatApp, new(model, level));
        AddChat(NewId, "New", "");
        var sent = await Call(tasks, "send_task", new { project = "side", message = "Look it up" });
        Assert.False(sent.Error, sent.Text);
        var agent = await AgentAsync();
        Assert.Equal(LocalProjects.AntigravityFolder, agent.Called("session/new")?.Str("cwd"));
        Assert.Equal(variant, agent.Called("session/set_model")?.Str("modelId"));
        tasks.ChatApp = "claude";
        Used(NewId, variant);
        agent.Says("m", "Here it is.");
        agent.End();
        var report = AgentReport.Task((await ReportAsync(tasks)).Text)!;
        Assert.Equal(("Antigravity", "", variant), (report.App, report.Project, report.Model));
        Assert.Contains("Here it is.", report.Result);
        Assert.Equal(fallback, report.ModelNote.Length > 0);
    }

    [Theory]
    [InlineData("tier:balanced", "", "gemini-4-neon-high", "gemini-4-neon-high", true, false)]
    [InlineData("tier:flagship", "high", "gemini-carbon-high", "gemini-carbon-high", false, false)]
    [InlineData("gemini-4-neon", "xhigh", "gemini-4-neon-xhigh", "gemini-4-neon-xhigh", false, false)]
    [InlineData("gemini-4-neon", "xhigh", "gemini-4-neon-xhigh", "gemini-4-helium-high", true, true)] // It used another one after all.
    [InlineData("", "", "", "gemini-4-helium-high", true, false)]
    [InlineData("gemini-4-neon", "xhigh", "gemini-4-neon-xhigh", "gemini-4-neon-xhigh", true, false, true)]
    public async Task ItGetsTheChosenModelAndSkyreachChecksWhatItUsed(string model, string effort, string passed, string used, bool newChat, bool told, bool temporary = false)
    {
        await using var tasks = Tasks();
        if (!temporary) tasks.Choose("antigravity", new(model, effort));
        if (newChat) AddChat(NewId, "New", "");
        var sent = await Call(tasks, "send_task", newChat ? new { project = _folder, app = "antigravity", message = "Go", model = temporary ? model : "", effort = temporary ? effort : "" } : (object)new { chat = ChatId, message = "Go" });
        Assert.False(sent.Error, sent.Text);
        var agent = await AgentAsync();
        Assert.Equal(passed, agent.Called("session/set_model")?.Str("modelId") ?? "");
        Used(newChat ? NewId : ChatId, used);
        agent.Says("m", "Done.");
        agent.End();
        Assert.Equal(told, (await ReportAsync(tasks)).Text.Contains("\"model_note\":"));
    }

    [Theory]
    [InlineData("gemini-9", "high", "gemini-9")]
    [InlineData("gemini-4-neon", "medium", "Gemini Neon")]
    [InlineData("gemini-4-neon", "", "needs a thinking level")]
    [InlineData("", "high", "only together with a model")]
    [InlineData("gemini-helium-tiered", "xhigh", "gemini-helium-tiered")] // Chosen when Skyreach still worked with the app.
    public async Task WhatAntigravityWouldReplaceIsNotSent(string model, string effort, string told)
    {
        await using var tasks = Tasks();
        tasks.Choose("antigravity", new(model, effort));
        Assert.Contains(told, (await Call(tasks, "send_task", new { chat = ChatId, message = "Go" })).Text);
        Assert.Equal(0, Started);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectLookupIsAttachedOnlyToAnOptedInAntigravityParent(bool side)
    {
        await using var tasks = Tasks();
        tasks.ChatApp = "antigravity";
        tasks.Choose("antigravity", new("tier:balanced", "low"));
        tasks.ChooseSide("antigravity", new("tier:balanced", "low"));
        tasks.AllowSideChats = true;
        AddChat(NewId, "New", "");
        var sent = await Call(tasks, "send_task", new { project = side ? "side" : _folder, app = "antigravity", message = "Go" });
        Assert.False(sent.Error, sent.Text);
        var agent = await AgentAsync();
        var opened = agent.Called("session/new")!.Value;
        Assert.Equal(!side, opened.Items("mcpServers").Any());
        Assert.Equal(!side, opened.GetRawText().Contains("side_lookup"));
        Used(NewId, "gemini-4-neon-low");
        agent.Says("m", "Complete.");
        agent.End();
        await ReportAsync(tasks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScopedAntigravityTaskUsesOnlyTheSessionGateway(bool side)
    {
        await using var tasks = Tasks();
        tasks.Desktop = new AgentTasksTests.TestDesktop();
        tasks.ChatApp = "antigravity";
        tasks.Choose("antigravity", new("tier:balanced", "low"));
        tasks.ChooseSide("antigravity", new("tier:balanced", "low"));
        AddChat(NewId, "New", "");
        var sent = await Call(tasks, AgentTools.Send, new { project = side ? "side" : _folder, app = "antigravity", message = "Inspect", pc = new { window = "42" } });
        Assert.False(sent.Error, sent.Text);
        var agent = await AgentAsync();
        var opened = agent.Called("session/new")!.Value;
        Assert.Equal(!side, opened.GetRawText().Contains("side_lookup"));
        var server = Assert.Single(opened.Items("mcpServers"));
        var key = Assert.Single(server.Items("headers")).Str("value")["Bearer ".Length..];
        await TaskAccessTests.VerifyProviderAsync(server.Str("url"), key);
        Used(NewId, "gemini-4-neon-low");
        agent.Says("m", "Complete.");
        agent.End();
        await ReportAsync(tasks);
    }

    [Fact]
    public async Task RefusedSideChatModelKeepsTheSameSessionAndSendsOnlyOnce()
    {
        _setup = agent => agent.Refuses["session/set_model"] = new(-32602, "Unknown model");
        await using var tasks = Tasks();
        tasks.ChatApp = "antigravity";
        AddChat(NewId, "New", "");
        var sent = await Call(tasks, "send_task", new { project = "side", message = "Go" });
        Assert.False(sent.Error, sent.Text);
        var agent = await AgentAsync();
        Assert.Single(agent.Prompts);
        Used(NewId, "gemini-4-neon-high");
        agent.Says("m", "Done.");
        agent.End();
        var report = AgentReport.Task((await ReportAsync(tasks)).Text)!;
        Assert.Equal("gemini-4-neon-high", report.Model);
        Assert.Contains("account", report.ModelNote);
    }

    [Fact]
    public async Task AModelThatItRefusesMeansNoTask()
    {
        _setup = agent => agent.Refuses["session/set_model"] = new(-32602, "Unknown model");
        await using var tasks = Tasks();
        tasks.Choose("antigravity", new("tier:flagship"));
        Assert.Contains("Unknown model", await FailureAsync(tasks, await Call(tasks, "send_task", new { chat = ChatId, message = "Go" })));
        Assert.Empty(_agents[0].Prompts);
        Assert.True(_agents[0].Disposed);
    }

    private AntigravityStore Store => AntigravityStore.OfCli(_gemini);
    private AgentTasks Tasks(TimeProvider? clock = null) => new(_ => Task.FromResult<ICodexAppServer>(new NoCodex()), _state, clock ?? new AfternoonClock(),
        new AntigravityTasks(Store, AntigravityStore.OfApp(_gemini), (folder, _) =>
        {
            var agent = new Agent(folder);
            _setup(agent);
            lock (_agents) _agents.Add(agent);
            return Task.FromResult<IAcp>(agent);
        }, () => _installed ? "agy.exe" : null, _ => _open) { ReadModels = _ => Task.FromResult(AgentModels.Antigravity(Listed)) });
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
    public async Task FindsAndReadsConversationsButNotThoseOfSubagentsOrArchivedOnes()
    {
        await using var tasks = Tasks();
        var found = JsonSerializer.Deserialize<JsonElement>((await Call(tasks, "find_chats", new { })).Text);
        var chat = Assert.Single(found.Items("latest_chats"));
        Assert.Equal((ChatId, "antigravity", "修复钓鱼脚本"), (chat.Str("id"), chat.Str("app"), chat.Str("title")));
        Assert.Equal(_folder, chat.Str("project"), ignoreCase: true);
        var read = JsonSerializer.Deserialize<JsonElement>((await Call(tasks, "read_chat", new { chat = ChatId })).Text);
        Assert.Equal(["Fix the script", "Which one?"], read.Items("messages").Select(m => m.Str("text")));
        File.WriteAllText(Path.Combine(_gemini, "antigravity-cli", "annotations", ChatId + ".pbtxt"), "archived:true");
        Assert.Empty(Store.List());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunsTheTaskAndBringsBackItsAnswer(bool newChat)
    {
        await using var tasks = Tasks();
        const string message = "修复 \"it\" 100%\n--now";
        var sent = await Call(tasks, "send_task", newChat ? new { project = _folder, app = "antigravity", message } : (object)new { chat = ChatId, message });
        Assert.Contains("(Antigravity)", sent.Text);
        var agent = await AgentAsync();
        Assert.Equal(_folder, agent.Folder, ignoreCase: true);
        Assert.Equal([message], agent.Prompts);
        Assert.Equal(newChat ? null : ChatId, agent.Called("session/resume")?.Str("sessionId"));
        Assert.Equal(newChat, agent.Called("session/new") != null);
        // Closing Skyreach would end it.
        Assert.True(tasks.OwnsRunningTask);
        agent.Says("1", "I will ", "look.");
        agent.Works();
        agent.Says("2", "All tests ", "pass.");
        agent.Says("3", "Nothing else.");
        Assert.Null(tasks.NextReport()); // Still running.
        agent.End();
        var report = await ReportAsync(tasks);
        Assert.Contains("\"result\": \"All tests pass.\\n\\nNothing else.\"", report.Text);
        Assert.Contains("\"completed\"", report.Text);
        Assert.True(agent.Disposed);
        Assert.False(tasks.OwnsRunningTask);
    }

    [Fact]
    public async Task ABusyChatGetsTheTaskAfterItsTurn()
    {
        Status(ChatId, "RUNNING");
        await using var tasks = Tasks();
        var busy = await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it", when = "now" });
        Assert.True(busy.Error);
        Assert.Contains("\"can_steer\":false", busy.Text); // Only the program that runs the turn could add to it.
        Assert.Contains("starts after that", (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it", when = "queue" })).Text);
        await Task.Delay(150);
        Assert.Equal(0, Started);
        Status(ChatId, "IDLE");
        await AgentAsync();
    }

    [Fact]
    public async Task TwoTasksForOneChatRunOneAfterTheOther()
    {
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { chat = ChatId, message = "One" });
        var first = await AgentAsync();
        first.Says("1", "First.");
        Assert.False((await Call(tasks, "send_task", new { chat = ChatId, message = "Two", when = "queue" })).Error);
        await Task.Delay(150);
        Assert.Equal(1, Started);
        first.End();
        Assert.Equal(["Two"], (await AgentAsync(2)).Prompts);
        Assert.True(first.Disposed);
    }

    [Fact]
    public async Task AStepLeftMarkedAsRunningDoesNotKeepAnAnsweredTurnOpen()
    {
        Asks(4, "Start the server");
        Step(ChatId, 5, 132, 2, []);
        Says(6, "The server runs.");
        await using var tasks = Tasks();
        var answer = await Read(tasks);
        Assert.Equal((false, "completed", "The server runs."), (answer.Bool("following"), answer.Str("state"), answer.Str("result")));
        // An approval that is open still counts.
        Step(ChatId, 5, 132, 9, []);
        Status(ChatId, "RUNNING");
        Assert.Equal(AntigravityTasks.Waits, (await Read(tasks, follow: false)).Prop("latest_turn").Str("needs_user"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunningTaskTakesAMessage(bool usage)
    {
        _setup = agent => agent.TellsUsage = usage;
        await using var tasks = Tasks();
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" })).Text.Split(' ')[1];
        var agent = await AgentAsync();
        agent.Says("1", "Fixing the button.");
        var steered = await Call(tasks, "steer_task", new { id, message = "Keep the button" });
        Assert.False(steered.Error, steered.Text);
        Assert.Contains("\"message_delivery\":\"active\"", steered.Text);
        Assert.Equal(["Fix it", "Keep the button"], agent.Prompts);
        Assert.Null(tasks.NextReport()); // The first request has its answer, but the turn goes on.
        agent.Works();
        agent.Says("2", "Kept it.");
        agent.End();
        Assert.Contains("\"result\": \"Kept it.\"", (await ReportAsync(tasks)).Text);
        Assert.True((await Call(tasks, "steer_task", new { id, message = "Too late" })).Error);
        Assert.Equal(1, Started);
    }

    [Theory]
    [InlineData("nothing", true, "failed")]
    [InlineData("nothing", false, "failed")]
    [InlineData("error", true, "failed")]
    [InlineData("answer", true, "completed")] // A model wrote about such an error.
    public async Task AUsedUpLimitIsNoResult(string saved, bool usage, string state)
    {
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" });
        var agent = await AgentAsync();
        const string limit = "RESOURCE_EXHAUSTED (code 429): Your quota resets at 3pm.";
        agent.Says("1", $"\n⚠ {limit}\n");
        if (saved != "nothing") Asks(4, "Fix it");
        if (saved == "answer") Says(5, $"⚠ {limit}");
        if (saved == "error") Step(ChatId, 5, 17, 3, Failure(limit));
        if (usage) agent.End();
        else agent.End(usage: null!);
        var report = AgentReport.Task((await ReportAsync(tasks)).Text)!;
        Assert.Equal((state, "Antigravity"), (report.State, report.App));
        Assert.Equal(state == "completed" ? "" : limit, report.Problem);
        Assert.Equal(state == "completed", report.Result.Contains("quota"));
    }

    /// <summary>The error of a step as version 1.6.4 keeps it.</summary>
    private static byte[] Failure(string reason, string details = "") => Field(24, Field(3, [.. Field(1, reason), .. Field(10, details)]));

    /// <summary>What happened on 2026-12-25: after much work, and so with tokens, a quota ran out. Antigravity ended the request as it does after an answer, with only a warning as its last text.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // It says nothing in the stream, only in the conversation.
    public async Task AQuotaThatRunsOutDuringTheWorkIsAFailureEverywhere(bool warns)
    {
        await using var tasks = Tasks();
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" })).Text.Split(' ')[1];
        var agent = await AgentAsync();
        agent.Says("1", "I look at the detector.");
        agent.Works();
        Asks(4, "Fix it");
        Says(5, "I look at the detector.");
        Step(ChatId, 6, 132, 3, []);
        Step(ChatId, 7, 17, 3, Failure("Individual quota reached. Resets in 41m41s.", "{\"quotaResetTimeStamp\":\"2099-12-25T16:16:41Z\"}"));
        if (warns) agent.Says("2", "⚠ Individual quota reached. Resets in 41m41s.");
        agent.End();
        var report = AgentReport.Task((await ReportAsync(tasks)).Text)!;
        const string reason = "Individual quota reached. Resets at 2099-12-25T16:16:41Z.";
        Assert.Equal(("failed", reason, "I look at the detector."), (report.State, report.Problem, report.Result));
        Assert.True(report.HasFailed);
        var shown = tasks.Snapshot().Single(t => t.Id == id);
        Assert.Equal((AgentTaskStage.Failed, reason), (shown.Stage, shown.Problem));
        Assert.Contains("\"state\":\"failed\"", (await Call(tasks, "task_status", new { })).Text);
        var turn = (await Read(tasks, follow: false)).Prop("latest_turn");
        Assert.Equal(("failed", reason), (turn.Str("state"), turn.Str("problem")));
        Assert.Equal(new DateTime(2099, 12, 25, 16, 16, 41, DateTimeKind.Utc), LimitReset.TryParseResetTime(reason, DateTimeOffset.UtcNow));
    }

    /// <summary>The program ends the request normally, but the last thing in the chat is a tool.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkWithoutAFinalAnswerIsNotCalledDone(bool wrote)
    {
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" });
        var agent = await AgentAsync();
        Asks(4, "Fix it");
        if (wrote)
        {
            agent.Says("1", "Now I run the tests.");
            Says(5, "Now I run the tests.");
        }
        agent.Works();
        Step(ChatId, 6, 132, 3, []);
        var follow = await Call(tasks, "send_task", new { project = _folder, app = "antigravity", message = "Release it", after = tasks.Snapshot().Single().Id });
        Assert.False(follow.Error, follow.Text);
        agent.End();
        var text = (await ReportAsync(tasks)).Text;
        var report = AgentReport.Task(text)!;
        Assert.Equal((AgentTasks.Unverified, AgentTasks.NoAnswer, wrote ? "Now I run the tests." : ""), (report.State, report.Problem, report.Result));
        Assert.Equal((false, false, true), (report.IsDone, report.HasFailed, report.IsUnverified));
        Assert.Contains("The state is unverified", text);
        Assert.Contains($"continues \"{report.Id}\"", text);
        Assert.Contains(tasks.Snapshot(), t => t.Id == report.Id && t.Stage == AgentTaskStage.Unverified);
        Assert.Equal(AgentTasks.Unverified, (await Read(tasks, follow: false)).Prop("latest_turn").Str("state"));
        // Nothing builds on work that may be missing.
        Assert.Equal(1, Started);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMessageThatAnErrorLeftBehindIsStillAnswered(bool recovers)
    {
        await using var tasks = Tasks();
        // An error of an earlier turn means nothing.
        Step(ChatId, 4, 17, 3, []);
        Assert.Equal(4, Store.Failed(ChatId));
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" })).Text.Split(' ')[1];
        var agent = await AgentAsync();
        agent.Works();
        Assert.False((await Call(tasks, "steer_task", new { id, message = "Keep the button" })).Error);
        await Task.Delay(150);
        Assert.Equal(["Fix it", "Keep the button"], agent.Prompts);
        Asks(5, "Fix it");
        Assert.Null(Store.Failed(ChatId));
        agent.Says("1", "\n⚠ Agent execution terminated due to error.\n");
        Step(ChatId, 6, 17, 3, []);
        await Until(() => agent.Prompts.Count == 3);
        Assert.Equal(AntigravityQueue.Wake, agent.Prompts[2]);
        if (recovers)
        {
            agent.Says("2", "Kept it.");
            agent.End();
            Assert.Contains("\"result\": \"Kept it.\"", (await ReportAsync(tasks)).Text);
        }
        else
        {
            Step(ChatId, 7, 17, 3, []);
            Assert.Contains(AntigravityBackend.Failed, (await ReportAsync(tasks)).Text);
        }
        Assert.Equal(3, agent.Prompts.Count);
        Asks(8, AntigravityQueue.Wake);
        Assert.DoesNotContain(Store.History(ChatId), m => m.Text.Contains(AntigravityQueue.RetryNote));
    }

    [Fact]
    public async Task AMessageWithoutAReceiptIsNotCalledDeliveredAndNotSentTwice()
    {
        _setup = agent => agent.Silent = true;
        await using var tasks = Tasks();
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" })).Text.Split(' ')[1];
        var agent = await AgentAsync();
        agent.Says("1", "On it.");
        Assert.DoesNotContain("\"message_delivery\":\"active\"", (await Call(tasks, "steer_task", new { id, message = "Keep the button" })).Text);
        await Call(tasks, "steer_task", new { id, message = "Keep the button" });
        Assert.Equal(["Fix it", "Keep the button"], agent.Prompts);
    }

    [Fact]
    public async Task StoppingEndsTheTurnAndItsProcess()
    {
        await using var tasks = Tasks();
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" })).Text.Split(' ')[1];
        var agent = await AgentAsync();
        agent.Says("1", "On it.");
        Assert.Contains("Stopped it.", (await Call(tasks, "stop_task", new { id })).Text);
        lock (_agents) Assert.True(_agents[^1].EndedAll);
        Assert.Null(tasks.NextReport());
        Assert.Equal(ChatId, agent.Called("session/cancel")!.Value.Str("sessionId"));
        Assert.True(agent.Disposed);
    }

    [Theory]
    [InlineData(true)]  // The turn had ended by itself.
    [InlineData(false)]
    public async Task AfterARestartTheSavedAnswerCountsAndNothingIsSentAgain(bool answered)
    {
        await using (var before = Tasks())
        {
            await Call(before, "send_task", new { chat = ChatId, message = "Fix it" });
            (await AgentAsync()).Says("1", "On it.");
            await Task.Delay(100);
        }
        Assert.True(_agents[0].Disposed);
        Asks(4, "Fix it");
        if (answered) Says(5, "Fixed meanwhile");
        else Step(ChatId, 5, 132, 6, []);
        await using var after = Tasks();
        after.Start();
        var report = await ReportAsync(after);
        Assert.Contains(answered ? "Fixed meanwhile" : AgentTasks.ClosedEarly, report.Text);
        Assert.Contains("\"task\": \"Fix it\"", report.Text);
        Assert.Equal(1, Started);
    }

    private const string Quota = "Individual quota reached. Resets in 41m41s.";
    private static string ResetsAt(DateTimeOffset time) => $"{{\"quotaResetTimeStamp\":\"{time.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}\"}}";
    private static string IdOf(ToolResult sent) => sent.Text.Split(' ')[1];

    /// <summary>A quota ends the work, Skyreach is closed before it sees that, and later started several times.</summary>
    [Fact]
    public async Task WorkThatAQuotaCutOffGoesOnOnceAfterRestarts()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 25, 15, 35, 0, TimeSpan.Zero));
        string first;
        await using (var tasks = Tasks(clock))
        {
            first = IdOf(await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it", summary = "修复检测" }));
            var agent = await AgentAsync();
            Asks(4, "Fix it");
            agent.Says("1", "I look at the detector.");
            agent.Works();
            Says(5, "I look at the detector.");
            Step(ChatId, 6, 132, 3, []);
        }
        Step(ChatId, 7, 17, 3, Failure(Quota, ResetsAt(clock.Now.AddMinutes(41))));
        for (var start = 0; start < 2; start++)
        {
            await using var tasks = Tasks(clock);
            tasks.Start();
            await Until(() => tasks.Snapshot().SingleOrDefault()?.Stage == AgentTaskStage.WaitsForReset);
            var waits = tasks.Snapshot().Single();
            // Counted from when it happened, not from when it was read.
            Assert.Equal((first, new DateTime(2026, 12, 25, 16, 18, 0, DateTimeKind.Utc)), (waits.Id, waits.ResumeAt));
            Assert.Contains("I look at the detector.", tasks.Read(first)!.Text);
            clock.Now += TimeSpan.FromMinutes(5);
            tasks.CheckResumes();
        }
        Assert.Equal(1, Started);

        clock.Now += TimeSpan.FromHours(1);
        string second;
        await using (var tasks = Tasks(clock))
        {
            tasks.Start();
            clock.Now += TimeSpan.FromSeconds(16);
            for (var i = 0; i < 3; i++) tasks.CheckResumes();
            var agent = await AgentAsync(2);
            Assert.Equal([AgentTasks.ResumePrompt], agent.Prompts);
            agent.Says("1", "Going on.");
            await Until(() => tasks.Snapshot().Single().Stage == AgentTaskStage.Working);
            second = tasks.Snapshot().Single().Id;
            Assert.Equal([first], tasks.Snapshot().Single().Continues);
            Asks(8, AgentTasks.ResumePrompt);
        }
        // Closed again, and this time it had been done.
        Says(9, "The detector is fixed.");
        await using (var tasks = Tasks(clock))
        {
            tasks.Start();
            var report = AgentReport.Task((await ReportAsync(tasks)).Text)!;
            Assert.Equal((second, "completed", "The detector is fixed."), (report.Id, report.State, report.Result));
            var shown = tasks.Snapshot().Single();
            Assert.Equal(("修复检测", AgentTaskStage.Completed), (shown.Summary, shown.Stage));
            Assert.Equal([first], shown.Continues);
            tasks.CheckResumes();
        }
        Assert.Equal(2, Started);
    }

    /// <summary>The limit lasts too long to wait for, so the user decides after a restart, and here for a new chat.</summary>
    [Fact]
    public async Task InterruptedWorkGoesOnInANewChatAsOneEntryAfterARestart()
    {
        string first, second;
        await using (var tasks = Tasks())
        {
            first = IdOf(await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it", summary = "修复检测" }));
            var agent = await AgentAsync();
            Asks(4, "Fix it");
            agent.Says("1", "I look at the detector.");
            agent.Works();
            Says(5, "I look at the detector.");
            Step(ChatId, 6, 17, 3, Failure(Quota, ResetsAt(DateTimeOffset.UtcNow.AddDays(3))));
            agent.End();
            var report = await ReportAsync(tasks);
            Assert.Equal("failed", AgentReport.Task(report.Text)!.State);
            tasks.Reported(report.Id);
        }
        await using (var tasks = Tasks())
        {
            tasks.Start();
            Assert.False(tasks.HasOpenTasks);
            Assert.Equal(first, JsonSerializer.Deserialize<JsonElement>((await Call(tasks, "task_status", new { })).Text).Items("need_decision").Single().Str("id"));
            var known = JsonSerializer.Deserialize<JsonElement>((await Call(tasks, "task_status", new { id = first })).Text).Items("tasks").Single();
            Assert.Equal((first, "failed", ChatId, "I look at the detector."), (known.Str("id"), known.Str("state"), known.Str("chat_id"), known.Str("last_progress")));
            Assert.Contains("Individual quota reached", known.Str("problem"));
            var sent = await Call(tasks, "send_task", new { project = _folder, app = "antigravity", message = "Go on", summary = "继续", when = "now", continues = first });
            Assert.False(sent.Error, sent.Text);
            second = IdOf(sent);
            var agent = await AgentAsync(2);
            Assert.NotNull(agent.Called("session/new"));
            // The new chat gets to know what happened in the old one.
            Assert.Contains("I look at the detector.", agent.Called("session/prompt")!.Value.Items("prompt").Single().Str("text"));
            AddChat(NewId, "New", "");
            Step(NewId, 0, 14, 3, Field(19, Field(2, "Go on")));
            agent.Says("1", "Half of it.");
            Step(NewId, 1, 15, 3, Field(20, Field(1, "Half of it.")));
            Step(NewId, 2, 132, 3, []);
            await Until(() => tasks.Snapshot().Single().Stage == AgentTaskStage.Working);
            Assert.Equal((second, "修复检测", NewId), (tasks.Snapshot().Single().Id, tasks.Snapshot().Single().Summary, tasks.Snapshot().Single().ChatId));
        }
        await using (var tasks = Tasks())
        {
            tasks.Start();
            var report = await ReportAsync(tasks);
            Assert.Contains(AgentTasks.ClosedEarly, report.Text);
            tasks.Reported(report.Id);
            var status = (await Call(tasks, "task_status", new { id = second })).Text;
            Assert.Contains($"\"earlier_chat_id\":\"{ChatId}\"", status);
            // The agent still names the first task and its chat. The work is in the new one.
            var third = IdOf(await Call(tasks, "send_task", new { chat = ChatId, message = "Finish it", summary = "完成", continues = first }));
            var agent = await AgentAsync(3);
            Assert.Equal(NewId, agent.Called("session/resume")?.Str("sessionId"));
            var shown = tasks.Snapshot().Single();
            Assert.Equal((third, "修复检测"), (shown.Id, shown.Summary));
            Assert.Equal([first, second], shown.Continues.Reverse());
            agent.Says("1", "Fixed.");
            agent.End();
            Assert.Equal("completed", AgentReport.Task((await ReportAsync(tasks)).Text)!.State);
            Assert.Single(tasks.Snapshot());
        }
        Assert.Equal(3, Started);
    }

    /// <summary>Its program ends before any sign of the message. Whether that arrived shows only in the chat.</summary>
    [Theory]
    [InlineData("nothing", false)]
    [InlineData("nothing", true)]
    [InlineData("answered", false)]
    [InlineData("answered", true)]
    [InlineData("working", true)]
    [InlineData("failed", true)]
    public async Task WhatMayHaveArrivedIsLookedForBeforeAnythingIsSentAgain(string there, bool continues)
    {
        string first;
        await using (var tasks = Tasks())
        {
            first = IdOf(await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it", summary = "修复检测" }));
            (await AgentAsync()).Crash();
            var report = await ReportAsync(tasks);
            tasks.Reported(report.Id);
            Assert.Equal(AgentTaskStage.Unconfirmed, tasks.Snapshot().Single().Stage);
        }
        if (there != "nothing") Asks(4, "Fix it");
        if (there == "answered") Says(5, "Fixed.");
        if (there == "working") Status(ChatId, "RUNNING");
        if (there == "failed") Step(ChatId, 5, 17, 3, Failure("It broke."));
        await using var after = Tasks();
        after.Start();
        var again = await Call(after, "send_task", continues ? new { chat = ChatId, message = "Fix it", summary = "修复检测", when = "now", continues = first } : (object)new { chat = ChatId, message = "Fix it", when = "now" });
        var sends = there is "nothing" or "failed";
        Assert.Equal(!sends, again.Error);
        if (!sends) Assert.Contains(there == "answered" ? "has answered it" : "works on it now", again.Text);
        else await AgentAsync(2);
        await Task.Delay(100);
        Assert.Equal(sends ? 2 : 1, Started);
        Assert.Equal(sends ? 1 : 0, after.Snapshot().Count);
        // The same call once more changes nothing. Only what has its answer can be asked for again.
        if (there == "answered") return;
        await Call(after, "send_task", new { chat = ChatId, message = "Fix it", when = "now" });
        Assert.Equal(sends ? 2 : 1, Started);
    }

    [Fact]
    public async Task AMessageThatNeverLeftCanBeSentAgainAfterARestart()
    {
        await using (var tasks = Tasks())
        {
            await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" });
            await AgentAsync();
            Assert.Contains("Fix it", File.ReadAllText(Path.Combine(_state, "agent-tasks.json")));
        }
        await using var after = Tasks();
        after.Start();
        Assert.Contains(AgentTasks.ClosedFirst, (await ReportAsync(after)).Text);
        var missed = after.Snapshot().Single();
        Assert.True(missed.CanRetry);
        Assert.True(await after.RetryAsync(missed.Id));
        Assert.Equal(["Fix it"], (await AgentAsync(2)).Prompts);
        Assert.Single(after.Snapshot());
        Assert.Equal(2, Started);
    }

    [Fact]
    public async Task ReportsWhatWentWrong()
    {
        await using var tasks = Tasks();
        // It ends before any sign of the message, so nobody knows.
        await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" });
        (await AgentAsync()).Crash();
        var report = await ReportAsync(tasks);
        Assert.Contains(AntigravityTasks.Unsure, report.Text);
        tasks.Reported(report.Id);

        await Call(tasks, "send_task", new { chat = ChatId, message = "Again" });
        var second = await AgentAsync(2);
        second.Says("1", "Halfway");
        second.Crash();
        report = await ReportAsync(tasks);
        Assert.Contains(AntigravityCli.Ended, report.Text);
        Assert.Contains("Halfway", report.Text);
        tasks.Reported(report.Id);

        // A rule of the user still asks. The result says so.
        await Call(tasks, "send_task", new { chat = ChatId, message = "Once more" });
        var third = await AgentAsync(3);
        third.Denies("execute");
        third.Says("1", "I could not run it.");
        third.End();
        report = await ReportAsync(tasks);
        Assert.Contains("did not run 1 action(s)", report.Text);
        Assert.Contains("I could not run it.", report.Text);
    }

    [Fact]
    public async Task TheInstallationIsATopicOnlyWhenAntigravityWasChosen()
    {
        _installed = false;
        await using var tasks = Tasks();
        // The project's latest chat is one of Antigravity.
        var sent = await Call(tasks, "send_task", new { project = _folder, message = "Go" });
        Assert.DoesNotContain("agy", sent.Text);
        if (!sent.Error) tasks.Reported((await ReportAsync(tasks)).Id);
        var chosen = await Call(tasks, "send_task", new { project = _folder, app = "antigravity", message = "Go" });
        Assert.Contains(AntigravityCli.Missing, await FailureAsync(tasks, chosen));
        Assert.Contains(AntigravityCli.Missing, await FailureAsync(tasks, await Call(tasks, "send_task", new { chat = ChatId, message = "Go" })));
        Assert.Equal(0, Started);
    }

    [Fact]
    public async Task AChatOfTheAppCanBeReadButNotContinued()
    {
        AddAppChat();
        await using var tasks = Tasks();
        var chats = JsonSerializer.Deserialize<JsonElement>((await Call(tasks, "find_chats", new { })).Text).Items("latest_chats").ToList();
        Assert.Equal((2, true, false), (chats.Count, chats.Single(c => c.Str("id") == AppChat).Bool("read_only"), chats.Single(c => c.Str("id") == ChatId).Bool("read_only")));
        var read = JsonSerializer.Deserialize<JsonElement>((await Call(tasks, "read_chat", new { chat = AppChat })).Text);
        Assert.Equal(["Old question", "Old answer"], read.Items("messages").Select(m => m.Str("text")));
        var sent = await Call(tasks, "send_task", new { chat = AppChat, message = "Go on" });
        Assert.Equal((true, true), (sent.Error, sent.Text.Contains(AntigravityTasks.OfApp)));
        Assert.Equal(0, Started);
    }

    [Theory]
    [InlineData("""{"options":[{"optionId":"a","kind":"allow_once"},{"optionId":"r","kind":"reject_once"}]}""", """{"outcome":{"outcome":"selected","optionId":"r"}}""")]
    [InlineData("""{"options":[{"optionId":"a","kind":"allow_always"}]}""", """{"outcome":{"outcome":"cancelled"}}""")]
    public void NothingIsApprovedInTheUsersPlace(string request, string answer) =>
        Assert.Equal(answer, JsonSerializer.Serialize(AntigravityCli.Rejection(JsonSerializer.Deserialize<JsonElement>(request))));

    [Fact]
    public void OnlyItsOwnProcessWorksWithoutApprovals()
    {
        Assert.Equal(["acp", "--dangerously-skip-permissions"], AntigravityCli.Command(@"C:\x\agy.exe", _folder).ArgumentList);
        Assert.Null(AntigravityCli.Find("relative;" + _folder, _folder));
        var bin = Directory.CreateDirectory(Path.Combine(_folder, "agy", "bin")).FullName;
        File.WriteAllText(Path.Combine(bin, "agy.exe"), "");
        Assert.Equal(Path.Combine(bin, "agy.exe"), AntigravityCli.Find("", _folder));
    }

    /// <summary>Earlier versions of Skyreach turned on a sidecar in the app.</summary>
    [Fact]
    public void TheOldSidecarIsTurnedOffAndTheUsersSettingsStay()
    {
        var file = Path.Combine(_config, "config.json");
        var original = File.ReadAllText(file);
        AntigravityTasks.TurnOffSidecar(_gemini);
        Assert.Equal(original, File.ReadAllText(file));
        File.WriteAllText(file, original.Replace("\"sidecars\":{", "\"sidecars\":{\"skyreach\":{\"enabled\":true},\"other\":{\"enabled\":true},"));
        AntigravityTasks.TurnOffSidecar(_gemini);
        var settings = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file));
        var sidecars = settings.Prop("sidecars");
        Assert.Equal((false, true, false), (sidecars.Prop("skyreach").Bool("enabled"), sidecars.Prop("other").Bool("enabled"), sidecars.Prop("theirs").Bool("enabled")));
        Assert.Equal("“中文”", settings.Prop("userSettings").Str("name"));
        Assert.True(settings.Prop("plugins").Prop("swarm").Bool("enabled"));
        File.WriteAllText(file, "no json");
        AntigravityTasks.TurnOffSidecar(_gemini);
        Assert.Equal("no json", File.ReadAllText(file));
    }

    // Following a turn that Skyreach did not start

    private static async Task<JsonElement> Read(AgentTasks tasks, bool follow = true)
    {
        var result = await Call(tasks, "read_chat", new { chat = ChatId, follow });
        Assert.False(result.Error, result.Text);
        return JsonSerializer.Deserialize<JsonElement>(result.Text);
    }
    private void Asks(int index, string text) => Step(ChatId, index, 14, 3, Field(19, Field(2, text)));
    private void Says(int index, string text) => Step(ChatId, index, 15, 3, Field(20, Field(1, text)));

    [Fact]
    public async Task AStoredFailureWhileStillRunningAlertsWithoutForwardingItsDetails()
    {
        Asks(4, "Run the tests");
        Step(ChatId, 5, 132, 2, []);
        Status(ChatId, "RUNNING");
        await using var tasks = Tasks();
        await Read(tasks);
        Step(ChatId, 5, 132, 3, []);
        Step(ChatId, 6, 17, 3, Failure("Internal diagnostics"));
        var alert = await ReportAsync(tasks);
        Assert.True(AgentReport.Task(alert.Text) is { IsPrompt: true });
        Assert.DoesNotContain("Internal diagnostics", alert.Text + alert.News);
        tasks.Reported(alert.Id);
        Status(ChatId, "IDLE");
        Assert.True(AgentReport.Task((await ReportAsync(tasks)).Text)!.HasFailed);
    }

    [Fact]
    public async Task AntigravityPushesAWaitingStepAndAFinalRequestBeforeIdle()
    {
        Asks(4, "Run the tests");
        Step(ChatId, 5, 132, 2, []);
        Status(ChatId, "RUNNING");
        await using var tasks = Tasks();
        await Read(tasks);
        Step(ChatId, 5, 132, 9, []);
        var permission = await ReportAsync(tasks);
        Assert.True(AgentReport.Task(permission.Text) is { App: "Antigravity", IsPrompt: true });
        tasks.Reported(permission.Id);
        Step(ChatId, 6, 132, 9, []);
        Step(ChatId, 5, 132, 3, []);
        var another = await ReportAsync(tasks);
        Assert.NotEqual(permission.Id, another.Id);
        tasks.Reported(another.Id);
        Step(ChatId, 6, 132, 3, []);
        Says(7, "Ready.\nSKYREACH: attention | Connect the device.");
        var prompt = await ReportAsync(tasks);
        Assert.Equal("Connect the device.", prompt.Say);
        tasks.Reported(prompt.Id);
        Assert.Null(tasks.NextReport());
        Says(8, "Passed.");
        Status(ChatId, "IDLE");
        Assert.Contains("Passed.", (await ReportAsync(tasks)).Text);
    }

    [Fact]
    public async Task FollowsTheRunningTurnWithWhatTheUserAddsToIt()
    {
        Asks(4, "Run the tests");
        Step(ChatId, 5, 132, 9, []);
        Status(ChatId, "RUNNING");
        await using var tasks = Tasks();
        Assert.Equal(AntigravityTasks.Waits, (await Read(tasks, follow: false)).Prop("latest_turn").Str("needs_user"));
        var first = await Read(tasks);
        Assert.Equal((true, "Run the tests", AntigravityTasks.Waits), (first.Bool("following"), first.Str("task"), first.Str("needs_user")));
        Step(ChatId, 5, 132, 2, []);
        // Typed while it works, so it belongs to the same turn.
        Asks(6, "Also the slow ones");
        Assert.Equal(first.Str("id"), (await Read(tasks)).Str("id"));
        Step(ChatId, 5, 132, 3, []);
        Says(7, "12 passed.");
        await Task.Delay(100);
        Assert.Null(tasks.NextReport()); // Still running.
        // The next turn starts before Skyreach looks.
        Asks(8, "Now deploy");
        var report = await ReportAsync(tasks);
        Assert.Contains("\"result\": \"12 passed.\"", report.Text);
        tasks.Reported(report.Id);
        var next = await Read(tasks);
        Assert.Equal((false, "Now deploy"), (next.Bool("already_tracked"), next.Str("task")));
        Assert.Contains("goes on", (await Call(tasks, "stop_task", new { id = next.Str("id") })).Text);
        Assert.Equal(0, Started); // Nothing was ever sent.
    }

    [Fact]
    public async Task DetailsShowTheProgressOfItsOwnAndOfFollowedTurns()
    {
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { chat = ChatId, message = "Go" });
        var agent = await AgentAsync();
        var id = tasks.Snapshot().Single().Id;
        agent.Says("m1", "Looking ", "at it.");
        agent.Works();
        agent.Says("m2", "Done.");
        var content = tasks.Read(id)!;
        Assert.Equal(("run_command", true), (content.Steps.Single().Text, content.Steps.Single().Runs));
        Assert.Equal(new AgentTaskContent("Go", "Looking at it.\n\nDone.", false, false) { Folder = _folder, Steps = content.Steps }, content);
        agent.End();
        tasks.Reported((await ReportAsync(tasks)).Id);
        Assert.Equal(new AgentTaskContent("Go", "Done.", true, true) { Folder = _folder }, tasks.Read(id));

        Asks(4, "Run the tests");
        Says(5, "Starting.");
        Step(ChatId, 6, 132, 2, []);
        Says(7, "Halfway.");
        Step(ChatId, 8, 132, 2, []);
        Status(ChatId, "RUNNING");
        id = (await Read(tasks)).Str("id");
        await Until(() => tasks.Read(id) is { Ended: false, Text: "Starting.\n\nHalfway." });
    }

    [Theory]
    [InlineData(3, "completed", "Done")]
    [InlineData(6, "stopped", "Done")]
    [InlineData(12, "stopped", "Done")]
    public async Task AnEndedTurnIsAnsweredAtOnce(int lastState, string state, string text)
    {
        Asks(4, "Run the tests");
        Says(5, text);
        if (lastState != 3) Step(ChatId, 6, 132, lastState, []);
        await using var tasks = Tasks();
        var answer = await Read(tasks);
        Assert.Equal((false, state, text), (answer.Bool("following"), answer.Str("state"), answer.Str("result")));
        Assert.Null(tasks.NextReport());
    }

    [Fact]
    public async Task AFollowedTurnIsFoundAgainAfterARestart()
    {
        Asks(4, "Run the tests");
        Status(ChatId, "RUNNING");
        await using (var before = Tasks()) Assert.True((await Read(before)).Bool("following"));
        Says(5, "12 passed.");
        Status(ChatId, "IDLE");
        await using var after = Tasks();
        after.Start();
        var report = await ReportAsync(after);
        Assert.Contains("12 passed.", report.Text);
        Assert.Contains("\"task\": \"Run the tests\"", report.Text);
    }
}

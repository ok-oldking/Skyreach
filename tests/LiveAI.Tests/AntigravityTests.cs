using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using LiveAI.Core.Chat;
using LiveAI.Core.Chat.Antigravity;

namespace LiveAI.Tests;

public sealed class AntigravityTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private const string ChatId = "66666666-6666-4666-8666-666666666666", ChildId = "77777777-7777-4777-8777-777777777777", NewId = "88888888-8888-4888-8888-888888888888";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("liveai agy %20 ");
    private readonly string _folder, _state, _gemini, _config, _summaries;
    private readonly List<JsonElement> _jobs = [];
    private readonly CancellationTokenSource _done = new();
    private bool _open = true;
    /// <summary>Antigravity accepts messages, but they never show up.</summary>
    private volatile bool _loses;

    static AntigravityTests()
    {
        AgentTasks.SettleWait = TimeSpan.FromSeconds(1);
        AntigravityTasks.TakenWithin = TimeSpan.FromMilliseconds(400);
        AntigravityTasks.Poll = TimeSpan.FromMilliseconds(20);
        AntigravityTasks.GoneAfter = TimeSpan.FromMilliseconds(200);
        AntigravityTasks.BackgroundWithin = TimeSpan.FromMilliseconds(600);
        AntigravityBridge.TakenWithin = TimeSpan.FromMilliseconds(800);
        AntigravityBridge.StopsWithin = TimeSpan.Zero;
    }

    public AntigravityTests()
    {
        _folder = _root.CreateSubdirectory("ok wow").FullName;
        _state = _root.CreateSubdirectory("state").FullName;
        _gemini = _root.CreateSubdirectory("gemini").FullName;
        _config = Directory.CreateDirectory(Path.Combine(_gemini, "config")).FullName;
        Directory.CreateDirectory(Path.Combine(_config, "projects"));
        var data = Directory.CreateDirectory(Path.Combine(_gemini, "antigravity")).FullName;
        Directory.CreateDirectory(Path.Combine(data, "conversations"));
        Directory.CreateDirectory(Path.Combine(data, "annotations"));
        _summaries = Path.Combine(data, "conversation_summaries.db");
        Execute(_summaries, """
            create table conversation_summaries (conversation_id text primary key, title text, preview text, workspace_uris text,
            last_modified_time text, status text, not_fully_idle numeric, killed numeric, parent_conversation_id text)
            """);
        AddChat(ChatId, "修复钓鱼脚本", "");
        AddChat(ChildId, "Subagent", ChatId);
        Step(ChatId, 0, 14, 3, Field(19, Field(2, "Fix the script")));
        Step(ChatId, 1, 15, 3, Field(20, Field(1, "Looking")));
        Step(ChatId, 2, 132, 7, Field(5, Field(4, "tool")));
        Step(ChatId, 3, 15, 3, [.. Field(5, "metadata"), .. Field(20, [.. Field(1, "Which one?"), .. Field(8, "Which one?")])]);
        File.WriteAllText(Path.Combine(_config, "projects", "p.json"), JsonSerializer.Serialize(new
        {
            id = "project-1", projectResources = new { resources = new[] { new { gitFolder = new { folderUri = Link(_folder) } } } }
        }));
        File.WriteAllText(Path.Combine(_config, "config.json"), """{"plugins":{"swarm":{"enabled":true}},"sidecars":{"theirs":{"enabled":false}},"userSettings":{"name":"“中文”"}}""");
    }

    public void Dispose()
    {
        _done.Cancel();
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
        sqlite3_busy_timeout(db, 5000); // LiveAI may be reading.
        try { Assert.Equal(0, sqlite3_exec(db, Encoding.UTF8.GetBytes(sql + "\0"), 0, 0, 0)); }
        finally { sqlite3_close(db); }
    }

    private string Conversation(string id) => Path.Combine(_gemini, "antigravity", "conversations", id + ".db");

    private void AddChat(string id, string title, string parent)
    {
        Execute(_summaries, $"insert into conversation_summaries values ('{id}', '{title}', '', '[\"{Link(_folder)}\"]', '{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fffffff}+00:00', 'CASCADE_RUN_STATUS_IDLE', 0, 0, '{parent}')");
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

    /// <summary>Stands in for the sidecar and Antigravity: a message becomes the chat's next step, and the turn starts.</summary>
    private void RunSidecar(string? refuses = null) => _ = Task.Run(async () =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(_config, "sidecars", "liveai", "jobs")).FullName;
        while (!_done.IsCancellationRequested)
        {
            foreach (var file in Directory.GetFiles(folder, "*.job"))
            {
                var job = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file));
                File.Delete(file);
                var args = job.Items("args").Select(a => a.GetString()!).ToList();
                object answer = new { code = 1, output = "", error = refuses };
                if (refuses == null)
                {
                    var starts = args[0] == "new-conversation";
                    var id = starts ? NewId : args[^2];
                    if (starts) AddChat(id, "New", "");
                    Status(id, "RUNNING");
                    int before;
                    lock (_jobs) before = _jobs.Count;
                    if (!_loses) Step(id, 10 + before * 10, 14, 3, Field(19, Field(2, args[^1])));
                    answer = new { code = 0, output = JsonSerializer.Serialize(new { response = new { newConversation = new { conversationId = id } } }), error = "" };
                }
                lock (_jobs) _jobs.Add(job);
                File.WriteAllText(Path.ChangeExtension(file, ".tmp2"), JsonSerializer.Serialize(answer));
                File.Move(Path.ChangeExtension(file, ".tmp2"), Path.ChangeExtension(file, ".answer"));
            }
            await Task.Delay(10);
        }
    });

    private sealed class NoCodex : ICodexAppServer
    {
        public event Action<string, JsonElement>? Notified { add { } remove { } }
        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token) => method == "thread/read"
            ? throw new CodexAppServerException("not found", refused: true) : Task.FromResult(JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() }));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The list of models that Antigravity saves with a turn, and the model that the turn used.</summary>
    private void Catalog(string id, string used, params (string Name, string Id)[] models)
    {
        Execute(Conversation(id), "create table if not exists executor_metadata (idx integer primary key, data blob); create table if not exists gen_metadata (idx integer primary key, data blob)");
        byte[] list = [.. Field(3, "other"), .. models.SelectMany(m => Field(1, Field(5, [.. Field(1, m.Name), .. Field(2, Field(1, m.Id))])))];
        Execute(Conversation(id), $"insert or replace into executor_metadata values (0, x'{Convert.ToHexString(Field(10, Field(1, Field(13, Field(39, Field(10, list))))))}')");
        Execute(Conversation(id), $"insert or replace into gen_metadata values (0, x'{Convert.ToHexString(Field(3, Field(28, used)))}'), (1, x'{Convert.ToHexString(Field(3, "x"))}')");
    }

    private static readonly (string, string)[] Offered =
    [
        ("flash_lite", "gemini-3.5-flash-lite"), ("flash", "gemini-4-hydrogen-tiered-high"), ("pro", "gemini-helium-tiered-xhigh"),
        ("Gemini Neon (High)", "gemini-4-neon-high"), ("Gemini Neon (XHigh)", "gemini-4-neon-xhigh"), ("Gemini Neon (Low)", "gemini-4-neon-low"), ("Orchestrator (Neon)", "gemini-pro-orchestrator-neon")
    ];

    [Fact]
    public async Task ItsOwnListTellsTiersModelsAndLevels()
    {
        Assert.Null(Store.Models());
        await using var tasks = Tasks();
        await Assert.ThrowsAsync<AgentError>(() => tasks.ModelsAsync("antigravity", true, default));
        Catalog(ChatId, "gemini-4-neon-low", Offered);
        // The latest turn can have only the tiers.
        Catalog(ChildId, "gemini-4-neon-low", Offered[..3]);
        File.SetLastWriteTimeUtc(Conversation(ChildId), DateTime.UtcNow.AddMinutes(5));
        var models = await tasks.ModelsAsync("antigravity", true, default);
        Assert.Equal(["Gemini Neon", "Orchestrator (Neon)"], models.Models.Select(m => m.Name));
        Assert.Equal(["low", "high", "xhigh"], models.Models[0].Efforts);
        Assert.Equal(["gemini-helium-tiered-xhigh", "gemini-4-hydrogen-tiered-high", "gemini-3.5-flash-lite"], AgentModels.TierNames.Select(t => models.Tiers[t].Id));
        Assert.Empty(models.AnyEfforts);
        Assert.Equal("gemini-4-neon-low", Store.UsedModel(ChatId));
    }

    [Theory]
    [InlineData("tier:flagship", "", "pro", "gemini-helium-tiered-xhigh", true, false)]
    [InlineData("tier:economy", "", "flash_lite", "gemini-3.5-flash-lite", false, false)]
    [InlineData("gemini-4-neon", "xhigh", "gemini-4-neon-xhigh", "gemini-4-neon-xhigh", false, false)]
    [InlineData("gemini-4-neon", "xhigh", "gemini-4-neon-xhigh", "gemini-4-hydrogen-tiered-high", true, true)] // Its silent fallback.
    [InlineData("", "", "", "gemini-4-hydrogen-tiered-high", true, false)]
    public async Task ItGetsTheChosenModelAndLiveAIChecksWhatItUsed(string model, string effort, string passed, string used, bool newChat, bool told)
    {
        RunSidecar();
        Catalog(ChatId, "gemini-4-neon-low", Offered);
        await using var tasks = Tasks();
        tasks.Choose("antigravity", new(model, effort));
        var sent = await Call(tasks, "send_task", newChat ? new { project = _folder, app = "antigravity", message = "Go" } : (object)new { chat = ChatId, message = "Go" });
        Assert.False(sent.Error, sent.Text);
        await Until(() => Jobs == 1);
        string[] choice = passed.Length > 0 ? ["--model=" + passed] : [];
        Assert.Equal(newChat ? ["new-conversation", .. choice, "--title=Go", "--", "Go"] : ["send-message", "--as-user", .. choice, ChatId, "Go"], _jobs[0].Items("args").Select(a => a.GetString()!));
        var id = newChat ? NewId : ChatId;
        Catalog(id, used, Offered);
        Step(id, 12, 15, 3, Field(20, Field(1, "Done.")));
        Status(id, "IDLE");
        Assert.Equal(told, (await ReportAsync(tasks)).Text.Contains("\"model_note\":"));
    }

    [Theory]
    [InlineData("gemini-9", "high", "gemini-9")]
    [InlineData("gemini-4-neon", "medium", "Gemini Neon")]
    [InlineData("gemini-4-neon", "", "needs a thinking level")]
    [InlineData("", "high", "only together with a model")]
    [InlineData("tier:balanced", "high", "thinking level high")] // Antigravity sets the level of a tier.
    public async Task WhatAntigravityWouldReplaceIsNotSent(string model, string effort, string told)
    {
        RunSidecar();
        Catalog(ChatId, "gemini-4-neon-low", Offered);
        await using var tasks = Tasks();
        tasks.Choose("antigravity", new(model, effort));
        Assert.Contains(told, (await Call(tasks, "send_task", new { chat = ChatId, message = "Go" })).Text);
        Assert.Equal(0, Jobs);
    }

    private AntigravityStore Store => new(_gemini);
    private AgentTasks Tasks() => new(_ => Task.FromResult<ICodexAppServer>(new NoCodex()), _state,
        new AntigravityTasks(Store, new AntigravityBridge(_config), () => _open));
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

    private int Jobs { get { lock (_jobs) return _jobs.Count; } }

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
        File.WriteAllText(Path.Combine(_gemini, "antigravity", "annotations", ChatId + ".pbtxt"), "archived:true");
        Assert.Empty(Store.List());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendsAndBringsBackTheAnswerOfThatTurn(bool newChat)
    {
        RunSidecar();
        await using var tasks = Tasks();
        const string message = "修复 \"it\" 100%\n--now";
        object args = newChat ? new { project = _folder, app = "antigravity", message } : new { chat = ChatId, message };
        var sent = await Call(tasks, "send_task", args);
        Assert.Contains("(Antigravity)", sent.Text);
        await Until(() => Jobs == 1);
        var id = newChat ? NewId : ChatId;
        Assert.Equal(newChat ? "project-1" : "", _jobs[0].Str("project"));
        Assert.Equal(newChat ? ["new-conversation", "--title=修复 \"it\" 100% --now", "--", message] : ["send-message", "--as-user", ChatId, message],
            _jobs[0].Items("args").Select(a => a.GetString()!));
        Step(id, 11, 15, 3, Field(20, Field(1, "On it")));
        await Task.Delay(100);
        Assert.Null(tasks.NextReport()); // Still running.
        Assert.False(tasks.OwnsRunningTask);
        Step(id, 12, 15, 3, Field(20, Field(1, "All tests pass.")));
        // The user goes on in Antigravity before LiveAI looks.
        Step(id, 13, 14, 3, Field(19, Field(2, "Thanks")));
        Step(id, 14, 15, 3, Field(20, Field(1, "You're welcome")));
        Status(id, "IDLE");
        var report = await ReportAsync(tasks);
        Assert.Contains("\"result\": \"All tests pass.\"", report.Text);
        Assert.Contains("\"completed\"", report.Text);
    }

    [Fact]
    public async Task ABusyChatGetsTheTaskAfterItsTurn()
    {
        RunSidecar();
        Status(ChatId, "RUNNING");
        await using var tasks = Tasks();
        var busy = await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it", when = "now" });
        Assert.True(busy.Error);
        Assert.Contains("\"can_steer\":true", busy.Text);
        Assert.Contains("starts after that", (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it", when = "queue" })).Text);
        await Task.Delay(150);
        Assert.Equal(0, Jobs);
        Status(ChatId, "IDLE");
        await Until(() => Jobs == 1);
    }

    [Fact]
    public async Task ACommandLeftInTheBackgroundDoesNotHoldUpATaskThatStartsNow()
    {
        RunSidecar();
        Background(true);
        await using var tasks = Tasks();
        Assert.Contains("\"delivery\":\"active\"", (await Call(tasks, "send_task", new { chat = ChatId, message = "Start the server", when = "now" })).Text);
        Assert.Equal(1, Jobs);
    }

    [Fact]
    public async Task ACommandLeftInTheBackgroundHoldsUpNeitherTheTaskNorItsReport()
    {
        RunSidecar();
        Background(true);
        await using var tasks = Tasks();
        Assert.False((await Call(tasks, "send_task", new { chat = ChatId, message = "Start the server", when = "queue" })).Error);
        Assert.Equal(0, Jobs); // It may still lead to another answer.
        await Until(() => Jobs == 1);
        Step(ChatId, 11, 132, 2, []);
        Says(12, "The server runs.");
        Status(ChatId, "IDLE");
        await Task.Delay(200);
        Assert.Null(tasks.NextReport());
        var report = await ReportAsync(tasks);
        Assert.Contains("The server runs.", report.Text);
        Assert.Contains("still running in the background", report.Text);
        Assert.Contains("\"completed\"", report.Text);
        Assert.Equal(1, Jobs);
    }

    [Fact]
    public async Task AnAnswerThatFollowsBackgroundWorkIsTheOneReported()
    {
        RunSidecar();
        await using var tasks = Tasks();
        await Call(tasks, "send_task", new { chat = ChatId, message = "Run the tests" });
        await Until(() => Jobs == 1);
        Step(ChatId, 11, 132, 2, []);
        Says(12, "I started the tests.");
        Background(true);
        Status(ChatId, "IDLE");
        await Task.Delay(200);
        Status(ChatId, "RUNNING");
        // Longer than the wait, which starts again once the agent stops.
        await Task.Delay(800);
        Assert.Null(tasks.NextReport());
        Step(ChatId, 11, 132, 3, []);
        Says(13, "12 passed.");
        Background(false);
        Status(ChatId, "IDLE");
        var report = await ReportAsync(tasks);
        Assert.Contains("\"result\": \"12 passed.\"", report.Text);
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

    [Fact]
    public async Task ARunningTaskTakesAMessage()
    {
        RunSidecar();
        await using var tasks = Tasks();
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" })).Text.Split(' ')[1];
        await Until(() => Jobs == 1);
        Status(ChatId, "RUNNING");
        var steered = await Call(tasks, "steer_task", new { id, message = "Keep the button" });
        Assert.False(steered.Error, steered.Text);
        Assert.Contains("\"message_delivery\":\"active\"", steered.Text);
        Assert.Equal(["send-message", "--as-user", ChatId, "Keep the button"], _jobs[1].Items("args").Select(a => a.GetString()!));
        Status(ChatId, "IDLE");
        Assert.True((await Call(tasks, "steer_task", new { id, message = "Too late" })).Error);
        Assert.Equal(2, Jobs);
    }

    [Fact]
    public async Task AnAcceptedMessageThatDoesNotShowUpIsNotCalledDelivered()
    {
        RunSidecar();
        await using var tasks = Tasks();
        var id = (await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" })).Text.Split(' ')[1];
        _loses = true;
        var steered = await Call(tasks, "steer_task", new { id, message = "Keep the button" });
        Assert.Contains("\"message_delivery\":\"queued\"", steered.Text);
        Assert.Contains("has not read it yet", steered.Text);
        await Call(tasks, "steer_task", new { id, message = "Keep the button" });
        Assert.Equal(2, Jobs);
    }

    [Fact]
    public async Task ATaskIsFollowedAgainAfterARestart()
    {
        RunSidecar();
        await using (var before = Tasks())
        {
            await Call(before, "send_task", new { chat = ChatId, message = "Fix it" });
            await Until(() => Jobs == 1);
            await Task.Delay(100);
        }
        Step(ChatId, 11, 15, 3, Field(20, Field(1, "Fixed meanwhile")));
        Status(ChatId, "IDLE");
        await using var after = Tasks();
        after.Start();
        var report = await ReportAsync(after);
        Assert.Contains("Fixed meanwhile", report.Text);
        Assert.Contains("\"task\": \"Fix it\"", report.Text);
        Assert.Equal(1, Jobs);
    }

    [Fact]
    public async Task ReportsWhatWentWrong()
    {
        await using var tasks = Tasks();
        // No sidecar runs. The request is taken back, so it cannot be sent later.
        var failure = await FailureAsync(tasks, await Call(tasks, "send_task", new { chat = ChatId, message = "Fix it" }));
        Assert.Contains(AntigravityBridge.NoAnswer, failure);
        Assert.Empty(Directory.GetFiles(Path.Combine(_config, "sidecars", "liveai", "jobs")));
        if (tasks.NextReport() is { } report) tasks.Reported(report.Id);

        RunSidecar();
        await Call(tasks, "send_task", new { chat = ChatId, message = "Again" });
        await Until(() => Jobs == 1);
        var needs = "";
        tasks.NeedsUser += (_, note) => needs = note;
        Step(ChatId, 11, 132, 9, []);
        await Until(() => needs == AntigravityTasks.Waits);
        _open = false;
        Assert.Contains(AntigravityTasks.Closed, (await ReportAsync(tasks)).Text);
        Assert.NotNull(new AntigravityTasks(Store, new AntigravityBridge(_config)).CannotStart(_state));
    }

    [Fact]
    public async Task TheSwitchKeepsTheUsersOtherSettings()
    {
        var file = Path.Combine(_config, "config.json");
        var original = File.ReadAllText(file);
        // One that never turned it on leaves it alone.
        await new AntigravityBridge(_config).SwitchAsync(false);
        Assert.Equal(original, File.ReadAllText(file));
        var bridge = new AntigravityBridge(_config);
        await bridge.SwitchAsync(true);
        var settings = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file));
        Assert.True(settings.Prop("sidecars").Prop("liveai").Bool("enabled"));
        Assert.False(settings.Prop("sidecars").Prop("theirs").Bool("enabled"));
        Assert.Equal("“中文”", settings.Prop("userSettings").Str("name"));
        Assert.True(settings.Prop("plugins").Prop("swarm").Bool("enabled"));
        var sidecar = Path.Combine(_config, "sidecars", "liveai");
        Assert.Contains("agentapi", File.ReadAllText(Path.Combine(sidecar, "bridge.ps1")));
        Assert.Equal("bridge.ps1", JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(sidecar, "sidecar.json"))).Items("args").Last().GetString());
        // Neither does a copy with separate settings that found it on.
        var copy = new AntigravityBridge(_config, owns: false);
        await copy.SwitchAsync(true);
        await copy.SwitchAsync(false);
        Assert.True(JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file)).Prop("sidecars").Prop("liveai").Bool("enabled"));
        await bridge.SwitchAsync(false);
        Assert.False(JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file)).Prop("sidecars").Prop("liveai").Bool("enabled"));
    }

    // Following a turn that LiveAI did not start

    private static async Task<JsonElement> Read(AgentTasks tasks, bool follow = true)
    {
        var result = await Call(tasks, "read_chat", new { chat = ChatId, follow });
        Assert.False(result.Error, result.Text);
        return JsonSerializer.Deserialize<JsonElement>(result.Text);
    }
    private void Asks(int index, string text) => Step(ChatId, index, 14, 3, Field(19, Field(2, text)));
    private void Says(int index, string text) => Step(ChatId, index, 15, 3, Field(20, Field(1, text)));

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
        // The next turn starts before LiveAI looks.
        Asks(8, "Now deploy");
        var report = await ReportAsync(tasks);
        Assert.Contains("\"result\": \"12 passed.\"", report.Text);
        tasks.Reported(report.Id);
        var next = await Read(tasks);
        Assert.Equal((false, "Now deploy"), (next.Bool("already_tracked"), next.Str("task")));
        Assert.Contains("goes on", (await Call(tasks, "stop_task", new { id = next.Str("id") })).Text);
        // Nothing was ever sent.
        Assert.False(Directory.Exists(Path.Combine(_config, "sidecars", "liveai")));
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

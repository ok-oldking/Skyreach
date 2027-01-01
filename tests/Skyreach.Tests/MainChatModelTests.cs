using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;

namespace Skyreach.Tests;

/// <summary>The model that the user chooses for Skyreach's own chat.</summary>
public partial class CodexAppServerTests
{
    /// <summary>A Codex that keeps the model of each chat, and drops the level when a chat is opened with only a model.</summary>
    private sealed class ModelCodex
    {
        public readonly Dictionary<string, (string Model, string Effort)> Chats = new() { ["t1"] = ("gpt-6-luna", "low") };
        public readonly List<(string Chat, string Model, string Effort)> Ran = [];
        public readonly Server Server;
        public string NewestSol = "gpt-6.2-sol";
        public bool NoModels, KeepsItsOwn, OpenInDesktop;
        /// <summary>Holds the reply until the test completes it.</summary>
        public TaskCompletionSource? Hold;
        private readonly HashSet<string> _loaded = [];
        private readonly List<object> _turns = [];
        private int _count;

        public ModelCodex() => Server = new(Handle);

        private static object Model(string id, string name, params string[] efforts) => new
        {
            id, model = id, displayName = name, isDefault = id.EndsWith("astra"), defaultReasoningEffort = "medium", inputModalities = new[] { "text" },
            supportedReasoningEfforts = efforts.Select(e => new { reasoningEffort = e })
        };

        private object? Handle(string method, JsonElement data)
        {
            var id = data.Str("threadId");
            switch (method)
            {
                case "model/list":
                    if (NoModels) throw new CodexAppServerException("Offline", refused: true);
                    return new { data = new[] { Model("gpt-6.3-astra", "GPT-6.3-Astra", "low", "medium", "high", "ultra"), Model(NewestSol, NewestSol.ToUpperInvariant(), "low", "medium", "high"), Model("gpt-6-luna", "GPT-6-Luna", "low", "medium") } };
                case "config/read": return new { config = new { model = "gpt-6.3-astra", model_reasoning_effort = "high" } };
                case "thread/start":
                    var made = $"new{++_count}";
                    Chats[made] = (data.Str("model", "gpt-6.3-astra"), "high");
                    _loaded.Add(made);
                    return new { thread = new { id = made, projectId = data.Str("projectId") } };
                case "thread/read":
                    return new { thread = new { id, name = "Example chat", cwd = Folder, model = Chats[id].Model, reasoningEffort = Chats[id].Effort, turns = _turns.ToArray() } };
                case "thread/resume":
                    if (OpenInDesktop)
                    {
                        // The desktop takes the queued message when it refuses a second writer.
                        // A timer could finish the turn before this path ran on a busy machine.
                        Start();
                        throw new CodexAppServerException("thread has an active writer", refused: true);
                    }
                    if (!KeepsItsOwn && data.Str("model") is { Length: > 0 } resumed) Chats[id] = (resumed, data.Prop("config").Str("model_reasoning_effort", "high"));
                    _loaded.Add(id);
                    // The real one does not wait for thread/queue/start.
                    if (!KeepsItsOwn) Start();
                    return null;
                case "thread/settings/update":
                    if (!KeepsItsOwn) Chats[id] = (data.Str("model", Chats[id].Model), data.Str("effort", Chats[id].Effort));
                    return null;
                case "thread/loaded/list": return new { data = _loaded.ToArray() };
                case "thread/queue/add":
                    var client = data.Str("clientUserMessageId");
                    void Run()
                    {
                        Ran.Add((id, Chats[id].Model, Chats[id].Effort));
                        lock (_turns) _turns.Add(Turn("completed", "Hi", client, "Done"));
                    }
                    _run = Run;
                    // A chat that this server has open starts at once.
                    if (_loaded.Contains(id) && !OpenInDesktop) Start();
                    return Queued(client, data);
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/queue/start":
                    Start();
                    throw new CodexAppServerException("Already started", refused: true);
                default: return null;
            }
        }

        private Action? _run;
        private void Start()
        {
            if (Interlocked.Exchange(ref _run, null) is not { } run) return;
            if (Hold is { } hold) _ = hold.Task.ContinueWith(_ => run());
            else run();
        }

        public (string Model, string Effort) Last => (Ran[^1].Model, Ran[^1].Effort);
        public IEnumerable<JsonElement> Of(params string[] methods) => Server.Calls.Where(c => methods.Contains(c.Method)).Select(c => c.Params);
    }

    /// <summary>"" when the message was answered, otherwise why it was not sent.</summary>
    private static async Task<string> SendAsync(CodexAppServerBackend chat, string session)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Sent(bool ok, string _, string error) { if (!ok) done.TrySetResult(error); }
        void Finished(bool ok, string error) => done.TrySetResult(ok ? "" : error);
        chat.SendFinished += Sent;
        chat.ResponseFinished += Finished;
        chat.RequestSend(new(session, "Hi", []));
        try { return await done.Task.WaitAsync(Timeout); }
        finally
        {
            chat.SendFinished -= Sent;
            chat.ResponseFinished -= Finished;
        }
    }

    private static async Task<string> NewChatAsync(CodexAppServerBackend chat)
    {
        var opened = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(ChatSession? session) { if (session != null) opened.TrySetResult(session.Id); }
        chat.SessionChanged += Changed;
        chat.OpenChat(CodexAppServerBackend.Id);
        try { return await opened.Task.WaitAsync(Timeout); }
        finally { chat.SessionChanged -= Changed; }
    }

    [Fact]
    public async Task TheMainChatRunsOnTheChoiceInOpenAndNewChats()
    {
        var codex = new ModelCodex();
        var (chat, session) = await ConnectAsync(codex.Server, "t1");
        await using var cleanup = chat;
        chat.Choose(new("tier:balanced", "low"));
        Assert.Equal("", await SendAsync(chat, session.Id));
        Assert.Equal(("t1", "gpt-6.2-sol", "low"), codex.Ran[^1]);
        // Changed between two messages.
        chat.Choose(new("gpt-6.3-astra", "ultra"));
        Assert.Equal("", await SendAsync(chat, session.Id));
        Assert.Equal(("t1", "gpt-6.3-astra", "ultra"), codex.Ran[^1]);
        // The level alone keeps the model. The model alone gets the level of Codex's settings, or its own default.
        chat.Choose(new("", "low"));
        Assert.Equal("", await SendAsync(chat, session.Id));
        Assert.Equal(("gpt-6.3-astra", "low"), codex.Last);
        chat.Choose(new("tier:balanced"));
        Assert.Equal("", await SendAsync(chat, session.Id));
        Assert.Equal(("gpt-6.2-sol", "high"), codex.Last);
        chat.Choose(new("tier:economy"));
        var fresh = await NewChatAsync(chat);
        Assert.Equal("", await SendAsync(chat, fresh));
        Assert.Equal(("new1", "gpt-6-luna", "medium"), codex.Ran[^1]);
        // A new version of the tier, without a restart. The picked model stays.
        chat.Choose(new("tier:balanced", "low"));
        codex.NewestSol = "gpt-6.4-sol";
        Assert.Equal("", await SendAsync(chat, fresh));
        Assert.Equal(("gpt-6.4-sol", "low"), codex.Last);
        // Default leaves the open chat alone and names nothing for a new one.
        chat.Choose(new());
        Assert.Equal("", await SendAsync(chat, fresh));
        Assert.Equal(("gpt-6.4-sol", "low"), codex.Last);
        var plain = await NewChatAsync(chat);
        Assert.Equal("", await SendAsync(chat, plain));
        Assert.Equal(("new2", "gpt-6.3-astra", "high"), codex.Ran[^1]);
        Assert.All(codex.Of("thread/start", "thread/resume"), p => Assert.Contains(p.Str("model"), p.Str("threadId").Length > 0 ? new[] { "gpt-6.2-sol" } : [""]));
        Assert.DoesNotContain(codex.Server.Calls, c => c.Method.StartsWith("config/") && c.Method != "config/read");
    }

    [Fact]
    public async Task WithoutAnyChoiceTheMainChatWorksAsBefore()
    {
        var codex = new ModelCodex();
        var (chat, session) = await ConnectAsync(codex.Server, "t1");
        await using var cleanup = chat;
        chat.Choose(null);
        Assert.Equal("", await SendAsync(chat, session.Id));
        Assert.Equal("gpt-6-luna", codex.Last.Model);
        Assert.Equal("", await SendAsync(chat, await NewChatAsync(chat)));
        Assert.Equal(("new1", "gpt-6-luna"), (codex.Ran[^1].Chat, codex.Ran[^1].Model));
        Assert.All(codex.Of("thread/start", "thread/resume"), p => Assert.Equal("gpt-6-luna", p.Str("model")));
        Assert.Empty(codex.Of("thread/settings/update", "model/list"));
    }

    [Theory]
    [InlineData("gpt-5-gone", "", CodexAppServerBackend.ModelGone)]
    [InlineData("tier:balanced", "ultra", CodexAppServerBackend.LevelUnfit)]
    [InlineData("", "high", CodexAppServerBackend.LevelUnfit)] // The chat runs on Luna.
    [InlineData("tier:balanced", "low", CodexAppServerBackend.NotApplied)]
    [InlineData("tier:economy", "low", CodexAppServerBackend.ModelsUnread)]
    public async Task AChoiceThatDoesNotWorkSendsNothing(string model, string effort, string expected)
    {
        var codex = new ModelCodex { KeepsItsOwn = expected == CodexAppServerBackend.NotApplied };
        var (chat, session) = await ConnectAsync(codex.Server, "t1");
        await using var cleanup = chat;
        // Open in this server, as after a first message.
        Assert.Equal("", await SendAsync(chat, session.Id));
        codex.Chats["t1"] = ("gpt-6-luna", "low");
        codex.NoModels = expected == CodexAppServerBackend.ModelsUnread;
        chat.Choose(new(model, effort));
        Assert.Equal(expected, await SendAsync(chat, session.Id));
        Assert.Single(codex.Ran);
        Assert.Single(codex.Of("thread/queue/add"));
        Assert.True(Skyreach.Core.Localization.ChineseCatalog.Strings.ContainsKey(expected));
        // Default always works again.
        chat.Choose(new());
        Assert.Equal("", await SendAsync(chat, session.Id));
    }

    [Fact]
    public async Task ALevelThatDoesNotFitAClosedChatIsToldBeforeCodexHasTheMessage()
    {
        var codex = new ModelCodex();
        var (chat, session) = await ConnectAsync(codex.Server, "t1");
        await using var cleanup = chat;
        chat.Choose(new("", "high"));
        Assert.Equal(CodexAppServerBackend.LevelUnfit, await SendAsync(chat, session.Id));
        Assert.Empty(codex.Of("thread/queue/add"));
    }

    [Fact]
    public async Task AMessageThatCodexAlreadyHasIsTakenBackWhenTheChoiceFails()
    {
        var codex = new ModelCodex { KeepsItsOwn = true };
        var (chat, session) = await ConnectAsync(codex.Server, "t1");
        await using var cleanup = chat;
        chat.Choose(new("tier:balanced"));
        Assert.Equal(CodexAppServerBackend.NotApplied, await SendAsync(chat, session.Id));
        Assert.Single(codex.Of("thread/queue/delete"));
        Assert.Empty(codex.Ran);
    }

    [Fact]
    public async Task AChangeDuringAReplyAppliesToTheNextMessage()
    {
        var codex = new ModelCodex { Hold = new() };
        var (chat, session) = await ConnectAsync(codex.Server, "t1");
        await using var cleanup = chat;
        chat.Choose(new("tier:balanced", "low"));
        var running = SendAsync(chat, session.Id);
        while (!codex.Server.Called("thread/resume")) await Task.Delay(10);
        var updates = codex.Of("thread/settings/update").Count();
        chat.Choose(new("tier:flagship", "ultra"));
        await Task.Delay(100);
        Assert.Equal(updates, codex.Of("thread/settings/update").Count());
        codex.Hold.SetResult();
        Assert.Equal("", await running);
        Assert.Equal(("gpt-6.2-sol", "low"), codex.Last);
        Assert.Equal("", await SendAsync(chat, session.Id));
        Assert.Equal(("gpt-6.3-astra", "ultra"), codex.Last);
    }

    [Theory]
    [InlineData("tier:balanced", true)]
    [InlineData("tier:economy", false)]
    public async Task ItSaysWhenCodexDesktopAnswersWithAnotherModel(string model, bool told)
    {
        var codex = new ModelCodex { OpenInDesktop = true };
        var (chat, session) = await ConnectAsync(codex.Server, "t1");
        await using var cleanup = chat;
        var notices = new List<string>();
        chat.Notice += notices.Add;
        chat.Choose(new(model));
        Assert.Equal("", await SendAsync(chat, session.Id));
        Assert.Equal(told, notices.Contains(CodexAppServerBackend.KeptChoice));
        Assert.Equal("gpt-6-luna", codex.Last.Model);
    }

    [Fact]
    public async Task TheModelMenuOffersTiersAndMarksWhatIsGone()
    {
        var codex = new ModelCodex();
        var (chat, session) = await ConnectAsync(codex.Server, "t1");
        await using var cleanup = chat;
        var states = new System.Collections.Concurrent.ConcurrentQueue<ModelPickerState>();
        chat.ModelStateChanged += (_, state) => states.Enqueue(state);
        async Task<ModelPickerState> ShownAsync(ModelChoice choice)
        {
            states.Clear();
            chat.Choose(choice);
            chat.RequestModelOptions(session.Id);
            while (states.LastOrDefault() is not { Models.Count: > 0 } last || last.SelectedModelId != choice.Model) await Task.Delay(10);
            return states.Last();
        }
        var tier = await ShownAsync(new("tier:balanced", "low"));
        Assert.Equal(["", "tier:flagship", "tier:balanced", "tier:economy", "gpt-6.3-astra", "gpt-6.2-sol", "gpt-6-luna"], tier.Models.Select(m => m.Id));
        Assert.Equal(("GPT-6.2-SOL", "GPT-6.2-SOL", "low"), (tier.Current, tier.Selected!.Label, tier.SelectedThinkingId));
        Assert.Equal(["", "low", "medium", "high"], tier.Selected.Levels.Select(l => l.Id));
        // Default shows what the chat runs on.
        Assert.Equal("GPT-6-Luna", (await ShownAsync(new())).Current);
        var gone = await ShownAsync(new("gpt-5-gone"));
        Assert.Equal(("", false), (gone.Current, gone.Selected!.Available));
        codex.NewestSol = "gpt-7-other";
        Assert.False((await ShownAsync(new("tier:balanced"))).Selected!.Available);
    }

    [Fact]
    public void AnAgentsChoiceIsSaved()
    {
        var folder = Directory.CreateTempSubdirectory("skyreach-tests-");
        try
        {
            var path = Path.Combine(folder.FullName, "config.json");
            File.WriteAllText(path, """{"codex_chat": "t1"}""");
            var store = new SettingsStore(path);
            // An older config never chose, which is not the same as Default.
            Assert.Null(ChatProviders.Codex.SavedModel!(store.Settings));
            store.SaveNow();
            Assert.Null(ChatProviders.Codex.SavedModel!(new SettingsStore(path).Settings));
            foreach (var choice in new ModelChoice[] { new("tier:flagship", "ultra"), new("gpt-6.2-sol"), new() })
            {
                store.Update(s => ChatProviders.Codex.SaveModel!(s, choice));
                store.SaveNow();
                var again = new SettingsStore(path).Settings;
                Assert.Equal((choice, "t1"), (ChatProviders.Codex.SavedModel!(again), again.CodexChat));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Older versions had one choice for the main chat and one for tasks. A pick goes before Default, and the main chat before tasks.</summary>
    [Theory]
    [InlineData("null", "", "", "", null, "")]
    [InlineData("null", "", "tier:economy", "low", "tier:economy", "low")]
    [InlineData("\"\"", "", "tier:economy", "", "tier:economy", "")]
    [InlineData("\"\"", "", "", "", "", "")]
    [InlineData("\"gpt-9\"", "high", "", "", "gpt-9", "high")]
    [InlineData("\"gpt-9\"", "", "tier:economy", "low", "gpt-9", "")]
    [InlineData("\"\"", "high", "tier:economy", "low", "", "high")]
    public void TheTwoChoicesOfAnOlderVersionBecomeOne(string chat, string chatEffort, string task, string taskEffort, string? model, string effort)
    {
        var folder = Directory.CreateTempSubdirectory("skyreach-tests-");
        try
        {
            var path = Path.Combine(folder.FullName, "config.json");
            string Old(string app) => $"\"{app}_chat_model\": {chat}, \"{app}_chat_effort\": \"{chatEffort}\", \"{app}_task_model\": \"{task}\", \"{app}_task_effort\": \"{taskEffort}\"";
            File.WriteAllText(path, $"{{{Old("codex")}, {Old("claude")}, {Old("antigravity")}, \"agent_tasks\": false}}");
            for (var start = 0; start < 2; start++)
            {
                var store = new SettingsStore(path);
                var s = store.Settings;
                Assert.Equal([(model, effort), (model, effort), (model, effort)], new[] { (s.CodexModel, s.CodexEffort), (s.ClaudeModel, s.ClaudeEffort), (s.AntigravityModel, s.AntigravityEffort) });
                // Work in other chats that was turned off is not turned on by it.
                Assert.False(s.AgentTasks);
                store.SaveNow();
                Assert.DoesNotContain("task_model", File.ReadAllText(path));
            }
        }
        finally { folder.Delete(recursive: true); }
    }
}

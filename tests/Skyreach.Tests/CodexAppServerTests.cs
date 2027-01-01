using System.Collections.Concurrent;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

public partial class CodexAppServerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);
    private const string OtherFolder = @"E:\projects\example";
    private static string Folder => LocalProjects.CodexFolder;

    static CodexAppServerTests()
    {
        CodexAppServerBackend.PickupWait = TimeSpan.FromMilliseconds(150);
        CodexAppServerBackend.PollInterval = TimeSpan.FromMilliseconds(20);
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public async Task AccountSpeakersUseVoiceIdsAndConfirmTheSelectionWithoutOpeningAChat()
    {
        var selected = "maple";
        const string sample = "https://persistent.oaistatic.com/voice/previews/orbit.zh.m4a";
        await using var server = new Server((method, data) =>
        {
            if (method == "account/voiceSettings/write")
            {
                selected = data.Str("voice");
                return new { };
            }
            Assert.Equal("account/voiceSettings/read", method);
            Assert.Equal("zh-CN", data.Str("spokenLanguage"));
            return new
            {
                selected,
                voices = new[]
                {
                    new { voice = "maple", name = "Maple", accent = "English (United States)", previewUrl = "file:///local" },
                    new { voice = "orbit", name = "Spruce", accent = "English (United States)", previewUrl = sample },
                    new { voice = "wutong", name = "Wutong", accent = "Mandarin Chinese", previewUrl = "https://other.example/voice/previews/a.m4a" }
                }
            };
        });
        var list = await CodexAccountVoices.ReadAsync(server, "zh", null, default);
        Assert.Equal("maple", list.Selected);
        Assert.Single(server.Calls);
        Assert.Null(list.Speakers[0].Preview);
        Assert.Equal(new Uri(sample), list.Speakers[1].Preview);
        Assert.Null(list.Speakers[2].Preview);
        var changed = await CodexAccountVoices.ReadAsync(server, "zh", list.Speakers[1].Id, default);
        Assert.Equal("orbit", changed.Selected);
        Assert.Equal(["account/voiceSettings/read", "account/voiceSettings/write", "account/voiceSettings/read"],
            server.Calls.Select(c => c.Method));
    }

    /// <summary>Answers app-server requests from a handler and records every call.</summary>
    private sealed class Server(Func<string, JsonElement, object?> handle) : ICodexAppServer
    {
        public readonly ConcurrentQueue<(string Method, JsonElement Params)> Calls = new();
        public event Action<string, JsonElement>? Notified;
        public void Notify(string method, object parameters) => Notified?.Invoke(method, Json(parameters));
        public bool Called(string method) => Calls.Any(c => c.Method == method);

        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            var data = Json(parameters);
            Calls.Enqueue((method, data));
            var result = handle(method, data);
            if (method == "project/create" && result == null)
                result = new { project = new { id = "local-id", name = data.Str("name"), roots = data.Prop("roots") } };
            if (method == "thread/start" && result == null)
                result = new { thread = new { id = "t", projectId = data.Str("projectId") } };
            if (method == "thread/turns/list" && result == null)
                throw new CodexAppServerException("Unknown method", refused: true);
            return Task.FromResult(FullAccess.Grant(method, Json(result ?? new { })));
        }

        public ValueTask DisposeAsync()
        {
            // A new connection can get the same object, but nothing more comes through the old one.
            Notified = null;
            return ValueTask.CompletedTask;
        }
    }

    private static object Thread(object[] turns) => new
    {
        id = "t1", name = "Example chat", preview = "", cwd = Folder, model = "gpt-test", turns
    };

    private static object Turn(string status, string user, string? clientId, params string[] replies) => new
    {
        id = clientId ?? user, status,
        completedAt = status == "inProgress" ? null : (long?)1_800_000_000,
        items = new object[] { new { type = "userMessage", id = "u", clientId, content = new[] { new { type = "text", text = user } } } }
            .Concat(replies.Select((text, i) => (object)new { type = "agentMessage", id = $"a{i}", text })).ToArray()
    };

    private static async Task<(CodexAppServerBackend Chat, ChatSession Session)> ConnectAsync(Server server, string restore = "", string? prompt = null)
    {
        var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server)) { RestoreChat = restore, OpeningPrompt = prompt };
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += session => { if (session != null) opened.TrySetResult(session); };
        chat.Start();
        return (chat, await opened.Task.WaitAsync(Timeout));
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("stopped")]
    [InlineData("failed")]
    public void SavedTaskReportsAreNotMessagesFromTheUser(string state)
    {
        var report = AgentReport.Create("r", state, "Fix *it*", "", "secret task", "secret result", null).Text;
        var typed = AgentReport.Visible(report);
        var history = CodexThreads.History(Json(new
        {
            turns = new[]
            {
                Turn("completed", report, null, "It **works**."), Turn("completed", typed, null, "Fine."),
                Turn("completed", ChatRequest.Continue("s").Text, null, "Done.")
            }
        }).Items("turns")).Select(CodexReply.Format).ToList();
        Assert.Equal([ChatMessage.ReportRole, "assistant", "user", "assistant", "user", "assistant"], history.Select(m => m.Role));
        Assert.Equal((typed, ""), (history[0].Text, history[0].Html));
        Assert.Contains("Fix *it*", typed);
        Assert.Equal((typed, true, false), (history[2].Text, history[2].IsUser, history[2].IsReport));
        Assert.Contains("<strong>works</strong>", history[1].Html);
        Assert.All(history, m => Assert.False(m.Text.Contains("secret") || m.Text.Contains("skyreach_")));
    }

    [Fact]
    public void ReadsHistoryTitlesAndProjects()
    {
        var thread = Json(new
        {
            name = "", preview = "Fix the overlay\nand more", cwd = Folder,
            turns = new[] { Turn("completed", "Hello", null, "Looking now.", "**Done**") }
        });
        var history = CodexThreads.History(thread.Items("turns"));
        Assert.Equal(["user", "assistant"], history.Select(m => m.Role));
        Assert.Equal("Looking now.\n\n**Done**", history[1].Text);
        Assert.Equal("Fix the overlay and more", CodexThreads.Title(thread));
        Assert.True(CodexThreads.IsManaged(thread));
        Assert.False(CodexThreads.IsManaged(Json(new { cwd = OtherFolder })));
        Assert.False(CodexThreads.IsManaged(Json(new { cwd = Path.Combine(OtherFolder, "Skyreach") })));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ToolsStartWithANewDraftAndFallBackWhenDesktopOwnsTheWriter(bool draft)
    {
        string? client = null;
        var server = new Server((method, data) => method switch
        {
            "thread/list" => new { data = new[] { Thread([]) } },
            "thread/read" => new { thread = Thread(client == null ? [] : [Turn("completed", "Hi", client, "Done")]) },
            "thread/resume" => throw new CodexAppServerException("active writer", refused: true),
            "thread/fork" => throw new CodexAppServerException("cannot copy", refused: true),
            "thread/queue/add" => Queued(client = data.Str("clientUserMessageId"), data),
            _ => null
        });
        await using var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server))
            { EnablePresentation = true, RestoreChat = draft ? "" : "t1", App = new CompanionTests.Recorder() };
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
        chat.Start();
        var session = await opened.Task.WaitAsync(Timeout);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.RequestSend(new(session.Id, "Hi", []));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Single(server.Calls, c => c.Method == "thread/queue/add");
        var configured = Assert.Single(server.Calls, c => c.Method != "thread/fork" && c.Params.Prop("config").Prop("mcp_servers").ValueKind == JsonValueKind.Object);
        Assert.Equal(!draft, server.Called("thread/fork"));
        Assert.Equal(draft ? "thread/start" : "thread/resume", configured.Method);
        var offered = configured.Params.Prop("config").Prop("mcp_servers").Prop("skyreach").Items("enabled_tools").Select(t => t.GetString()!);
        Assert.Subset(offered.ToHashSet(), new HashSet<string> { "speak", "more_tools", "use_tool" });
        Assert.Contains("- settings: app_status", configured.Params.Str("developerInstructions"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DraftEnablesOnlyPresentationAndNeverQueuesTwiceOnFallback(bool refused)
    {
        var turns = new List<object>();
        var server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/start" when refused && data.Prop("config").TryGetProperty("mcp_servers", out _):
                    throw new CodexAppServerException("No MCP", refused: true);
                case "thread/read": return new { thread = new { id = "t", name = "Skyreach test", turns } };
                case "thread/queue/add":
                    var client = data.Str("clientUserMessageId");
                    var turn = Turn("completed", "Hi", client, refused ? "Summary." : "[Summary.](https://example.org)");
                    if (!refused)
                    {
                        var items = Json(turn).Items("items").ToList();
                        items.Insert(1, PresentationTests.Output("s", "speak", "Spoken."));
                        items.Insert(2, PresentationTests.Output("s2", "speak", "Next."));
                        items.Insert(3, PresentationTests.Output("d", "display_message", "Detailed."));
                        turn = new { id = client, status = "completed", items };
                    }
                    turns.Add(turn);
                    return Queued(client, data);
                default: return null;
            }
        });
        await using var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server))
            { EnablePresentation = true, OpeningPrompt = "Custom prompt" };
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += session => { if (session != null) opened.TrySetResult(session); };
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var speech = new List<string>();
        var reply = "";
        var native = new List<string>();
        chat.NativeReplyReady += native.Add;
        chat.LocalVoiceUpdated += (text, final) => { if (final) speech.Add(text); };
        chat.ResponseChanged += (_, text) => reply = text;
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.Start();
        var draft = await opened.Task.WaitAsync(Timeout);
        chat.RequestSend(new(draft.Id, "Hi", []));
        Assert.True(await done.Task.WaitAsync(Timeout));
        var starts = server.Calls.Where(c => c.Method == "thread/start").Select(c => c.Params).ToList();
        Assert.Equal(refused ? 2 : 1, starts.Count);
        var instructions = starts[0].Str("developerInstructions");
        Assert.Contains("Custom prompt", instructions);
        Assert.Contains("display_message", instructions);
        Assert.DoesNotContain("change_settings", instructions);
        if (refused) Assert.Equal("Custom prompt", starts[1].Str("developerInstructions"));
        Assert.Single(server.Calls, c => c.Method == "thread/queue/add");
        Assert.Equal(refused ? "Summary." : "Detailed.", reply);
        Assert.Equal("Summary.", Assert.Single(native));
        Assert.Equal(refused ? "Summary." : "Spoken.\n\nNext.", Assert.Single(speech));
    }

    private sealed class NoDesktop : Skyreach.Core.Platform.IDesktopControl
    {
        public Task<ToolResult> CallAsync(string tool, JsonElement args, Action<string> acting, CancellationToken token) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ControllingThePcFollowsTheSettingAndReplacesOtherTools()
    {
        string? client = null;
        var server = new Server((method, data) => method switch
        {
            "thread/read" => new { thread = new { id = "t1", cwd = Folder, turns = client == null ? [] : new[] { Turn("completed", "Hi", client, "Done") } } },
            "config/read" => new { config = new { mcp_servers = new Dictionary<string, object> { ["ok-use"] = new { command = "python" }, ["other"] = new { command = "x" } } } },
            "thread/queue/add" => Queued(client = data.Str("clientUserMessageId"), data),
            _ => null
        });
        await using var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server)) { EnablePresentation = true, RestoreChat = "t1" };
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
        chat.Start();
        var session = await opened.Task.WaitAsync(Timeout);
        async Task<JsonElement> SendAsync(bool allowed)
        {
            chat.Desktop = allowed ? new NoDesktop() : null;
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Finished(bool ok, string _) => done.TrySetResult(ok);
            chat.ResponseFinished += Finished;
            chat.RequestSend(new(session.Id, "Hi", []));
            Assert.True(await done.Task.WaitAsync(Timeout));
            chat.ResponseFinished -= Finished;
            return server.Calls.LastOrDefault(c => c.Params.Prop("config").Prop("mcp_servers").ValueKind == JsonValueKind.Object).Params;
        }

        foreach (var (allowed, toggled) in new[] { (false, false), (true, false), (true, false), (true, true), (false, false) })
        {
            // Off and on again without a message in between.
            if (toggled) chat.Desktop = null;
            var sent = await SendAsync(allowed);
            Assert.Equal(allowed, chat.OffersDesktop);
            var servers = sent.Prop("config").Prop("mcp_servers");
            Assert.Equal(allowed, sent.Str("developerInstructions").Contains("control_window"));
            Assert.Equal(allowed ? ["ok-use", "skyreach"] : new[] { "skyreach" }, servers.EnumerateObject().Select(s => s.Name).Order());
            Assert.Equal(allowed, sent.Prop("config").Prop("plugins").ValueKind == JsonValueKind.Object);
            Assert.Equal(allowed, sent.Str("developerInstructions").Contains("control this PC"));
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task TurnsAttachAutomaticOutputAndOrdinaryChatSurvivesRefusal(bool refused, bool audio)
    {
        Server? server = null;
        server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/read": return new { thread = new { id = "t1", cwd = Folder } };
                case "model/list": return new { data = new[] { new { id = "gpt-test", isDefault = true, inputModalities = new[] { "audio" } } } };
                case "thread/resume" when refused && data.Prop("config").TryGetProperty("mcp_servers", out _):
                    throw new CodexAppServerException("Unsupported", refused: true);
                case "thread/turns/list": return new { data = Array.Empty<object>() };
                case "thread/loaded/list": return new { data = new[] { "t1" } };
                case "thread/queue/add": return Queued(data.Str("clientUserMessageId"), data);
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/queue/start":
                    void Item(object item, string turnId = "mine") =>
                        server!.Notify("item/completed", new { threadId = "t1", turnId, item });
                    foreach (var early in new[] { "I'll check.", "Still checking." })
                    {
                        var id = early;
                        server!.Notify("item/started", new { threadId = "t1", turnId = "mine", item = new { type = "agentMessage", id, phase = "commentary", text = "" } });
                        server.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = "mine", itemId = id, delta = early });
                        Item(new { type = "agentMessage", id, phase = "commentary", text = early });
                    }
                    if (!refused)
                    {
                        Item(PresentationTests.Output("other", "speak", "Wrong turn"), "old");
                        Item(PresentationTests.Output("old-voice", "show_transcript", "Wrong turn"), "old");
                        Item(PresentationTests.Output("v", "show_transcript", "My question."));
                        Item(PresentationTests.Output("p", "set_progress", "Checking"));
                        Item(PresentationTests.Output("a", "notify", "Attention"));
                        Item(PresentationTests.Output("s", "speak", "Short."));
                        Item(PresentationTests.Output("s2", "speak", "Next."));
                        Item(PresentationTests.Output("s2", "speak", "Next."));
                        Item(PresentationTests.Output("d", "display_message", "**Full answer**"));
                    }
                    Item(new { type = "agentMessage", id = "f", text = "Plain reply." });
                    server!.Notify("turn/completed", new { threadId = "t1", turn = new { id = "mine", status = "completed" } });
                    return new { turn = new { id = "mine" } };
                default: return null;
            }
        });
        await using var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server))
            { EnablePresentation = true, RestoreChat = "t1" };
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += session => { if (session != null) opened.TrySetResult(session); };
        chat.Start();
        var session = await opened.Task.WaitAsync(Timeout);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var speech = new List<string>();
        var progress = new List<string>();
        var notices = new List<string>();
        var prompts = new List<(string, string)>();
        chat.VoicePromptUpdated += (id, prompt) => prompts.Add((id, prompt));
        var display = "";
        var screens = new List<string>();
        chat.ResponseHtmlChanged += (html, _) => { display = html; screens.Add(html); };
        var lines = new List<(string, bool)>();
        chat.SpeechLineReady += (line, answer) => lines.Add((line, answer));
        var partialSpeech = new List<string>();
        chat.LocalVoiceUpdated += (text, final) => (final ? speech : partialSpeech).Add(text.TrimEnd());
        chat.Progress += progress.Add;
        chat.Notice += notices.Add;
        chat.SendFinished += (ok, _, error) => { if (!ok) done.TrySetException(new InvalidOperationException(error)); };
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.RequestSend(new(session.Id, "Test", [], audio ? [1, 2, 3] : null));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Single(server.Calls, c => c.Method == "thread/queue/add");
        // Full access applies before the task runs.
        var resumed = server.Calls.TakeWhile(c => c.Method != "thread/queue/start").Where(c => c.Method == "thread/resume").ToList();
        Assert.NotEmpty(resumed);
        Assert.All(resumed, c => Assert.True(FullAccess.Asked(c.Params)));
        var configured = server.Calls.Where(c => c.Params.Prop("config").Prop("mcp_servers").ValueKind == JsonValueKind.Object);
        var setup = Assert.Single(configured).Params;
        Assert.Contains("display_message", setup.Str("developerInstructions"));
        Assert.Contains("show_transcript", setup.Str("developerInstructions"));
        Assert.Equal(8, setup.Prop("config").Prop("mcp_servers").Prop("skyreach").Items("enabled_tools").Count());
        var output = !refused;
        if (audio) Assert.Equal((session.Id, "My question.\nTest"), Assert.Single(prompts));
        else Assert.Empty(prompts);
        Assert.Contains(output ? "<strong>Full answer</strong>" : "Plain reply.", display);
        Assert.Contains("I'll check.", System.Net.WebUtility.HtmlDecode(screens[0]));
        (string, bool)[] heard = [("I'll check.", false), ("Still checking.", false), ("Short.", true), ("Next.", true)];
        Assert.Equal(output ? heard : heard[..2], lines);
        if (output) Assert.DoesNotContain("check", display);
        if (output) Assert.Equal(["Short.", "Short.\n\nNext."], partialSpeech);
        Assert.Equal(output ? "Short.\n\nNext." : "I'll check.\nStill checking.\nPlain reply.", Assert.Single(speech).ReplaceLineEndings("\n"));
        Assert.Equal(output ? new[] { "Checking" } : [], progress);
        Assert.Equal(output ? new[] { "Attention" } : [], notices);
    }

    [Theory]
    [InlineData("Done", "Done", "Done")]
    [InlineData("Done\n\n[Guide](https://example.org)", "Done\nGuide", "Done")]
    [InlineData("[Guide](https://example.org)", "Guide", "")]
    [InlineData("Hello [One](https://example.org) Goodbye", "Hello One Goodbye", "Hello Goodbye")]
    [InlineData("https://example.org", "https://example.org", "")]
    public async Task CodexDesktopRunsAQueuedMessage(string markdown, string display, string speech)
    {
        string? clientId = null;
        var reads = 0;
        var server = new Server((method, data) => method switch
        {
            "thread/list" => new { data = new[] { Thread([]) } },
            // While Codex Desktop runs the turn, app-server reports it as interrupted with no completion time.
            "thread/read" => new { thread = Thread(clientId == null ? [] : ++reads < 4
                ? [Running(Turn("interrupted", "Hi", clientId, "Working"))] : [Turn("completed", "Hi", clientId, markdown)]) },
            "thread/queue/add" => Queued(clientId = data.Str("clientUserMessageId"), data),
            "thread/queue/list" => new { data = Array.Empty<object>() },
            _ => null
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        Assert.Equal("Example chat", session.Title);
        Assert.Equal(chat.SkyreachProject(), session.Project);

        var sent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = "";
        string? localScript = null, nativeReply = null;
        chat.LocalVoiceUpdated += (text, final) => { if (final) localScript = text; };
        chat.NativeReplyReady += reply => nativeReply = reply;
        chat.SendFinished += (success, _, _) => sent.TrySetResult(success);
        chat.ResponseChanged += (_, text) => reply = text;
        chat.ResponseFinished += (success, _) => done.TrySetResult(success);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", [[1, 2, 3]]));

        Assert.True(await sent.Task.WaitAsync(Timeout));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal(display, reply.ReplaceLineEndings("\n"));
        Assert.Equal(speech, localScript);
        Assert.Equal(display, nativeReply?.ReplaceLineEndings("\n"));
        Assert.False(server.Called("thread/queue/start"));
        var input = server.Calls.Single(c => c.Method == "thread/queue/add").Params.Prop("input").Items().ToList();
        Assert.Equal(["text", "localImage"], input.Select(i => i.Str("type")));
        Assert.Equal("original", input[1].Str("detail"));
        await chat.DisposeAsync();
    }

    [Theory]
    [InlineData("", "usual")]
    [InlineData("other", "other")]
    public async Task ThePickerShowsTheModelCodexUsesAndTheOneChosen(string configured, string shown)
    {
        var server = new Server((method, _) => method switch
        {
            // This chat names no model of its own.
            "thread/read" => new { thread = new { id = "t1", name = "Example chat", preview = "", cwd = Folder, turns = Array.Empty<object>() } },
            "model/list" => new { data = new[] { new { id = "other", displayName = "Other", isDefault = false }, new { id = "usual", displayName = "Usual", isDefault = true } } },
            "config/read" => new { config = new { model = configured } },
            _ => null
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        await using var cleanup = chat;
        var states = System.Threading.Channels.Channel.CreateUnbounded<ModelPickerState>();
        chat.ModelStateChanged += (_, state) => states.Writer.TryWrite(state);
        async Task<ModelPickerState> NextAsync() => await states.Reader.ReadAsync().AsTask().WaitAsync(Timeout);

        chat.RequestModelOptions(session.Id);
        var state = await NextAsync();
        while (state.Models.Count == 0) state = await NextAsync();
        Assert.Equal(("", shown == "usual" ? "Usual" : "Other"), (state.SelectedModelId, state.Current));
        Assert.Equal(["other", "usual"], state.Models.Where(m => m.Id.Length > 0 && !m.Id.StartsWith("tier:")).Select(m => m.Id));

        chat.RequestSelectModel(session.Id, "usual", "");
        Assert.Equal("Usual", (await NextAsync()).Selected?.Label);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task QueuesDirectAudioOnlyForSupportedModelsAndRemovesTemporaryFiles(bool supported, bool refuse)
    {
        string? client = null;
        string? path = null;
        byte[]? audio = null;
        var server = new Server((method, data) =>
        {
            switch (method)
            {
                case "model/list":
                    return new { data = new[] { new { id = "gpt-test", inputModalities = supported ? new[] { "audio" } : ["text"] } } };
                case "thread/read":
                    return new { thread = Thread(client == null ? [] : [Turn("completed", "", client, "Done")]) };
                case "thread/queue/add":
                    path = data.Items("input").Single(i => i.Str("type") == "localAudio").Str("path");
                    audio = File.ReadAllBytes(path);
                    if (refuse) throw new CodexAppServerException("Queue refused", refused: true);
                    return Queued(client = data.Str("clientUserMessageId"), data);
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        await using var cleanup = chat;
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SendFinished += (ok, _, error) => { if (!ok) done.TrySetResult(error); };
        chat.ResponseFinished += (ok, message) => done.TrySetResult(ok ? "Done" : message);
        chat.RequestSend(new(session.Id, "", [[1, 2]], [3, 4, 5]));
        var result = await done.Task.WaitAsync(Timeout);
        if (!supported)
        {
            Assert.Contains("Sherpa", result);
            Assert.False(server.Called("thread/queue/add"));
            return;
        }
        Assert.Equal(refuse ? "Queue refused" : "Done", result);
        Assert.Equal(new byte[] { 3, 4, 5 }, audio);
        Assert.EndsWith(".ogg", path);
        var input = Assert.Single(server.Calls, c => c.Method == "thread/queue/add").Params.Items("input").ToList();
        Assert.Equal(["localAudio", "localImage"], input.Select(i => i.Str("type")));
        Assert.All(input, i => Assert.False(File.Exists(i.Str("path"))));
    }

    [Fact]
    public void SavedAudioOnlyTurnsKeepAUserBubbleWithoutExposingAudio()
    {
        var turn = Json(new { items = new[] { new { type = "userMessage", content = new[] { new { type = "audio", data = "private" } } } } });
        var user = Assert.Single(CodexThreads.History([turn]));
        Assert.True(user.IsUser);
        Assert.Equal(new ChatRequest("s", "", [], [1]).DisplayText, user.Text);
        Assert.DoesNotContain("private", user.Text);
        var audio = Json(new { id = "voice", items = turn.Prop("items") });
        Assert.Null(CodexThreads.FindTurn([audio], "missing", "", ""));
        Assert.Equal(audio, CodexThreads.FindTurn([audio], "missing", "", "", hasAudio: true));
    }

    private static object Running(object turn)
    {
        var json = JsonSerializer.SerializeToNode(turn)!.AsObject();
        json["completedAt"] = null;
        return json;
    }

    private static object Queued(string clientId, JsonElement data) =>
        new { queuedSubmission = new { id = "q1", clientUserMessageId = clientId, input = data.Prop("input") } };

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(Timeout);
        while (!condition()) await Task.Delay(10, limit.Token);
    }

    [Fact]
    public async Task AChatIsShortenedBetweenMessagesAndAMessageWaitsForIt()
    {
        var turns = new List<object>();
        Server? server = null;
        server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = new[] { Thread([]) } };
                case "thread/read": return new { thread = Thread([.. turns]) };
                case "thread/loaded/list": return new { data = new[] { "t1" } };
                case "thread/queue/add":
                    var client = data.Str("clientUserMessageId");
                    turns.Add(Turn("completed", data.Prop("input").EnumerateArray().First().Str("text"), client, "Done"));
                    server!.Notify("thread/tokenUsage/updated", new { threadId = "t1", turnId = client, tokenUsage = new { last = new { totalTokens = 190_000 }, total = new { totalTokens = 900_000 } } });
                    // Another chat, such as a task.
                    server.Notify("thread/tokenUsage/updated", new { threadId = "t2", turnId = "x", tokenUsage = new { last = new { totalTokens = 7 } } });
                    server.Notify("thread/tokenUsage/updated", new { threadId = "t1", turnId = client, tokenUsage = new { last = new { totalTokens = 190_000 } } });
                    return Queued(client, data);
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server, restore: "t1", prompt: "Be brief.");
        await using var _ = chat;
        chat.CompactAt = 200_000;
        var replies = System.Threading.Channels.Channel.CreateUnbounded<bool>();
        chat.ResponseFinished += (ok, _) => replies.Writer.TryWrite(ok);
        async Task RepliedAsync() => Assert.True(await replies.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
        chat.RequestSend(new(session.Id, "Hello", []) { Handover = "What was said before." });
        await RepliedAsync();
        Assert.EndsWith("Hello\n<skyreach_handover>\nWhat was said before.\n</skyreach_handover>", server.Calls.Single(c => c.Method == "thread/queue/add").Params.Prop("input").EnumerateArray().First().Str("text"));
        await UntilAsync(() => !chat.OwnsRunningTask);
        Assert.Equal(190_000, chat.ContextTokens);

        var shortened = chat.CompactAsync();
        await UntilAsync(() => server.Called("thread/compact/start"));
        chat.RequestSend(new(session.Id, "And now?", []));
        server.Notify("turn/started", new { threadId = "t1", turn = new { id = "c" } });
        server.Notify("turn/completed", new { threadId = "t2", turn = new { id = "x", status = "completed" } });
        await Task.Delay(100);
        Assert.Single(server.Calls, c => c.Method == "thread/queue/add");
        Assert.False(shortened.IsCompleted);
        server.Notify("thread/tokenUsage/updated", new { threadId = "t1", turnId = "c", tokenUsage = new { last = new { totalTokens = 30_000 } } });
        server.Notify("turn/completed", new { threadId = "t1", turn = new { id = "c", status = "completed" } });
        Assert.True(await shortened.WaitAsync(Timeout));
        await RepliedAsync();
        Assert.Equal(2, server.Calls.Count(c => c.Method == "thread/queue/add"));
        Assert.Equal(["Hello", "Done", "And now?", "Done"], CodexThreads.History(Json(turns).EnumerateArray()).Select(m => m.Text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("t1")]
    public async Task CodexGetsItsLimitForNewAndReopenedChats(string restore)
    {
        string? client = null;
        var server = new Server((method, data) => method switch
        {
            "thread/list" => new { data = new[] { Thread([]) } },
            "thread/read" => new { thread = Thread(client == null ? [] : [Turn("completed", "Hi", client, "Done")]) },
            "thread/queue/add" => Queued(client = data.Str("clientUserMessageId"), data),
            _ => null
        });
        await using var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server)) { EnablePresentation = true, RestoreChat = restore, CompactAt = 220_000 };
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
        chat.Start();
        var session = await opened.Task.WaitAsync(Timeout);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.RequestSend(new(session.Id, "Hi", []));
        Assert.True(await done.Task.WaitAsync(Timeout));
        var configs = server.Calls.Where(c => c.Method is "thread/start" or "thread/resume").Select(c => c.Params.Prop("config")).ToList();
        Assert.NotEmpty(configs);
        Assert.All(configs, c => Assert.Equal(235_000, c.Num("model_auto_compact_token_limit")));
    }

    [Fact]
    public async Task TheTitleFollowsWhenCodexRenamesTheChat()
    {
        var turns = new List<object>();
        var name = "";
        var preview = new string('a', 100);
        await using var server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/read": return new { thread = new { id = "t1", name, preview, cwd = Folder, turns } };
                case "thread/queue/add":
                    var client = data.Str("clientUserMessageId");
                    turns.Add(Turn("completed", "Hi", client, "Done"));
                    return Queued(client, data);
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        await using var cleanup = chat;
        var titles = new List<string>();
        chat.ConversationTitleChanged += (_, title) => titles.Add(title);
        async Task Ask()
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Finished(bool ok, string _) => done.TrySetResult(ok);
            chat.ResponseFinished += Finished;
            chat.RequestSend(new(session.Id, "Hi", []));
            Assert.True(await done.Task.WaitAsync(Timeout));
            chat.ResponseFinished -= Finished;
        }
        await Ask();
        name = "Boss strategy";
        await Ask();
        Assert.Equal(["Boss strategy"], titles);
    }

    [Theory]
    [InlineData("stream")]
    [InlineData("pages")]
    [InlineData("history")]
    public async Task ReadAloudMatchesOnlyTheFinalMessageEvenWhenChatDisplaysProgress(string source)
    {
        var progress = new { id = "a", type = "agentMessage", phase = "commentary", text = "Checking." };
        var answer = new { id = "b", type = "agentMessage", phase = "final_answer", text = "**Done.** [Guide](https://example.org)" };
        object[] turns = [];
        Server? server = null;
        server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/read": return new { thread = Thread(turns) };
                case "thread/turns/list" when source != "history": return new { data = turns };
                case "thread/queue/add":
                    var clientId = data.Str("clientUserMessageId");
                    if (source != "stream")
                    {
                        var user = Json(Turn("completed", "Hi", clientId)).Items("items").First();
                        turns = [new { id = "turn", status = "completed", items = new object[] { user, progress, answer } }];
                    }
                    return Queued(clientId, data);
                case "thread/items/list": return new { data = new[] { progress, answer }.Select(item => new { item }) };
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/queue/start":
                    server!.Notify("item/started", new { threadId = "t1", turnId = "turn", item = progress });
                    server.Notify("item/completed", new { threadId = "t1", turnId = "turn", item = progress });
                    server.Notify("item/completed", new { threadId = "t1", turnId = "turn", item = answer });
                    server.Notify("turn/completed", new { threadId = "t1", turn = new { id = "turn", status = "completed" } });
                    return new { turn = new { id = "turn" } };
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        await using var cleanup = chat;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var native = new List<string>();
        var lines = new List<(string, bool)>();
        chat.SpeechLineReady += (line, answer) => lines.Add((line, answer));
        var visible = "";
        chat.NativeReplyReady += native.Add;
        chat.ResponseChanged += (_, text) => visible = text;
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.RequestSend(new(session.Id, "Hi", []));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Contains("Checking.", visible);
        Assert.Contains("Done. Guide", visible);
        Assert.Equal("Done. Guide", Assert.Single(native));
        // Saved turns arrive with the answer, too late for the early message to be useful.
        Assert.Equal(source == "stream" ? [("Checking.", false)] : [], lines);
    }

    [Fact]
    public async Task PollsTurnStatusAndStreamsOnlyNewDesktopItems()
    {
        string? clientId = null;
        var itemReads = 0;
        var previous = Turn("completed", "Hi", "old", "Previous answer.");
        var server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = new[] { Thread([]) } };
                case "thread/read": return new { thread = Thread([]) };
                case "thread/queue/add": return Queued(clientId = data.Str("clientUserMessageId"), data);
                case "thread/turns/list":
                    if (clientId == null || data.Str("cursor") == "older") return new { data = new[] { previous } };
                    if (data.Str("itemsView") == "summary")
                        return new { data = new[] { Running(Turn("interrupted", "Hi", clientId)) } };
                    return new
                    {
                        data = new[] { new { id = clientId, status = itemReads < 2 ? "inProgress" : "completed" } },
                        nextCursor = "older"
                    };
                case "thread/items/list":
                    itemReads++;
                    return itemReads switch
                    {
                        1 => new { data = new[] { new { item = new { id = "a", type = "agentMessage", text = "Working." } } },
                            nextCursor = "next" },
                        2 => new { data = new[] { new { item = new { id = "tool", type = "commandExecution" } } } },
                        _ => new { data = new[] { new { item = new { id = "b", type = "agentMessage",
                            text = "| Item | Value |\n| --- | --- |\n| Count | 2 |\n\n**Done.**" } } } }
                    };
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        await using var cleanup = chat;
        Assert.Equal("Previous answer.", session.History![1].Text);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replies = new List<string>();
        var speech = new List<(string Text, bool Final)>();
        chat.LocalVoiceUpdated += (text, final) => speech.Add((text.ReplaceLineEndings("\n"), final));
        chat.ResponseChanged += (_, text) => { if (text.Length > 0) replies.Add(text); };
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", []));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal("Working.", replies[0]);
        Assert.Contains("Count", replies[1]);
        Assert.EndsWith("Done.", replies[1]);
        Assert.Equal([("Working.", false), ("Working.\nDone.", false), ("Working.\nDone.", true)], speech);
        Assert.DoesNotContain(server.Calls, c => c.Method == "thread/read" && c.Params.Bool("includeTurns"));
        var pages = server.Calls.Where(c => c.Method == "thread/turns/list").Select(c => c.Params).ToList();
        Assert.Equal(10, Assert.Single(pages, p => p.Str("itemsView") == "full").Num("limit"));
        Assert.Equal(1, Assert.Single(pages, p => p.Str("itemsView") == "summary").Num("limit"));
        Assert.Equal("notLoaded", pages[^1].Str("itemsView"));
        var items = server.Calls.Where(c => c.Method == "thread/items/list").Select(c => c.Params).ToList();
        Assert.All(items, p => Assert.Equal(clientId, p.Str("turnId")));
        Assert.Equal("u", items[0].Prop("cursor").Str("itemId"));
        Assert.Equal("next", items[1].Str("cursor"));
        Assert.Equal("tool", items[2].Prop("cursor").Str("itemId"));
    }

    [Fact]
    public void RepeatedTextOnlyMatchesANewTurnWithoutAClientId()
    {
        var old = Json(Turn("completed", "Hi", null));
        var other = Json(Turn("completed", "Hi", "other"));
        Assert.Null(CodexThreads.FindTurn([other, old], "ours", "Hi", old.Str("id")));
        Assert.Equal(old, CodexThreads.FindTurn([old], "ours", "Hi", ""));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StreamsAutoStartedTurnsAndIgnoresOtherTurns(bool startsOnAdd)
    {
        Server? server = null;
        string? clientId = null;
        object? turn = null;
        void AutoStart()
        {
            turn = Turn("inProgress", "Hi", clientId);
            server!.Notify("turn/started", new { threadId = "t1", turn = new { id = "other" } });
            server.Notify("turn/started", new { threadId = "t1", turn });
            server.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = "other", itemId = "a", delta = "Wrong." });
            server.Notify("turn/completed", new { threadId = "t1", turn = new { id = "other", status = "completed" } });
            server.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = clientId, itemId = "a", delta = "First." });
        }
        server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = new[] { Thread([]) } };
                case "thread/read": return new { thread = Thread([]) };
                case "thread/turns/list": return new { data = turn == null ? Array.Empty<object>() : new[] { turn } };
                case "thread/queue/add":
                    clientId = data.Str("clientUserMessageId");
                    if (startsOnAdd) AutoStart();
                    return Queued(clientId, data);
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/resume": AutoStart(); return new { };
                case "thread/queue/start": throw new CodexAppServerException("queued submission not found", refused: true);
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        await using var cleanup = chat;
        var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var speech = new List<(string Text, bool Final)>();
        chat.LocalVoiceUpdated += (text, final) => speech.Add((text, final));
        chat.ResponseChanged += (_, text) => { if (text.Length > 0) first.TrySetResult(text); };
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", []));
        Assert.Equal("First.", await first.Task.WaitAsync(Timeout));
        Assert.False(done.Task.IsCompleted);
        Assert.False(server.Called("thread/items/list"));
        server.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = clientId, itemId = "a", delta = "txt is ready." });
        var completed = new { threadId = "t1", turnId = clientId, item = new { type = "agentMessage", id = "a", text = "First.txt is ready." } };
        server.Notify("item/completed", completed);
        server.Notify("item/completed", completed);
        server.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = clientId, itemId = "a", delta = " Late." });
        server.Notify("turn/completed", new { threadId = "t1", turn = new { id = clientId, status = "completed" } });
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal([("First.txt is ready.", false), ("First.txt is ready.", true)], speech);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunsTheMessageWhenNoAppPicksItUp(bool alreadyLoaded)
    {
        Server? server = null;
        server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = new[] { Thread([]) } };
                case "thread/read": return new { thread = new { id = "t1", cwd = Folder } };
                case "thread/loaded/list": return new { data = alreadyLoaded ? new[] { "t1" } : Array.Empty<string>() };
                case "thread/turns/list": return new { data = Array.Empty<object>() };
                case "thread/queue/add": return Queued(data.Str("clientUserMessageId"), data);
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/queue/start":
                    Task.Run(async () =>
                    {
                        await Task.Delay(30);
                        server!.Notify("turn/started", new { threadId = "t1", turn = new { id = "turn1" } });
                        server.Notify("item/agentMessage/delta", new { threadId = "t1", itemId = "a", delta = "Hel" });
                        server.Notify("item/agentMessage/delta", new { threadId = "t1", itemId = "a", delta = "lo" });
                        server.Notify("turn/completed", new { threadId = "t1", turn = new { id = "turn1", status = "completed" } });
                    });
                    return new { };
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        chat.OpeningPrompt = "Updated instructions";
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = "";
        chat.ResponseChanged += (_, text) => reply = text;
        chat.ResponseFinished += (success, _) => done.TrySetResult(success);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", []));

        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal("Hello", reply);
        var resume = Assert.Single(server.Calls, c => c.Method == "thread/resume").Params;
        AssertNoMemoryOfItsOwn(resume);
        Assert.Equal("Updated instructions", resume.Str("developerInstructions"));
        var polls = server.Calls.Count(c => c.Method == "thread/turns/list" && c.Params.Str("itemsView") == "notLoaded");
        if (alreadyLoaded) Assert.Equal(2, polls); // Baseline and first queue check, no pickup delay.
        else Assert.True(polls > 2);
        Assert.Equal("q1", server.Calls.Single(c => c.Method == "thread/queue/start").Params.Str("queuedSubmissionId"));
        await chat.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASpokenMessageJoinsTheRunningTask(bool accepted)
    {
        Server? server = null;
        void Say(string item, string text) => server!.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = "turn1", itemId = item, delta = text });
        server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = new[] { Thread([]) } };
                case "thread/read": return new { thread = Thread([]) };
                case "thread/turns/list": return new { data = Array.Empty<object>() };
                case "thread/loaded/list": return new { data = new[] { "t1" } };
                case "thread/queue/add": return Queued(data.Str("clientUserMessageId"), data);
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/queue/start":
                    Say("a", "Working.");
                    return new { turn = new { id = "turn1" } };
                case "turn/steer":
                    Assert.Equal(("t1", "turn1"), (data.Str("threadId"), data.Str("expectedTurnId")));
                    Assert.True(File.Exists(data.Items("input").Last().Str("path")));
                    return accepted ? new { turnId = "turn1" } : throw new CodexAppServerException("no active turn", refused: true);
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        await using var cleanup = chat;
        var working = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replies = new List<string>();
        chat.ResponseChanged += (_, text) =>
        {
            if (text.Length > 0) replies.Add(text);
            if (text == "Working.") working.TrySetResult();
        };
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        var spoken = new ChatRequest(session.Id, "Use the blue one", [[1, 2, 3]]);
        Assert.False(await chat.SteerAsync(spoken));
        chat.RequestSend(new ChatRequest(session.Id, "First question", []));
        await working.Task.WaitAsync(Timeout);
        Assert.True(chat.OwnsRunningTask);
        Assert.Equal(accepted, await chat.SteerAsync(spoken));
        // The rest of the message from before belongs to the first answer.
        Say("a", " Still.");
        Say("b", "Blue it is.");
        server.Notify("turn/completed", new { threadId = "t1", turn = new { id = "turn1", status = "completed" } });
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal(accepted ? "Blue it is." : "Working. Still.\nBlue it is.", replies[^1]);
        Assert.False(server.Called("turn/interrupt"));
        Assert.False(chat.OwnsRunningTask);
        var picture = server.Calls.Single(c => c.Method == "turn/steer").Params.Items("input").Last().Str("path");
        for (var i = 0; i < 100 && File.Exists(picture); i++) await Task.Delay(20);
        Assert.False(File.Exists(picture));
    }

    /// <summary>What Codex does with the first and the second attempt: take it, refuse it, or end without an answer.</summary>
    [Theory]
    [InlineData("take", "", true)]
    [InlineData("refuse", "take", true)]
    [InlineData("refuse", "refuse", false)]
    [InlineData("die", "", false)]
    public async Task WhatTheUserHeardNeverCostsOrRepeatsTheirMessage(string first, string second, bool added)
    {
        Server? server = null;
        var attempts = new Queue<string>(new[] { first, second }.Where(a => a.Length > 0));
        server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = new[] { Thread([]) } };
                case "thread/read": return new { thread = Thread([]) };
                case "thread/turns/list": return new { data = Array.Empty<object>() };
                case "thread/loaded/list": return new { data = new[] { "t1" } };
                case "thread/queue/add": return Queued(data.Str("clientUserMessageId"), data);
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/queue/start":
                    server!.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = "turn1", itemId = "a", delta = "Working." });
                    return new { turn = new { id = "turn1" } };
                case "turn/steer":
                    var answer = attempts.TryDequeue(out var next) ? next : "take";
                    return answer == "take" ? new { turnId = "turn1" } : throw new CodexAppServerException("no", refused: answer == "refuse");
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        await using var cleanup = chat;
        var working = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.ResponseChanged += (_, text) => { if (text == "Working.") working.TrySetResult(); };
        chat.RequestSend(new ChatRequest(session.Id, "First question", []) { Heard = "HEARD" });
        await working.Task.WaitAsync(Timeout);
        // The queue takes no extra context. It must not end up in the message instead.
        Assert.DoesNotContain("HEARD", server.Calls.Single(c => c.Method == "thread/queue/add").Params.GetRawText());

        Assert.Equal(added, await chat.SteerAsync(new ChatRequest(session.Id, "Let him test it", []) { Heard = "HEARD" }));
        var sent = server.Calls.Where(c => c.Method == "turn/steer").Select(c => c.Params).ToList();
        Assert.Equal(second.Length > 0 ? 2 : 1, sent.Count);
        var context = sent[0].Prop("additionalContext").Prop(CodexAppServerBackend.HeardKey);
        Assert.Equal(("untrusted", "HEARD"), (context.Str("kind"), context.Str("value")));
        Assert.All(sent, s => Assert.DoesNotContain("HEARD", s.Prop("input").GetRawText()));
        Assert.All(sent, s => Assert.Equal("Let him test it", Assert.Single(s.Items("input")).Str("text")));
        Assert.Single(sent.Select(s => s.Str("clientUserMessageId")).Distinct());
        if (sent.Count > 1) Assert.False(sent[1].TryGetProperty("additionalContext", out _));
        if (!added) return;

        // Without words that were heard, or after this Codex refused them, the message goes out plainly at once.
        await chat.SteerAsync(new ChatRequest(session.Id, "Next", []) { Heard = first == "refuse" ? "HEARD" : null });
        var calls = server.Calls.Where(c => c.Method == "turn/steer").ToList();
        Assert.Equal(sent.Count + 1, calls.Count);
        Assert.False(calls[^1].Params.TryGetProperty("additionalContext", out _));
    }

    private static object Said(string id, string text = "") => new
    {
        type = "userMessage", id, content = text.Length > 0 ? new object[] { new { type = "text", text } } : [new { type = "audio", url = "x" }]
    };
    private static object Tool(string id, string tool, string text) => new
    {
        type = "mcpToolCall", id, server = "skyreach", tool, status = "completed", arguments = new { text },
        result = new { content = new[] { new { type = "text", text = CodexPresentation.Accepted } } }
    };
    private static readonly object Noise = Tool("i", "ignore_utterance", "Noise");
    private static object Answer(string text) => new { type = "agentMessage", id = "a", text };
    private static object RejectedIgnore(bool invalid) => new
    {
        type = "mcpToolCall", id = "i", server = "skyreach", tool = CodexPresentation.IgnoreTool, status = "completed",
        arguments = invalid ? (object)new { } : new { text = "Noise" },
        result = new
        {
            isError = true,
            content = new[] { new { type = "text", text = invalid ? "Invalid tool arguments." : "This message was meant for you. Answer it." } }
        }
    };

    [Theory]
    [InlineData("stream", "accepted")]
    [InlineData("stream", "invalid")]
    [InlineData("stream", "refused")]
    [InlineData("items", "accepted")]
    [InlineData("items", "invalid")]
    [InlineData("items", "refused")]
    [InlineData("whole", "accepted")]
    [InlineData("whole", "invalid")]
    [InlineData("whole", "refused")]
    public async Task BareIgnoreMarkerStaysOutOfRepliesAndReload(string transport, string receipt)
    {
        var turns = new List<object>();
        Server? server = null;
        var stream = transport == "stream";
        var marker = CodexPresentation.IgnoreTool;
        var ignored = 0;
        var failed = false;
        object[] items = [];
        object Save(string id)
        {
            var turn = new { id, status = failed ? "failed" : "completed", error = failed ? new { message = "Synthetic transport error." } : null, items };
            turns.Insert(0, turn);
            return turn;
        }
        server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/read": return new { thread = Thread(turns.AsEnumerable().Reverse().ToArray()) };
                case "thread/turns/list" when transport != "whole": return new { data = turns.ToArray() };
                case "thread/items/list": return new { data = items.Skip(1).Select(item => new { item }) };
                case "thread/loaded/list": return new { data = new[] { "t1" } };
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/queue/add":
                    var input = Assert.Single(data.Items("input"));
                    var text = MessageStamp.Remove(input.Str("text"));
                    failed = text == "Backend error";
                    var user = new { type = "userMessage", id = "u", clientId = data.Str("clientUserMessageId"), content = new[] { input } };
                    var answer = text switch
                    {
                        "Next question" => "The answer is seven.",
                        "Explain the tool" => $"{marker} drops background speech.",
                        "Say just the name" => marker,
                        "Real refusal" => "I can't do that.",
                        "Tool details" => $"{marker} needs a reason.",
                        _ => marker
                    };
                    var tool = receipt == "accepted" || text == "Second noise" ? Noise : RejectedIgnore(receipt == "invalid");
                    items = failed || text is "First noise" or "Second noise" or "Real refusal" or "Tool details"
                        ? [user, tool, Answer(answer)] : [user, Answer(answer)];
                    if (!stream) Save(data.Str("clientUserMessageId"));
                    return Queued(data.Str("clientUserMessageId"), data);
                case "thread/queue/start":
                    var turnId = $"turn{turns.Count + 1}";
                    var turn = Save(turnId);
                    foreach (var item in items.Skip(1))
                    {
                        var json = Json(item);
                        if (json.Str("type") == "agentMessage")
                            foreach (var delta in json.Str("text").Chunk(6))
                                server!.Notify("item/agentMessage/delta", new { threadId = "t1", turnId, itemId = json.Str("id"), delta = new string(delta) });
                        server!.Notify("item/completed", new { threadId = "t1", turnId, item });
                    }
                    server!.Notify("turn/completed", new { threadId = "t1", turn });
                    return new { turn = new { id = turnId } };
                case "thread/revert": throw new CodexAppServerException("History is read only.", refused: true);
                default: return null;
            }
        });
        await using (var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server)) { EnablePresentation = true, RestoreChat = "t1" })
        {
            var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            var done = System.Threading.Channels.Channel.CreateUnbounded<(bool Ok, string Message)>();
            var shown = new ConcurrentQueue<string>();
            var voice = new ConcurrentQueue<string>();
            var native = new ConcurrentQueue<string>();
            chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
            chat.ResponseFinished += (ok, message) => done.Writer.TryWrite((ok, message));
            chat.ResponseChanged += (_, text) => { if (text.Length > 0) shown.Enqueue(text); };
            chat.InterimReply += message => shown.Enqueue(message.Text);
            chat.LocalVoiceUpdated += (text, _) => { if (text.Length > 0) voice.Enqueue(text); };
            chat.SpeechLineReady += (text, _) => voice.Enqueue(text);
            chat.NativeReplyReady += text => { if (text.Length > 0) native.Enqueue(text); };
            chat.UtteranceIgnored += () => ignored++;
            chat.Start();
            var session = await opened.Task.WaitAsync(Timeout);
            async Task Send(string text, bool mic, string? expected, string? error = null)
            {
                shown.Clear();
                voice.Clear();
                native.Clear();
                chat.RequestSend(new(session.Id, text, [], FreeMic: mic) { Stamp = new(DateTimeOffset.Now, mic ? MessageInput.Mic : MessageInput.Typed) });
                var result = await done.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
                Assert.Equal(error == null, result.Ok);
                if (error != null) Assert.Contains(error, result.Message);
                if (expected == null)
                {
                    Assert.Empty(shown);
                    Assert.Empty(voice);
                    Assert.Empty(native);
                }
                else
                {
                    Assert.Equal(expected, shown.Last());
                    Assert.NotEmpty(voice);
                    Assert.Equal(expected, Assert.Single(native));
                }
            }

            await Send("First noise", true, null);
            Assert.Equal(receipt == "accepted" ? 1 : 0, ignored);
            await Send("Second noise", true, null);
            Assert.Equal(receipt == "accepted" ? 2 : 1, ignored);
            await Send("Next question", true, "The answer is seven.");
            await Send("Explain the tool", true, $"{marker} drops background speech.");
            await Send("Say just the name", false, marker);
            if (receipt != "accepted")
            {
                await Send("Real refusal", true, "I can't do that.");
                await Send("Tool details", true, $"{marker} needs a reason.");
                await Send("Backend error", true, null, "Synthetic transport error.");
            }
        }

        var (reloaded, loaded) = await ConnectAsync(server, "t1");
        await using var cleanup = reloaded;
        var expectedAnswers = new List<string> { "The answer is seven.", $"{marker} drops background speech.", marker };
        if (receipt != "accepted") expectedAnswers.AddRange(["I can't do that.", $"{marker} needs a reason."]);
        Assert.Equal(expectedAnswers, loaded.History!.Where(m => m.Role == "assistant").Select(m => m.Text));
    }

    [Fact]
    public void IgnoredSpeechIsNotShownAgain()
    {
        static (string Shown, bool Only) Read(params object[] items)
        {
            var turn = Json(new { id = "turn1", status = "completed", items });
            return (string.Join("|", CodexThreads.History([turn]).Select(m => m.Text)), CodexThreads.OnlyIgnored(turn));
        }
        Assert.Equal(("", true), Read(Said("1"), Tool("t", "show_transcript", "the of seven"), Noise, Answer("Ignored.")));
        Assert.Equal(("", true), Read(Said("1", "the of seven"), Noise));
        // One call for two messages, or one call each.
        Assert.Equal(("", true), Read(Said("1"), Said("2"), Noise));
        Assert.Equal(("", true), Read(Said("1"), Said("2"), Noise, Tool("j", "ignore_utterance", "Noise"), Answer("Nothing.")));
        // One call for two messages, and a comment. It is hidden, but only Skyreach's own count allows to delete it.
        Assert.Equal(("", true), Read(Said("1"), Said("2"), Noise, Answer("Ignored.")));
        Assert.False(CodexThreads.OnlyIgnored(Json(new { id = "turn1", status = "completed", items = new[] { Said("1"), Said("2"), Noise, Answer("Ignored.") } }), certain: true));
        Assert.Equal(("Typed|Paris", false), Read(Said("1", "Typed"), Said("2"), Noise, Answer("Paris")));
        Assert.Equal(("Typed", false), Read(Said("1", "Typed"), Said("2"), Noise, Answer(CodexPresentation.IgnoreTool)));
        // During a task only the noise goes.
        Assert.Equal(("Do it|Done", false), Read(Said("1", "Do it"), new { type = "commandExecution", id = "c" }, Said("2"), Noise, Answer("Done")));
        Assert.Equal(("Really|Yes", false), Read(Said("1"), Noise, Said("2", "Really"), Answer("Yes")));
        Assert.Equal(("Say the tool name|ignore_utterance", false), Read(Said("1"), Noise, Said("2", "Say the tool name"), Answer(CodexPresentation.IgnoreTool)));
        Assert.Equal(("Hi|Hello", false), Read(Said("1", "Hi"), Answer("Hello")));
        Assert.False(Read(Said("1"), Answer("Hello")).Only);
    }

    private static object Note(string id, string text) => new { type = "agentMessage", id, phase = "commentary", text };
    private static object Command(string id) => new { type = "commandExecution", id };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANoteAfterTheWorkHasBegunIsNotReadAloud(bool saysFirst)
    {
        Server? server = null;
        void Item(object item, string method = "item/completed") => server!.Notify(method, new { threadId = "t1", turnId = "turn1", item });
        server = new Server((method, data) => method switch
        {
            "thread/read" => new { thread = new { id = "t1", cwd = LocalProjects.CodexFolder } },
            "thread/turns/list" => new { data = Array.Empty<object>() },
            "thread/loaded/list" => new { data = new[] { "t1" } },
            "thread/queue/add" => Queued(data.Str("clientUserMessageId"), data),
            "thread/queue/list" => new { data = new[] { new { id = "q1" } } },
            "thread/queue/start" => new { turn = new { id = "turn1" } },
            "turn/steer" => new { turnId = "turn1" },
            _ => null
        });
        await using var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server)) { EnablePresentation = true, RestoreChat = "t1" };
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new System.Collections.Concurrent.ConcurrentQueue<string>();
        chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.LocalVoiceUpdated += (text, final) => { if (final) output.Enqueue("voice: " + text); };
        chat.SpeechLineReady += (text, answer) => output.Enqueue((answer ? "answer: " : "early: ") + text);
        chat.AnswerRestarted += _ => output.Enqueue("restarted");
        chat.Start();
        var session = await opened.Task.WaitAsync(Timeout);
        var stamp = new MessageStamp(DateTimeOffset.Now, MessageInput.Voice);
        var edit = Tool("edit", "show_transcript", $"#{stamp.VoiceId} Won");
        var corrections = new List<(string, string)>();
        chat.VoiceCorrected += (id, words) => corrections.Add((id, words));
        chat.RequestSend(new(session.Id, "One", []) { Stamp = stamp });
        await UntilAsync(() => chat.OwnsRunningTask);
        Item(Tool("p", "set_progress", "Looking"));
        if (saysFirst) Item(Note("n1", "Let me look."));
        Item(Command("c1"), "item/started");
        Item(Command("c1"));
        Item(Note("n2", "A note."));
        Item(Command("c2"), "item/started");
        Item(edit, "item/started");
        Assert.True(await chat.SteerAsync(new(session.Id, "Two", [])));
        // Codex takes the message only after the steps that it had already asked for.
        Item(edit);
        Item(Command("c2"));
        Item(Command("c3"));
        Item(Said("u2", "Two"));
        Item(Note("n3", "Two as well, then."));
        Item(Command("c4"));
        Item(Note("n4", "Another note."));
        Item(Answer("Both are done."));
        server.Notify("turn/completed", new { threadId = "t1", turn = new { id = "turn1", status = "completed" } });
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal((stamp.VoiceId, "Won"), Assert.Single(corrections));
        Assert.Single(server.Calls, c => c.Method == "thread/queue/start");
        Assert.Equal([.. saysFirst ? ["early: Let me look."] : Array.Empty<string>(), "restarted", "early: Two as well, then.", "voice: Both are done."], output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // The last text is then the answer.
    public async Task AWorkingNoteIsHiddenOnceCodexHasSpoken(bool displays)
    {
        Server? server = null;
        void Item(object item, string method = "item/completed") => server!.Notify(method, new { threadId = "t1", turnId = "turn1", item });
        void Write(string id, string text)
        {
            Item(Note(id, ""), "item/started");
            foreach (var piece in text.Chunk(7)) server!.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = "turn1", itemId = id, delta = new string(piece) });
            Item(Note(id, text));
        }
        server = new Server((method, data) => method switch
        {
            "thread/read" => new { thread = new { id = "t1", cwd = LocalProjects.CodexFolder } },
            "thread/turns/list" => new { data = Array.Empty<object>() },
            "thread/loaded/list" => new { data = new[] { "t1" } },
            "thread/queue/add" => Queued(data.Str("clientUserMessageId"), data),
            "thread/queue/list" => new { data = new[] { new { id = "q1" } } },
            "thread/queue/start" => new { turn = new { id = "turn1" } },
            "turn/steer" => new { turnId = "turn1" },
            _ => null
        });
        await using var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server)) { EnablePresentation = true, RestoreChat = "t1" };
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new System.Collections.Concurrent.ConcurrentQueue<string>();
        chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.ResponseChanged += (_, text) => { if (text.Length > 0) output.Enqueue("shown: " + text); };
        chat.InterimReply += m => output.Enqueue("interim: " + m.Text);
        chat.SpeechLineReady += (text, answer) => output.Enqueue((answer ? "answer: " : "early: ") + text);
        chat.AnswerRestarted += _ => output.Enqueue("restarted");
        chat.Start();
        var session = await opened.Task.WaitAsync(Timeout);
        chat.RequestSend(new(session.Id, "One", []));
        await UntilAsync(() => chat.OwnsRunningTask);
        Write("n1", "Look.");
        Item(Tool("s1", "speak", "I send it on."));
        Item(Command("c1"));
        Write("n2", "Now the layout task goes back in.");
        Item(Command("c2"));
        Assert.True(await chat.SteerAsync(new(session.Id, "Two", [])));
        Item(Said("u2", "Two"));
        Write("n3", "Two as well, then.");
        Item(Command("c3"));
        Item(Tool("s2", "speak", "It is on its way."));
        Write("n4", "Another note.");
        if (displays) Item(Tool("d", "display_message", "The task runs again."));
        Item(Answer("Told the user."));
        server.Notify("turn/completed", new { threadId = "t1", turn = new { id = "turn1", status = "completed" } });
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal(["shown: Look.", "early: Look.", "interim: Look.", "answer: I send it on.", "interim: I send it on.", "restarted",
            "answer: It is on its way.", "interim: It is on its way.", "shown: " + (displays ? "The task runs again." : "Told the user.")], output.Distinct());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // An older Codex sends the whole turn each time.
    public async Task ANoteAfterTheWorkHasBegunIsNotReadAloudFromAnotherAppsTurn(bool whole)
    {
        string? clientId = null;
        // The first poll brings the text together with the work after it.
        object[][] polls = [[Note("n1", "Let me look."), Command("c1")], [Note("n2", "A note.")], [Command("c2")], [Answer("Done.")]];
        var reads = 0;
        var server = new Server((method, data) =>
        {
            object Now(int polled) => new
            {
                id = clientId, status = polled < polls.Length ? "inProgress" : "completed",
                items = Json(Turn("completed", "Hi", clientId)).Items("items").Cast<object>().Concat(polls.Take(polled).SelectMany(p => p)).ToArray()
            };
            switch (method)
            {
                case "thread/list": return new { data = new[] { Thread([]) } };
                case "thread/read": return new { thread = Thread(clientId == null ? [] : [Now(Math.Min(++reads, polls.Length))]) };
                case "thread/queue/add": return Queued(clientId = data.Str("clientUserMessageId"), data);
                case "thread/queue/list": return new { data = Array.Empty<object>() };
                case "thread/turns/list" when !whole: return new { data = clientId == null ? [] : new[] { Now(data.Str("itemsView") == "summary" ? 0 : reads) } };
                case "thread/items/list" when !whole: return new { data = (reads < polls.Length ? polls[reads++] : []).Select(item => new { item }) };
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        await using var cleanup = chat;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new List<string>();
        chat.SpeechLineReady += (line, _) => lines.Add(line);
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.RequestSend(new(session.Id, "Hi", []));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal(["Let me look."], lines);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)] // Typed.
    [InlineData(false, true)] // A bare marker is never the answer to the earlier typed message.
    public async Task ACommentOnIgnoredSpeechIsNeitherShownNorRead(bool freeMic, bool bareMarker)
    {
        Server? server = null;
        void Item(object item) => server!.Notify("item/completed", new { threadId = "t1", turnId = "turn1", item });
        server = new Server((method, data) => method switch
        {
            "thread/read" => new { thread = new { id = "t1", cwd = LocalProjects.CodexFolder } },
            "thread/turns/list" => new { data = Array.Empty<object>() },
            "thread/loaded/list" => new { data = new[] { "t1" } },
            "thread/queue/add" => Queued(data.Str("clientUserMessageId"), data),
            "thread/queue/list" => new { data = new[] { new { id = "q1" } } },
            "thread/queue/start" => new { turn = new { id = "turn1" } },
            "turn/steer" => new { turnId = "turn1" },
            _ => null
        });
        await using var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server)) { EnablePresentation = true, RestoreChat = "t1" };
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var ignored = 0;
        chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.ResponseChanged += (_, text) => { if (text.Length > 0) output.Enqueue("shown: " + text); };
        chat.LocalVoiceUpdated += (text, final) => { if (final) output.Enqueue("voice: " + text); };
        chat.SpeechLineReady += (text, _) => output.Enqueue("line: " + text);
        chat.NativeReplyReady += text => output.Enqueue("native: " + text);
        chat.UtteranceIgnored += () => ignored++;
        chat.Start();
        var session = await opened.Task.WaitAsync(Timeout);
        chat.RequestSend(new(session.Id, "One", [], FreeMic: freeMic));
        Assert.True(await chat.SteerAsync(new(session.Id, "Two", [], FreeMic: true)));
        Assert.True(await chat.SteerAsync(new(session.Id, "Three", [], FreeMic: true)));
        Item(Noise);
        Item(Tool("j", "ignore_utterance", "Noise"));
        Item(Answer(bareMarker ? CodexPresentation.IgnoreTool : "Ignored."));
        server.Notify("turn/completed", new { threadId = "t1", turn = new { id = "turn1", status = "completed" } });
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal(freeMic || bareMarker ? [] : ["shown: Ignored.", "voice: Ignored.", "native: Ignored."], output.Where(x => x != "native: "));
        Assert.Equal(freeMic ? 3 : 2, ignored);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)] // Codex refuses.
    [InlineData(false, false, false)] // Typed.
    public async Task IgnoredFreeMicMessagesAreDeletedFromTheChat(bool freeMic, bool refuses, bool expected)
    {
        var turns = new List<object>();
        Server? server = null;
        server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/read": return new { thread = new { id = "t1", cwd = LocalProjects.CodexFolder } };
                case "thread/turns/list": return new { data = turns.ToArray() };
                case "thread/loaded/list": return new { data = new[] { "t1" } };
                case "thread/queue/add": return Queued(data.Str("clientUserMessageId"), data);
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/queue/start":
                    turns.Add(new { id = "turn1", status = "completed", items = new[] { Said("1", "the of seven"), Noise } });
                    server!.Notify("item/completed", new { threadId = "t1", turnId = "turn1", item = Noise });
                    server.Notify("turn/completed", new { threadId = "t1", turn = new { id = "turn1", status = "completed" } });
                    return new { turn = new { id = "turn1" } };
                case "thread/revert": return refuses ? throw new CodexAppServerException("not paginated", refused: true) : new { };
                default: return null;
            }
        });
        await using var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server)) { EnablePresentation = true, RestoreChat = "t1" };
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.Start();
        chat.RequestSend(new((await opened.Task.WaitAsync(Timeout)).Id, "the of seven", [], FreeMic: freeMic));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal(expected, server.Called("thread/revert"));
        if (expected) Assert.Equal("turn1", server.Calls.Single(c => c.Method == "thread/revert").Params.Str("beforeTurnId"));
    }

    [Fact]
    public async Task SaysWhenCodexPausedElsewhereTheQueueAfterAnInterruptedTask()
    {
        string? clientId = null;
        var resumed = false;
        var old = Turn("interrupted", "Old", "old", "Partial");
        await using var server = new Server((method, data) => method switch
        {
            "thread/list" => new { data = new[] { Thread([old]) } },
            "thread/read" => new { thread = Thread([old]) },
            "thread/turns/list" => new { data = Volatile.Read(ref resumed) ? new[] { Turn("completed", "Hi", clientId, "Done"), old } : [old] },
            "thread/queue/add" => Queued(clientId = data.Str("clientUserMessageId"), data),
            "thread/queue/list" => new { data = new[] { new { id = "q1" } } },
            "thread/resume" => throw new CodexAppServerException("thread t1 already has an active writer", refused: true),
            _ => null
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        await using var cleanup = chat;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activity = new List<string>();
        chat.ResponseChanged += (state, _) =>
        {
            if (state.Length > 0) activity.Add(state);
            if (state == CodexAppServerBackend.PausedElsewhere) Volatile.Write(ref resumed, true);
        };
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", []));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal([CodexAppServerBackend.PausedElsewhere, "Waiting for the reply…"], activity.SkipWhile(a => a != CodexAppServerBackend.PausedElsewhere));
    }

    /// <summary>Codex Desktop has the chat open. It would run each message itself, and nothing could join its reply.</summary>
    [Fact]
    public async Task FollowUpsJoinTheReplyInACopyWhenCodexDesktopHasTheChat()
    {
        Server? server = null;
        void Say(string item, string text) => server!.Notify("item/agentMessage/delta", new { threadId = "copy", turnId = "turn1", itemId = item, delta = text });
        server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/read": return new { thread = Thread([]) };
                case "thread/turns/list": return new { data = new[] { Turn("completed", "Before", "old", "Earlier") } };
                case "thread/loaded/list": return new { data = new[] { "copy" } };
                case "thread/resume" when data.Str("threadId") == "t1":
                    throw new CodexAppServerException("thread t1 already has an active writer", refused: true);
                case "thread/fork": return new { thread = new { id = "copy", name = "Example chat", cwd = Folder } };
                case "thread/queue/add": return Queued(data.Str("clientUserMessageId"), data);
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/queue/start":
                    Say("a", "Working.");
                    return new { turn = new { id = "turn1" } };
                case "turn/steer": return new { turnId = "turn1" };
                default: return null;
            }
        });
        await using var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server)) { EnablePresentation = true, RestoreChat = "t1" };
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessions = 0;
        var saved = "";
        var notices = new List<string>();
        chat.SessionChanged += s => { if (s == null) return; sessions++; opened.TrySetResult(s); };
        chat.ChatOpened += id => saved = id;
        chat.Notice += notices.Add;
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        var voice = new List<string>();
        chat.AnswerRestarted += _ => voice.Add("restarted");
        chat.LocalVoiceUpdated += (text, _) => voice.Add(text);
        chat.Start();
        var session = await opened.Task.WaitAsync(Timeout);

        chat.RequestSend(new(session.Id, "First", [], FreeMic: true));
        Assert.True(await chat.SteerAsync(new(session.Id, "Second", [], FreeMic: true) { Handover = "Something is open." }));
        Assert.True(await chat.SteerAsync(new(session.Id, "Third", [], FreeMic: true)));
        // Both arrived while the reply was still being written.
        Assert.False(done.Task.IsCompleted);
        Say("b", "All three.");
        server.Notify("turn/completed", new { threadId = "copy", turn = new { id = "turn1", status = "completed" } });
        Assert.True(await done.Task.WaitAsync(Timeout));

        var steered = server.Calls.Where(c => c.Method == "turn/steer").Select(c => c.Params).ToList();
        // The new answer comes after both, and nothing said before them is repeated.
        Assert.Equal(["restarted", "restarted"], voice[..2]);
        Assert.StartsWith("All three.", Assert.Single(voice[2..]));
        Assert.Equal([HandoverNote.Add("Second", "Something is open."), "Third"], steered.Select(s => Assert.Single(s.Items("input")).Str("text")));
        Assert.All(steered, s => Assert.Equal("copy", s.Str("threadId")));
        Assert.Equal("copy", Assert.Single(server.Calls, c => c.Method == "thread/queue/add").Params.Str("threadId"));
        var fork = Assert.Single(server.Calls, c => c.Method == "thread/fork").Params;
        Assert.Equal("t1", fork.Str("threadId"));
        Assert.Equal(JsonValueKind.Object, fork.Prop("config").Prop("mcp_servers").ValueKind);
        // The same conversation goes on, and opens again next time.
        Assert.Equal(("copy", 1), (saved, sessions));
        Assert.Equal([CodexAppServerBackend.Copied], notices);

        // The next message stays in the copy.
        chat.RequestSend(new(session.Id, "Fourth", []));
        for (var i = 0; i < 200 && server.Calls.Count(c => c.Method == "thread/queue/add") < 2; i++) await Task.Delay(20);
        Assert.Equal("copy", server.Calls.Last(c => c.Method == "thread/queue/add").Params.Str("threadId"));
        Assert.Single(server.Calls, c => c.Method == "thread/fork");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutACopyEachMessageStillArrivesOnceAndInOrder(bool desktopIsReplying)
    {
        var turns = new List<object>();
        var gate = new object();
        if (desktopIsReplying) turns.Add(Running(Turn("interrupted", "Typed in Desktop", "typed", "Working")));
        var server = new Server((method, data) =>
        {
            lock (gate)
                switch (method)
                {
                    case "thread/read": return new { thread = Thread([]) };
                    case "thread/turns/list": return new { data = turns.ToArray() };
                    case "thread/resume": throw new CodexAppServerException("thread t1 already has an active writer", refused: true);
                    case "thread/fork": throw new CodexAppServerException("cannot copy", refused: true);
                    case "thread/queue/add":
                        var text = data.Items("input").First().Str("text");
                        var clientId = data.Str("clientUserMessageId");
                        if (desktopIsReplying && turns.Count == 1) turns[0] = Turn("completed", "Typed in Desktop", "typed", "Done");
                        turns.Insert(0, Turn("completed", text, clientId, "Reply to " + text));
                        return Queued(clientId, data);
                    default: return null;
                }
        });
        await using var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server)) { EnablePresentation = true, RestoreChat = "t1" };
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> done = new();
        chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
        chat.SendFinished += (ok, _, error) => { if (!ok) done.TrySetException(new Exception(error)); };
        chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
        chat.Start();
        var session = await opened.Task.WaitAsync(Timeout);
        foreach (var text in new[] { "First", "Second" })
        {
            done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.RequestSend(new(session.Id, text, []));
            Assert.True(await done.Task.WaitAsync(Timeout));
        }
        var added = server.Calls.Where(c => c.Method == "thread/queue/add").Select(c => c.Params).ToList();
        Assert.Equal(["First", "Second"], added.Select(a => a.Items("input").First().Str("text")));
        Assert.All(added, a => Assert.Equal("t1", a.Str("threadId")));
        // While Desktop still replies, a copy would miss that reply. The second message may try one.
        Assert.Equal(desktopIsReplying ? 1 : 2, server.Calls.Count(c => c.Method == "thread/fork"));
    }

    [Fact]
    public async Task KeepsWaitingWhenCodexDesktopOwnsTheChat()
    {
        var started = 0;
        string? clientId = null;
        var server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = new[] { Thread([]) } };
                // Codex Desktop picks the message up late, after Skyreach's resume was refused.
                case "thread/read":
                    return new { thread = Thread(clientId != null && Volatile.Read(ref started) > 0
                        ? [Turn("completed", "Hi", clientId, "From Desktop")] : []) };
                case "thread/queue/add": return Queued(clientId = data.Str("clientUserMessageId"), data);
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/resume":
                    Interlocked.Increment(ref started);
                    throw new CodexAppServerException("thread t1 already has an active writer", refused: true);
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = "";
        chat.ResponseChanged += (_, text) => { if (text.Length > 0) reply = text; };
        chat.ResponseFinished += (success, _) => done.TrySetResult(success);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", []));

        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal("From Desktop", reply);
        Assert.Equal(1, started);
        Assert.False(server.Called("thread/queue/start"));
        await chat.DisposeAsync();
    }

    [Fact]
    public async Task InterruptsTheOwnedTurnBeforeSendingAFollowUpFromItsCompletionHandler()
    {
        Server? server = null;
        var submissions = 0;
        server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = new[] { Thread([]) } };
                case "thread/read": return new { thread = Thread([]) };
                case "thread/turns/list": return new { data = Array.Empty<object>() };
                case "thread/loaded/list": return new { data = new[] { "t1" } };
                case "thread/queue/add":
                    submissions++;
                    return Queued(data.Str("clientUserMessageId"), data);
                case "thread/queue/list": return new { data = new[] { new { id = "q1" } } };
                case "thread/queue/start":
                    var id = $"turn{submissions}";
                    if (submissions > 1)
                    {
                        server!.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = "turn1", itemId = "a", delta = "Late." });
                        server.Notify("turn/completed", new { threadId = "t1", turn = new { id = "turn1", status = "interrupted" } });
                    }
                    server!.Notify("item/agentMessage/delta", new { threadId = "t1", turnId = id, itemId = "a",
                        delta = submissions == 1 ? "Partial." : "New answer." });
                    if (submissions > 1)
                        server.Notify("turn/completed", new { threadId = "t1", turn = new { id, status = "completed" } });
                    return new { turn = new { id } };
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        await using var cleanup = chat;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replies = new List<string>();
        var speech = new List<string>();
        chat.SendFinished += (ok, _, error) => { if (!ok) done.TrySetException(new Exception(error)); };
        chat.ResponseChanged += (_, text) =>
        {
            if (text.Length > 0) replies.Add(text);
            if (text == "Partial.") chat.RequestStopReply();
        };
        chat.LocalVoiceUpdated += (text, _) => speech.Add(text);
        chat.ResponseFinished += (ok, message) =>
        {
            if (message == "Stopped" && submissions == 1)
                chat.RequestSend(new ChatRequest(session.Id, "New question", [[1, 2, 3]]));
            else done.TrySetResult(ok);
        };
        chat.RequestSend(new ChatRequest(session.Id, "First question", []));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal(["Partial.", "New answer."], replies);
        Assert.Equal(["New answer."], speech);
        var calls = server.Calls.Where(c => c.Method is "thread/queue/add" or "turn/interrupt").ToList();
        Assert.Equal(["thread/queue/add", "turn/interrupt", "thread/queue/add"], calls.Select(c => c.Method));
        Assert.Equal("turn1", calls[1].Params.Str("turnId"));
        var input = calls[2].Params.Items("input").ToList();
        Assert.Equal("New question", input[0].Str("text"));
        Assert.Equal("localImage", input[1].Str("type"));
    }

    [Fact]
    public async Task WaitsBehindABusyChatAndWithdrawsOnStop()
    {
        var server = new Server((method, data) => method switch
        {
            "thread/list" => new { data = new[] { Thread([]) } },
            // Codex Desktop is still answering an earlier message.
            "thread/read" => new { thread = Thread([Turn("inProgress", "Earlier", "other")]) },
            "thread/queue/add" => Queued(data.Str("clientUserMessageId"), data),
            "thread/queue/list" => new { data = new[] { new { id = "q1" } } },
            _ => null
        });
        var (chat, session) = await ConnectAsync(server, "t1");
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.ResponseFinished += (_, message) => done.TrySetResult(message);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", []));

        await Task.Delay(CodexAppServerBackend.PickupWait * 4);
        Assert.False(server.Called("thread/queue/start"));
        chat.RequestStopReply();
        Assert.Equal("Stopped", await done.Task.WaitAsync(Timeout));
        Assert.Equal("q1", server.Calls.Single(c => c.Method == "thread/queue/delete").Params.Str("queuedSubmissionId"));
        await chat.DisposeAsync();
    }

    [Theory]
    [InlineData(true, "approval", CodexAppServerBackend.MayNeedApproval)]
    [InlineData(false, "approval", CodexAppServerBackend.MayNeedApproval)]
    [InlineData(true, "long step", CodexAppServerBackend.NoProgress)]
    [InlineData(true, "unknown", CodexAppServerBackend.NoProgress)]
    [InlineData(true, "answer", null)] // Research with full access, and then a long answer.
    [InlineData(false, "answer", null)]
    [InlineData(true, "answer of a chat that can ask", null)]
    public async Task SaysWhenATaskInCodexDesktopMayNeedTheUser(bool ownMessage, string doing, string? expected)
    {
        var wait = CodexAppServerBackend.QuietWait;
        CodexAppServerBackend.QuietWait = TimeSpan.FromMilliseconds(200);
        var file = Path.GetTempFileName();
        File.WriteAllText(file, CodexActivityTests.Turn(doing == "answer" ? "never" : "on-request") + CodexActivityTests.Exec("1", CodexActivityTests.Search) + CodexActivityTests.Output("1") + doing switch
        {
            "approval" => CodexActivityTests.Exec("2", CodexActivityTests.Commit), "long step" => CodexActivityTests.Exec("2", "dotnet test"), _ => ""
        });
        try
        {
            string? clientId = null;
            var quiet = System.Diagnostics.Stopwatch.StartNew();
            var approved = false;
            // Either Desktop runs this message, or an earlier task there holds it back.
            object[] Turns() => clientId == null ? [] : Volatile.Read(ref approved) || expected == null && quiet.ElapsedMilliseconds > 1000
                ? [Turn("completed", "Hi", clientId, "Done")]
                : [ownMessage ? Turn("inProgress", "Hi", clientId) : Turn("inProgress", "Earlier", "other")];
            object Add(JsonElement data)
            {
                quiet.Restart();
                return Queued(clientId = data.Str("clientUserMessageId"), data);
            }
            await using var server = new Server((method, data) => method switch
            {
                "thread/list" => new { data = new[] { Thread([]) } },
                "thread/read" => new { thread = new { id = "t1", name = "Example chat", cwd = Folder, path = doing == "unknown" ? null : file, turns = Turns() } },
                "thread/turns/list" => new { data = Turns() },
                "thread/items/list" => new { data = Volatile.Read(ref approved)
                    ? new object[] { new { item = new { type = "agentMessage", id = "a0", text = "Done" } } } : [] },
                "thread/queue/add" => Add(data),
                "thread/queue/list" => new { data = new[] { new { id = "q1" } } },
                _ => null
            });
            var (chat, session) = await ConnectAsync(server, "t1");
            await using var cleanup = chat;
            var notices = new List<string>();
            chat.Notice += text =>
            {
                notices.Add(text);
                if (text.Length > 0) Volatile.Write(ref approved, true);
            };
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            chat.ResponseFinished += (ok, _) => done.TrySetResult(ok);
            chat.RequestSend(new ChatRequest(session.Id, "Hi", []));
            Assert.True(await done.Task.WaitAsync(Timeout));
            // It goes away once the task continues.
            Assert.Equal(expected == null ? [] : [expected, ""], notices);
        }
        finally
        {
            CodexAppServerBackend.QuietWait = wait;
            File.Delete(file);
        }
    }

    private static void AssertNoMemoryOfItsOwn(JsonElement parameters)
    {
        var config = parameters.Prop("config");
        Assert.False(config.Prop("memories.use_memories").GetBoolean());
        Assert.False(config.Prop("memories.generate_memories").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreloadingAfterRestoreRegistersSkyreachWithoutChangingChats(bool failOnce)
    {
        object? project = null;
        var attempts = 0;
        object Create(JsonElement data)
        {
            if (++attempts == 1 && failOnce) throw new CodexAppServerException("Unavailable", refused: true);
            project = new { id = "local", name = data.Str("name"), roots = data.Prop("roots"), metadata = data.Prop("metadata") };
            return new { project };
        }
        var server = new Server((method, data) => method switch
        {
            "thread/list" => new { data = new[] { Thread([]) } },
            "thread/read" => new { thread = Thread([]) },
            "project/list" when project != null => new { data = new[] { project } },
            "project/create" => Create(data),
            _ => null
        });
        var (chat, restored) = await ConnectAsync(server, "t1", Skyreach.Core.Configuration.ChatPrompt.Default("zh"));
        await using var cleanup = chat;
        Assert.Equal(Folder, restored.Project!.Id);
        Assert.Equal(1, attempts);
        var reconnected = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += session => { if (session != null) reconnected.TrySetResult(session); };
        chat.RequestReconnect();
        Assert.Equal(restored.Project, (await reconnected.Task.WaitAsync(Timeout)).Project);
        Assert.NotNull(project);
        Assert.Equal(failOnce ? 2 : 1, attempts);
        Assert.All(server.Calls.Where(c => c.Method == "project/create"),
            c => Assert.Equal("Skyreach (Auto-managed)", c.Params.Str("name")));
        Assert.False(server.Called("thread/start"));
        Assert.False(server.Called("thread/queue/add"));
    }

    [Fact]
    public async Task DeletedProjectKeysAreSkippedOnlyForConfirmedDeletions()
    {
        await using var chat = new CodexAppServerBackend();
        var project = chat.SkyreachProject();
        var key = "skyreach-local-" + LocalProjects.Fingerprint(project.Id.ToUpperInvariant());
        var server = new Server((method, data) =>
        {
            if (method != "project/create") return null;
            var requested = data.Str("idempotencyKey");
            if (requested == key || requested == key + "-1")
                throw new CodexAppServerException($"idempotency key refers to deleted project: {requested}", true, -32602);
            return null;
        });
        Assert.Equal("local-id", await CodexProjects.EnsureAsync(server, project, CancellationToken.None));
        Assert.Equal([key, key + "-1", key + "-2"], server.Calls.Where(c => c.Method == "project/create")
            .Select(c => c.Params.Str("idempotencyKey")));

        var refused = new Server((method, _) => method == "project/create"
            ? throw new CodexAppServerException("Invalid project root", true, -32602) : null);
        await Assert.ThrowsAsync<CodexAppServerException>(() => CodexProjects.EnsureAsync(refused, project, CancellationToken.None));
        Assert.Single(refused.Calls, c => c.Method == "project/create");
    }

    [Fact]
    public async Task RepairsOnlyTheNameOfTheManagedProjectAndReusesItsId()
    {
        await using var chat = new CodexAppServerBackend();
        var local = chat.SkyreachProject();
        var roots = new[] { new { path = local.Id } };
        var managed = new { id = "managed", name = "Old title", roots, metadata = new { source = "skyreach" } };
        var server = new Server((method, _) => method switch
        {
            "project/list" => new { data = new object[] { new { id = "personal", name = "My folder", roots }, managed } },
            "project/update" => new { project = managed with { name = local.Name } },
            _ => null
        });
        Assert.Equal("managed", await CodexProjects.EnsureAsync(server, local, CancellationToken.None));
        var update = Assert.Single(server.Calls, c => c.Method == "project/update").Params;
        Assert.Equal("managed", update.Str("projectId"));
        Assert.Equal(local.Name, update.Str("name"));
        Assert.Equal(2, update.EnumerateObject().Count());
        Assert.False(server.Called("project/create"));
    }

    [Fact]
    public async Task OriginalDesktopProjectIsRenamedInPlaceAndHistoryUsesTheSameLabel()
    {
        await using var chat = new CodexAppServerBackend();
        var local = chat.SkyreachProject();
        var original = new { id = "desktop", name = "Skyreach", roots = new[] { new { path = local.Id } } };
        var server = new Server((method, data) => method switch
        {
            "project/list" => new { data = new[] { original } },
            "project/update" => new { project = original with { name = data.Str("name") } },
            _ => null
        });
        Assert.Equal("desktop", await CodexProjects.EnsureAsync(server, local, CancellationToken.None));
        var update = Assert.Single(server.Calls, c => c.Method == "project/update").Params;
        Assert.Equal("Skyreach (Auto-managed)", update.Str("name"));
        Assert.Equal("desktop", update.Str("projectId"));
        Assert.False(server.Called("project/create"));
    }

    [Fact]
    public async Task NewChatsPreferTheDesktopProjectForTheSameLocalPromptFolder()
    {
        string? folder = null;
        const string name = "Skyreach (Auto-managed)";
        var server = new Server((method, data) => method switch
        {
            "project/list" when data.Str("cursor") == "" => new
            {
                data = new object[]
                {
                    new { id = "other", name, roots = new[] { new { path = OtherFolder } } },
                    new { id = "cloud", name, roots = new[] { new { path = folder } },
                        metadata = new Dictionary<string, string> { ["codex.chatGptBacking"] = "linked" } },
                    new { id = "managed", name, roots = new[] { new { path = folder } }, metadata = new { source = "skyreach" } }
                },
                nextCursor = "next"
            },
            "project/list" when data.Str("cursor") == "next" => new
            {
                data = new[] { new { id = "desktop", name, roots = new[] { new { path = folder } } } }
            },
            _ => null
        });
        var (chat, _) = await ConnectAsync(server);
        await using var cleanup = chat;
        chat.OpeningPrompt = Skyreach.Core.Configuration.ChatPrompt.Default("zh");
        folder = chat.SkyreachProject().Id;
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += session => { if (session != null) opened.TrySetResult(session); };
        chat.OpenChat(chat.ProviderId);
        Assert.Equal(name, (await opened.Task.WaitAsync(Timeout)).Project!.Name);
        Assert.False(server.Called("project/create"));
        var start = Assert.Single(server.Calls, c => c.Method == "thread/start").Params;
        Assert.Equal("desktop", start.Str("projectId"));
        Assert.Contains("不复述听错的词", start.Str("developerInstructions"));
    }

    [Fact]
    public async Task NewChatsReuseOneProjectAndKeepTheLatestInstructions()
    {
        var server = new Server((_, _) => null);
        var (chat, initial) = await ConnectAsync(server, prompt: "Give one hint.");
        await using var cleanup = chat;
        Assert.Equal(chat.SkyreachProject(), initial.Project);
        var prepared = Assert.Single(server.Calls, c => c.Method == "project/create").Params;
        Assert.Equal("Skyreach (Auto-managed)", prepared.Str("name"));
        Assert.False(server.Called("thread/start"));
        Assert.False(server.Called("thread/list"));

        var changes = System.Threading.Channels.Channel.CreateUnbounded<ChatSession>();
        chat.SessionChanged += session => { if (session != null) changes.Writer.TryWrite(session); };
        chat.OpenChat(chat.ProviderId);
        var first = await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.Equal(initial.Project, first.Project);
        Assert.True(Directory.Exists(first.Project!.Id));
        chat.OpeningPrompt = "Give two hints.";
        chat.OpenChat(chat.ProviderId);
        var second = await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.Equal(first.Project, second.Project);
        chat.OpeningPrompt = Skyreach.Core.Configuration.ChatPrompt.Default("en");
        chat.OpenChat(chat.ProviderId);
        var third = await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.Equal("Skyreach (Auto-managed)", third.Project!.Name);
        Assert.Equal(first.Project, third.Project);

        var created = server.Calls.Where(c => c.Method == "project/create").Select(c => c.Params).ToList();
        Assert.Equal(4, created.Count);
        Assert.All(created, c => Assert.Equal(prepared.Str("idempotencyKey"), c.Str("idempotencyKey")));
        Assert.Equal(first.Project.Name, created[0].Str("name"));
        Assert.Equal(first.Project.Id, Assert.Single(created[0].Items("roots")).Str("path"));
        Assert.Equal("source", Assert.Single(created[0].Prop("metadata").EnumerateObject()).Name);
        var starts = server.Calls.Where(c => c.Method == "thread/start").Select(c => c.Params).ToList();
        Assert.Equal(3, starts.Count);
        Assert.All(starts, AssertNoMemoryOfItsOwn);
        Assert.Equal("local-id", starts[0].Str("projectId"));
        Assert.Equal(first.Project.Id, starts[0].Str("cwd"));
        Assert.Equal("Give one hint.", starts[0].Str("developerInstructions"));
        Assert.Equal("Give two hints.", starts[1].Str("developerInstructions"));
        Assert.DoesNotContain("Ready", starts[2].Str("developerInstructions"));
        Assert.False(server.Called("thread/queue/add"));
    }

    [Fact]
    public async Task OlderServersCanUseThePromptFolderWithoutNativeProjects()
    {
        var server = new Server((method, _) => method == "project/create"
            ? throw new CodexAppServerException("Missing", refused: true, code: -32601) : null);
        var (chat, initial) = await ConnectAsync(server);
        await using var cleanup = chat;
        var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += session => { if (session != null) opened.TrySetResult(session); };
        chat.OpeningPrompt = "../unsafe";
        chat.OpenChat(chat.ProviderId);
        var project = (await opened.Task.WaitAsync(Timeout)).Project!;
        Assert.True(LocalProjects.IsManaged(project));
        Assert.Equal(Path.GetDirectoryName(chat.SkyreachProject().Id), Path.GetDirectoryName(project.Id));
        var start = Assert.Single(server.Calls, c => c.Method == "thread/start").Params;
        Assert.Equal(project.Id, start.Str("cwd"));
        Assert.False(start.TryGetProperty("projectId", out _));
        AssertNoMemoryOfItsOwn(start);
    }

    [Theory]
    [InlineData("project/create")]
    [InlineData("thread/start")]
    public async Task DraftQuestionIsNotSentToAnUnexpectedLocalProject(string missingLink)
    {
        var server = new Server((method, _) => method switch
        {
            "project/create" when missingLink == method => new { project = new { id = "local-only" } },
            "thread/start" => new { thread = new { id = "unassigned" } },
            _ => null
        });
        var (chat, draft) = await ConnectAsync(server);
        await using var cleanup = chat;
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SendFinished += (_, _, error) => result.TrySetResult(error);
        chat.RequestSend(new(draft.Id, "Question?", []));
        Assert.Equal(CodexProjects.OpenFailed, await result.Task.WaitAsync(Timeout));
        Assert.False(server.Called("thread/queue/add"));
    }

    [Theory]
    [InlineData("en", "Ready")]
    [InlineData("zh", "准备好了")]
    public void ProjectInstructionsOmitTheBuiltInSetupAcknowledgment(string language, string ready)
    {
        var prompt = Skyreach.Core.Configuration.ChatPrompt.Default(language);
        Assert.NotEmpty(prompt);
        Assert.DoesNotContain(ready, prompt);
    }

    [Fact]
    public async Task FirstCodexQuestionUsesThePromptProjectWithoutSendingSetup()
    {
        var turns = new List<object>();
        var server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = Array.Empty<object>() };
                case "thread/start": return new { thread = new { id = "t", projectId = "local-id" } };
                case "thread/read": return new { thread = new { id = "t", turns } };
                case "thread/queue/add":
                    var id = data.Str("clientUserMessageId");
                    turns.Add(Turn("completed", data.Items("input").First().Str("text"), id, "Answer"));
                    return Queued(id, data);
                default: return null;
            }
        });
        var (chat, draft) = await ConnectAsync(server);
        await using var cleanup = chat;
        chat.OpeningPrompt = "Give hints.";
        ChatSession? started = draft;
        chat.SessionChanged += s => started = s;
        var done = System.Threading.Channels.Channel.CreateUnbounded<string>();
        chat.SendFinished += (ok, _, error) => { if (!ok) done.Writer.TryWrite(error); };
        chat.ResponseFinished += (_, error) => done.Writer.TryWrite(error);
        var replies = new List<string>();
        chat.ResponseChanged += (_, reply) => replies.Add(reply);
        foreach (var question in new[] { "Question?", "Another?" })
        {
            chat.RequestSend(new(draft.Id, question, []));
            Assert.Equal("", await done.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
        }
        Assert.Equal(draft.Id, started!.Id);
        Assert.Equal("Skyreach (Auto-managed)", started.Project!.Name);
        var start = Assert.Single(server.Calls, c => c.Method == "thread/start").Params;
        Assert.Equal("local-id", start.Str("projectId"));
        Assert.Equal("Give hints.", start.Str("developerInstructions"));
        Assert.Equal(["Question?", "Another?"], server.Calls.Where(c => c.Method == "thread/queue/add")
            .Select(c => c.Params.Items("input").First().Str("text")));
        Assert.DoesNotContain("Ready", replies);
        Assert.Contains("Answer", replies);
    }

    [Fact]
    public async Task RecentChatsOnlyListAndOpenSkyreachsOwnProject()
    {
        var server = new Server((method, data) => method switch
        {
            "thread/list" => new { data = new object[] { new { id = "t2", name = "Other", cwd = OtherFolder }, new { id = "t3", name = "Unknown" }, Thread([]) } },
            "thread/read" when data.Str("threadId") == "t2" => new { thread = new { id = "t2", name = "Other", cwd = OtherFolder } },
            "thread/read" => new { thread = Thread([Turn("completed", "Earlier", null, "Answer")]) },
            _ => null
        });
        var (chat, draft) = await ConnectAsync(server, prompt: "Give hints.");
        await using var cleanup = chat;
        var loaded = new TaskCompletionSource<IReadOnlyList<RecentChat>>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.RecentChatsLoaded += (_, list, _) => loaded.TrySetResult(list);
        chat.RequestRecentChats(draft.Id);
        var recent = await loaded.Task.WaitAsync(Timeout);
        Assert.Equal(LocalProjects.CodexFolder, Assert.Single(server.Calls, c => c.Method == "thread/list").Params.Str("cwd"));
        Assert.Equal(new RecentChat("Example chat", "t1", false), Assert.Single(recent));

        var changes = System.Threading.Channels.Channel.CreateUnbounded<ChatSession>();
        chat.SessionChanged += session => { if (session != null) changes.Writer.TryWrite(session); };
        var refused = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.OpeningFailed += error => refused.TrySetResult(error);
        chat.OpenRecentChat(draft.Id, new RecentChat("Other", "t2", false));
        Assert.Contains("Skyreach's project", await refused.Task.WaitAsync(Timeout));
        chat.OpenRecentChat(draft.Id, recent[0]);
        var previous = await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.Equal("Answer", previous.History!.Last().Text);

        chat.OpenChat(chat.ProviderId);
        var fresh = await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.Empty(fresh.History!);
        var start = Assert.Single(server.Calls, c => c.Method == "thread/start").Params;
        Assert.Equal(LocalProjects.CodexFolder, start.Str("cwd"));
        Assert.Equal("Give hints.", start.Str("developerInstructions"));
        Assert.False(server.Called("thread/queue/add"));
    }

    [Fact]
    public async Task EmptyManagedDraftSurvivesReconnectAndRejectsStaleMessages()
    {
        var server = new Server((method, _) => method == "thread/list" ? new { data = new[] { Thread([]) } } : null);
        var (chat, draft) = await ConnectAsync(server, prompt: "Give hints.");
        await using var cleanup = chat;
        Assert.Empty(draft.History!);
        var changes = System.Threading.Channels.Channel.CreateUnbounded<ChatSession?>();
        chat.SessionChanged += session => changes.Writer.TryWrite(session);
        chat.RequestReconnect();
        Assert.Null(await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
        var reopened = await changes.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.Equal(chat.SkyreachProject(), reopened!.Project);
        Assert.Empty(reopened.History!);
        var rejected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SendFinished += (_, _, message) => rejected.TrySetResult(message);
        chat.RequestSend(new(draft.Id, "Stale question", []));
        Assert.Contains("changed", await rejected.Task.WaitAsync(Timeout));
        Assert.False(server.Called("thread/list"));
        Assert.False(server.Called("thread/start"));
        Assert.False(server.Called("thread/queue/add"));
    }

    [Fact]
    public async Task SendsTheFirstMessageOfANewChat()
    {
        string? clientId = null;
        var server = new Server((method, data) =>
        {
            switch (method)
            {
                case "thread/list": return new { data = data.Str("cwd").Length > 0 ? Array.Empty<object>() : new[] { Thread([]) } };
                case "thread/start": return new { thread = new { id = "t2", projectId = "local-id" } };
                // A chat without a sent message has no saved turns, and the app server refuses to list them.
                case "thread/read" when data.Prop("includeTurns").ValueKind == JsonValueKind.True && clientId == null:
                    throw new CodexAppServerException("list_turns is not supported yet", refused: true);
                case "thread/read":
                    return new { thread = new { id = "t2", name = "New chat", cwd = Folder,
                        turns = clientId == null ? [] : new[] { Turn("completed", "Hi", clientId, "Welcome") } } };
                case "thread/queue/add": return Queued(clientId = data.Str("clientUserMessageId"), data);
                case "thread/queue/list": return new { data = Array.Empty<object>() };
                default: return null;
            }
        });
        var (chat, session) = await ConnectAsync(server);
        Assert.Equal(chat.SkyreachProject(), session.Project);

        var sent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = "";
        var title = "";
        chat.SendFinished += (success, _, message) => sent.TrySetResult(success ? "" : message);
        chat.ResponseChanged += (_, text) => reply = text;
        chat.ConversationTitleChanged += (_, text) => title = text;
        chat.ResponseFinished += (success, _) => done.TrySetResult(success);
        chat.RequestSend(new ChatRequest(session.Id, "Hi", []));

        Assert.Equal("", await sent.Task.WaitAsync(Timeout));
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal("Welcome", reply);
        Assert.Equal("New chat", title);
        Assert.Equal("t2", server.Calls.Single(c => c.Method == "thread/queue/add").Params.Str("threadId"));
        Assert.Equal("Skyreach (Auto-managed)", Assert.Single(server.Calls, c => c.Method == "project/create").Params.Str("name"));
        Assert.False(Assert.Single(server.Calls, c => c.Method == "thread/start").Params.TryGetProperty("developerInstructions", out _));
        Assert.Equal(Folder, Assert.Single(server.Calls, c => c.Method == "thread/start").Params.Str("cwd"));
        await chat.DisposeAsync();
    }

    [Theory]
    [InlineData("managed")]
    [InlineData("elsewhere")]
    [InlineData("missing")]
    public async Task ReopensOnlyAManagedChatAtStart(string saved)
    {
        var exists = saved == "managed";
        var server = new Server((method, data) => method switch
        {
            "thread/list" => new { data = new[] { Thread([]) } },
            "thread/read" when data.Str("threadId") == "saved" => saved != "missing"
                ? new { thread = new { id = "saved", name = "Saved chat", cwd = exists ? Folder : OtherFolder, turns = new[] { Turn("completed", "Hi", null, "Hello") } } }
                : throw new CodexAppServerException("thread not found: saved", refused: true),
            "thread/read" => new { thread = Thread([]) },
            _ => null
        });
        var opened = new List<string>();
        var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server)) { RestoreChat = "saved" };
        chat.ChatOpened += opened.Add;
        var session = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += s => { if (s != null) session.TrySetResult(s); };
        chat.Start();
        var first = await session.Task.WaitAsync(Timeout);

        Assert.Equal(exists ? "Saved chat" : "", first.Title);
        Assert.Equal(chat.SkyreachProject(), first.Project);
        Assert.False(server.Called("thread/list"));
        Assert.Equal(exists ? 2 : 0, first.History?.Count);
        Assert.Equal(exists ? new[] { "saved" } : [], opened);
        await chat.DisposeAsync();
    }
}

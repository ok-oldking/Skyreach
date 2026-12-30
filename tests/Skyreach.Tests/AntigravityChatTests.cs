using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Antigravity;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

/// <summary>Skyreach's main chat with Antigravity, with a scripted command line program.</summary>
public sealed class AntigravityChatTests : IDisposable
{
    private const string Gemini = "gemini-4-neon-high", Claude = "claude-opus-5-5-high";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Skyreach-AgyChat-");
    private string Folder => Path.Combine(_root.FullName, "Skyreach");
    private string RecoveryFile => Path.Combine(_root.FullName, "open.json");
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));

    static AntigravityChatTests()
    {
        AntigravityBackend.RefusesWithin = TimeSpan.FromMilliseconds(30);
        AntigravityBackend.SettlesWithin = TimeSpan.FromMilliseconds(80);
        AntigravityBackend.StopsWithin = TimeSpan.FromMilliseconds(300);
        AntigravityBackend.StartsWithin = TimeSpan.FromMilliseconds(300);
        AntigravityQueue.Poll = TimeSpan.FromMilliseconds(20);
    }

    /// <summary>The conversations on the disk, as updates that repeat them.</summary>
    private sealed class Saved(string folder) : IAntigravityChats
    {
        public readonly ConcurrentDictionary<string, List<JsonElement>> Chats = new();
        public readonly HashSet<string> Elsewhere = [], Cut = [];
        public List<OtherChat> List(string of) => of != folder ? [] : Chats.Keys.Select(id => new OtherChat("antigravity", id, "Title of " + id[..4], folder, DateTime.UtcNow)).ToList();
        public long? LastStep(string id) => Chats.TryGetValue(id, out var steps) ? steps.Count : -1;
        public readonly ConcurrentDictionary<string, long> Failures = new();
        public long? Failed(string id) => Failures.TryGetValue(id, out var step) && step == LastStep(id) ? step : null;
        public bool Busy(string id) => Elsewhere.Contains(id);
        public bool Answered(string id) => !Cut.Contains(id);
    }

    private sealed class Process(Saved saved) : IAcp
    {
        public readonly List<(string Method, JsonElement Params)> Calls = [];
        private readonly List<TaskCompletionSource<JsonElement>> _open = [];
        public readonly Dictionary<string, AcpException> Refuses = [];
        public string Model = Gemini;
        public bool TakesAudio { get; set; } = true;
        public bool HasEnded { get; set; }
        public bool Disposed, IgnoresCancel;
        /// <summary>The method that it never answers.</summary>
        public string Hangs = "";
        private string _chat = "";
        public event Action<JsonElement>? Updated;
        public event Action<string>? Refused;

        public List<JsonElement> Called(string method) { lock (Calls) return Calls.Where(c => c.Method == method).Select(c => c.Params).ToList(); }
        public string Instructions => Calls.Last(c => c.Method is "session/new" or "session/resume" or "session/load").Params.Prop("_meta").Prop("antigravity").Prop("systemPrompt").Str("append");
        public (string Url, string Key) Server
        {
            get
            {
                var server = Calls.Last(c => c.Method is "session/new" or "session/resume" or "session/load").Params.Items("mcpServers").Single();
                return (server.Str("url"), server.Items("headers").Single().Str("value"));
            }
        }

        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            var data = JsonSerializer.SerializeToElement(parameters);
            lock (Calls) Calls.Add((method, data));
            if (HasEnded) return Task.FromException<JsonElement>(new IOException(AntigravityCli.Ended));
            if (Refuses.TryGetValue(method, out var error)) return Task.FromException<JsonElement>(error);
            switch (method)
            {
                case "session/new":
                    _chat = Guid.NewGuid().ToString();
                    break;
                case "session/load" or "session/resume":
                    _chat = data.Str("sessionId");
                    if (method == "session/load") foreach (var step in saved.Chats[_chat].ToArray()) Updated?.Invoke(step);
                    if (method == Hangs) return Task.Delay(Timeout.Infinite, token).ContinueWith(_ => default(JsonElement), token);
                    break;
                case "session/list" when method == Hangs:
                    return Task.Delay(Timeout.Infinite, token).ContinueWith(_ => default(JsonElement), token);
                case "session/prompt":
                    var prompt = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var steps = saved.Chats.GetOrAdd(_chat, _ => []);
                    // Recordings and pictures are not repeated.
                    foreach (var part in data.Items("prompt").Where(p => p.Str("type") == "text"))
                        steps.Add(Json(new { sessionUpdate = "user_message_chunk", content = new { type = "text", text = part.Str("text") } }));
                    lock (Calls)
                    {
                        _open.LastOrDefault()?.TrySetResult(Json(new { stopReason = "end_turn", usage = new { totalTokens = 5 } }));
                        _open.Add(prompt);
                    }
                    return prompt.Task.WaitAsync(token);
            }
            return Task.FromResult(Json(new { sessionId = _chat, models = new { currentModelId = Model } }));
        }

        public Task NotifyAsync(string method, object parameters)
        {
            lock (Calls) Calls.Add((method, JsonSerializer.SerializeToElement(parameters)));
            if (method == "session/cancel" && !IgnoresCancel) End("cancelled");
            return Task.CompletedTask;
        }

        private int _steps;
        private void Tell(object update)
        {
            var step = Json(update);
            saved.Chats[_chat].Add(step);
            Updated?.Invoke(step);
        }
        public void Say(string text)
        {
            var id = $"step-{++_steps}";
            foreach (var piece in text.Chunk(7)) Tell(new { sessionUpdate = "agent_message_chunk", messageId = id, content = new { type = "text", text = new string(piece) } });
        }
        public void SayChunk(string text, string messageId) =>
            Tell(new { sessionUpdate = "agent_message_chunk", messageId, content = new { type = "text", text } });
        public void Think(string text = "Thinking...") =>
            Updated?.Invoke(Json(new { sessionUpdate = "agent_thought_chunk", content = new { type = "text", text } }));
        public void Call(string tool, string text, string answer = "Skyreach accepted this output.", string server = "skyreach") =>
            BeginCall(tool, text, answer, server)();
        public Action BeginCall(string tool, string text, string answer = "Skyreach accepted this output.", string server = "skyreach")
        {
            var id = $"call-{++_steps}";
            // Both ways in which Antigravity offers the tools of a server.
            var direct = _steps % 2 == 0;
            var name = direct ? $"mcp_{server}_{tool}" : "call_mcp_tool";
            object input = direct ? new { text, toolSummary = "Does it" } : new { ServerName = server, ToolName = tool, Arguments = new { text } };
            Updated?.Invoke(Json(new { sessionUpdate = "tool_call", toolCallId = id, name, status = "in_progress", rawInput = input }));
            return () => Tell(new { sessionUpdate = "tool_call_update", toolCallId = id, name, status = "completed", rawInput = input, rawOutput = answer });
        }
        public void Work() => Updated?.Invoke(Json(new { sessionUpdate = "tool_call", toolCallId = $"call-{++_steps}", name = "run_command", status = "in_progress" }));
        public void Use(int tokens) => Updated?.Invoke(Json(new { sessionUpdate = "usage_update", used = tokens, size = 1_000_000 }));
        public void Name(string title) => Updated?.Invoke(Json(new { sessionUpdate = "session_info_update", title }));
        /// <summary>An error ends the work. A message that joined stays in the queue, and its request gets no answer.</summary>
        public void Fail(string text = "Agent execution terminated due to error.")
        {
            Say($"\n⚠ {text}\n");
            saved.Failures[_chat] = saved.Chats[_chat].Count;
        }
        public void Deny() => Refused?.Invoke("execute");
        public void End(string reason = "end_turn", bool usage = true)
        {
            lock (Calls) _open[^1].TrySetResult(usage ? Json(new { stopReason = reason, usage = new { totalTokens = 5 } }) : Json(new { stopReason = reason }));
        }
        public void Crash()
        {
            HasEnded = true;
            lock (Calls) foreach (var prompt in _open) prompt.TrySetException(new IOException(AntigravityCli.Ended));
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            Crash();
            return ValueTask.CompletedTask;
        }
        private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    }

    private Saved? _disk;
    private Saved Disk => _disk ??= new(Folder);
    private readonly List<Process> _processes = [];
    private Action<Process> _setup = _ => { };
    private readonly Channel<ChatSession> _sessions = Channel.CreateUnbounded<ChatSession>();
    private readonly Channel<(bool Success, string Error)> _sends = Channel.CreateUnbounded<(bool, string)>();
    private readonly Channel<(bool Success, string Error)> _replies = Channel.CreateUnbounded<(bool, string)>();
    private readonly ConcurrentQueue<string> _log = new();
    private readonly ConcurrentQueue<string> _opened = new();
    private volatile string _shown = "";
    private ModelPickerState _picker = ModelPickerState.Empty;
    private const string Listed = "gemini-4-neon-high\tGemini Neon (High)\ngemini-4-neon-medium\tGemini Neon (Medium)\ngemini-4-helium-low\tGemini Helium (Low)\nclaude-opus-5-5-high\tClaude Opus 5.5 (High)\n";

    private AntigravityBackend Start(string restore = "", bool recover = false, ModelChoice? choice = null)
    {
        var backend = new AntigravityBackend(Disk, () => "agy.exe", (folder, _) =>
        {
            Assert.Equal(Folder, folder);
            var process = new Process(Disk);
            _setup(process);
            lock (_processes) _processes.Add(process);
            return Task.FromResult<IAcp>(process);
        }, Folder)
        {
            RestoreChat = restore, OpeningPrompt = "Be brief.", RecoveryFile = recover ? RecoveryFile : null,
            ReadModels = _ => Task.FromResult(AgentModels.Antigravity(Listed))
        };
        backend.Choose(choice);
        backend.SessionChanged += s => { if (s != null) _sessions.Writer.TryWrite(s); };
        backend.SendFinished += (ok, _, error) => _sends.Writer.TryWrite((ok, error));
        backend.ResponseFinished += (ok, error) => _replies.Writer.TryWrite((ok, error));
        backend.ResponseChanged += (_, text) => _shown = text;
        backend.ChatOpened += _opened.Enqueue;
        backend.ModelStateChanged += (_, state) => _picker = state;
        backend.SpeechLineReady += (line, answer) => _log.Enqueue($"{(answer ? "answer" : "early")}: {line}");
        backend.LocalVoiceUpdated += (text, final) => { if (final) _log.Enqueue("voice: " + text.Trim()); };
        backend.VoicePromptUpdated += (_, text) => _log.Enqueue("heard: " + text);
        backend.ConversationTitleChanged += (_, title) => _log.Enqueue("title: " + title);
        backend.AnswerRestarted += _ => _log.Enqueue("restarted");
        backend.UtteranceIgnored += () => _log.Enqueue("ignored");
        backend.Notice += text => _log.Enqueue("notice: " + text);
        backend.OpeningFailed += text => _log.Enqueue("failed: " + text);
        backend.ReplyRecovered += (_, state, _) => _log.Enqueue($"recovered: {state}");
        backend.Start();
        return backend;
    }

    private CancellationToken Token => _timeout.Token;
    private async Task<ChatSession> OpenedAsync() => await _sessions.Reader.ReadAsync(Token);
    private async Task UntilAsync(Func<bool> condition) { while (!condition()) await Task.Delay(10, Token); }
    private Process Newest { get { lock (_processes) return _processes[^1]; } }
    private int Count { get { lock (_processes) return _processes.Count; } }
    private async Task<Process> SentAsync(AntigravityBackend backend, ChatRequest request)
    {
        backend.RequestSend(request);
        var (sent, error) = await _sends.Reader.ReadAsync(Token);
        Assert.True(sent, error);
        return Newest;
    }
    private async Task<(bool Success, string Error)> RepliedAsync(AntigravityBackend backend)
    {
        var reply = await _replies.Reader.ReadAsync(Token);
        await UntilAsync(() => !backend.OwnsRunningTask);
        return reply;
    }

    [Fact]
    public async Task ANewChatStartsWithItsFirstMessageAndTheReadyProcessContinuesIt()
    {
        await using var backend = Start();
        var draft = await OpenedAsync();
        Assert.Equal((Folder, "Antigravity"), (draft.Project!.Id, draft.Project.Source));
        // Started before the first message, because that takes seconds.
        await UntilAsync(() => Count == 1 && Newest.Called("session/list").Count == 1);
        Assert.Empty(Newest.Called("session/new"));

        var process = await SentAsync(backend, new(draft.Id, "Which way?", [[1, 2, 3]]) { Heard = "Hello." });
        Assert.True(backend.OwnsRunningTask);
        Assert.StartsWith("Be brief.", process.Instructions);
        Assert.Contains("display_message", process.Instructions);
        Assert.DoesNotContain("Codex", process.Instructions);
        Assert.Empty(process.Called("session/set_model"));
        var parts = process.Called("session/prompt").Single().Items("prompt").ToList();
        Assert.Equal(["text", "image", "text", "text"], parts.Select(p => p.Str("type")));
        Assert.Equal("image/webp", parts[1].Str("mimeType"));
        Assert.Equal("Which way?", parts[2].Str("text"));
        process.Say("Let me look.");
        process.Call("speak", "Go north.");
        process.Call("display_message", "Go **north** to the bridge.");
        process.Name("The way north");
        process.Say("Told the user to go north.");
        process.End();
        Assert.Equal((true, ""), await RepliedAsync(backend));
        Assert.Equal("Go north to the bridge.", _shown);
        Assert.Equal(["title: Which way?", "early: Let me look.", "answer: Go north.", "title: The way north", "voice: Go north."], _log);
        var id = Assert.Single(_opened);

        _log.Clear();
        Assert.Same(process, await SentAsync(backend, new(draft.Id, "And then?", [])));
        Assert.Single(process.Called("session/new"));
        Assert.Empty(process.Called("session/resume"));
        // Without Skyreach's tools, the answer itself is shown and read.
        process.Say("Cross the bridge.");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.Equal(["voice: Cross the bridge."], _log);

        // Changed instructions only need the chat to be opened again, in the same process.
        backend.OpeningPrompt = "Be long.";
        await SentAsync(backend, new(draft.Id, "Why?", []));
        Assert.StartsWith("Be long.", process.Instructions);
        Assert.Equal((1, 1), (Count, process.Called("session/resume").Count));
        process.Say("Because.");
        process.End();
        await RepliedAsync(backend);

        // The history shows what the overlay showed.
        backend.RequestReconnect();
        var again = await OpenedAsync();
        Assert.Equal(["Which way?", "Go north to the bridge.", "And then?", "Cross the bridge.", "Why?", "Because."], again.History!.Select(m => m.Text));
        var recent = new TaskCompletionSource<IReadOnlyList<RecentChat>>();
        backend.RecentChatsLoaded += (_, chats, _) => recent.TrySetResult(chats);
        backend.RequestRecentChats(again.Id);
        var listed = Assert.Single(await recent.Task.WaitAsync(Token));
        Assert.Equal((id, true), (listed.Target, listed.IsCurrent));
        backend.OpenChat(backend.ProviderId);
        Assert.Empty((await OpenedAsync()).History!);
    }

    [Fact]
    public async Task AChatIsShortenedBetweenMessagesAndAMessageWaitsForIt()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        Assert.False(await backend.CompactAsync());
        var process = await SentAsync(backend, new(chat.Id, "Hello", []) { Handover = "What was said before." });
        Assert.Contains("What was said before.", process.Called("session/prompt").Single().Items("prompt").First().Str("text"));
        process.Use(190_000);
        process.Say("Hi.");
        process.End();
        await RepliedAsync(backend);
        Assert.Equal(190_000, backend.ContextTokens);

        _log.Clear();
        var shortened = backend.CompactAsync();
        await UntilAsync(() => process.Called("session/prompt").Count == 2);
        Assert.Equal("/compact", process.Called("session/prompt")[1].Items("prompt").Single().Str("text"));
        backend.RequestSend(new(chat.Id, "And now?", []));
        await Task.Delay(100, Token);
        Assert.Equal(2, process.Called("session/prompt").Count);
        process.Say("Compacted.");
        // The size of the work itself, not of the chat after it.
        process.Use(191_000);
        process.End();
        Assert.True(await shortened);
        Assert.Equal(0, backend.ContextTokens);
        Assert.True((await _sends.Reader.ReadAsync(Token)).Success);
        // Still the same process, and the chat was not opened again.
        Assert.Equal((1, 0, 3), (Count, process.Called("session/resume").Count, process.Called("session/prompt").Count));
        process.Use(12_000);
        Assert.Equal(12_000, backend.ContextTokens);
        process.Say("Later.");
        process.End();
        await RepliedAsync(backend);
        Assert.Equal(("Later.", "voice: Later."), (_shown, Assert.Single(_log)));

        backend.RequestReconnect();
        Assert.Equal(["Hello", "Hi.", "And now?", "Later."], (await OpenedAsync()).History!.Select(m => m.Text));
    }

    [Fact]
    public async Task StopEndsTheShorteningAndTheNextMessageStartsAnotherProcess()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Hello", []));
        process.Say("Hi.");
        process.End();
        await RepliedAsync(backend);
        process.IgnoresCancel = true;
        var shortened = backend.CompactAsync();
        await UntilAsync(() => process.Called("session/prompt").Count == 2);
        backend.RequestStopReply();
        Assert.False(await shortened);
        var next = await SentAsync(backend, new(chat.Id, "And now?", []));
        Assert.NotSame(process, next);
        next.Say("Later.");
        next.End();
        Assert.True((await RepliedAsync(backend)).Success);
    }

    [Fact]
    public async Task VoiceCorrectionIsNotAnAnswerAndSurvivesReopening()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var stamp = new MessageStamp(DateTimeOffset.Now, MessageInput.Mic);
        var edits = new List<(string, string)>();
        backend.VoiceCorrected += (id, words) => edits.Add((id, words));
        var process = await SentAsync(backend, new(chat.Id, "SS 跟 S 二那个图标", [], FreeMic: true) { Stamp = stamp });
        process.Call("speak", "好的。");
        var finish = process.BeginCall("show_transcript", $"#{stamp.VoiceId} S 跟 SR 那个图标");
        Assert.True(await backend.SteerAsync(new(chat.Id, "Next", [])).WaitAsync(Token));
        finish();
        process.Call("display_message", "Next answer.");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.Equal((stamp.VoiceId, "S 跟 SR 那个图标"), Assert.Single(edits));
        backend.RequestReconnect();
        var again = await OpenedAsync();
        Assert.Equal(["S 跟 SR 那个图标", "好的。", "Next", "Next answer."], again.History!.Select(m => m.Text));
        Assert.Equal("SS 跟 S 二那个图标", again.History![0].OriginalText);
        Assert.Equal(["S 跟 SR 那个图标", "Next"], again.Said);
    }

    [Fact]
    public async Task OnlyAddressedCorrectionsCanReplaceAKnownRecording()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var recording = VoiceMessage.Encode(Enumerable.Range(0, 16000).Select(i => MathF.Sin(i / 9f) / 2).ToArray())!;
        var stamp = new MessageStamp(DateTimeOffset.Now, MessageInput.Mic);
        var process = await SentAsync(backend, new(chat.Id, "Typed", [], recording) { Stamp = stamp, Transcript = "AB store" });
        process.Call("show_transcript", "unrelated");
        process.Call("show_transcript", $"#{stamp.VoiceId} AB store");
        process.Call("show_transcript", $"#{stamp.VoiceId} App Store");
        process.Call("display_message", "OK");
        process.End();
        await RepliedAsync(backend);
        Assert.DoesNotContain(_log, line => line.Contains("unrelated"));
        backend.RequestReconnect();
        var message = (await OpenedAsync()).History![0];
        Assert.Equal(("App Store\nTyped", "AB store\nTyped"), (message.Text, message.OriginalText));
    }

    [Fact]
    public async Task ARecordingGoesToTheModelAndItsTranscriptBecomesTheMessage()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var recording = VoiceMessage.Encode(Enumerable.Range(0, 16000).Select(i => MathF.Sin(i / 9f) / 2).ToArray())!;
        var stamp = new MessageStamp(DateTimeOffset.Now, MessageInput.Voice);
        var process = await SentAsync(backend, new(chat.Id, "Typed as well", [], recording) { Stamp = stamp });
        var parts = process.Called("session/prompt").Single().Items("prompt").ToList();
        Assert.Equal(["audio", "text", "text"], parts.Select(p => p.Str("type")));
        Assert.Equal(stamp.Add("Typed as well"), parts[1].Str("text"));
        Assert.Equal("audio/ogg", parts[0].Str("mimeType"));
        Assert.Equal(VoiceMessage.WithoutEmptyEnd(recording), Convert.FromBase64String(parts[0].Str("data")));
        process.Call("show_transcript", "What is this?");
        process.Call("display_message", "A tone.");
        process.End();
        await RepliedAsync(backend);
        Assert.Contains("heard: What is this?\nTyped as well", _log);

        // One that joins the reply, with nothing typed.
        await SentAsync(backend, new(chat.Id, "Go on.", []));
        process.Work();
        Assert.True(await backend.SteerAsync(new(chat.Id, "", [], recording) { Stamp = stamp }).WaitAsync(Token));
        Assert.Contains(process.Called("session/prompt").Last().Items("prompt"), p => p.Str("text") == stamp.Add(""));
        process.Call("show_transcript", "Stop there.");
        process.Say("Stopped there.");
        process.End();
        await RepliedAsync(backend);
        Assert.Contains("heard: Stop there.", _log);
        backend.RequestReconnect();
        Assert.Equal(["What is this?\nTyped as well", "A tone.", "Go on.", "Stop there.", "Stopped there."], (await OpenedAsync()).History!.Select(m => m.Text));
    }

    [Fact]
    public async Task AModelThatCannotHearGetsNoRecording()
    {
        _setup = p => p.Model = Claude;
        await using var backend = Start();
        var chat = await OpenedAsync();
        backend.RequestSend(new(chat.Id, "", [], [1]));
        Assert.Equal((false, AntigravityBackend.Deaf), await _sends.Reader.ReadAsync(Token));
        Assert.Empty(Newest.Called("session/prompt"));
        backend.Choose(new("claude-opus-5-5", "high"));
        backend.RequestSend(new(chat.Id, "", [], [1]));
        Assert.Equal((false, AntigravityBackend.Deaf), await _sends.Reader.ReadAsync(Token));
        backend.Choose(new("gemini-4-neon", "high"));
        var process = await SentAsync(backend, new(chat.Id, "", [], [1]));
        Assert.Equal("gemini-4-neon-high", process.Called("session/set_model").Single().Str("modelId"));
        process.Say("I hear you.");
        process.End();
        await RepliedAsync(backend);
    }

    [Fact]
    public async Task WhatAntigravityWritesAsAnErrorIsNoAnswer()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "", [], [1]));
        process.Say("\n⚠ INVALID_ARGUMENT (code 400): The file is corrupted.\n");
        process.End(usage: false);
        Assert.Equal((false, AntigravityBackend.BadRecording), await RepliedAsync(backend));
        await SentAsync(backend, new(chat.Id, "Hello?", []));
        process.Say("\n⚠ RESOURCE_EXHAUSTED (code 429): Your quota resets at 3pm.\n");
        process.End(usage: false);
        Assert.Equal((false, "RESOURCE_EXHAUSTED (code 429): Your quota resets at 3pm."), await RepliedAsync(backend));
        Assert.DoesNotContain(_log, l => l.StartsWith("voice"));
        Assert.Equal("", _shown);
        await SentAsync(backend, new(chat.Id, "Hello?", []));
        process.End();
        Assert.Equal((false, AntigravityBackend.NoAnswer), await RepliedAsync(backend));
        // A real answer can start with the same sign.
        await SentAsync(backend, new(chat.Id, "Warn me.", []));
        process.Say("⚠ Careful.");
        process.Deny();
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.Equal("⚠ Careful.", _shown);
        Assert.Contains("notice: " + AntigravityBackend.RefusedAction, _log);
    }

    [Fact]
    public async Task AMessageJoinsTheReplyAndItsAnswerStartsOver()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Find the bug.", []));
        process.Call("speak", "I am looking.");
        process.Work();
        Assert.True(await backend.SteerAsync(new(chat.Id, "Only in the parser.", []) { Heard = "I am looking." }).WaitAsync(Token));
        process.Call("display_message", "The parser drops a bracket.");
        process.Say("Told the user about the parser.");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.Equal("The parser drops a bracket.", _shown);
        Assert.Equal(["title: Find the bug.", "answer: I am looking.", "restarted", "voice: The parser drops a bracket."], _log);
        // Too late for this turn, so Skyreach sends it afterwards.
        Assert.False(await backend.SteerAsync(new(chat.Id, "Thanks.", [])));

        // One that comes during the last words gets an answer of its own.
        _log.Clear();
        await SentAsync(backend, new(chat.Id, "One?", []));
        process.Say("First answer.");
        Assert.True(await backend.SteerAsync(new(chat.Id, "Two?", [])).WaitAsync(Token));
        process.Say("Second answer.");
        process.End();
        await RepliedAsync(backend);
        Assert.Equal(["voice: First answer.", "restarted", "voice: Second answer."], _log);

        // One that Antigravity refuses leaves the reply alone.
        _log.Clear();
        await SentAsync(backend, new(chat.Id, "Three?", []));
        process.Refuses["session/prompt"] = new(-32602, "no");
        Assert.False(await backend.SteerAsync(new(chat.Id, "Four?", [])).WaitAsync(Token));
        process.Say("Third answer.");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.Equal(["voice: Third answer."], _log);
    }

    [Theory]
    [InlineData("Let me look.")]
    [InlineData("")]
    public async Task ANoteAfterTheWorkHasBegunIsNotReadAloud(string first)
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Find the bug.", []));
        _log.Clear();
        process.Call("set_progress", "Looking");
        if (first.Length > 0) process.Say(first);
        process.Work();
        process.Say("A note.");
        process.Work();
        // The first sentence about an added message is read again.
        Assert.True(await backend.SteerAsync(new(chat.Id, "Only in the parser.", [])).WaitAsync(Token));
        process.Say("Only the parser, then.");
        process.Work();
        process.Say("Another note.");
        process.Work();
        process.Say("Found it.");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.Equal([.. first.Length > 0 ? ["early: " + first] : Array.Empty<string>(), "restarted", "early: Only the parser, then.", "voice: Found it."], _log);

        // speak works at any time.
        _log.Clear();
        await SentAsync(backend, new(chat.Id, "Again.", []));
        process.Work();
        process.Say("A note.");
        process.Call("speak", "Still fine.");
        process.Say("Told the user.");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.Equal(["answer: Still fine.", "voice: Still fine."], _log);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // The last text is then the answer.
    public async Task AWorkingNoteIsHiddenOnceAntigravityHasSpoken(bool displays)
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Fix the layout.", []));
        _log.Clear();
        var output = new ConcurrentQueue<string>();
        backend.ResponseChanged += (_, text) => output.Enqueue(text);
        backend.InterimReply += m => output.Enqueue("interim: " + m.Text);
        process.Say("Let me look.");
        process.Call("speak", "I send it on.");
        process.Work();
        Assert.Equal(["Let me", "Let me look.", "interim: Let me look.", "interim: I send it on."], output.Distinct());
        output.Clear();
        process.Say("Now the layout task goes back in.");
        process.Work();
        Assert.True(await backend.SteerAsync(new(chat.Id, "Hurry.", [])).WaitAsync(Token));
        process.Work();
        process.Say("Hurrying, then.");
        process.Work();
        Assert.Empty(output);
        process.Call("speak", "It is on its way.");
        process.Say("Another note.");
        process.Work();
        Assert.Equal(["interim: It is on its way."], output);
        output.Clear();
        if (displays) process.Call("display_message", "The task runs again.");
        process.Say("Told the user.");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.Equal([displays ? "The task runs again." : "Told the user."], output);
        Assert.Equal(["early: Let me look.", "answer: I send it on.", "restarted", "answer: It is on its way.", "voice: It is on its way."], _log);
    }

    [Fact]
    public async Task AMessageThatAnErrorLeftBehindIsAnsweredWithoutAnotherOne()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Find the bug.", []));
        process.Work();
        Assert.True(await backend.SteerAsync(new(chat.Id, "Yes, go on.", [])).WaitAsync(Token));
        process.Fail();
        await UntilAsync(() => process.Called("session/prompt").Count == 3);
        var prompts = process.Called("session/prompt").Select(p => p.Items("prompt").First().Str("text")).ToList();
        // Antigravity still has the message, so only a note goes there.
        Assert.Equal(["Find the bug.", "Yes, go on.", AntigravityQueue.Wake], prompts);
        Assert.True(backend.OwnsRunningTask);
        // The old error does not count again.
        await Task.Delay(200, Token);
        Assert.Equal(3, process.Called("session/prompt").Count);
        Assert.True(await backend.SteerAsync(new(chat.Id, "And hurry.", [])).WaitAsync(Token));
        process.Say("Went on.");
        process.End();
        Assert.Equal((true, ""), await RepliedAsync(backend));
        Assert.Equal("Went on.", _shown);
        Assert.Equal(["title: Find the bug.", "restarted", "restarted", "voice: Went on."], _log);
        backend.RequestReconnect();
        var history = (await OpenedAsync()).History!.Select(m => m.Text).ToList();
        Assert.Equal(["Find the bug.", "Yes, go on.", "And hurry.", "Went on."], history.Where(t => !t.Contains('⚠')));
        Assert.DoesNotContain(history, t => t.Contains(AntigravityQueue.RetryNote));
    }

    [Theory]
    [InlineData(true)]  // Antigravity answers the note with the error.
    [InlineData(false)] // It leaves the note behind as well.
    public async Task AnErrorThatComesAgainEndsTheReply(bool answers)
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Find the bug.", []));
        process.Work();
        Assert.True(await backend.SteerAsync(new(chat.Id, "Yes, go on.", [])).WaitAsync(Token));
        process.Fail();
        await UntilAsync(() => process.Called("session/prompt").Count == 3);
        process.Fail("Still broken.");
        if (answers) process.End(usage: false);
        Assert.Equal((false, "Still broken."), await RepliedAsync(backend));
        Assert.Equal(3, process.Called("session/prompt").Count);
        Assert.DoesNotContain(_log, l => l.StartsWith("voice") || l.StartsWith("early"));
        // The chat goes on as usual.
        await SentAsync(backend, new(chat.Id, "Hello?", []));
        process.Say("Hello.");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
    }

    [Fact]
    public async Task AReplyWithAWaitingMessageCanStillBeStopped()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Find the bug.", []));
        process.Work();
        Assert.True(await backend.SteerAsync(new(chat.Id, "Yes, go on.", [])).WaitAsync(Token));
        backend.RequestStopReply();
        Assert.Equal((false, "Stopped"), await RepliedAsync(backend));
        Assert.Equal(2, process.Called("session/prompt").Count);
    }

    [Fact]
    public async Task IgnoredSpeechIsHiddenAndOnlySkyreachsOwnToolsCount()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Turn on the lights", [], FreeMic: true) { Snapshots = "Pictures 1 to 3" });
        process.Call(CodexPresentation.IgnoreTool, "Talk with someone else");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.Contains("ignored", _log);
        await SentAsync(backend, new(chat.Id, "What is this?", []));
        process.Call("display_message", "Refused", answer: "Tool unavailable or invalid arguments.");
        for (var i = 0; i < 2; i++) process.Call("display_message", "Someone else", server: "other");
        process.Say("A timer.");
        process.End();
        await RepliedAsync(backend);
        Assert.Equal("A timer.", _shown);
        backend.RequestReconnect();
        Assert.Equal(["What is this?", "A timer."], (await OpenedAsync()).History!.Select(m => m.Text));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // Turned into text by a local model.
    public async Task ACommentOnIgnoredSpeechIsNeitherShownNorRead(bool audio)
    {
        var recording = audio ? VoiceMessage.Encode(Enumerable.Range(0, 16000).Select(i => MathF.Sin(i / 9f) / 2).ToArray()) : null;
        await using var backend = Start();
        var chat = await OpenedAsync();
        ChatRequest Heard(string text) => new(chat.Id, audio ? "" : text, [], recording, FreeMic: true);
        var process = await SentAsync(backend, new(chat.Id, "Hello?", []));
        process.Say("Hello.");
        process.End();
        await RepliedAsync(backend);
        _log.Clear();
        _shown = "";

        // As on 2026-12-24: Antigravity took the third and fourth message together, so five messages got four calls.
        await SentAsync(backend, Heard("One"));
        Assert.True(await backend.SteerAsync(Heard("Two")).WaitAsync(Token));
        process.Say("Raid chat.");
        process.Call(CodexPresentation.IgnoreTool, "Raid voice chat");
        Assert.True(await backend.SteerAsync(Heard("Three")).WaitAsync(Token));
        Assert.True(await backend.SteerAsync(Heard("Four")).WaitAsync(Token));
        process.Call(CodexPresentation.IgnoreTool, "Raid voice chat");
        Assert.True(await backend.SteerAsync(Heard("Five")).WaitAsync(Token));
        // A comment before a further call is not worth hearing either.
        process.Say("More raid chat.");
        process.Call(CodexPresentation.IgnoreTool, "Raid voice chat");
        process.Call(CodexPresentation.IgnoreTool, "Raid voice chat");
        process.Say("Ignored stray raid voice chat utterances.");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.DoesNotContain("Ignored", _shown);
        Assert.DoesNotContain(_log, l => l.StartsWith("voice") || l.StartsWith("early") || l.StartsWith("answer"));
        // The overlay learns that the message without a call of its own was ignored as well.
        Assert.Equal(5, _log.Count(l => l == "ignored"));
        backend.RequestReconnect();
        Assert.Equal(["Hello?", "Hello."], (await OpenedAsync()).History!.Select(m => m.Text));
    }

    [Fact]
    public async Task IgnoredSpeechDoesNotTakeAwayARealAnswer()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        ChatRequest Heard(string text) => new(chat.Id, text, [], FreeMic: true);
        async Task<string[]> AfterAsync(ChatRequest first, Action<Process> before, string[] added, Action<Process> after)
        {
            _log.Clear();
            var process = await SentAsync(backend, first);
            before(process);
            foreach (var text in added) Assert.True(await backend.SteerAsync(Heard(text)).WaitAsync(Token));
            after(process);
            process.End();
            Assert.True((await RepliedAsync(backend)).Success);
            return _log.Where(l => l.StartsWith("voice")).ToArray();
        }
        void Noise(Process process) => process.Call(CodexPresentation.IgnoreTool, "Noise");

        // The user typed the question.
        Assert.Equal(["voice: Paris."], await AfterAsync(new(chat.Id, "Capital?", []), _ => { }, ["Noise"], p => { Noise(p); p.Say("Paris."); }));
        Assert.Equal("Paris.", _shown);
        // Antigravity works on what was said before.
        Assert.Equal(["voice: Fixed."], await AfterAsync(Heard("Fix it"), p => p.Work(), ["Noise"], p => { Noise(p); p.Say("Fixed."); }));
        // The last message was a real one.
        Assert.Equal(["voice: Yes."], await AfterAsync(Heard("Noise"), Noise, ["Really?"], p => p.Say("Yes.")));
        // Two came together, and one of them was meant for Antigravity.
        Assert.Equal(["voice: Three."], await AfterAsync(Heard("Noise"), _ => { }, ["What time?"], p => { Noise(p); p.Call("speak", "Three."); p.Say("Told the time."); }));
        Assert.Single(_log, l => l == "ignored");
        // The answer was already on the screen, but not read yet. The comment does not replace it.
        Assert.Equal(["voice: Go north."], await AfterAsync(new(chat.Id, "Where?", []), p => p.Call("display_message", "Go north."), ["Noise"],
            p => { Noise(p); p.Say("Ignored noise."); }));
        Assert.Equal("Go north.", _shown);
        // The same with an answer that was complete.
        Assert.Equal(["voice: Go south."], await AfterAsync(Heard("Where?"), p => p.Say("Go south."), ["Noise"], p => { Noise(p); p.Say("Ignored noise."); }));
        Assert.Equal("Go south.", _shown);
    }

    [Fact]
    public async Task StopIsAskedForAndAProcessThatDoesNotListenIsEnded()
    {
        await using var backend = Start(recover: true);
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Count to a million.", []));
        process.Work();
        Assert.True(File.Exists(RecoveryFile));
        backend.RequestStopReply();
        Assert.Equal((false, "Stopped"), await RepliedAsync(backend));
        Assert.Equal(process.Called("session/prompt").Single().Str("sessionId"), process.Called("session/cancel").Single().Str("sessionId"));
        Assert.False(File.Exists(RecoveryFile) || process.Disposed);
        process.IgnoresCancel = true;
        await SentAsync(backend, new(chat.Id, "Again.", []));
        process.Work();
        backend.RequestStopReply();
        Assert.Equal((false, "Stopped"), await RepliedAsync(backend));
        Assert.True(process.Disposed);
        var next = await SentAsync(backend, new(chat.Id, "Stop at ten.", []));
        Assert.NotSame(process, next);
        Assert.Equal(_opened.Single(), next.Called("session/resume").Single().Str("sessionId"));
        next.Say("Ten.");
        next.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.DoesNotContain(_log, l => l.StartsWith("recovered"));
    }

    [Fact]
    public async Task AReplyThatWasCutOffCanBeContinuedOnce()
    {
        string id;
        await using (var before = Start(recover: true))
        {
            var chat = await OpenedAsync();
            var process = await SentAsync(before, new(chat.Id, "Change the file.", []));
            process.Say("I change it now.");
            id = _opened.Single();
            // Skyreach is killed here.
        }
        Disk.Cut.Add(id);
        while (_replies.Reader.TryRead(out _)) { }
        await using var backend = Start(restore: id, recover: true);
        var session = await OpenedAsync();
        Assert.Equal(["Change the file.", "I change it now."], session.History!.Select(m => m.Text));
        await UntilAsync(() => _log.Contains("recovered: Interrupted"));
        var next = await SentAsync(backend, ChatRequest.Continue(session.Id));
        next.Say("It is changed.");
        next.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.False(File.Exists(RecoveryFile));
        backend.RequestSend(ChatRequest.Continue(session.Id));
        Assert.Equal((false, CodexAppServerBackend.NothingToContinue), await _sends.Reader.ReadAsync(Token));

        // The process alone can end as well.
        _log.Clear();
        await SentAsync(backend, new(session.Id, "One more.", []));
        next.Crash();
        Assert.Equal((false, AntigravityBackend.Failed), await RepliedAsync(backend));
        await UntilAsync(() => _log.Contains("recovered: Interrupted"));
    }

    [Fact]
    public async Task AChatThatWentOnElsewhereIsReadAgainAndABusyOneIsLeftAlone()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "One?", []));
        process.Say("One.");
        process.End();
        await RepliedAsync(backend);
        var id = _opened.Single();
        // A process never sees what another one adds.
        Disk.Chats[id].Add(JsonSerializer.SerializeToElement(new { sessionUpdate = "user_message_chunk", content = new { type = "text", text = "From a terminal" } }));
        var next = await SentAsync(backend, new(chat.Id, "Two?", []));
        Assert.True(process.Disposed);
        Assert.Equal((2, id), (Count, next.Called("session/resume").Single().Str("sessionId")));
        next.Say("Two.");
        next.End();
        await RepliedAsync(backend);
        Disk.Chats[id].Add(JsonSerializer.SerializeToElement(new { }));
        Disk.Elsewhere.Add(id);
        backend.RequestSend(new(chat.Id, "Three?", []));
        Assert.Equal((false, AntigravityBackend.Busy), await _sends.Reader.ReadAsync(Token));
    }

    [Fact]
    public async Task OnlyChatsInItsOwnFolderAreOpenedAndOneThatEndedIsStartedAgain()
    {
        await using var backend = Start(restore: Guid.NewGuid().ToString());
        var chat = await OpenedAsync();
        Assert.Empty(chat.History!);
        Assert.Empty(_opened);
        await UntilAsync(() => Count == 1);
        Newest.HasEnded = true;
        var process = await SentAsync(backend, new(chat.Id, "Hello?", []));
        Assert.Equal(2, Count);
        process.Say("Hello.");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
    }

    [Fact]
    public async Task AProcessThatHangsBeforeAMessageIsReplacedOnce()
    {
        string id;
        // While it gets ready.
        _setup = p => p.Hangs = Count == 0 ? "session/list" : "";
        await using (var before = Start())
        {
            var draft = await OpenedAsync();
            var process = await SentAsync(before, new(draft.Id, "One?", []));
            process.Say("One.");
            process.End();
            await RepliedAsync(before);
            id = _opened.Single();
        }
        // While it reads the history, which must not appear twice.
        var count = Count;
        _setup = p => p.Hangs = Count == count ? "session/load" : "";
        await using var backend = Start(restore: id);
        var chat = await OpenedAsync();
        Assert.Equal(["One?", "One."], chat.History!.Select(m => m.Text));
        Assert.Equal(count + 2, Count);
        // While it opens the chat for a message, which must arrive once.
        Disk.Chats[id].Add(JsonSerializer.SerializeToElement(new { }));
        _setup = p => p.Hangs = Count == count + 2 ? "session/resume" : "";
        var next = await SentAsync(backend, new(chat.Id, "Two?", []));
        Assert.Equal(count + 4, Count);
        lock (_processes) Assert.Equal(1, _processes.Skip(count).Sum(p => p.Called("session/prompt").Count));
        next.Say("Two.");
        next.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.DoesNotContain(_log, l => l.StartsWith("failed"));
        await backend.DisposeAsync(); // And once more at the end.
    }

    [Fact]
    public async Task TheChosenModelIsUsedOrNothingIsSent()
    {
        await using var backend = Start(choice: new("tier:balanced"));
        var chat = await OpenedAsync();
        await UntilAsync(() => _picker.Current == "Gemini Neon");
        var process = await SentAsync(backend, new(chat.Id, "One?", []));
        Assert.Empty(process.Called("session/set_model")); // It runs on that one already.
        process.Say("One.");
        process.End();
        await RepliedAsync(backend);
        foreach (var (choice, problem) in new[] { (new ModelChoice("gemini-gone"), AntigravityBackend.ModelGone), (new ModelChoice("gemini-4-neon", "max"), CodexAppServerBackend.LevelUnfit) })
        {
            backend.Choose(choice);
            backend.RequestSend(new(chat.Id, "Two?", []));
            Assert.Equal((false, problem), await _sends.Reader.ReadAsync(Token));
        }
        // Each level is a model of its own, so without one it takes the level that the settings take.
        backend.Choose(new("gemini-4-neon"));
        await SentAsync(backend, new(chat.Id, "Three?", []));
        Assert.Equal("gemini-4-neon-medium", process.Called("session/set_model").Single().Str("modelId"));
        Assert.Equal("medium", _picker.SelectedThinkingId);
        Assert.Equal(["medium", "high"], _picker.Selected!.Levels.Select(l => l.Id));
        process.Say("Three.");
        process.End();
        await RepliedAsync(backend);
        backend.Choose(new());
        await SentAsync(backend, new(chat.Id, "Four?", []));
        Assert.Equal(Gemini, process.Called("session/set_model").Last().Str("modelId"));
        process.Say("Four.");
        process.End();
        await RepliedAsync(backend);
        process.Refuses["session/set_model"] = new(-32602, "unknown model");
        backend.Choose(new("gemini-4-helium", "low"));
        backend.RequestSend(new(chat.Id, "Five?", []));
        Assert.Equal((false, AntigravityBackend.ModelGone), await _sends.Reader.ReadAsync(Token));
    }

    private sealed class Control : IDesktopControl
    {
        public Task<ToolResult> CallAsync(string name, JsonElement args, Action<string> operating, CancellationToken token) => Task.FromResult(new ToolResult("Windows"));
    }

    [Fact]
    public async Task TheToolsWorkOnlyDuringAReplyAndOnlyWhileTheUserAllowsThem()
    {
        await using var backend = Start();
        backend.Desktop = new Control();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Open the app.", []));
        Assert.Contains("control_window", process.Instructions);
        var (url, key) = process.Server;
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        async Task<JsonElement> Ask(string method, string bearer)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = method == "tools/call" ? OnDemandToolsTests.Call(OnDemandToolsTests.Pc, "list_windows", new { }) : new { } })
            };
            message.Headers.Authorization = AuthenticationHeaderValue.Parse(bearer);
            using var response = await client.SendAsync(message, Token);
            return response.IsSuccessStatusCode ? (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).Prop("result") : JsonSerializer.SerializeToElement(new { code = (int)response.StatusCode });
        }
        async Task<string> Call() => (await Ask("tools/call", key)).Items("content").First().Str("text");
        Assert.Equal("Windows", await Call());
        Assert.Equal(401, (await Ask("tools/call", "Bearer wrong")).Num("code"));
        backend.Desktop = null;
        Assert.NotEqual("Windows", await Call());
        backend.Desktop = new Control();
        process.Say("Done.");
        process.End();
        await RepliedAsync(backend);
        // Between two replies the process stays connected, but can do nothing.
        Assert.NotEqual("Windows", await Call());
        Assert.NotEmpty((await Ask("tools/list", key)).Items("tools"));

        // Antigravity reads the tools only once, so fewer or more of them need a new process with its own key.
        backend.Desktop = null;
        var next = await SentAsync(backend, new(chat.Id, "And now?", []));
        Assert.NotSame(process, next);
        Assert.DoesNotContain("control_window", next.Instructions);
        Assert.Equal(401, (await Ask("tools/list", key)).Num("code"));
        next.Say("Now.");
        next.End();
        await RepliedAsync(backend);
    }

    [Fact]
    public async Task WhatIsAttachedTravelsAndComesBackWithTheHistory()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Read this.", [[1]])
        {
            Attachments = [new(AttachmentKind.Image, "Image 1") { Picture = [1] }, new(AttachmentKind.Text, "Pasted text 1", Text: "Long words")]
        });
        process.Say("Read.");
        process.End();
        await RepliedAsync(backend);
        backend.RequestReconnect();
        var question = (await OpenedAsync()).History![0];
        Assert.Equal(("Read this.", 2, "Long words"), (question.Text, question.Attachments.Count, question.Attachments[1].Text));
    }

    [Fact]
    public async Task TheObserverAsksInAFolderOfItsOwnAndNeverActs()
    {
        Process? process = null;
        var data = "";
        var acts = false;
        var chats = new Saved("");
        await using var observer = new AntigravityObserver
        {
            Connect = (folder, _) =>
            {
                data = folder;
                process = new Process(chats);
                return Task.FromResult<IAcp>(process);
            }
        };
        async Task<string?> Look()
        {
            var look = observer.CheckAsync(new("Watch the boss", "", "", new([1, 2, 3], [])), Token);
            await UntilAsync(() => process?.Called("session/prompt").Count > 0);
            if (acts) process!.Work();
            else
            {
                process!.Say("```json\n{\"reason\":\"Low health\",\"action\":\"notify\",\"message\":\"Heal now.\"}\n```");
                process.End();
            }
            return await look;
        }
        Assert.Equal("Heal now.", await Look());
        Assert.Equal("Low health", observer.LastReason);
        Assert.Empty(process!.Called("session/new").Single().Items("mcpServers"));
        Assert.Equal(["image", "text"], process.Called("session/prompt").Single().Items("prompt").Select(p => p.Str("type")));
        await observer.DisposeAsync();
        Assert.True(process.Disposed);
        Assert.False(Directory.Exists(data));
        (acts, process) = (true, null);
        await Assert.ThrowsAsync<InvalidOperationException>(Look);
        Assert.True(process!.Disposed);
        Assert.False(Directory.Exists(data));
        var command = AntigravityCli.PrivateCommand("agy", "a", "b").ArgumentList;
        Assert.Equal(["acp", "--gemini-dir", "b"], command);
    }

    [Fact]
    public void ARecordingEndsWithAPageThatHasSound()
    {
        var made = VoiceMessage.Encode(Enumerable.Range(0, 32000).Select(i => MathF.Sin(i / 9f) / 2).ToArray())!;
        var clean = VoiceMessage.WithoutEmptyEnd(made);
        Assert.True(clean.Length < made.Length);
        Assert.Equal(4, clean[clean.AsSpan().LastIndexOf("OggS"u8) + 5] & 4);
        // Every sample is still there, and the checksum fits, or the reader would drop the page.
        Assert.Equal(new VoiceCaption(made, "").Decode(Token).Length, new VoiceCaption(clean, "").Decode(Token).Length);
        Assert.Same(clean, VoiceMessage.WithoutEmptyEnd(clean));
        byte[] other = [1, 2, 3];
        Assert.Same(other, VoiceMessage.WithoutEmptyEnd(other));
    }

    [Theory]
    [InlineData("step-late")]
    [InlineData("")]
    public async Task TrailingSummaryAfterJoinedMessageDoesNotLeakIntoEarlySpeech(string trailingMessageId)
    {
        var recording = VoiceMessage.Encode(Enumerable.Range(0, 16000).Select(i => MathF.Sin(i / 9f) / 2).ToArray())!;
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Report task result.", []));
        // Turn 1 presents via speak + display_message, then user joins a voice follow-up before Turn 1's 1-line summary arrives.
        process.Call("speak", "First turn spoken answer.");
        process.Call("display_message", "First turn full display.");
        Assert.True(await backend.SteerAsync(new(chat.Id, "", [], recording, FreeMic: true)).WaitAsync(Token));

        // Turn 1's trailing 1-line history summary arrives AFTER Restart(), with a new or empty messageId.
        const string leakedSummary = "Turn one one-line history summary that must never be spoken.";
        process.SayChunk(leakedSummary[..20], trailingMessageId);
        process.SayChunk(leakedSummary[20..], trailingMessageId);

        // Turn 2 starts with show_transcript, then calls speak + display_message + its own trailing summary.
        process.Call("show_transcript", "Check the second thing too.");
        process.Call("speak", "Second turn spoken answer.");
        process.Call("display_message", "Second turn full display.");
        process.Say("Turn two history summary.");
        process.End();

        Assert.True((await RepliedAsync(backend)).Success);
        Assert.Equal("Second turn full display.", _shown);
        Assert.DoesNotContain(_log, entry => entry.Contains(leakedSummary));
        Assert.DoesNotContain(_log, entry => entry.StartsWith("early:"));
        Assert.Contains("answer: Second turn spoken answer.", _log);
        Assert.Contains("voice: Second turn spoken answer.", _log);
    }

    [Fact]
    public async Task EmptyMessageIdAndLateTrailingSummaryAreBlockedAcrossJoinedTurns()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();

        // 1. Mid-stream unnamed (empty messageId) message interrupted by SteerAsync must not leak remaining chunks into Turn 2.
        var process = await SentAsync(backend, new(chat.Id, "First question.", []));
        process.SayChunk("First half ", "");
        Assert.True(await backend.SteerAsync(new(chat.Id, "Second question.", [])).WaitAsync(Token));
        process.SayChunk("leaked second half.", "");
        process.Think();
        process.Work();
        process.Say("Clean second answer.");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.Equal("Clean second answer.", _shown);
        Assert.DoesNotContain(_log, entry => entry.Contains("leaked second half"));
        Assert.DoesNotContain(_log, entry => entry.StartsWith("early:"));

        // 2. Late trailing summary after speak/display_message, followed by thought and plain-text Turn 2 answer (no tools in Turn 2).
        _log.Clear();
        await SentAsync(backend, new(chat.Id, "Third question.", []));
        process.Call("speak", "Third spoken.");
        process.Call("display_message", "Third displayed.");
        Assert.True(await backend.SteerAsync(new(chat.Id, "Fourth question.", [])).WaitAsync(Token));
        process.Say("Third trailing summary.");
        process.Think();
        process.Say("Fourth plain answer.");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.Equal("Fourth plain answer.", _shown);
        Assert.DoesNotContain(_log, entry => entry.Contains("Third trailing summary"));
        Assert.Equal(["answer: Third spoken.", "restarted", "voice: Fourth plain answer."], _log);

        // 3. Two rapid joins while Turn 1's trailing summary arrives between them must never flush the summary.
        _log.Clear();
        await SentAsync(backend, new(chat.Id, "Fifth question.", []));
        process.Call("speak", "Fifth spoken.");
        process.Call("display_message", "Fifth displayed.");
        Assert.True(await backend.SteerAsync(new(chat.Id, "Sixth A.", [])).WaitAsync(Token));
        process.Say("Fifth trailing summary.");
        Assert.True(await backend.SteerAsync(new(chat.Id, "Sixth B.", [])).WaitAsync(Token));
        process.Call("speak", "Sixth spoken.");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.DoesNotContain(_log, entry => entry.Contains("Fifth trailing summary"));
        Assert.Equal(["answer: Fifth spoken.", "restarted", "restarted", "answer: Sixth spoken.", "voice: Sixth spoken."], _log);

        // 4. Regression guard: Turn 1 presents with no trailing summary, Turn 2 answers directly in plain text with no tools or thought.
        _log.Clear();
        await SentAsync(backend, new(chat.Id, "Seventh question.", []));
        process.Call("speak", "Seventh spoken.");
        process.Call("display_message", "Seventh displayed.");
        Assert.True(await backend.SteerAsync(new(chat.Id, "Eighth question.", [])).WaitAsync(Token));
        process.Say("Eighth direct answer.");
        process.End();
        Assert.True((await RepliedAsync(backend)).Success);
        Assert.Equal("Eighth direct answer.", _shown);
        Assert.Equal(["answer: Seventh spoken.", "restarted", "voice: Eighth direct answer."], _log);
    }

    public void Dispose()
    {
        _timeout.Dispose();
        _root.Delete(recursive: true);
    }
}

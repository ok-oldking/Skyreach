using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;

namespace Skyreach.Tests;

/// <summary>Skyreach's main chat with Claude Code, with a scripted command line.</summary>
public sealed class ClaudeChatTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Skyreach-ClaudeChat-");
    private string Folder => Path.Combine(_root.FullName, "Skyreach");
    private string RecoveryFile => Path.Combine(_root.FullName, "open.json");
    private string Chats => _root.CreateSubdirectory("projects/" + string.Concat(Folder.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'))).FullName;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));

    /// <summary>One started process. It writes the transcript as Claude Code does.</summary>
    private sealed class Process(ProcessStartInfo command, string first, ClaudeInput more, Func<JsonElement, bool> accept, string chats)
    {
        public readonly ProcessStartInfo Command = command;
        public readonly JsonElement First = JsonSerializer.Deserialize<JsonElement>(first);
        public readonly string Instructions = Value(command, "--append-system-prompt-file") is { Length: > 0 } file ? File.ReadAllText(file) : "";
        public string Id => Value(Command, "--session-id") is { Length: > 0 } id ? id : Value(Command, "--resume");
        public readonly ClaudeInput More = more;
        private int _messages;

        public static string Value(ProcessStartInfo command, string option) =>
            command.ArgumentList.SkipWhile(a => a != option).Skip(1).FirstOrDefault() ?? "";

        private void Save(object row) => File.AppendAllText(Path.Combine(chats, Id + ".jsonl"), JsonSerializer.Serialize(row) + "\n");
        private string _last = "";
        private string Next()
        {
            var id = Guid.NewGuid().ToString();
            (_last, var parent) = (id, _last);
            _parent = parent.Length == 0 ? null : parent;
            return id;
        }
        private string? _parent;

        public bool Row(object row)
        {
            var json = JsonSerializer.SerializeToElement(row);
            ClaudeCli.RequireFullAccess(json);
            var finished = accept(json);
            More.Accept(json);
            if (finished) More.Finish();
            return finished;
        }

        public void Init(string mode = "bypassPermissions", string model = "claude-opus-5-6")
        {
            Row(new { type = "system", subtype = "hook_started", session_id = Id });
            Row(new { type = "system", subtype = "init", session_id = Id, permissionMode = mode, model, mcp_servers = new[] { new { name = "skyreach", status = "pending" } } });
            User(First);
        }

        public void User(JsonElement message)
        {
            var path = Path.Combine(chats, Id + ".jsonl");
            if (_last.Length == 0 && File.Exists(path))
                _last = File.ReadLines(path).Select(l => JsonSerializer.Deserialize<JsonElement>(l).Str("uuid")).LastOrDefault(i => i.Length > 0) ?? "";
            _parent = _last.Length == 0 ? null : _last;
            _last = message.Str("uuid");
            Save(new { type = "user", uuid = _last, parentUuid = _parent, sessionId = Id, cwd = Command.WorkingDirectory, message = message.Prop("message") });
        }

        public void Joined(string id, JsonElement message)
        {
            var row = Next();
            Save(new { type = "attachment", uuid = row, parentUuid = _parent, sessionId = Id,
                attachment = new { type = "queued_command", commandMode = "prompt", source_uuid = id, prompt = message.Prop("message").Prop("content") } });
        }

        /// <summary>Claude Code tells the chat that a command in the background has ended.</summary>
        public void Notified()
        {
            var row = Next();
            Save(new { type = "user", uuid = row, parentUuid = _parent, sessionId = Id, origin = new { kind = "task-notification" }, message = new { role = "user", content = "<task-notification>\nx\n</task-notification>" } });
        }

        public void Find() => Row(new
        {
            type = "assistant", session_id = Id, message = new { id = "found", model = "claude-opus-5-6", content = new[] { new { type = "tool_use", id = "f", name = "ToolSearch" } } }
        });

        public void Say(string text, bool more = false, params (string Id, string Tool, object Input)[] calls)
        {
            var id = $"msg_{++_messages}";
            Row(new { type = "stream_event", session_id = Id, @event = new { type = "message_start", message = new { id } } });
            foreach (var piece in text.Chunk(7))
                Row(new { type = "stream_event", session_id = Id, @event = new { type = "content_block_delta", delta = new { type = "text_delta", text = new string(piece) } } });
            var stop = more || calls.Length > 0 ? "tool_use" : "end_turn";
            var content = new List<object>();
            if (text.Length > 0) content.Add(new { type = "text", text });
            content.AddRange(calls.Select(c => new { type = "tool_use", id = c.Id, name = c.Tool is "Bash" or "ToolSearch" ? c.Tool : "mcp__skyreach__" + c.Tool, input = c.Input }));
            Row(new { type = "assistant", session_id = Id, message = new { id, model = "claude-opus-5-6", content } });
            Row(new { type = "stream_event", session_id = Id, @event = new { type = "message_delta", delta = new { stop_reason = stop } } });
            Save(new { type = "assistant", uuid = Next(), parentUuid = _parent, sessionId = Id, message = new { id, model = "claude-opus-5-6", stop_reason = stop, content } });
        }

        public void Result(string call, string text = "Skyreach accepted this output.", bool error = false)
        {
            var message = new { content = new[] { new { type = "tool_result", tool_use_id = call, is_error = error, content = new[] { new { type = "text", text } } } } };
            Row(new { type = "user", session_id = Id, message });
            Save(new { type = "user", uuid = Next(), parentUuid = _parent, sessionId = Id, message });
        }

        public void Call(string tool, string text, string say = "", string answer = "Skyreach accepted this output.")
        {
            var id = Guid.NewGuid().ToString();
            Say(say, calls: (id, tool, new { text }));
            Result(id, answer, answer != "Skyreach accepted this output.");
        }

        /// <summary>The same for a tool that is offered only through use_tool.</summary>
        public void CallLater(string tool, string text)
        {
            var id = Guid.NewGuid().ToString();
            Say("", calls: (id, "use_tool", new { tool, arguments = new { text }, guide = "x" }));
            Result(id, "Skyreach accepted this output.", false);
        }

        public bool End(string text = "") => Row(new { type = "result", subtype = "success", session_id = Id, result = text });
    }

    private readonly Channel<Process> _processes = Channel.CreateUnbounded<Process>();
    private readonly ConcurrentDictionary<Process, TaskCompletionSource> _ends = new();
    private readonly Channel<ChatSession> _sessions = Channel.CreateUnbounded<ChatSession>();
    private readonly Channel<(bool Success, string Error)> _sends = Channel.CreateUnbounded<(bool, string)>();
    private readonly Channel<(bool Success, string Error)> _replies = Channel.CreateUnbounded<(bool, string)>();
    private readonly ConcurrentQueue<string> _log = new();
    private readonly ConcurrentQueue<string> _opened = new();
    private string _shown = "";
    private bool? _connecting;

    private ClaudeCodeBackend Start(string restore = "", bool recover = false, AgentModels? models = null, ModelChoice? choice = null)
    {
        var backend = new ClaudeCodeBackend(new ClaudeSessions(_root.FullName), () => "claude.exe", async (command, first, more, accept, token) =>
        {
            var process = new Process(command, first, more, accept, Chats);
            var end = _ends[process] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _processes.Writer.TryWrite(process);
            try { await end.Task.WaitAsync(token); }
            finally { more.Settle(); }
        }, Folder)
        {
            RestoreChat = restore, OpeningPrompt = "Be brief.", RecoveryFile = recover ? RecoveryFile : null,
            ReadModels = (_, _) => models != null ? Task.FromResult(models) : throw new ClaudeError(ClaudeCli.NoModels)
        };
        backend.Choose(choice);
        backend.SessionChanged += s =>
        {
            if (s == null) return;
            _connecting ??= backend.IsConnecting;
            _sessions.Writer.TryWrite(s);
        };
        backend.SendFinished += (ok, _, error) => _sends.Writer.TryWrite((ok, error));
        backend.ResponseFinished += (ok, error) => _replies.Writer.TryWrite((ok, error));
        backend.ResponseChanged += (_, text) => _shown = text;
        backend.ChatOpened += _opened.Enqueue;
        backend.SpeechLineReady += (line, answer) => _log.Enqueue($"{(answer ? "answer" : "early")}: {line}");
        backend.LocalVoiceUpdated += (text, final) => { if (final) _log.Enqueue("voice: " + text.Trim()); };
        backend.AnswerRestarted += _ => _log.Enqueue("restarted");
        backend.UtteranceIgnored += () => _log.Enqueue("ignored");
        backend.Notice += text => _log.Enqueue("notice: " + text);
        backend.Progress += text => _log.Enqueue("progress: " + text);
        backend.ProactiveRequested += (tool, text) => _log.Enqueue($"{tool}: {text}");
        backend.ReplyRecovered += (_, state, _) => _log.Enqueue($"recovered: {state}");
        backend.Start();
        return backend;
    }

    private CancellationToken Token => _timeout.Token;
    private async Task<ChatSession> OpenedAsync() => await _sessions.Reader.ReadAsync(Token);
    private async Task<Process> SentAsync(ClaudeCodeBackend backend, ChatRequest request)
    {
        backend.RequestSend(request);
        return await _processes.Reader.ReadAsync(Token);
    }
    private void Exit(Process process) => _ends[process].SetResult();
    private async Task UntilAsync(Func<bool> condition) { while (!condition()) await Task.Delay(10, Token); }

    [Fact]
    public async Task ANewChatStartsWithItsFirstMessageAndTheNextOneContinuesIt()
    {
        await using var backend = Start();
        var draft = await OpenedAsync();
        // Asked while it opened the chat. After Start returns, it can be done already.
        Assert.True(_connecting);
        Assert.Equal((Folder, "Claude Code"), (draft.Project!.Id, draft.Project.Source));
        Assert.Empty(_opened);

        var first = await SentAsync(backend, new(draft.Id, "Which way?", [[1, 2, 3]]));
        Assert.False(backend.IsConnecting);
        Assert.True(backend.OwnsRunningTask);
        var arguments = first.Command.ArgumentList;
        Assert.Equal(Folder, first.Command.WorkingDirectory);
        Assert.Contains("--session-id", arguments);
        Assert.Equal("Which way?", Process.Value(first.Command, "--name"));
        // Full auto, and only in this process.
        Assert.Equal(("bypassPermissions", "none"), (Process.Value(first.Command, "--permission-mode"), Process.Value(first.Command, "--permission-prompts")));
        Assert.Equal("off", Process.Value(first.Command, "--system-prompt-snapshot"));
        Assert.Equal("", Process.Value(first.Command, "--model"));
        Assert.StartsWith("Be brief.", first.Instructions);
        Assert.Contains("display_message", first.Instructions);
        // The key and the question never appear on the command line.
        Assert.DoesNotContain(arguments, a => a.Contains(first.Command.Environment["SKYREACH_MCP_KEY"]!) || a.Contains("Be brief."));
        Assert.Equal(["image", "text"], first.First.Prop("message").Items("content").Select(c => c.Str("type")));

        // Not sent before Claude Code told that it works with full access.
        Assert.False(_sends.Reader.TryRead(out _));
        first.Init();
        Assert.True((await _sends.Reader.ReadAsync(Token)).Success);
        Assert.Equal([first.Id], _opened);
        var interim = new ConcurrentQueue<string>();
        backend.InterimReply += m => interim.Enqueue(m.Text);
        first.Call("speak", "Go north.", say: "Let me look.");
        Assert.Equal(["Let me look.", "Go north."], interim);
        Assert.True(backend.ShowsEarlyMessage);
        first.Call("display_message", "Go **north** to the bridge.");
        first.Say("Told the user to go north.");
        Assert.True(first.End("Told the user to go north."));
        Exit(first);
        Assert.Equal((true, ""), await _replies.Reader.ReadAsync(Token));
        Assert.Equal("Go north to the bridge.", _shown);
        Assert.False(backend.ShowsEarlyMessage);
        Assert.Equal(2, interim.Count);
        Assert.Equal(["early: Let me look.", "answer: Go north.", "voice: Go north."], _log);
        await UntilAsync(() => !backend.OwnsRunningTask);
        Assert.False(File.Exists(Process.Value(first.Command, "--append-system-prompt-file")));

        _log.Clear();
        var second = await SentAsync(backend, new(draft.Id, "And then?", []));
        Assert.Equal(first.Id, Process.Value(second.Command, "--resume"));
        Assert.DoesNotContain("--session-id", second.Command.ArgumentList);
        Assert.NotEqual(first.Command.Environment["SKYREACH_MCP_KEY"], second.Command.Environment["SKYREACH_MCP_KEY"]);
        second.Init();
        // Without Skyreach's tools, the answer itself is shown and read.
        second.Say("Cross the bridge.");
        second.End("Cross the bridge.");
        Exit(second);
        Assert.True((await _replies.Reader.ReadAsync(Token)).Success);
        Assert.Equal("Cross the bridge.", _shown);
        Assert.Equal(["voice: Cross the bridge."], _log);

        // The history shows what the overlay showed.
        backend.RequestReconnect();
        var again = await OpenedAsync();
        Assert.Equal("Which way?", again.Title);
        Assert.Equal(["Which way?", "Go north to the bridge.", "And then?", "Cross the bridge."], again.History!.Select(m => m.Text));
        var recent = new TaskCompletionSource<IReadOnlyList<RecentChat>>();
        backend.RecentChatsLoaded += (_, chats, _) => recent.TrySetResult(chats);
        backend.RequestRecentChats(again.Id);
        Assert.Equal(new RecentChat("Which way?", first.Id, true), Assert.Single(await recent.Task.WaitAsync(Token)));
        backend.OpenChat(backend.ProviderId);
        Assert.Empty((await OpenedAsync()).History!);
    }

    /// <summary>Like Claude Code, with the size of the chat after it.</summary>
    private static void Compact(Process process, int after)
    {
        process.Init();
        process.Row(new { type = "system", subtype = "compact_boundary", session_id = process.Id, compact_metadata = new { trigger = "manual", pre_tokens = 190_000, post_tokens = after } });
        process.End();
    }

    private async Task AnswerAsync(Process process, string text)
    {
        process.Init();
        process.Say(text);
        process.End(text);
        Exit(process);
        Assert.Equal((true, ""), await _replies.Reader.ReadAsync(Token));
    }

    [Fact]
    public async Task AChatIsShortenedBetweenMessagesAndAMessageWaitsForIt()
    {
        await using var backend = Start();
        backend.CompactAt = 200_000;
        var draft = await OpenedAsync();
        // There is nothing to shorten yet.
        Assert.False(await backend.CompactAsync());
        var first = await SentAsync(backend, new(draft.Id, "Hello", []) { Handover = "What was said before." });
        Assert.Equal("260000", Process.Value(first.Command, "--autocompact"));
        Assert.Equal(["<skyreach_handover>\nWhat was said before.\n</skyreach_handover>", "Hello"], first.First.Prop("message").Items("content").Select(c => c.Str("text")));
        first.Init();
        Assert.False(backend.HasWorked);
        first.Row(new { type = "assistant", session_id = first.Id, message = new { id = "u", model = "claude-opus-5-6", content = Array.Empty<object>(),
            usage = new { input_tokens = 10, cache_read_input_tokens = 200_000, cache_creation_input_tokens = 900, output_tokens = 90 } } });
        first.Say("Hi.");
        first.End("Hi.");
        Exit(first);
        Assert.True((await _replies.Reader.ReadAsync(Token)).Success);
        await UntilAsync(() => !backend.OwnsRunningTask);
        Assert.Equal(201_000, backend.ContextTokens);

        _log.Clear();
        var shortened = backend.CompactAsync();
        var compaction = await _processes.Reader.ReadAsync(Token);
        Assert.Equal("/compact", compaction.First.Prop("message").Items("content").Single().Str("text"));
        Assert.Equal(first.Id, Process.Value(compaction.Command, "--resume"));
        // The same as for a message, or Claude Code would read all of it again without its cache.
        Assert.Equal(first.Instructions, compaction.Instructions);
        backend.RequestSend(new(draft.Id, "And now?", []));
        await Task.Delay(100, Token);
        Assert.False(_processes.Reader.TryRead(out _));
        Compact(compaction, 4_000);
        Exit(compaction);
        Assert.True(await shortened);
        Assert.Equal(4_000, backend.ContextTokens);
        var next = await _processes.Reader.ReadAsync(Token);
        Assert.Equal("And now?", next.First.Prop("message").Items("content").Single().Str("text"));
        Assert.True((await _sends.Reader.ReadAsync(Token)).Success);
        await AnswerAsync(next, "Later.");
        Assert.Equal(["voice: Later."], _log);

        // The user never sees the note or the command.
        backend.RequestReconnect();
        Assert.Equal(["Hello", "Hi.", "And now?", "Later."], (await OpenedAsync()).History!.Select(m => m.Text));
    }

    [Fact]
    public async Task AMessageThatWasSentFirstIsNotKeptWaiting()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        await AnswerAsync(await SentAsync(backend, new(chat.Id, "One", [])), "1");
        await UntilAsync(() => !backend.OwnsRunningTask);
        var shortened = backend.CompactAsync();
        backend.RequestSend(new(chat.Id, "Two", []));
        // The shortening may already have begun. If not, it is left out.
        var next = await _processes.Reader.ReadAsync(Token);
        var began = next.First.Prop("message").Items("content").Single().Str("text") == "/compact";
        if (began)
        {
            Compact(next, 1000);
            Exit(next);
            next = await _processes.Reader.ReadAsync(Token);
        }
        await AnswerAsync(next, "2");
        Assert.Equal(began, await shortened);
        Assert.False(_processes.Reader.TryRead(out _));
    }

    [Fact]
    public async Task AnOlderClaudeCodeWorksWithoutTheLimit()
    {
        var commands = new ConcurrentQueue<bool>();
        await using var backend = new ClaudeCodeBackend(new ClaudeSessions(_root.FullName), () => "claude.exe", (command, first, more, accept, _) =>
        {
            commands.Enqueue(command.ArgumentList.Contains("--autocompact"));
            if (commands.Last()) throw new ClaudeError(ClaudeCli.TooOld);
            var process = new Process(command, first, more, accept, Chats);
            process.Init();
            process.Say("Hi.");
            process.End("Hi.");
            more.Settle();
            return Task.CompletedTask;
        }, Folder) { ReadModels = (_, _) => throw new ClaudeError(ClaudeCli.NoModels) };
        backend.SessionChanged += s => { if (s != null) _sessions.Writer.TryWrite(s); };
        backend.ResponseFinished += (ok, error) => _replies.Writer.TryWrite((ok, error));
        backend.Start();
        var chat = await OpenedAsync();
        for (var i = 0; i < 2; i++)
        {
            backend.RequestSend(new(chat.Id, "Hello", []));
            Assert.Equal((true, ""), await _replies.Reader.ReadAsync(Token));
        }
        Assert.Equal([true, false, false], commands);
    }

    [Fact]
    public async Task AChatThatWasDeletedIsReportedAsGone()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var first = await SentAsync(backend, new(chat.Id, "One", []));
        await AnswerAsync(first, "1");
        while (_sends.Reader.TryRead(out _)) { }
        File.Delete(Path.Combine(Chats, first.Id + ".jsonl"));
        backend.RequestSend(new(chat.Id, "Two", []));
        var (sent, error) = await _sends.Reader.ReadAsync(Token);
        Assert.False(sent);
        Assert.True(ChatProblem.EndsSession(error), error);
    }

    [Fact]
    public async Task ANoticeAboutALostCommandIsNotTheReply()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Go on.", []));
        var message = process.First.Str("uuid");
        process.Row(new { type = "command_lifecycle", command_uuid = message, state = "queued", session_id = process.Id });
        process.Init();
        Assert.False(process.Row(new { type = "result", subtype = "success", session_id = process.Id, num_turns = 0, result = "", origin = new { kind = "task-notification" } }));
        // The reply still takes messages.
        Assert.True(process.More.Open);
        process.Row(new { type = "command_lifecycle", command_uuid = message, state = "started", session_id = process.Id });
        process.Say("Went on.");
        Assert.True(process.End("Went on."));
        Exit(process);
        Assert.Equal((true, ""), await _replies.Reader.ReadAsync(Token));
        Assert.Equal("Went on.", _shown);
        Assert.Equal(["voice: Went on."], _log);
    }

    [Fact]
    public async Task OnlyChatsInItsOwnFolderAreOpened()
    {
        var other = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(_root.CreateSubdirectory("projects/other").FullName, other + ".jsonl"), JsonSerializer.Serialize(new
        {
            type = "user", cwd = _root.FullName, sessionId = other, uuid = "a", message = new { content = "Private work" }
        }) + "\n");
        await using var backend = Start(restore: other);
        Assert.Empty((await OpenedAsync()).History!);
        Assert.Empty(_opened);
    }

    [Fact]
    public async Task VoiceCorrectionIsParallelWithSpeechAndReplayed()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var stamp = new MessageStamp(DateTimeOffset.Now, MessageInput.Voice);
        var edits = new List<(string, string)>();
        backend.VoiceCorrected += (id, words) => edits.Add((id, words));
        var process = await SentAsync(backend, new(chat.Id, "上传 AB store", []) { Stamp = stamp });
        process.Init();
        process.Say("", true, ("s", "speak", new { text = "好的。" }),
            ("f", "show_transcript", new { text = $"#{stamp.VoiceId} 上传 App Store" }));
        process.Result("s");
        Assert.Contains("answer: 好的。", _log);
        Assert.Empty(edits);
        var steering = backend.SteerAsync(new(chat.Id, "Next", []));
        var lines = process.More.ReadAllAsync(Token).GetAsyncEnumerator(Token);
        Assert.True(await lines.MoveNextAsync());
        var added = lines.Current;
        added.Written = true;
        process.Row(new { type = "command_lifecycle", command_uuid = added.Id, state = "queued" });
        Assert.True(await steering.WaitAsync(Token));
        process.Joined(added.Id, JsonSerializer.Deserialize<JsonElement>(ClaudeCli.Input(added.Request, added.Id)));
        process.Result("f");
        process.Row(new { type = "command_lifecycle", command_uuid = added.Id, state = "completed" });
        process.Say("Done.");
        process.End("Done.");
        Exit(process);
        Assert.True((await _replies.Reader.ReadAsync(Token)).Success);
        Assert.Equal((stamp.VoiceId, "上传 App Store"), Assert.Single(edits));
        backend.RequestReconnect();
        var message = (await OpenedAsync()).History![0];
        Assert.Equal(("上传 App Store", "上传 AB store"), (message.Text, message.OriginalText));
    }

    [Fact]
    public async Task AMessageJoinsTheReplyAndItsAnswerStartsOver()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Find the bug.", []));
        process.Init();
        process.Call("speak", "I am looking.");
        var stamp = new MessageStamp(DateTimeOffset.Now, MessageInput.Voice);
        var steering = backend.SteerAsync(new(chat.Id, "Only in the parser.", []) { Heard = "I am looking.", Stamp = stamp });
        Assert.False(steering.IsCompleted);
        var lines = process.More.ReadAllAsync(Token).GetAsyncEnumerator(Token);
        Assert.True(await lines.MoveNextAsync());
        var added = lines.Current;
        added.Written = true;
        var content = JsonSerializer.Deserialize<JsonElement>(ClaudeCli.Input(added.Request, added.Id)).Prop("message").Items("content").Select(c => c.Str("text")).ToList();
        Assert.Equal(["<skyreach_heard>\nI am looking.\n</skyreach_heard>", stamp.Add("Only in the parser.")], content);
        process.Row(new { type = "command_lifecycle", command_uuid = added.Id, state = "queued" });
        Assert.True(await steering.WaitAsync(Token));
        process.Call("display_message", "The parser drops a bracket.");
        process.Say("Told the user about the parser.");
        process.Row(new { type = "command_lifecycle", command_uuid = added.Id, state = "completed" });
        Assert.True(process.End());
        // Too late for this turn, so Skyreach sends it afterwards.
        Assert.False(await backend.SteerAsync(new(chat.Id, "Thanks.", [])));
        Exit(process);
        Assert.True((await _replies.Reader.ReadAsync(Token)).Success);
        Assert.Equal("The parser drops a bracket.", _shown);
        Assert.Equal(["answer: I am looking.", "restarted", "voice: The parser drops a bracket."], _log);
    }

    private static void Work(Process process, string say = "", string tool = "Bash")
    {
        var id = Guid.NewGuid().ToString();
        process.Say(say, calls: (id, tool, new { command = "dir" }));
        process.Result(id, "ok");
    }

    [Theory]
    [InlineData("Let me look.")] // In the same message as the first call.
    [InlineData("")]
    public async Task ANoteAfterTheWorkHasBegunIsNotReadAloud(string first)
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Try it.", []));
        process.Init();
        var interim = new ConcurrentQueue<string>();
        backend.InterimReply += m => interim.Enqueue(m.Text);
        // Looking up a tool and telling the progress is not work yet.
        Work(process, tool: "ToolSearch");
        process.Call("set_progress", "Looking");
        Work(process, first);
        Work(process, "My own key file has too-open permissions.");
        process.Call("set_progress", "Fixing", say: "Tightening them.");
        // It is still shown.
        Assert.Contains("Tightening them.", interim);
        process.Say("It works.");
        process.End("It works.");
        Exit(process);
        Assert.True((await _replies.Reader.ReadAsync(Token)).Success);
        Assert.Equal([.. first.Length > 0 ? ["early: " + first] : Array.Empty<string>(), "voice: It works."], _log.Where(l => !l.StartsWith("progress")));

        // The next message starts over, and speak works at any time.
        _log.Clear();
        process = await SentAsync(backend, new(chat.Id, "Again.", []));
        process.Init();
        Work(process, "Once more.");
        Work(process, "A note.");
        process.Call("speak", "It still works.", say: "Another note.");
        process.Say("Told the user.");
        process.End("Told the user.");
        Exit(process);
        Assert.True((await _replies.Reader.ReadAsync(Token)).Success);
        Assert.Equal(["early: Once more.", "answer: It still works.", "voice: It still works."], _log);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // The last text is then the answer.
    public async Task AWorkingNoteIsHiddenOnceClaudeHasSpoken(bool displays)
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Fix the layout.", []));
        process.Init();
        var (shown, interim) = (new ConcurrentQueue<string>(), new ConcurrentQueue<string>());
        backend.ResponseChanged += (_, text) => shown.Enqueue(text);
        backend.InterimReply += m => interim.Enqueue(m.Text);
        process.Call("speak", "I send it on.", say: "Let me look.");
        Work(process);
        var before = shown.Count;
        Work(process, "Now the layout task goes back in with Claude Code.");
        process.Call("set_progress", "Sending", say: "One more note.");
        process.Call("speak", "It is on its way.", say: "And another one.");
        Assert.Equal(before, shown.Count);
        if (displays) process.Call("display_message", "The task runs again.");
        process.Say("Told the user.");
        process.End("Told the user.");
        Exit(process);
        Assert.True((await _replies.Reader.ReadAsync(Token)).Success);
        Assert.Equal(displays ? "The task runs again." : "Told the user.", Assert.Single(shown.Skip(before)));
        Assert.Equal(["Let me look.", "I send it on.", "It is on its way."], interim);
        Assert.Equal(["early: Let me look.", "answer: I send it on.", "progress: Sending", "answer: It is on its way.", "voice: I send it on.\n\nIt is on its way."], _log);
    }

    [Theory]
    [InlineData("speak")]
    [InlineData("display_message")]
    public async Task AnAddedMessageDoesNotBringWorkingNotesBack(string tool)
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Find the bug.", []));
        process.Init();
        process.Call(tool, "I am looking.");
        var steering = backend.SteerAsync(new(chat.Id, "Only in the parser.", []));
        var lines = process.More.ReadAllAsync(Token).GetAsyncEnumerator(Token);
        await lines.MoveNextAsync();
        lines.Current.Written = true;
        process.Row(new { type = "command_lifecycle", command_uuid = lines.Current.Id, state = "queued" });
        Assert.True(await steering.WaitAsync(Token));
        process.Row(new { type = "command_lifecycle", command_uuid = lines.Current.Id, state = "started" });
        _log.Clear();
        var output = new ConcurrentQueue<string>();
        backend.ResponseChanged += (_, text) => output.Enqueue(text);
        backend.InterimReply += m => output.Enqueue(m.Text);
        Work(process, "Only the parser, then.");
        Work(process, "A note.");
        Assert.Empty(output);
        process.Say("Found it.");
        process.End("Found it.");
        Exit(process);
        Assert.True((await _replies.Reader.ReadAsync(Token)).Success);
        Assert.Equal(["Found it."], output);
        Assert.Equal(["voice: Found it."], _log);
    }

    [Fact]
    public async Task TheFirstSentenceAfterAnAddedMessageIsReadAlthoughTheWorkHadBegun()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Find the bug.", []));
        process.Init();
        Work(process);
        var steering = backend.SteerAsync(new(chat.Id, "Only in the parser.", []));
        var lines = process.More.ReadAllAsync(Token).GetAsyncEnumerator(Token);
        await lines.MoveNextAsync();
        lines.Current.Written = true;
        process.Row(new { type = "command_lifecycle", command_uuid = lines.Current.Id, state = "queued" });
        Assert.True(await steering.WaitAsync(Token));
        // Claude was already asked for this step when the message came.
        Work(process);
        process.Row(new { type = "command_lifecycle", command_uuid = lines.Current.Id, state = "started" });
        Work(process, "Only the parser, then.");
        Work(process, "A note.");
        process.Say("Found it.");
        process.End("Found it.");
        Exit(process);
        Assert.True((await _replies.Reader.ReadAsync(Token)).Success);
        Assert.Equal(["restarted", "early: Only the parser, then.", "voice: Found it."], _log);
    }

    [Fact]
    public async Task AMessageThatComesDuringTheLastWordsGetsAnAnswerOfItsOwn()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "One?", []));
        process.Init();
        process.Say("First answer.");
        var steering = backend.SteerAsync(new(chat.Id, "Two?", []));
        var lines = process.More.ReadAllAsync(Token).GetAsyncEnumerator(Token);
        await lines.MoveNextAsync();
        lines.Current.Written = true;
        process.Row(new { type = "command_lifecycle", command_uuid = lines.Current.Id, state = "queued" });
        Assert.True(await steering.WaitAsync(Token));
        process.End("First answer.");
        Assert.Equal(["voice: First answer.", "restarted"], _log);
        process.Row(new { type = "command_lifecycle", command_uuid = lines.Current.Id, state = "started" });
        process.Say("Second answer.");
        process.End("Second answer.");
        Exit(process);
        Assert.True((await _replies.Reader.ReadAsync(Token)).Success);
        Assert.Equal("Second answer.", _shown);
        Assert.Equal(["voice: First answer.", "restarted", "voice: Second answer."], _log);
    }

    [Fact]
    public async Task AMessageThatNeverLeftIsSentLaterAndOneWithoutAReceiptIsNot()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "One?", []));
        process.Init();
        var unwritten = backend.SteerAsync(new(chat.Id, "Two?", []));
        var written = backend.SteerAsync(new(chat.Id, "Three?", []));
        var lines = process.More.ReadAllAsync(Token).GetAsyncEnumerator(Token);
        await lines.MoveNextAsync();
        await lines.MoveNextAsync();
        Assert.Equal("Three?", lines.Current.Request.Text);
        lines.Current.Written = true;
        Exit(process);
        Assert.False(await unwritten.WaitAsync(Token));
        Assert.True(await written.WaitAsync(Token));
    }

    [Fact]
    public async Task WithoutFullAccessNothingIsSentAndLimitsAreToldInClaudesWords()
    {
        await using var backend = Start(recover: true);
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Do it.", []));
        var refused = Assert.Throws<ClaudeError>(() => process.Init(mode: "default"));
        _ends[process].SetException(refused);
        Assert.Equal((false, ClaudeCli.NoFullAccess), await _sends.Reader.ReadAsync(Token));
        Assert.Empty(_opened);
        await UntilAsync(() => !File.Exists(RecoveryFile));

        process = await SentAsync(backend, new(chat.Id, "Do it.", []));
        Assert.Contains("--session-id", process.Command.ArgumentList);
        process.Init();
        var limit = Assert.Throws<ClaudeError>(() => process.Row(new
        {
            type = "result", subtype = "success", is_error = true, session_id = process.Id, result = "You've hit your session limit · resets 3pm"
        }));
        _ends[process].SetException(limit);
        Assert.True((await _sends.Reader.ReadAsync(Token)).Success);
        Assert.Equal((false, "You've hit your session limit · resets 3pm"), await _replies.Reader.ReadAsync(Token));
        // Claude Code tries again by itself after such a row.
        process = await SentAsync(backend, new(chat.Id, "Again.", []));
        process.Init();
        process.Row(new { type = "system", subtype = "api_retry", session_id = process.Id, error = "overloaded" });
        process.Say("Done.");
        Assert.True(process.End("Done."));
        Exit(process);
        Assert.True((await _replies.Reader.ReadAsync(Token)).Success);
    }

    [Fact]
    public async Task IgnoredSpeechIsHiddenAndSkyreachsNotesAreNotPartOfTheMessage()
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Turn on the lights", [], FreeMic: true) { Snapshots = "Pictures 1 to 3" });
        Assert.Equal("<skyreach_snapshots>\nPictures 1 to 3\n</skyreach_snapshots>", process.First.Prop("message").Items("content").First().Str("text"));
        process.Init();
        process.Call(CodexPresentation.IgnoreTool, "Talk with someone else");
        process.Say("Not for me.");
        process.End();
        Exit(process);
        await _replies.Reader.ReadAsync(Token);
        Assert.Equal("ignored", _log.First());
        process = await SentAsync(backend, new(chat.Id, "What is this?", []) { Snapshots = "Pictures 4 to 6" });
        process.Init();
        process.Call("more_tools", "watching", answer: "The rules");
        process.CallLater("start_proactive", "Watch the timer");
        // A call that Skyreach refused has no effect.
        process.Call("display_message", "Refused", answer: "Tool unavailable or invalid arguments.");
        process.Say("A timer.");
        process.End();
        Exit(process);
        await _replies.Reader.ReadAsync(Token);
        Assert.Contains("start_proactive: Watch the timer", _log);
        backend.RequestReconnect();
        Assert.Equal(["What is this?", "A timer."], (await OpenedAsync()).History!.Select(m => m.Text));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // The user typed the first message.
    public async Task ACommentOnIgnoredSpeechIsNeitherShownNorRead(bool freeMic)
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "One", [], FreeMic: freeMic));
        process.Init();
        var lines = process.More.ReadAllAsync(Token).GetAsyncEnumerator(Token);
        var added = new List<string>();
        foreach (var text in new[] { "Two", "Three" })
        {
            var steering = backend.SteerAsync(new(chat.Id, text, [], FreeMic: true));
            Assert.True(await lines.MoveNextAsync());
            lines.Current.Written = true;
            process.Row(new { type = "command_lifecycle", command_uuid = lines.Current.Id, state = "queued" });
            Assert.True(await steering.WaitAsync(Token));
            added.Add(lines.Current.Id);
            process.Joined(lines.Current.Id, JsonSerializer.Deserialize<JsonElement>(ClaudeCli.Input(lines.Current.Request, lines.Current.Id)));
        }
        // Two calls for three messages. Claude Code can have to look the tool up first.
        process.Find();
        process.Call(CodexPresentation.IgnoreTool, "Noise", say: "More noise.");
        process.Call(CodexPresentation.IgnoreTool, "Noise");
        process.Say("Ignored the noise.");
        foreach (var id in added) process.Row(new { type = "command_lifecycle", command_uuid = id, state = "completed" });
        process.End();
        Exit(process);
        Assert.True((await _replies.Reader.ReadAsync(Token)).Success);
        // Behind a typed question, the text can be its answer.
        Assert.Equal(freeMic ? [] : ["voice: Ignored the noise."], _log.Where(l => l.StartsWith("voice") || freeMic && l.StartsWith("early")));
        Assert.Equal(freeMic ? 3 : 2, _log.Count(l => l == "ignored"));
        Assert.Equal(!freeMic, _shown.Contains("Ignored"));
        await UntilAsync(() => !backend.OwnsRunningTask);
        backend.RequestReconnect();
        var history = (await OpenedAsync()).History!.Select(m => m.Text).ToList();
        if (freeMic) Assert.Empty(history);
        else Assert.Equal("One", history[0]);
    }

    [Fact]
    public async Task AReplyThatWasCutOffCanBeContinuedOnce()
    {
        string id;
        await using (var before = Start(recover: true))
        {
            var chat = await OpenedAsync();
            var process = await SentAsync(before, new(chat.Id, "Change the file.", []));
            process.Init();
            process.Say("I change it now.", more: true);
            id = process.Id;
            // Skyreach is killed here.
        }
        Assert.True(File.Exists(RecoveryFile));
        await using var backend = Start(restore: id, recover: true);
        var session = await OpenedAsync();
        Assert.Equal(["Change the file.", "I change it now."], session.History!.Select(m => m.Text));
        await UntilAsync(() => _log.Contains("recovered: Interrupted"));
        var next = await SentAsync(backend, ChatRequest.Continue(session.Id));
        Assert.Contains("First check what was already done", next.First.Prop("message").Items("content").Single().Str("text"));
        next.Init();
        next.Say("It is changed.");
        next.End();
        Exit(next);
        while (!(await _replies.Reader.ReadAsync(Token)).Success) { }
        Assert.False(File.Exists(RecoveryFile));
        while (_sends.Reader.TryRead(out _)) { }
        backend.RequestSend(ChatRequest.Continue(session.Id));
        Assert.Equal((false, CodexAppServerBackend.NothingToContinue), await _sends.Reader.ReadAsync(Token));
        backend.RequestReconnect();
        Assert.Equal(["Change the file.", "I change it now.", "Continue the interrupted reply", "It is changed."], (await OpenedAsync()).History!.Select(m => m.Text));
    }

    [Fact]
    public async Task StopEndsTheProcessAndTheChatGoesOn()
    {
        await using var backend = Start(recover: true);
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Count to a million.", []));
        process.Init();
        backend.RequestStopReply();
        Assert.Equal((false, "Stopped"), await _replies.Reader.ReadAsync(Token));
        Assert.False(File.Exists(RecoveryFile));
        Assert.DoesNotContain(_log, l => l.StartsWith("recovered"));
        Assert.Equal(process.Id, Process.Value((await SentAsync(backend, new(chat.Id, "Stop at ten.", []))).Command, "--resume"));
    }

    [Theory]
    [InlineData("idle", "cli")]
    [InlineData("idle", "claude-desktop")]
    [InlineData("busy", "cli")]
    public async Task AChatThatIsOpenElsewhereIsNotDisturbed(string status, string entrypoint)
    {
        await using var backend = Start();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "One?", []));
        process.Init();
        process.Say("One.");
        process.End();
        Exit(process);
        await _replies.Reader.ReadAsync(Token);
        await _sends.Reader.ReadAsync(Token);
        File.WriteAllText(Path.Combine(_root.CreateSubdirectory("sessions").FullName, "1.json"), JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId, sessionId = process.Id, status, entrypoint, startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        }));
        backend.RequestSend(new(chat.Id, "Two?", []));
        if (status == "busy")
        {
            Assert.Equal((false, ClaudeCodeBackend.Busy), await _sends.Reader.ReadAsync(Token));
            return;
        }
        var next = await _processes.Reader.ReadAsync(Token);
        Assert.Equal(process.Id, Process.Value(next.Command, "--resume"));
        // Claude's desktop app reads the chat again. A terminal does not, so Skyreach leaves its chat alone.
        Assert.Equal(entrypoint == "cli", next.Command.ArgumentList.Contains("--fork-session"));
        next.Init();
        Assert.Equal(entrypoint == "cli", next.Id != process.Id);
        Assert.Equal(entrypoint == "cli", _log.Contains("notice: " + CodexAppServerBackend.Copied));
        Assert.Equal(next.Id, _opened.Last());
    }

    [Fact]
    public async Task TheChosenModelIsUsedOrNothingIsSent()
    {
        AgentModel opus = new("claude-opus-5-6", "Opus 5.6", ["low", "high"]), haiku = new("claude-haiku-5-5", "Haiku 5.5", []);
        var models = new AgentModels([opus, haiku], new Dictionary<string, AgentModel> { ["balanced"] = opus }, ["low", "high"]);
        await using var backend = Start(models: models, choice: new("tier:balanced", "high"));
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "One?", []));
        Assert.Equal(("claude-opus-5-6", "high"), (Process.Value(process.Command, "--model"), Process.Value(process.Command, "--effort")));
        process.Init();
        process.Say("One.");
        process.End();
        Exit(process);
        await _replies.Reader.ReadAsync(Token);
        await _sends.Reader.ReadAsync(Token);
        Assert.DoesNotContain("notice: " + ClaudeCodeBackend.OtherModel, _log);
        foreach (var (choice, problem) in new[] { (new ModelChoice("claude-gone"), ClaudeCodeBackend.ModelGone), (new ModelChoice("claude-haiku-5-5", "high"), CodexAppServerBackend.LevelUnfit) })
        {
            backend.Choose(choice);
            backend.RequestSend(new(chat.Id, "Two?", []));
            Assert.Equal((false, problem), await _sends.Reader.ReadAsync(Token));
        }
        backend.Choose(new("claude-haiku-5-5"));
        process = await SentAsync(backend, new(chat.Id, "Three?", []));
        process.Init(model: "claude-haiku-5-5");
        process.Say("Three."); // The script answers as Opus.
        process.End();
        Exit(process);
        await _replies.Reader.ReadAsync(Token);
        Assert.Contains("notice: " + ClaudeCodeBackend.OtherModel, _log);
    }

    // Work in the background

    private readonly ConcurrentQueue<string> _late = new();

    private async Task<(ClaudeCodeBackend Backend, ChatSession Chat, Process Process, IAsyncEnumerator<ClaudeInput.Message> Lines)> WithBackgroundAsync(bool recover = false, AgentModels? models = null)
    {
        var backend = Start(recover: recover, models: models);
        backend.LateAnswer += (message, speech) => _late.Enqueue($"{message.Text}|{speech.Trim()}");
        backend.BackgroundStopped += () => _log.Enqueue("background stopped");
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Build it.", []));
        Lifecycle(process, process.First.Str("uuid"), "started");
        process.Init();
        Tasks(process, 1);
        process.Say("It is building.");
        Assert.False(process.End("It is building."));
        // The process goes on, and the reply is over.
        Assert.Equal((true, ""), await _replies.Reader.ReadAsync(Token));
        Assert.True((await _sends.Reader.ReadAsync(Token)).Success);
        Assert.True(backend.WorksInBackground && backend.OwnsRunningTask && process.More.Open);
        return (backend, chat, process, process.More.ReadAllAsync(Token).GetAsyncEnumerator(Token));
    }

    private static void Tasks(Process process, int count) => process.Row(new
    {
        type = "system", subtype = "background_tasks_changed", session_id = process.Id, tasks = Enumerable.Range(0, count).Select(i => new { task_id = "t" + i, task_type = "local_bash" })
    });
    private static void Lifecycle(Process process, string id, string state) => process.Row(new { type = "command_lifecycle", command_uuid = id, state, session_id = process.Id });
    private static void Begins(Process process) => process.Row(new { type = "system", subtype = "init", session_id = process.Id, permissionMode = "bypassPermissions", model = "claude-opus-5-6" });
    private static void EndOwn(Process process, string text) => process.Row(new { type = "result", subtype = "success", session_id = process.Id, result = text, origin = new { kind = "task-notification" } });

    private async Task<ClaudeInput.Message> NextAsync(IAsyncEnumerator<ClaudeInput.Message> lines)
    {
        Assert.True(await lines.MoveNextAsync().AsTask().WaitAsync(Token));
        lines.Current.Written = true;
        return lines.Current;
    }

    private async Task AnswerJoinedAsync(Process process, ClaudeInput.Message message, string text)
    {
        Lifecycle(process, message.Id, "queued");
        Assert.True((await _sends.Reader.ReadAsync(Token)).Success);
        Lifecycle(process, message.Id, "started");
        Begins(process);
        process.Say(text);
        process.End(text);
        Assert.Equal((true, ""), await _replies.Reader.ReadAsync(Token));
        Assert.Equal(text, _shown);
    }

    [Fact]
    public async Task MessagesAfterTheAnswerAreAnsweredInOrderWhileACommandRunsInTheBackground()
    {
        var (backend, chat, process, lines) = await WithBackgroundAsync();
        await using var _ = backend;
        for (var i = 1; i <= 3; i++)
        {
            backend.RequestSend(new(chat.Id, $"Question {i}", []));
            var message = await NextAsync(lines);
            Assert.Equal($"Question {i}", message.Request.Text);
            await AnswerJoinedAsync(process, message, $"Answer {i}");
            Assert.True(backend.WorksInBackground);
        }
        Assert.Equal(["voice: It is building.", "voice: Answer 1", "voice: Answer 2", "voice: Answer 3"], _log);
        Assert.Empty(_late);
        // No other process was started, and none was ended.
        Assert.False(_processes.Reader.TryRead(out var _));
        Assert.False(_ends[process].Task.IsCompleted);
        Assert.False(_sends.Reader.TryRead(out var _) || _replies.Reader.TryRead(out var _));
    }

    [Fact]
    public async Task WhatClaudeSaysAboutTheEndOfACommandIsAnAnswerOfItsOwn()
    {
        var (backend, chat, process, lines) = await WithBackgroundAsync();
        await using var _ = backend;
        Tasks(process, 0);
        // The user speaks at the same moment. Claude Code takes the message only after its own turn.
        backend.RequestSend(new(chat.Id, "What is next?", []));
        var message = await NextAsync(lines);
        Begins(process);
        Lifecycle(process, message.Id, "queued");
        process.Say("The build is done.");
        EndOwn(process, "The build is done.");
        Assert.Equal(["The build is done.|The build is done."], _late);
        Assert.NotEqual("The build is done.", _shown);
        Assert.False(_replies.Reader.TryRead(out var _));
        await AnswerJoinedAsync(process, message, "The tests.");
        Assert.Equal(["voice: It is building.", "voice: The tests."], _log);
        Assert.Single(_late);
        Assert.False(backend.WorksInBackground);
    }

    [Fact]
    public async Task AMessageThatJoinsClaudesOwnTurnGetsWhatComesAfterIt()
    {
        var (backend, chat, process, lines) = await WithBackgroundAsync();
        await using var _ = backend;
        Tasks(process, 0);
        Begins(process);
        process.Call("display_message", "The build is **done**.");
        Assert.True(backend.WorksInBackground);
        backend.RequestSend(new(chat.Id, "Which version?", []));
        var message = await NextAsync(lines);
        Lifecycle(process, message.Id, "queued");
        Lifecycle(process, message.Id, "started");
        process.Say("Version 7.");
        // Claude Code still names the command as the origin of this turn.
        EndOwn(process, "Version 7.");
        Assert.Equal((true, ""), await _replies.Reader.ReadAsync(Token));
        Assert.Equal("Version 7.", _shown);
        Assert.Equal(["The build is done.|The build is done."], _late);
    }

    [Fact]
    public async Task StopEndsTheWorkInTheBackgroundAndTheChatGoesOn()
    {
        var (backend, chat, process, _) = await WithBackgroundAsync(recover: true);
        await using var _1 = backend;
        backend.RequestStopReply();
        await UntilAsync(() => _log.Contains("background stopped"));
        Assert.False(backend.WorksInBackground || backend.OwnsRunningTask);
        // The answer was complete before.
        Assert.False(_replies.Reader.TryRead(out var _));
        var next = await SentAsync(backend, new(chat.Id, "Go on.", []));
        Assert.Equal(process.Id, Process.Value(next.Command, "--resume"));
        await AnswerAsync(next, "Fine.");
        Assert.Equal(1, _log.Count(l => l == "background stopped"));
    }

    [Fact]
    public async Task ATypedMessageInterruptsOnlyTheReply()
    {
        var (backend, chat, process, lines) = await WithBackgroundAsync();
        await using var _ = backend;
        Assert.False(backend.TryInterruptReply());
        backend.RequestSend(new(chat.Id, "Write an essay.", []));
        var essay = await NextAsync(lines);
        // Claude does not have it yet, so there is nothing to interrupt.
        Assert.False(backend.TryInterruptReply());
        Lifecycle(process, essay.Id, "started");
        process.Say("Whales", more: true);
        Assert.True(backend.TryInterruptReply());
        Assert.Contains("\"interrupt\"", (await NextAsync(lines)).Control);
        process.Row(new { type = "result", subtype = "error_during_execution", is_error = true, session_id = process.Id });
        Assert.Equal((false, "Stopped"), await _replies.Reader.ReadAsync(Token));
        await _sends.Reader.ReadAsync(Token);
        Assert.True(backend.WorksInBackground);
        backend.RequestSend(new(chat.Id, "Never mind.", []));
        await AnswerJoinedAsync(process, await NextAsync(lines), "All right.");
        Assert.DoesNotContain("background stopped", _log);
    }

    [Fact]
    public async Task ALimitEndsTheReplyAndNotTheWorkInTheBackground()
    {
        var (backend, chat, process, lines) = await WithBackgroundAsync();
        await using var _ = backend;
        backend.RequestSend(new(chat.Id, "More.", []));
        Lifecycle(process, (await NextAsync(lines)).Id, "started");
        process.Row(new { type = "result", subtype = "success", is_error = true, session_id = process.Id, result = "You've hit your session limit" });
        Assert.Equal((false, "You've hit your session limit"), await _replies.Reader.ReadAsync(Token));
        Assert.True(backend.WorksInBackground);
    }

    [Fact]
    public async Task AnotherModelAndShorteningKeepTheWorkInTheBackground()
    {
        AgentModel haiku = new("claude-haiku-5-5", "Haiku 5.5", ["low", "high"]);
        var (backend, chat, process, lines) = await WithBackgroundAsync(models: new AgentModels([haiku], new Dictionary<string, AgentModel>(), ["low", "high"]));
        await using var _ = backend;
        backend.Choose(new("claude-haiku-5-5", "low"));
        backend.RequestSend(new(chat.Id, "Quick.", []));
        Assert.Contains("claude-haiku-5-5", (await NextAsync(lines)).Control);
        Assert.Contains("\"effortLevel\":\"low\"", (await NextAsync(lines)).Control);
        await AnswerJoinedAsync(process, await NextAsync(lines), "Yes.");

        string? compacted = null;
        backend.ContextCompacted += id => compacted = id;
        var shortened = backend.CompactAsync();
        var compact = await NextAsync(lines);
        Assert.Equal("/compact", compact.Request.Text);
        Lifecycle(process, compact.Id, "started");
        Begins(process);
        process.Row(new { type = "system", subtype = "compact_boundary", session_id = process.Id, compact_metadata = new { post_tokens = 4_000 } });
        process.End();
        Assert.True(await shortened.WaitAsync(Token));
        Assert.Equal(process.Id, compacted);
        Assert.Equal(4_000, backend.ContextTokens);
        Assert.True(backend.WorksInBackground);
        Assert.Empty(_late);
        Assert.False(_processes.Reader.TryRead(out var _));
    }

    [Fact]
    public async Task AnotherChatEndsTheWorkInTheBackgroundAndReconnectingDoesNot()
    {
        var (backend, chat, process, lines) = await WithBackgroundAsync();
        await using var _ = backend;
        backend.RequestReconnect();
        var again = await OpenedAsync();
        Assert.True(backend.WorksInBackground);
        backend.RequestSend(new(again.Id, "Still there?", []));
        await AnswerJoinedAsync(process, await NextAsync(lines), "Yes.");
        backend.OpenChat(backend.ProviderId);
        Assert.Empty((await OpenedAsync()).History!);
        await UntilAsync(() => _log.Contains("background stopped"));
        Assert.False(backend.WorksInBackground || backend.OwnsRunningTask);
    }

    [Fact]
    public async Task ClosingEndsTheProcessWithWorkInTheBackground()
    {
        var (backend, _, process, _) = await WithBackgroundAsync(recover: true);
        var ended = false;
        backend.BackgroundChanged += () => ended = true;
        await backend.DisposeAsync().AsTask().WaitAsync(Token);
        // DisposeAsync waited for the process.
        Assert.True(ended);
        Assert.False(backend.OwnsRunningTask);
        Assert.False(File.Exists(RecoveryFile));
        Assert.DoesNotContain("background stopped", _log);
    }

    [Fact]
    public async Task AProcessThatHasNothingLeftToDoEndsAndTheNextMessageGetsAnother()
    {
        var linger = ClaudeCodeBackend.Linger;
        ClaudeCodeBackend.Linger = TimeSpan.FromMilliseconds(200);
        try
        {
            var (backend, chat, process, _) = await WithBackgroundAsync();
            await using var _1 = backend;
            Tasks(process, 0);
            Assert.True(backend.WorksInBackground); // Claude may still say something about it.
            await UntilAsync(() => !process.More.Open);
            Assert.False(backend.WorksInBackground || backend.OwnsRunningTask);
            backend.RequestSend(new(chat.Id, "Next.", []));
            await Task.Delay(100, Token);
            Assert.False(_processes.Reader.TryRead(out var _));
            Exit(process);
            await AnswerAsync(await _processes.Reader.ReadAsync(Token), "Done.");
            Assert.DoesNotContain("background stopped", _log);
        }
        finally { ClaudeCodeBackend.Linger = linger; }
    }

    [Fact]
    public async Task TheHistoryKeepsALateAnswerApart()
    {
        var (backend, _, process, _) = await WithBackgroundAsync();
        await using var _1 = backend;
        Tasks(process, 0);
        process.Notified();
        process.Say("The build is done.");
        EndOwn(process, "The build is done.");
        backend.RequestReconnect();
        Assert.Equal(["Build it.", "It is building.", "The build is done."], (await OpenedAsync()).History!.Select(m => m.Text));
    }

    private sealed class Control : IDesktopControl
    {
        public Task<ToolResult> CallAsync(string name, JsonElement args, Action<string> operating, CancellationToken token) => Task.FromResult(new ToolResult("Windows"));
    }

    [Fact]
    public async Task PcControlReplacesOtherServersOnlyWhileTheUserAllowsIt()
    {
        File.WriteAllText(_root.FullName + ".json", """{"mcpServers":{"my.ok-use":{"command":"x"},"notes":{"command":"notes"}}}""");
        await using var backend = Start();
        backend.Desktop = new Control();
        var chat = await OpenedAsync();
        var process = await SentAsync(backend, new(chat.Id, "Open the app.", []));
        Assert.Equal("mcp__my_ok-use,mcp__ok-use,mcp__computer-use,Skill(ok-use)", Process.Value(process.Command, "--disallowedTools"));
        Assert.Contains("control_window", process.Instructions);
        var url = JsonSerializer.Deserialize<JsonElement>(Process.Value(process.Command, "--mcp-config")).Prop("mcpServers").Prop("skyreach").Str("url");
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", process.Command.Environment["SKYREACH_MCP_KEY"]);
        async Task<string> Call()
        {
            using var response = await client.PostAsJsonAsync(url, new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call", @params = OnDemandToolsTests.Call(OnDemandToolsTests.Pc, "list_windows", new { })
            }, Token);
            return response.IsSuccessStatusCode ? (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).Prop("result").Items("content").First().Str("text") : response.StatusCode.ToString();
        }
        Assert.Equal("Windows", await Call());
        backend.Desktop = null;
        Assert.NotEqual("Windows", await Call());
        process.Init();
        process.Say("Done.");
        process.End();
        Exit(process);
        await _replies.Reader.ReadAsync(Token);
        // The key ends with its process.
        Assert.Equal("Unauthorized", await Call());
        process = await SentAsync(backend, new(chat.Id, "And now?", []));
        Assert.Equal("", Process.Value(process.Command, "--disallowedTools"));
        Assert.DoesNotContain("control_window", process.Instructions);
    }

    [Fact]
    public async Task TheObserverAsksOnceAndKeepsNothing()
    {
        JsonElement asked = default;
        await using var observer = new ClaudeObserver
        {
            Find = () => "claude.exe",
            Ask = (command, question, _) =>
            {
                foreach (var option in new[] { "--safe-mode", "--no-session-persistence", "--strict-mcp-config" }) Assert.Contains(option, command.ArgumentList);
                Assert.Equal("", Process.Value(command, "--tools"));
                Assert.DoesNotContain(command.ArgumentList, a => a.Contains("boss"));
                asked = JsonSerializer.Deserialize<JsonElement>(question);
                return Task.FromResult(JsonSerializer.SerializeToElement(new { type = "result", structured_output = new { reason = "Low health", action = "notify", message = "Heal now." } }));
            }
        };
        var frame = new WindowFrame([1, 2, 3], []);
        Assert.Equal("Heal now.", await observer.CheckAsync(new("Watch the boss", "", "", frame), Token));
        Assert.Equal("Low health", observer.LastReason);
        Assert.Contains("boss", asked.Prop("message").Items("content").Last().Str("text"));
    }

    public void Dispose()
    {
        _timeout.Dispose();
        File.Delete(_root.FullName + ".json");
        _root.Delete(recursive: true);
    }
}

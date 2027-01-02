using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Antigravity;

namespace Skyreach.Tests;

/// <summary>One conversation in the records of several agents and accounts. Everything here is made up.</summary>
public sealed class ConversationHistoryTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("history").FullName;
    private string LedgerFile => Path.Combine(_folder, "conversations.json");
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static readonly DateTime Start = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private static long Unix(int minute) => new DateTimeOffset(Start.AddMinutes(minute)).ToUnixTimeSeconds();
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private sealed class Records : IPastChats
    {
        public readonly Dictionary<string, PastChat> Chats = [];
        public readonly List<string> Asked = [];
        public Task<PastChat> ReadAsync(string app, string chat, CancellationToken token)
        {
            Asked.Add(app + ":" + chat);
            return Task.FromResult(Chats.GetValueOrDefault(app + ":" + chat) ?? new(PastState.Missing, []));
        }
        public void Add(string chat, int minute, params string[] texts) => Chats[chat] = new(PastState.Read,
            texts.Select((t, i) => new PastMessage($"{chat} {i / 2}", Start.AddMinutes(minute + i), new(i % 2 == 0 ? "user" : "assistant", t))).ToList());
    }

    private static async Task<JsonElement> Call(ConversationHistory history, string tool, object args, bool error = false)
    {
        var result = await history.CallAsync(tool, Json(args), CancellationToken.None);
        Assert.True(result.Error == error, result.Text);
        return JsonSerializer.Deserialize<JsonElement>(result.Text);
    }
    private static Task<JsonElement> Search(ConversationHistory history, string query) => Call(history, HistoryTools.Search, new { query });
    private static string[] Texts(JsonElement found, string list = "matches") => found.Items(list).Select(m => m.Str("text")).ToArray();

    private (ConversationLedger Ledger, Records Records, ConversationHistory History, string Line) Three()
    {
        var (ledger, records) = (new ConversationLedger(LedgerFile), new Records());
        var line = ledger.Open(null, "codex", "a", "copied", used: true);
        Assert.Equal(line, ledger.Open(line, "codex@relay", "b", "switched", used: true));
        Assert.Equal(line, ledger.Open(line, "claude", "c", "switched", used: false));
        ledger.Use("claude", "c");
        records.Add("codex:a", 0, "数据库用什么？", "我们选 SQLite，因为它简单。");
        records.Add("codex@relay:b", 100, "The port is 8123", "Noted.");
        records.Add("claude:c", 200, "Go on", "Sure.", "Which port and 数据库 did we choose?");
        var history = new ConversationHistory(ledger, records);
        history.Show(line, "claude", "c");
        return (ledger, records, history, line);
    }

    [Fact]
    public async Task VoiceEditsFollowTheirOwnMessageIntoSearchAndHandover()
    {
        const string original = "刚才 scary 做的图标", fixedText = "刚才 Skyreach 做的图标";
        var first = new MessageStamp(DateTimeOffset.Now, MessageInput.Voice);
        var next = new MessageStamp(first.Sent, MessageInput.Mic);
        var typed = new MessageStamp(first.Sent, MessageInput.Typed);
        object User(MessageStamp stamp, string text) => new { type = "userMessage", content = new[] { new { type = "text", text = stamp.Add(text) } } };
        var turn = Json(new { items = new object[]
        {
            User(first, original), User(next, "嗯好"), User(typed, original),
            PresentationTests.Output("s", "speak", "好的。"),
            PresentationTests.Output("same", "show_transcript", $"#{first.VoiceId} {original}"),
            PresentationTests.Output("f", "show_transcript", $"#{first.VoiceId} {fixedText}"),
            PresentationTests.Output("n", "show_transcript", $"#{next.VoiceId} 嗯好"),
            PresentationTests.Output("t", "show_transcript", "Overwrite typed"),
            PresentationTests.Output("x", "show_transcript", $"#{next.VoiceId} Wrong", status: "failed")
        } });
        var history = CodexThreads.History([turn]);
        Assert.Equal([fixedText, "嗯好", original, "好的。"], history.Select(m => m.Text));
        Assert.Equal([true, true, false, false], history.Select(m => m.IsVoice));
        Assert.Equal(original, history[0].OriginalText);
        Assert.All(history.Skip(1), m => Assert.Null(m.OriginalText));
        Assert.Equal(original, CodexThreads.UserText(turn.Items("items").First()));
        var note = HandoverNote.Compose(history.Take(2).ToList(), [], 1);
        Assert.Contains(fixedText, note);
        Assert.DoesNotContain(original, note);
        var (_, records, search, _) = Three();
        records.Chats["codex@relay:b"] = new(PastState.Read, [new("v", Start, history[0])]);
        Assert.Equal([fixedText], Texts(await Search(search, "Skyreach")));
        Assert.Empty(Texts(await Search(search, "scary")));
    }

    [Fact]
    public void CorrectedRecordingPreservesTheRecognitionAndAnyTypedPart()
    {
        var request = new ChatRequest("s", "Typed", [], [1]) { Stamp = new(Start, MessageInput.Mic), Transcript = "AB store" };
        var input = RecordingNote.Add(request.AgentMessage, RecordingNote.Known(request));
        ChatMessage Reload(params object[] calls) => CodexThreads.History([Json(new
        {
            items = new object[] { new { type = "userMessage", content = new object[] { new { type = "text", text = input }, new { type = "localAudio" } } } }.Concat(calls)
        })]).Single();
        Assert.Equal("AB store\nTyped", Reload().Text);
        Assert.Equal("AB store\nTyped", Reload(PresentationTests.Output("old", "show_transcript", "wrong bubble")).Text);
        var corrected = Reload(PresentationTests.Output("f", "show_transcript", $"#{request.Stamp.VoiceId} App Store"));
        Assert.Equal("App Store\nTyped", corrected.Text);
        Assert.Equal("AB store\nTyped", corrected.OriginalText);
        Assert.True(corrected.IsVoice);
        var withoutAudio = Json(new { type = "userMessage", content = new[] { new { type = "text", text = input } } });
        var edit = PresentationTests.Output("f", "show_transcript", $"#{request.Stamp.VoiceId} App Store");
        Assert.Equal(corrected, Assert.Single(CodexThreads.History([Json(new { items = new object[] { withoutAudio, edit } })])));
        Assert.Equal("AB store\nTyped", CodexThreads.Question(withoutAudio.Items("content")).Message.Text);
    }

    [Fact]
    public void PastingARecordingNoteDoesNotTruncateATypedMessage()
    {
        var text = RecordingNote.Add("Explain this", RecordingNote.Compose("example"));
        var typed = new MessageStamp(Start, MessageInput.Typed);
        var user = new { type = "userMessage", content = new[] { new { type = "text", text = typed.Add(text) } } };
        Assert.Equal(text, CodexThreads.UserText(Json(user)));
        var restored = Assert.Single(CodexThreads.History([Json(new { items = new[] { user } })]));
        Assert.Equal(text, restored.Text);
        Assert.False(restored.IsVoice);
    }

    [Fact]
    public void RestoredHistoryPreservesVoiceOriginAcrossBackendsAndStorage()
    {
        var voice = new MessageStamp(Start, MessageInput.Voice);
        var mic = new MessageStamp(Start, MessageInput.Mic);
        var typed = new MessageStamp(Start, MessageInput.Typed);

        // Storage JSON round-trip preserves IsVoice and omits it for typed/assistant.
        var storedVoice = new ChatMessage("user", "语音消息") { IsVoice = true }.ForStorage();
        var storedTyped = new ChatMessage("user", "文字消息").ForStorage();
        var jsonVoice = JsonSerializer.Serialize(storedVoice);
        var jsonTyped = JsonSerializer.Serialize(storedTyped);
        Assert.Contains("\"IsVoice\":true", jsonVoice);
        Assert.DoesNotContain("IsVoice", jsonTyped);
        Assert.True(JsonSerializer.Deserialize<ChatMessage>(jsonVoice)!.IsVoice);
        Assert.False(JsonSerializer.Deserialize<ChatMessage>(jsonTyped)!.IsVoice);

        // Antigravity transcript preserves voice/mic vs typed.
        var ag = new AntigravityTranscript();
        ag.AcceptSaved(Start, [voice.Add("查一下天气"), AntigravityTranscript.Mark("1", spoken: false, joined: false)]);
        ag.AcceptSaved(Start.AddSeconds(1), "晴天。", []);
        ag.AcceptSaved(Start.AddSeconds(2), [typed.Add("谢谢"), AntigravityTranscript.Mark("2", spoken: false, joined: false)]);
        ag.AcceptSaved(Start.AddSeconds(3), "不客气。", []);
        var agHistory = ag.History();
        Assert.Equal([true, false, false, false], agHistory.Select(m => m.IsVoice));

        // Claude transcript and ClaudeSessions preserve voice/mic vs typed.
        var claudeFile = Path.Combine(_folder, "claude.jsonl");
        File.WriteAllLines(claudeFile,
        [
            JsonSerializer.Serialize(new { sessionId = "s1", uuid = "u1", parentUuid = "", type = "user", message = new { content = voice.Add("打开设置") } }),
            JsonSerializer.Serialize(new { sessionId = "s1", uuid = "a1", parentUuid = "u1", type = "assistant", message = new { stop_reason = "end_turn", content = new[] { new { type = "text", text = "好的。" } } } }),
            JsonSerializer.Serialize(new { sessionId = "s1", uuid = "u2", parentUuid = "a1", type = "user", message = new { content = typed.Add("文字输入") } }),
            JsonSerializer.Serialize(new { sessionId = "s1", uuid = "a2", parentUuid = "u2", type = "assistant", message = new { stop_reason = "end_turn", content = new[] { new { type = "text", text = "收到。" } } } }),
            JsonSerializer.Serialize(new { sessionId = "s1", uuid = "u3", parentUuid = "a2", type = "user", message = new { content = mic.Add("自由麦说话") } }),
            JsonSerializer.Serialize(new { sessionId = "s1", uuid = "a3", parentUuid = "u3", type = "assistant", message = new { stop_reason = "end_turn", content = new[] { new { type = "text", text = "明白。" } } } })
        ]);
        var claudeHistory = ClaudeTranscript.Read(claudeFile, CancellationToken.None).History();
        Assert.Equal([true, false, false, false, true, false], claudeHistory.Select(m => m.IsVoice));
        var claudeSessionsHistory = ClaudeSessions.History(new("s1", "", new("p", "p", "claude"), claudeFile, Start), CancellationToken.None);
        Assert.Equal([true, false, false, false, true, false], claudeSessionsHistory.Select(m => m.IsVoice));
    }

    [Fact]
    public async Task AllOfTheConversationIsFoundWhicheverAccountRanIt()
    {
        var (_, _, history, _) = Three();
        // Two characters are a word in Chinese. The question that is being answered is no match.
        var match = Assert.Single((await Search(history, "数据库")).Items("matches"));
        Assert.Equal(("数据库用什么？", "user", "codex", "1"), (match.Str("text"), match.Str("from"), match.Str("agent"), match.Str("session")));
        Assert.Equal(["我们选 SQLite，因为它简单。"], Texts(await Search(history, "简单 ｓｑｌｉｔｅ")));
        var port = Assert.Single((await Search(history, "PORT")).Items("matches"));
        Assert.Equal(("codex@relay", "2", Start.AddMinutes(100).ToLocalTime().ToString("yyyy-MM-dd HH:mm")), (port.Str("agent"), port.Str("session"), port.Str("at")));

        // Not the words that were said, but close.
        var similar = await Search(history, "我们选择数据库用什么");
        Assert.Equal("数据库用什么？", Texts(similar)[0]);
        Assert.True(similar.Bool("only_similar"));
        Assert.Empty(Texts(await Search(history, "天气")));

        // From one account to the next, word for word.
        var read = await Call(history, HistoryTools.Read, new { @ref = port.Str("ref"), around = 2 });
        Assert.Equal(["数据库用什么？", "我们选 SQLite，因为它简单。", "The port is 8123", "Noted.", "Go on"], Texts(read, "messages"));
        Assert.Equal(JsonValueKind.Undefined, read.Prop("not_read").ValueKind);
        var earlier = await Call(history, HistoryTools.Search, new { query = "", before = port.Str("ref"), limit = 1 });
        Assert.Equal(["我们选 SQLite，因为它简单。"], Texts(earlier));
        Assert.True(earlier.Bool("more"));
    }

    [Fact]
    public async Task WhatIsGoneOrOutOfReachIsNamed()
    {
        var (ledger, records, history, line) = Three();
        records.Chats.Remove("codex:a");
        records.Chats["codex@relay:b"] = PastChat.Without(PastState.Unavailable);
        var found = await Search(history, "SQLite");
        Assert.Empty(Texts(found));
        Assert.Equal([("2", true), ("1", false)], found.Items("not_read").Select(m => (m.Str("session"), m.Str("reason").Contains("account"))));
        Assert.Contains("gone", found.Items("not_read").Last().Str("reason"));
        // A session that never had a message leaves no gap.
        ledger.Open(line, "codex", "empty", "new_session", used: false);
        Assert.Equal(2, (await Search(history, "SQLite")).Items("not_read").Count());
        var unknown = await Call(history, HistoryTools.Read, new { @ref = "1-0000000000" }, error: true);
        Assert.Equal(2, unknown.Items("not_read").Count());
    }

    [Fact]
    public async Task AnotherConversationIsNeverRead()
    {
        var (ledger, records, history, _) = Three();
        var other = ledger.Open(null, "codex", "new", "copied", used: true);
        records.Add("codex:new", 300, "Hello", "Hi.", "What was the port?");
        history.Show(other, "codex", "new");
        records.Asked.Clear();
        Assert.Empty(Texts(await Search(history, "8123")));
        Assert.Equal(["codex:new"], records.Asked);
        history.Show(null, "codex", "");
        Assert.True((await history.CallAsync(HistoryTools.Search, Json(new { query = "port" }), CancellationToken.None)).Error);
    }

    [Fact]
    public async Task ACopyOfAChatIsNotFoundTwiceAndAnswersStaySmall()
    {
        var (ledger, records, history, line) = Three();
        var first = records.Chats["codex@relay:b"];
        ledger.Open(line, "codex@relay", "copy", "copied", used: true);
        records.Chats["codex@relay:copy"] = first with { Messages = [.. first.Messages, new("later", Start.AddMinutes(500), new("user", new string('长', 5_000) + "尾巴"))] };
        Assert.Single((await Search(history, "8123")).Items("matches"));

        var match = Assert.Single((await Search(history, "尾巴")).Items("matches"));
        Assert.EndsWith("尾巴", match.Str("text"));
        Assert.InRange(match.Str("text").Length, 10, ConversationHistory.SnippetRoom);
        var (all, offset) = ("", 0);
        for (var i = 0; i < 10; i++)
        {
            var part = Assert.Single((await Call(history, HistoryTools.Read, new { @ref = match.Str("ref"), around = 0, offset })).Items("messages"));
            Assert.InRange(ConversationHistory.Weight(part.Str("text")), 1, ConversationHistory.ReadRoom);
            all += part.Str("text");
            if (part.Num("next_offset") is not { } next) break;
            offset = (int)next;
        }
        Assert.Equal(new string('长', 5_000) + "尾巴", all);
    }

    [Fact]
    public void TheLedgerSurvivesARestartAndHoldsNoText()
    {
        var (ledger, _, _, line) = Three();
        ledger.Compact("codex", "a");
        var again = new ConversationLedger(LedgerFile);
        Assert.Equal([(1, "codex", "a", "start"), (2, "codex@relay", "b", "switched"), (3, "claude", "c", "switched")], again.Get(line)!.Parts.Select(p => (p.Number, p.App, p.Chat, p.Reason)));
        Assert.NotNull(again.Get(line)!.Parts[0].Compacted);
        // A chat stays where it is, also when it is opened from the list of chats.
        Assert.Equal(line, again.Open(null, "codex", "a", "copied", used: true));
        Assert.NotEqual(line, again.Open(null, "codex", "other", "copied", used: true));
        Assert.DoesNotContain("SQLite", File.ReadAllText(LedgerFile));

        File.WriteAllText(LedgerFile, "{ broken");
        new ConversationLedger(LedgerFile).Open(null, "claude", "x", "copied", used: false);
        Assert.Equal("{ broken", File.ReadAllText(LedgerFile + ".unreadable"));
    }

    // The records of the agents

    private static object Turn(int number, string said, string shown, string status = "completed") => new
    {
        id = $"turn-{number}", status, startedAt = Unix(number), completedAt = status == "completed" ? Unix(number) + 30 : (long?)null,
        items = new object[]
        {
            new { type = "userMessage", content = new[] { new { type = "text", text = said } } },
            new { type = "mcpToolCall", server = "skyreach", tool = "display_message", status = "completed", arguments = new { text = shown }, result = new { content = new[] { new { type = "text", text = CodexPresentation.Accepted } } } },
            new { type = "agentMessage", text = "One line." }
        }
    };

    private sealed class Account(params object[] turns) : ICodexAppServer
    {
        public object[] Turns = turns;
        public readonly List<string> Methods = [];
        public string? Refuses;
        public Func<int, Task>? Page;
        public event Action<string, JsonElement>? Notified { add { } remove { } }
        public event Action<string>? Disconnected { add { } remove { } }
        public async Task<JsonElement> CallAsync(string method, object? parameters, CancellationToken token)
        {
            Methods.Add(method);
            if (Refuses != null) throw new CodexAppServerException(Refuses, refused: true);
            var from = int.TryParse(Json(parameters!).Str("cursor"), out var at) ? at : 0;
            if (Page != null) await Page(from).WaitAsync(token);
            // Two on each page, newest first.
            return Json(new { data = Turns.Reverse().Skip(from).Take(2), nextCursor = from + 2 < Turns.Length ? $"{from + 2}" : null });
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task TheConversationGoesOnFromCodexToTheRelayAndIsReadFromBoth()
    {
        Directory.CreateDirectory(Path.Combine(_folder, ".codex"));
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_folder, ".codex-relay")).FullName, "config.toml"), "model = \"x\"");
        using var _ = CodexAccounts.UseForTest(_folder, Path.Combine(_folder, ".codex"));
        var own = new Account(Turn(1, "我们用哪个端口？", "端口是 **8123**。"), Turn(2, "Thanks", "Welcome."), Turn(3, "More", "Ok."));
        var relay = new Account(Turn(10, "And the name?", "It is Marlin."), Turn(11, "端口是多少？", "", "inProgress"));
        await using var tasks = new AgentTasks((account, _) => Task.FromResult<ICodexAppServer>(account.IsDefault ? own : relay), Path.Combine(_folder, "state"), TimeProvider.System);
        var ledger = new ConversationLedger(LedgerFile);
        var line = ledger.Open(ledger.Open(null, "codex", "a", "copied", true), "codex@relay", "b", "switched", true);
        var history = new ConversationHistory(ledger, () => tasks);
        history.Show(line, "codex@relay", "b");

        var found = await Search(history, "端口");
        Assert.Equal([("端口是 **8123**。", "agent", "codex"), ("我们用哪个端口？", "user", "codex")], found.Items("matches").Select(m => (m.Str("text"), m.Str("from"), m.Str("agent"))));
        Assert.Equal(["It is Marlin."], Texts(await Search(history, "marlin")));
        // It only reads, and what did not change is not read again.
        Assert.Equal(["thread/turns/list"], own.Methods.Concat(relay.Methods).Distinct());
        Assert.Equal(3, own.Methods.Count);

        relay.Refuses = "no rollout found for thread id b";
        Assert.Contains("gone", Assert.Single((await Search(history, "marlin")).Items("not_read")).Str("reason"));
        // The account was removed from this PC.
        var lost = ledger.Open(line, "codex@old", "z", "switched", true);
        Assert.Contains("cannot be reached", (await Search(history, "marlin")).Items("not_read").First().Str("reason"));
        Assert.Equal(line, lost);
    }

    [Fact]
    public async Task ReadingAnActiveTurnDoesNotFreezeItsRecognitionOrLoseTheAnswer()
    {
        var stamp = new MessageStamp(Start, MessageInput.Voice);
        var items = new List<object>
        {
            new { type = "userMessage", content = new[] { new { type = "text", text = stamp.Add("AB store") } } }
        };
        var status = "inProgress";
        var chats = new PastChats((_, _, _, _) => Task.FromResult(Json(new { data = new[] { new { id = "t", status, items } } })));
        var running = await chats.ReadAsync("codex", "a", default);
        Assert.Equal("AB store", Assert.Single(running.Messages).Message.Text);
        items.Add(PresentationTests.Output("edit", "show_transcript", $"#{stamp.VoiceId} App Store"));
        items.Add(PresentationTests.Output("answer", "display_message", "Done"));
        status = "completed";
        var finished = await chats.ReadAsync("codex", "a", default);
        Assert.Equal(["App Store", "Done"], finished.Messages.Select(m => m.Message.Text));
        Assert.Null(finished.Messages[0].Message.OriginalText);
        Assert.True(finished.Messages[0].Message.WasCorrected);
    }

    [Fact]
    public async Task ChangedAndDeletedTurnsOnTheLatestPageReplaceCachedText()
    {
        var last = Turn(2, "Second", "Latest");
        var server = new Account(Turn(1, "First", "Old"), last);
        var chats = new PastChats((_, _, cursor, token) => server.CallAsync("thread/turns/list", new { cursor }, token));
        Assert.Equal(4, (await chats.ReadAsync("codex", "a", default)).Messages.Count);
        server.Turns = [Turn(1, "First", "Corrected"), last];
        Assert.Equal("Corrected", (await chats.ReadAsync("codex", "a", default)).Messages[1].Message.Text);
        server.Turns = [last];
        Assert.Equal(["Second", "Latest"], (await chats.ReadAsync("codex", "a", default)).Messages.Select(m => m.Message.Text));
    }

    [Fact]
    public async Task ALongChatIsReadOnWhereTheTimeWasOver()
    {
        var server = new Account(Enumerable.Range(1, 6).Select(i => Turn(i, $"Question {i}", $"Answer {i}")).ToArray());
        var chats = new PastChats((_, _, cursor, token) => server.CallAsync("thread/turns/list", new { cursor }, token));
        using (var limit = new CancellationTokenSource())
        {
            server.Page = from => from < 4 ? Task.CompletedTask : Task.Delay(Timeout.Infinite, limit.Token);
            limit.CancelAfter(200);
            var part = await chats.ReadAsync("codex", "a", limit.Token);
            Assert.Equal((PastState.Partly, "Question 3"), (part.State, part.Messages[0].Message.Text));
        }
        server.Page = null;
        server.Methods.Clear();
        var all = await chats.ReadAsync("codex", "a", CancellationToken.None);
        Assert.Equal((PastState.Read, 12, "Question 1", "Answer 6"), (all.State, all.Messages.Count, all.Messages[0].Message.Text, all.Messages[^1].Message.Text));
        Assert.Equal(2, server.Methods.Count);
    }

    [Fact]
    public async Task ClaudeStillHasWhatItShortened()
    {
        var id = Guid.NewGuid().ToString();
        var rows = new List<object>();
        string? parent = null;
        void Row(string type, object message, bool summary = false, string? logical = null)
        {
            var uuid = Guid.NewGuid().ToString();
            rows.Add(new { type, uuid, parentUuid = logical == null ? parent : null, logicalParentUuid = logical, sessionId = id, isCompactSummary = summary, timestamp = Start.AddMinutes(rows.Count).ToString("O"), message });
            parent = uuid;
        }
        void Exchange(string said, string answer)
        {
            Row("user", new { role = "user", content = said });
            Row("assistant", new { role = "assistant", model = "claude-opus-5-6", stop_reason = "end_turn", content = new[] { new { type = "text", text = answer } } });
        }
        for (var i = 1; i <= 12; i++) Exchange($"Question {i}", $"Answer {i}");
        Row("system", new { }, logical: parent);
        Row("user", new { role = "user", content = "Summary: Question 1 was asked" }, summary: true);
        Exchange("After", "Yes.");
        Directory.CreateDirectory(Path.Combine(_folder, "projects", "p"));
        File.WriteAllLines(Path.Combine(_folder, "projects", "p", id + ".jsonl"), rows.Select(r => JsonSerializer.Serialize(r)));

        var chats = new PastChats((_, _, _, _) => throw new InvalidOperationException(), new ClaudeSessions(_folder));
        var past = await chats.ReadAsync("claude", id, CancellationToken.None);
        Assert.Equal((PastState.Read, 26, "Question 1", Start), (past.State, past.Messages.Count, past.Messages[0].Message.Text, past.Messages[0].At));
        Assert.DoesNotContain(past.Messages, m => m.Message.Text.StartsWith("Summary"));
        Assert.Equal(past.Messages.Count, past.Messages.Select(m => m.Key).Distinct().Count());
        Assert.Equal(PastState.Missing, (await chats.ReadAsync("claude", Guid.NewGuid().ToString(), CancellationToken.None)).State);
        // The overlay still shows only the last ones.
        Assert.Equal(20, ClaudeTranscript.Read(new ClaudeSessions(_folder).Transcript(id)!, CancellationToken.None).History().Count);
    }

    // The tools

    [Fact]
    public async Task OnlyTheOpenChatCanAskAndNotForAReport()
    {
        var (_, _, history, _) = Three();
        await using var host = new CodexMcpHost(presentation: true) { History = history };
        await host.StartAsync();
        host.Bind("chat");
        var process = new ProcessStartInfo();
        host.ConfigureProcess(process);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", process.Environment["SKYREACH_MCP_KEY"]);
        async Task<string> Ask(string thread)
        {
            using var response = await client.PostAsJsonAsync(host.Url, new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = OnDemandToolsTests.Call(host.Groups(), HistoryTools.Search, new { query = "8123" }, thread) });
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).Prop("result").Items("content").First().Str("text");
        }
        Assert.Contains("The port is 8123", await Ask("chat"));
        Assert.DoesNotContain("8123", await Ask("other"));
        host.IsReport = true;
        Assert.DoesNotContain("8123", await Ask("chat"));
        Assert.Contains("search_history", host.Instructions(null));
    }

    [Fact]
    public void TheNoteSaysWhereTheRestIs()
    {
        ChatMessage[] talk = [new("user", "Hello"), new("assistant", "Hi.")];
        var note = HandoverNote.Compose(talk, [], session: 2);
        Assert.Contains("ended in its session 2", note);
        Assert.Contains("\"history\" of more_tools", note);
        Assert.DoesNotContain("look up", HandoverNote.Compose(talk, []));
    }
}

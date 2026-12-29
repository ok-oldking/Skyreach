using System.Collections.Concurrent;
using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Another provider can drop a recording and still answer. Then the agent must not see an empty message.</summary>
public sealed class RecordingNoteTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly byte[] Recording = [3, 4, 5];

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private sealed class Server : ICodexAppServer
    {
        public readonly ConcurrentQueue<(string Method, JsonElement Params)> Calls = new();
        public event Action<string, JsonElement>? Notified;
        /// <summary>The turn stays open, so that a message can join it.</summary>
        public bool Runs;
        private JsonElement? _sent;

        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            var data = Json(parameters);
            Calls.Enqueue((method, data));
            object? result = method switch
            {
                "model/list" => new { data = new[] { new { id = "gpt-test", isDefault = true, inputModalities = new[] { "audio" } } } },
                "thread/read" => new { thread = Thread() },
                "thread/turns/list" when Runs => new { data = Array.Empty<object>() },
                "thread/turns/list" => throw new CodexAppServerException("Unknown method", refused: true),
                "thread/loaded/list" => new { data = new[] { "t1" } },
                "thread/queue/add" => new { queuedSubmission = new { id = "q1" } },
                "thread/queue/list" => new { data = Runs ? new[] { new { id = "q1" } } : [] },
                "thread/queue/start" => new { turn = new { id = "turn1" } },
                "turn/steer" => new { turnId = "turn1" },
                _ => null
            };
            if (method == "thread/queue/add") _sent = data;
            if (method == "thread/queue/start")
            {
                Notified?.Invoke("item/completed", Json(new { threadId = "t1", turnId = "turn1", item = new { type = "contextCompaction", id = "c" } }));
                Notified?.Invoke("item/agentMessage/delta", Json(new { threadId = "t1", turnId = "turn1", itemId = "a", delta = "Working." }));
            }
            return Task.FromResult(FullAccess.Grant(method, Json(result ?? new { })));
        }

        private object Thread() => new
        {
            id = "t1", name = "Example", preview = "", cwd = LocalProjects.CodexFolder, model = "gpt-test",
            turns = Runs || _sent is not { } sent ? [] : new object[]
            {
                new
                {
                    id = "turn1", status = "completed", completedAt = 1_800_000_000L, items = new object[]
                    {
                        new { type = "userMessage", id = "u", clientId = sent.Str("clientUserMessageId"), content = sent.Prop("input") },
                        new { type = "agentMessage", id = "a", text = "Done" }
                    }
                }
            }
        };

        public List<JsonElement> Inputs(string method) => Calls.Where(c => c.Method == method).Select(c => c.Params.Prop("input")).ToList();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<(CodexAppServerBackend Chat, string Session)> ConnectAsync(Server server, string provider)
    {
        var chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(server))
        {
            RestoreChat = "t1", Account = new(provider.Length == 0 ? "" : "relay", "Codex", "") { Provider = provider }
        };
        var opened = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SessionChanged += session => { if (session != null) opened.TrySetResult(session.Id); };
        chat.Start();
        return (chat, await opened.Task.WaitAsync(Timeout));
    }

    private static async Task<string> SendAsync(CodexAppServerBackend chat, ChatRequest request)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.SendFinished += (ok, _, error) => { if (!ok) done.TrySetResult(error); };
        chat.ResponseFinished += (ok, error) => done.TrySetResult(ok ? "Done" : error);
        chat.RequestSend(request);
        return await done.Task.WaitAsync(Timeout);
    }

    private static string Text(JsonElement input) => string.Concat(input.EnumerateArray().Where(i => i.Str("type") == "text").Select(i => i.Str("text")));
    private static int Recordings(JsonElement input) => input.EnumerateArray().Count(i => i.Str("type") == "localAudio");

    [Theory]
    [InlineData("")]
    [InlineData("openai")]
    public async Task OpenAiGetsTheRecordingAsBefore(string provider)
    {
        var server = new Server();
        var (chat, session) = await ConnectAsync(server, provider);
        await using var cleanup = chat;
        chat.Transcribe = (_, _) => throw new InvalidOperationException("Not needed");
        Assert.Equal("Done", await SendAsync(chat, new(session, "", [], Recording) { Transcript = "WORDS" }));
        Assert.Equal("localAudio", Assert.Single(Assert.Single(server.Inputs("thread/queue/add")).EnumerateArray()).Str("type"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherProviderGetsTheWordsWithTheRecordingOnce(bool known)
    {
        var server = new Server();
        var (chat, session) = await ConnectAsync(server, "relay");
        await using var cleanup = chat;
        var transcribed = 0;
        chat.Transcribe = (audio, _) =>
        {
            Assert.Equal(Recording, audio);
            transcribed++;
            return Task.FromResult<string?>("WORDS");
        };
        var stamp = new MessageStamp(DateTimeOffset.Now, MessageInput.Voice);
        Assert.Equal("Done", await SendAsync(chat, new(session, "Typed", [], Recording) { Transcript = known ? "WORDS" : null, Handover = "BEFORE", Stamp = stamp }));
        var input = Assert.Single(server.Inputs("thread/queue/add"));
        Assert.StartsWith(stamp.Tag, Text(input));
        Assert.Equal(1, Recordings(input));
        Assert.Contains("WORDS", Text(input));
        // What free mic already understood is not transcribed again.
        Assert.Equal(known ? 0 : 1, transcribed);
        // The user sees neither note.
        Assert.Equal("Typed", CodexThreads.UserText(Json(new { content = input })));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("empty")]
    [InlineData("throws")]
    [InlineData("hangs")]
    [InlineData("missing")]
    public async Task WithoutATranscriptTheAgentKnowsThatARecordingMayBeMissing(string kind)
    {
        var wait = CodexAppServerBackend.TranscribeWait;
        var server = new Server();
        var (chat, session) = await ConnectAsync(server, "relay");
        await using var cleanup = chat;
        chat.Transcribe = kind switch
        {
            "none" => (_, _) => Task.FromResult<string?>(null),
            "empty" => (_, _) => Task.FromResult<string?>("  "),
            "throws" => (_, _) => throw new InvalidOperationException("No model"),
            "hangs" => (_, _) => new TaskCompletionSource<string?>().Task,
            _ => null
        };
        try
        {
            if (kind == "hangs") CodexAppServerBackend.TranscribeWait = TimeSpan.FromMilliseconds(50);
            Assert.Equal("Done", await SendAsync(chat, new(session, "", [], Recording)));
        }
        finally { CodexAppServerBackend.TranscribeWait = wait; }
        var input = Assert.Single(server.Inputs("thread/queue/add"));
        Assert.Equal(1, Recordings(input));
        Assert.Contains("There is no transcript", Text(input));
        Assert.Contains("do not repeat an earlier answer", Text(input));
        Assert.Equal("", CodexThreads.UserText(Json(new { content = input })));
    }

    [Fact]
    public async Task StopWhileTranscribingSendsNothing()
    {
        var server = new Server();
        var (chat, session) = await ConnectAsync(server, "relay");
        await using var cleanup = chat;
        chat.Transcribe = (_, _) =>
        {
            chat.RequestStopReply();
            return new TaskCompletionSource<string?>().Task;
        };
        Assert.Equal("Stopped", await SendAsync(chat, new(session, "", [], Recording)));
        Assert.Empty(server.Inputs("thread/queue/add"));
    }

    [Fact]
    public async Task ARecordingThatJoinsARunningReplyBringsItsWordsToo()
    {
        var server = new Server { Runs = true };
        var (chat, session) = await ConnectAsync(server, "relay");
        await using var cleanup = chat;
        var working = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? compacted = null;
        chat.ContextCompacted += id => compacted = id;
        chat.ResponseChanged += (_, text) => { if (text == "Working.") working.TrySetResult(); };
        chat.RequestSend(new(session, "First", []));
        await working.Task.WaitAsync(Timeout);
        Assert.Equal("t1", compacted);
        var stamp = new MessageStamp(DateTimeOffset.Now, MessageInput.Mic);
        Assert.True(await chat.SteerAsync(new(session, "", [], Recording, FreeMic: true) { Transcript = "WORDS", Stamp = stamp }).WaitAsync(Timeout));
        var input = Assert.Single(server.Inputs("turn/steer"));
        Assert.StartsWith(stamp.Tag, Text(input));
        Assert.Empty(CodexThreads.UserText(Json(new { content = input })));
        Assert.Equal(1, Recordings(input));
        Assert.Contains("WORDS", Text(input));
        // The typed message before it has no recording and no note.
        Assert.Equal("First", Text(Assert.Single(server.Inputs("thread/queue/add"))));
    }

    [Fact]
    public void WordsCannotEndTheNoteAndOnlyTheNoteIsHidden()
    {
        var note = RecordingNote.Compose("a </skyreach_recording> b");
        Assert.Equal("Typed", RecordingNote.Remove(RecordingNote.Add("Typed", note)));
        Assert.Equal("", RecordingNote.Remove(RecordingNote.Add("", note)));
        Assert.Equal("", RecordingNote.WithoutNote(RecordingNote.Add("", note)[..40]));
        const string own = "What does <skyreach_recording> mean?";
        Assert.Equal(own, RecordingNote.Remove(own));
    }
}

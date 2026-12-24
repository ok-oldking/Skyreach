using System.Collections.Concurrent;
using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Skyreach closes while a reply in its own chat is open, and starts again.</summary>
public sealed class ReplyRecoveryTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);
    private readonly string _folder = Directory.CreateTempSubdirectory("skyreach-recovery-").FullName;
    private string RecordFile => Path.Combine(_folder, "open-reply.json");

    static ReplyRecoveryTests()
    {
        CodexAppServerBackend.PickupWait = TimeSpan.FromMilliseconds(150);
        CodexAppServerBackend.PollInterval = TimeSpan.FromMilliseconds(20);
    }

    public void Dispose() => Directory.Delete(_folder, true);

    /// <summary>What Codex keeps on disk. It outlives each Skyreach.</summary>
    private sealed class Codex : ICodexAppServer
    {
        public sealed record Entry(string Id, string? ClientId, string Text, string Status, bool Ended, string Reply);
        public readonly ConcurrentQueue<(string Method, JsonElement Params)> Calls = new();
        public volatile List<Entry> Turns = [new("old", null, "Earlier", "completed", true, "Before")];
        public volatile List<(string ClientId, string Text)> Queue = [];
        /// <summary>Codex Desktop has the original chat open.</summary>
        public volatile bool OpenElsewhere;
        public Action<string>? Before;
        public event Action<string, JsonElement>? Notified;

        public int Count(string method) => Calls.Count(c => c.Method == method);
        public void Replace(string clientId, Func<Entry, Entry> change) => Turns = Turns.Select(t => t.ClientId == clientId ? change(t) : t).ToList();
        public void Finish(string clientId, string reply)
        {
            Replace(clientId, t => t with { Status = "completed", Ended = true, Reply = reply });
            var id = Turns.First(t => t.ClientId == clientId).Id;
            Notify("item/completed", new { threadId = "t1", turnId = id, item = new { type = "agentMessage", id = "a-" + id, text = reply } });
            Notify("turn/completed", new { threadId = "t1", turn = new { id, status = "completed" } });
        }
        private void Notify(string method, object data) => Notified?.Invoke(method, JsonSerializer.SerializeToElement(data));

        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            var data = JsonSerializer.SerializeToElement(parameters);
            Calls.Enqueue((method, data));
            Before?.Invoke(method);
            return Task.FromResult(FullAccess.Grant(method, JsonSerializer.SerializeToElement(Answer(method, data) ?? new { })));
        }

        private object? Answer(string method, JsonElement data)
        {
            switch (method)
            {
                case "thread/read":
                    return new { thread = new { id = data.Str("threadId"), name = "Example chat", cwd = LocalProjects.CodexFolder } };
                case "thread/turns/list":
                    return new
                    {
                        data = Turns.Take(data.TryGetProperty("limit", out var limit) ? limit.GetInt32() : 50).Select(t => new
                        {
                            id = t.Id, status = t.Status, completedAt = t.Ended ? (long?)1_800_000_000 : null,
                            items = data.Str("itemsView") == "notLoaded" ? [] : new object[] { User(t) }.Concat(Reply(t)).ToArray()
                        })
                    };
                case "thread/items/list":
                    // Only what came after the item in the cursor.
                    var items = Turns.Where(t => t.Id == data.Str("turnId")).SelectMany(t => Reply(t).Prepend(User(t))).Select(i => JsonSerializer.SerializeToElement(i)).ToList();
                    return new { data = items.Skip(items.FindIndex(i => i.Str("id") == data.Prop("cursor").Str("itemId")) + 1).Select(item => new { item }) };
                case "thread/loaded/list": return new { data = Array.Empty<string>() };
                case "thread/resume" when OpenElsewhere && data.Str("threadId") == "t1":
                    throw new CodexAppServerException("thread t1 already has an active writer", refused: true);
                case "project/create": return new { project = new { id = "p", name = data.Str("name"), roots = data.Prop("roots") } };
                case "thread/start": return new { thread = new { id = "t3", projectId = data.Str("projectId") } };
                case "thread/fork": return new { thread = new { id = "copy", name = "Example chat", cwd = LocalProjects.CodexFolder } };
                case "thread/queue/list":
                    return new { data = Queue.Select(q => new { id = "q-" + q.ClientId, clientUserMessageId = q.ClientId, input = new[] { new { type = "text", text = q.Text } } }) };
                case "thread/queue/add":
                    var client = data.Str("clientUserMessageId");
                    Queue = [.. Queue, (client, data.Items("input").First().Str("text"))];
                    return new { queuedSubmission = new { id = "q-" + client } };
                case "thread/queue/start":
                    var next = Queue.First(q => "q-" + q.ClientId == data.Str("queuedSubmissionId"));
                    Queue = Queue.Where(q => q != next).ToList();
                    Turns = [new("turn-" + next.ClientId, next.ClientId, next.Text, "inProgress", false, ""), .. Turns];
                    return new { turn = new { id = "turn-" + next.ClientId } };
                default: return null;
            }
        }

        private static object User(Entry t) => new { type = "userMessage", id = "u-" + t.Id, clientId = t.ClientId, content = new[] { new { type = "text", text = t.Text } } };
        private static object[] Reply(Entry t) => t.Reply.Length == 0 ? [] : t.Reply.Split('|').Select((text, i) => (object)new { type = "agentMessage", id = $"a-{t.Id}-{i}", text }).ToArray();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class App : IAsyncDisposable
    {
        public readonly CodexAppServerBackend Chat;
        public readonly ConcurrentQueue<(RecoveredReply State, string? Question)> Recovered = new();
        public volatile ChatMessage? Question;
        public readonly ConcurrentQueue<(bool Success, string Message)> Finished = new();
        public readonly ConcurrentQueue<(bool Success, string Message)> Sent = new();
        public volatile string Reply = "";
        public volatile ChatSession? Session;

        public App(Codex codex, string file, bool? open = null, string restore = "t1", bool tools = false)
        {
            Chat = new CodexAppServerBackend(_ => Task.FromResult<ICodexAppServer>(codex)) { RestoreChat = restore, RecoveryFile = file, IsOpen = _ => open, GoneWait = TimeSpan.FromMilliseconds(200), EnablePresentation = tools };
            Chat.SessionChanged += s => { if (s != null) Session = s; };
            Chat.ReplyRecovered += (session, state, question) => { Assert.Equal(Session!.Id, session); Question = question; Recovered.Enqueue((state, question?.Text)); };
            Chat.ResponseFinished += (ok, message) => Finished.Enqueue((ok, message));
            Chat.SendFinished += (ok, _, message) => Sent.Enqueue((ok, message));
            Chat.ResponseChanged += (_, text) => Reply = text;
            Chat.Start();
        }

        public async Task<App> ReadyAsync()
        {
            await Until(() => Session != null && (!Chat.IsConnecting || !Recovered.IsEmpty));
            return this;
        }
        public ValueTask DisposeAsync() => Chat.DisposeAsync();
    }

    private Task<App> StartAsync(Codex codex, bool? open = null, bool tools = false) => new App(codex, RecordFile, open, tools: tools).ReadyAsync();

    /// <summary>Reading must not get in the way of Skyreach replacing the file.</summary>
    private string Record()
    {
        try
        {
            using var reader = new StreamReader(new FileStream(RecordFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return reader.ReadToEnd();
        }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var until = DateTime.UtcNow + Timeout; !condition() && DateTime.UtcNow < until;) await Task.Delay(10);
        Assert.True(condition());
    }

    private void Save(bool ranHere = false, bool report = false, string thread = "t1") =>
        File.WriteAllText(RecordFile, JsonSerializer.Serialize(new OpenReply(thread, "c1", ranHere, Report: report)));

    private static Codex With(string status, bool ended, string reply = "")
    {
        var codex = new Codex();
        codex.Turns = [new("turn-c1", "c1", "Question", status, ended, reply), .. codex.Turns];
        return codex;
    }

    private static void SentNothing(Codex codex)
    {
        foreach (var method in new[] { "thread/queue/add", "thread/queue/start", "turn/start", "turn/steer", "thread/fork" }) Assert.Equal(0, codex.Count(method));
    }

    [Fact]
    public async Task AnOpenReplyIsSavedWithoutItsTextUntilItEnds()
    {
        var codex = new Codex();
        var saved = "";
        codex.Before = method => { if (method == "thread/queue/add") saved = Record(); };
        await using var app = await StartAsync(codex);
        app.Chat.RequestSend(new(app.Session!.Id, "Private words", []));
        await Until(() => codex.Count("thread/queue/start") == 1 && Record().Contains("\"RanHere\":true"));
        var client = codex.Turns[0].ClientId!;
        // Written before Codex got the message, so no crash can leave a message that nobody looks for.
        Assert.Contains(client, saved);
        Assert.Contains("\"RanHere\":false", saved);
        Assert.DoesNotContain("Private", saved + Record());
        codex.Finish(client, "Done");
        await Until(() => !app.Finished.IsEmpty);
        Assert.False(File.Exists(RecordFile));
        Assert.Empty(app.Recovered);
    }

    [Fact]
    public async Task AReplyThatAnotherAppWritesIsFollowedToItsEndOnce()
    {
        Save();
        var codex = With("interrupted", false, "Partial");
        codex.OpenElsewhere = true;
        await using (var app = await StartAsync(codex, open: true))
        {
            Assert.Equal((RecoveredReply.Following, null), Assert.Single(app.Recovered));
            // A new message must not get in its way.
            app.Chat.RequestSend(new(app.Session!.Id, "Too early", []));
            await Until(() => !app.Sent.IsEmpty);
            Assert.False(Assert.Single(app.Sent).Success);
            await Until(() => app.Reply == "Partial");
            codex.Finish("c1", "Partial|The rest");
            await Until(() => !app.Finished.IsEmpty);
            Assert.Equal((true, ""), Assert.Single(app.Finished));
            Assert.Equal("Partial\nThe rest", app.Reply);
        }
        await using var again = await StartAsync(codex);
        Assert.Empty(again.Recovered);
        SentNothing(codex);
    }

    [Fact]
    public async Task ClosingAgainWhileFollowingKeepsTheRecord()
    {
        Save();
        var codex = With("interrupted", false);
        await using (await StartAsync(codex, open: true)) { }
        await using var app = await StartAsync(codex, open: true);
        Assert.Equal(RecoveredReply.Following, Assert.Single(app.Recovered).State);
        SentNothing(codex);
    }

    [Fact]
    public async Task AReplyThatEndedMeanwhileIsReportedOnce()
    {
        Save(ranHere: true);
        var codex = With("completed", true, "Finished without Skyreach");
        await using (var app = await StartAsync(codex))
        {
            Assert.Equal(RecoveredReply.Finished, Assert.Single(app.Recovered).State);
            Assert.Equal("Finished without Skyreach", app.Session!.History!.Last().Text);
            Assert.Empty(app.Finished);
        }
        await using var again = await StartAsync(codex);
        Assert.Empty(again.Recovered);
        SentNothing(codex);
    }

    [Fact]
    public async Task AQueuedMessageRunsOnceWithoutBeingAddedAgain()
    {
        Save();
        var codex = new Codex { Queue = [("c1", "Question")] };
        await using var app = await StartAsync(codex);
        Assert.Equal((RecoveredReply.Following, "Question"), Assert.Single(app.Recovered));
        await Until(() => codex.Count("thread/queue/start") == 1 && Record().Contains("\"RanHere\":true"));
        codex.Finish("c1", "Answer");
        await Until(() => !app.Finished.IsEmpty);
        Assert.Equal("Answer", app.Reply);
        Assert.Equal((0, 1), (codex.Count("thread/queue/add"), codex.Count("thread/queue/start")));
        Assert.False(File.Exists(RecordFile));
    }

    [Theory]
    [InlineData("completed", true)]
    [InlineData("stopped", true)]
    [InlineData("failed", true)]
    [InlineData(null, false)] // The user typed the heading of a report.
    public async Task AWaitingReportComesBackAsANoticeOfSkyreach(string? state, bool report)
    {
        Save(report: report);
        var text = state == null ? "任务已完成：Fix it" : AgentReport.Create("c1", state, "Fix it", "", "secret task", "secret result", null).Text;
        var codex = new Codex { Queue = [("c1", text)] };
        await using var app = await StartAsync(codex);
        Assert.Equal(RecoveredReply.Following, Assert.Single(app.Recovered).State);
        Assert.Equal((report, !report), (app.Question!.IsReport, app.Question.IsUser));
        Assert.Contains("Fix it", app.Question.Text);
        Assert.DoesNotContain("secret", app.Question.Text);
        Assert.DoesNotContain("skyreach_report", app.Question.Text);
    }

    [Fact]
    public async Task AMessageThatLeavesTheQueueDuringTheLookIsStillFound()
    {
        Save();
        var codex = new Codex();
        codex.Before = method =>
        {
            if (method == "thread/queue/list" && codex.Turns.Count == 1) codex.Turns = [.. With("interrupted", false).Turns];
        };
        await using var app = await StartAsync(codex, open: true);
        Assert.Equal(RecoveredReply.Following, Assert.Single(app.Recovered).State);
        SentNothing(codex);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // AgentTasks brings the result of a task back by itself.
    public async Task AMessageThatCodexNeverGotIsNotSentAgain(bool report)
    {
        Save(report: report);
        var codex = new Codex();
        await using (var app = await StartAsync(codex)) Assert.Equal(report ? [] : [(RecoveredReply.Missing, null)], app.Recovered);
        await using var again = await StartAsync(codex);
        Assert.Empty(again.Recovered);
        SentNothing(codex);
    }

    [Theory]
    [InlineData(true, false, null)] // Skyreach was killed.
    [InlineData(true, false, true)] // The same, and Codex Desktop has the chat open now. It does not run the old reply.
    [InlineData(true, true, null)] // Codex could still save the end.
    [InlineData(false, true, null)]
    public async Task ACutOffReplyOnlyOffersToContinue(bool ranHere, bool ended, bool? open)
    {
        Save(ranHere);
        var codex = With("interrupted", ended, "Half");
        for (var start = 0; start < 2; start++)
        {
            await using var app = await StartAsync(codex, open);
            Assert.Equal(RecoveredReply.Interrupted, Assert.Single(app.Recovered).State);
            Assert.Empty(app.Finished);
        }
        SentNothing(codex);
    }

    [Fact]
    public async Task AReplyWhoseAppIsGoneBecomesACutOffReply()
    {
        Save();
        var codex = With("interrupted", false, "Half");
        await using (var app = await StartAsync(codex, open: false))
        {
            await Until(() => app.Recovered.Count == 2);
            Assert.Equal([RecoveredReply.Following, RecoveredReply.Interrupted], app.Recovered.Select(r => r.State));
            Assert.Equal((false, AgentTasks.AppClosed), Assert.Single(app.Finished));
        }
        // Another app opened the chat since. It does not run the old reply.
        await using var again = await StartAsync(codex, open: true);
        Assert.Equal(RecoveredReply.Interrupted, Assert.Single(again.Recovered).State);
        SentNothing(codex);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinueSendsOneMessageThatAsksToCheckFirst(bool openElsewhere)
    {
        Save(ranHere: true);
        var codex = With("interrupted", false, "Half");
        codex.OpenElsewhere = openElsewhere;
        await using var app = await StartAsync(codex, open: openElsewhere ? true : null, tools: openElsewhere);
        var request = ChatRequest.Continue(app.Session!.Id);
        app.Chat.RequestSend(request);
        app.Chat.RequestSend(request);
        // The call is counted before its turn exists.
        await Until(() => codex.Count("thread/queue/start") == 1 && codex.Turns[0].ClientId != "c1");
        var client = codex.Turns[0].ClientId!;
        Assert.Contains(client, Record());
        // A stale reply must not hold up the copy of a chat that another app has open.
        Assert.Equal(openElsewhere ? 1 : 0, codex.Count("thread/fork"));
        if (openElsewhere) return;
        codex.Finish(client, "Rest");
        await Until(() => !app.Finished.IsEmpty);
        app.Chat.RequestSend(request);
        await Until(() => app.Sent.Any(s => s.Message == CodexAppServerBackend.NothingToContinue));
        var text = Assert.Single(codex.Calls, c => c.Method == "thread/queue/add").Params.Items("input").First().Str("text");
        Assert.Contains("First check what was already done", text);
        Assert.Contains("Never repeat", text);
        Assert.Equal(AgentReport.Visible(text), request.DisplayText);
        Assert.DoesNotContain("skyreach_continue", request.DisplayText);
        Assert.False(File.Exists(RecordFile));
    }

    [Fact]
    public async Task ContinueShowsAReplyThatEndedAfterAllInsteadOfSending()
    {
        Save(ranHere: true);
        var codex = With("interrupted", false, "Half");
        await using var app = await StartAsync(codex);
        codex.Finish("c1", "Whole");
        app.Chat.RequestSend(ChatRequest.Continue(app.Session!.Id));
        await Until(() => !app.Finished.IsEmpty);
        Assert.Equal("Whole", app.Reply);
        Assert.False(File.Exists(RecordFile));
        SentNothing(codex);
    }

    [Fact]
    public async Task ARefusedMessageLeavesTheOfferAndAnAcceptedOneReplacesIt()
    {
        Save(ranHere: true);
        var codex = With("interrupted", true, "Half");
        await using var app = await StartAsync(codex);
        codex.Before = method => { if (method == "thread/queue/add") throw new CodexAppServerException("no", refused: true); };
        app.Chat.RequestSend(ChatRequest.Continue(app.Session!.Id));
        await Until(() => app.Recovered.Count == 2);
        Assert.Equal(RecoveredReply.Interrupted, app.Recovered.Last().State);
        Assert.Contains("\"c1\"", Record());

        codex.Before = null;
        app.Chat.RequestSend(new(app.Session!.Id, "Something else", []));
        await Until(() => codex.Count("thread/queue/start") == 1);
        Assert.DoesNotContain("\"c1\"", Record());
    }

    [Theory]
    [InlineData("dismiss")]
    [InlineData("open")]
    [InlineData("new")]
    public async Task TheOfferEndsWhenTheUserMovesOn(string how)
    {
        Save(ranHere: true);
        var codex = With("interrupted", true, "Half");
        await using var app = await StartAsync(codex);
        Assert.True(File.Exists(RecordFile));
        if (how == "dismiss") app.Chat.ForgetInterrupted();
        else if (how == "open") app.Chat.OpenRecentChat(app.Session!.Id, new RecentChat("Other", "t2", false));
        else app.Chat.OpenChat(CodexAppServerBackend.Id);
        await Until(() => !File.Exists(RecordFile));
        SentNothing(codex);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingDuringAReplyThatRunsHereIsRecoveredAsCutOff(bool saved)
    {
        var codex = new Codex();
        string client;
        await using (var app = await StartAsync(codex))
        {
            app.Chat.RequestSend(new(app.Session!.Id, "Question", []));
            await Until(() => codex.Count("thread/queue/start") == 1 && Record().Contains("\"RanHere\":true"));
            client = codex.Turns[0].ClientId!;
        }
        codex.Replace(client, t => t with { Status = "interrupted", Ended = saved });
        await using var again = await StartAsync(codex);
        Assert.Equal(RecoveredReply.Interrupted, Assert.Single(again.Recovered).State);
        Assert.Equal(1, codex.Count("thread/queue/add"));
    }

    [Fact]
    public async Task StopLeavesNothingToRecover()
    {
        var codex = new Codex();
        await using var app = await StartAsync(codex);
        app.Chat.RequestSend(new(app.Session!.Id, "Question", []));
        await Until(() => codex.Count("thread/queue/start") == 1);
        app.Chat.RequestStopReply();
        await Until(() => !app.Finished.IsEmpty);
        Assert.False(File.Exists(RecordFile));
    }

    [Fact]
    public async Task OpensTheChatOfTheOpenReplyAndIgnoresADamagedRecord()
    {
        Save(ranHere: true, thread: "copy");
        var codex = With("interrupted", true, "Half");
        var opened = "";
        await using (var app = new App(codex, RecordFile))
        {
            app.Chat.ChatOpened += id => opened = id;
            await app.ReadyAsync();
            await Until(() => opened == "copy");
        }
        File.WriteAllText(RecordFile, "{");
        await using var again = await StartAsync(codex);
        Assert.Empty(again.Recovered);
        SentNothing(codex);
    }
}

using System.Text.Json;
using System.Threading.Channels;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

public class CodexReadAloudTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private const string Reply = "Turn left. Then stop.", Failed = "Codex Read Aloud could not play this reply.";

    private sealed class Call : IAudioCall
    {
        public bool Disposed;
        public string Offer => "offer";
        public event Action<float[]>? Audio;
        public event Action? Closed;
        public Task ConnectAsync(string answer, CancellationToken cancel) { Assert.Equal("answer", answer); return Task.CompletedTask; }
        public void Play(float level) => Audio?.Invoke(Enumerable.Repeat(level, 960).ToArray());
        public void Drop() => Closed?.Invoke();
        public void Dispose() => Disposed = true;
    }

    /// <summary>A Codex server that speaks as the test tells it to.</summary>
    private sealed class Server(Call call, Action<Server, Call, string> speak) : ICodexAppServer
    {
        public readonly List<(string Method, JsonElement Data)> Calls = [];
        public readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event Action<string, JsonElement>? Notified;
        public void Notify(string method, object data) => Notified?.Invoke(method, JsonSerializer.SerializeToElement(data));

        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            var data = JsonSerializer.SerializeToElement(parameters);
            lock (Calls) Calls.Add((method, data));
            object result = method switch
            {
                "config/read" => new { config = new { mcp_servers = new { notes = new { command = "x" } } } },
                "thread/start" => new { thread = new { id = "voice" } },
                _ => new { }
            };
            if (method == "thread/realtime/start") Notify("thread/realtime/sdp", new { threadId = "voice", sdp = "answer" });
            if (method == "thread/realtime/appendText") _ = Task.Run(() => speak(this, call, data.GetProperty("text").GetString()!));
            return Task.FromResult(JsonSerializer.SerializeToElement(result));
        }

        public ValueTask DisposeAsync() { Disposed.TrySetResult(); return ValueTask.CompletedTask; }
    }

    private static void Begin(Server server, Call call)
    {
        server.Notify("thread/realtime/transcript/delta", new { threadId = "voice", role = "assistant", delta = "Turn left" });
        call.Play(0.5f);
    }

    private static void SpeakAll(Server server, Call call, string text)
    {
        for (var i = 0; i < 100; i++) call.Play(0); // Only the end of the silence is kept.
        call.Play(0.001f); // A soft first sound.
        call.Play(0.5f);
        server.Notify("thread/realtime/transcript/done", new { threadId = "voice", role = "assistant", text = " " });
        call.Play(0.5f);
        server.Notify("thread/realtime/transcript/done", new { threadId = "voice", role = "assistant", text = Reply });
        call.Play(0.5f);
    }

    private sealed class Output : IAudioOutput, IAudioStream
    {
        public readonly List<float> Written = [];
        public bool Aborted;
        public volatile bool Held;
        public bool Paused { get => Held; set => Held = value; }
        public int SampleRate => 48000;
        public IAudioStream Open(int sampleRate) { Assert.Equal(48000, sampleRate); return this; }
        public void Write(ReadOnlySpan<float> samples) => Written.AddRange(samples);
        public double BufferedSeconds => 0;
        public double Played;
        public double PlayedSeconds => Played;
        public Task DrainAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Abort() => Aborted = true;
        public void Dispose() { }
    }

    private sealed class Setup
    {
        public readonly Output Output = new();
        public readonly List<Server> Servers = [];
        public readonly List<Call> Calls = [];
        public readonly CodexReadAloud Reader;
        public int Started;
        public readonly List<(string Text, double Fraction)> Heard = [];
        public void Progress(string text, double fraction) { lock (Heard) Heard.Add((text, fraction)); }
        public Setup(Action<Server, Call, string> speak, Exception? connect = null) => Reader = new CodexReadAloud(_ =>
        {
            var call = new Call();
            var server = new Server(call, speak);
            Calls.Add(call);
            Servers.Add(server);
            return connect == null ? Task.FromResult<ICodexAppServer>(server) : Task.FromException<ICodexAppServer>(connect);
        }, () => Calls[^1], Output);
        public Task<string?> ReadAsync(CancellationToken cancel = default, string reply = Reply) =>
            Task.Run(() =>
            {
                var lines = Channel.CreateUnbounded<string>();
                foreach (var passage in CodexReadAloud.Passages(reply)) lines.Writer.TryWrite(passage);
                lines.Writer.Complete();
                return Reader.ReadLines(lines.Reader, () => Started++, Progress, cancel);
            }).WaitAsync(Limit);
    }

    [Theory]
    [InlineData("修复 OK-WW #1996 和 #2008，OK-Script 3.0.39 占 12.5%。 " +
        "Fix OK-WW #1996 and #2008 in OK-Script v3.0.39 at 12.5%.",
        "修复 OK WW 一九九六号 和 二零零八号，OK Script 三点零点三九 占 百分之十二点五。 " +
        "Fix OK WW number 1996 and number 2008 in OK Script three point zero point thirty-nine at twelve point five percent.")]
    [InlineData("2 项任务更新：修复登录, 更新文档", "两项任务更新：修复登录, 更新文档")]
    [InlineData("2项任务更新：第 2 项, v1.2.2", "两项任务更新：第 2 项, 一点二点二")]
    public async Task SpeechScriptUsesEachSentencesLanguage(string text, string spoken)
    {
        var setup = new Setup((server, call, _) =>
        {
            call.Play(0.5f);
            server.Notify("thread/realtime/transcript/done", new { threadId = "voice", role = "assistant", text = spoken });
        });
        Assert.Null(await setup.ReadAsync(reply: text));
        var request = Assert.Single(setup.Servers).Calls.Single(c => c.Method == "thread/realtime/appendText").Data;
        Assert.Contains($"<script>\n{spoken}\n</script>", request.GetProperty("text").GetString());
        Assert.All(setup.Heard, sample => Assert.Equal(text, sample.Text));
    }

    [Fact]
    public async Task SpeaksTheReplyInARestrictedTemporaryChat()
    {
        var setup = new Setup(SpeakAll);
        Assert.Null(await setup.ReadAsync());

        Assert.Equal(1, setup.Started);
        Assert.Equal((15 + 3) * 960, setup.Output.Written.Count);
        Assert.Equal(960, setup.Output.Written.Count(s => s == 0.001f));
        Assert.Equal(3 * 960, setup.Output.Written.Count(s => s == 0.5f));
        var server = Assert.Single(setup.Servers);
        var thread = server.Calls.Single(c => c.Method == "thread/start").Data;
        Assert.True(thread.GetProperty("ephemeral").GetBoolean());
        Assert.Equal(("read-only", "never", 0), (thread.GetProperty("sandbox").GetString(),
            thread.GetProperty("approvalPolicy").GetString(), thread.GetProperty("environments").GetArrayLength()));
        Assert.False(thread.GetProperty("config").GetProperty("mcp_servers").GetProperty("notes").GetProperty("enabled").GetBoolean());
        Assert.Contains(Reply, server.Calls.Single(c => c.Method == "thread/realtime/appendText").Data.GetProperty("text").GetString());
        await server.Disposed.Task.WaitAsync(Limit);
        Assert.True(Assert.Single(setup.Calls).Disposed);
    }

    [Fact]
    public async Task SaysSoAndStopsRetryingWhenNoSessionStarts()
    {
        var setup = new Setup(SpeakAll, new CodexAppServerException("Not supported", refused: true));
        Assert.Equal(Failed, await setup.ReadAsync());
        Assert.Equal(Failed, await setup.ReadAsync());
        setup.Reader.Prepare();
        Assert.Single(setup.Servers);
    }

    [Fact]
    public async Task AFailedEarlyConnectionIsNotRetriedWhenTheReplyArrives()
    {
        var setup = new Setup(SpeakAll, new TimeoutException());
        setup.Reader.Prepare();
        using var limit = new CancellationTokenSource(Limit);
        while (setup.Servers.Count == 0) await Task.Delay(10, limit.Token);
        await Task.Delay(200, limit.Token);
        Assert.Equal(Failed, await setup.ReadAsync());
        Assert.Single(setup.Servers);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SaysThatTheLimitOfCodexIsUsedUp(bool reading)
    {
        var setup = new Setup((server, call, _) =>
        {
            if (reading) Begin(server, call);
            server.Notify("thread/realtime/error", new { threadId = "voice", message = "You have reached your usage limit." });
        });
        var error = await setup.ReadAsync();
        Assert.Equal(reading ? CodexReadAloud.LimitedWhileReading : CodexReadAloud.LimitedAtStart, error);
        Assert.StartsWith("Codex has reached its usage limit", error);
        Assert.StartsWith("Codex 的用量额度已用完", Skyreach.Core.Localization.ChineseCatalog.Strings[error!]);
    }

    [Fact]
    public async Task TheReasonIsToldForEveryReplyUntilItIsTriedAgain()
    {
        var setup = new Setup(SpeakAll, new CodexAppServerException("You've hit your usage limit.", refused: true));
        Assert.Equal(CodexReadAloud.LimitedAtStart, await setup.ReadAsync());
        Assert.Equal(CodexReadAloud.LimitedAtStart, await setup.ReadAsync());
        Assert.Single(setup.Servers);
    }

    [Fact]
    public async Task SaysThatTheReplyWasCutOff()
    {
        var setup = new Setup((server, call, _) => { Begin(server, call); call.Drop(); });
        Assert.Equal("Codex Read Aloud stopped before the end of this reply.", await setup.ReadAsync());
    }

    [Fact]
    public async Task SpeechEndsWithItsSoundWhenTheWordsTrailBehind()
    {
        // On a poor connection the voice finishes long before its transcript.
        var setup = new Setup((server, call, _) =>
        {
            Begin(server, call);
            for (var i = 0; i < 50; i++) call.Play(0.5f);
            for (var i = 0; i < 130; i++) call.Play(0);
        });
        var lines = Channel.CreateUnbounded<string>();
        lines.Writer.TryWrite(Reply);
        var reading = Task.Run(() => setup.Reader.ReadLines(lines.Reader, () => setup.Started++, setup.Progress, default));
        using var limit = new CancellationTokenSource(Limit);
        while (setup.Servers.Count == 0) await Task.Delay(10, limit.Token);
        await setup.Servers[0].Disposed.Task.WaitAsync(Limit);
        // The late words must not be taken for the next line, so it gets its own session.
        setup.Servers[0].Notify("thread/realtime/transcript/done", new { threadId = "voice", role = "assistant", text = Reply });
        lines.Writer.TryWrite(Reply);
        lines.Writer.Complete();
        Assert.Null(await reading.WaitAsync(Limit));
        Assert.Equal((2, 1), (setup.Servers.Count, setup.Started));
        Assert.Equal(2 * 51 * 960, setup.Output.Written.Count(s => s == 0.5f));
    }

    [Fact]
    public async Task APauseAfterTooLittleSpeechIsNotTheEnd()
    {
        var setup = new Setup((server, call, _) =>
        {
            Begin(server, call);
            for (var i = 0; i < 130; i++) call.Play(0);
            Thread.Sleep(300);
            call.Play(0.25f);
            server.Notify("thread/realtime/transcript/done", new { threadId = "voice", role = "assistant", text = Reply });
        });
        Assert.Null(await setup.ReadAsync());
        Assert.Equal(960, setup.Output.Written.Count(s => s == 0.25f));
    }

    [Fact]
    public async Task AnAnswerInsteadOfTheReplyIsNeverPlayed()
    {
        var setup = new Setup((server, call, _) =>
        {
            call.Play(0.5f);
            server.Notify("thread/realtime/transcript/delta", new { threadId = "voice", role = "assistant", delta = "I'll check" });
            call.Play(0.5f);
        });
        Assert.Equal(Failed, await setup.ReadAsync());
        Assert.Empty(setup.Output.Written);
        Assert.Equal(0, setup.Started);
    }

    [Theory]
    [InlineData("Run the command.", "Got it.", true, false)]
    [InlineData("Run the command.", "Ru", false, null)]
    [InlineData("Run the command.", "Run the", false, true)]
    [InlineData("## 结果\n先去桥边。", "先去桥边", false, true)]
    [InlineData("好的。", "好的", true, true)]
    [InlineData("7:45 is the time.", "Seven forty-five", false, true)]
    [InlineData("Run the command.", " ", true, null)]
    public void OnlyAClearMismatchCountsAsAnAnswer(string text, string spoken, bool complete, bool? expected) =>
        Assert.Equal(expected, CodexSpeech.IsReading(text, spoken, complete));

    [Fact]
    public async Task AsksOnceMoreWhenTheModelStaysSilent()
    {
        var requests = 0;
        var setup = new Setup((server, call, text) => { if (Interlocked.Increment(ref requests) == 2) SpeakAll(server, call, text); });
        Assert.Null(await setup.ReadAsync());
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task ClosesTheSessionIfTheReplyMakesCodexStartATask()
    {
        var setup = new Setup((server, _, _) => server.Notify("turn/started", new { threadId = "voice" }));
        Assert.Equal(Failed, await setup.ReadAsync());
        await setup.Servers[0].Disposed.Task.WaitAsync(Limit);
    }

    [Fact]
    public async Task StopSilencesTheDeviceAndEndsTheSession()
    {
        using var cancel = new CancellationTokenSource();
        var setup = new Setup((server, call, _) => { Begin(server, call); for (var i = 0; i < 12; i++) call.Play(0.5f); cancel.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setup.ReadAsync(cancel.Token));
        Assert.True(setup.Output.Aborted);
        await setup.Servers[0].Disposed.Task.WaitAsync(Limit);
    }

    [Fact]
    public async Task ReadsThroughTheSessionPreparedWhenTheMessageWasSent()
    {
        var setup = new Setup(SpeakAll);
        setup.Reader.Prepare();
        setup.Reader.Prepare();
        Assert.Null(await setup.ReadAsync());
        Assert.Single(setup.Servers);
        // A session is used once, so the next reply gets its own.
        Assert.Null(await setup.ReadAsync());
        Assert.Equal(2, setup.Servers.Count);
        setup.Reader.Prepare();
        while (setup.Servers.Count < 3) await Task.Delay(10);
        setup.Reader.Dispose();
        await setup.Servers[2].Disposed.Task.WaitAsync(Limit);
    }

    private static string Script(Server server, int index) => server.Calls.Where(c => c.Method == "thread/realtime/appendText")
        .ElementAt(index).Data.GetProperty("text").GetString()!;

    [Fact]
    public async Task SpeaksEachLineBeforeTheReplyIsFinishedAndJoinsWaitingLines()
    {
        var spoken = new SemaphoreSlim(0);
        var setup = new Setup((server, call, text) => { SpeakAll(server, call, text); spoken.Release(); });
        var lines = Channel.CreateUnbounded<string>();
        lines.Writer.TryWrite(Reply);
        var reading = Task.Run(() => setup.Reader.ReadLines(lines.Reader, () => setup.Started++, setup.Progress, default));
        Assert.True(await spoken.WaitAsync(Limit));
        Assert.False(reading.IsCompleted);
        lines.Writer.TryWrite(Reply); lines.Writer.TryWrite("Second."); lines.Writer.TryWrite("Third.");
        lines.Writer.Complete();
        Assert.Null(await reading.WaitAsync(Limit));

        var server = Assert.Single(setup.Servers);
        Assert.Equal(1, setup.Started);
        var requests = server.Calls.Count(c => c.Method == "thread/realtime/appendText");
        Assert.Contains("Third.", Script(server, requests - 1));
        Assert.InRange(requests, 2, 3);
    }

    [Fact]
    public async Task AQuietGapClosesTheSessionAndTheNextLineOpensAnother()
    {
        var previous = CodexReadAloud.IdleTimeout;
        CodexReadAloud.IdleTimeout = TimeSpan.FromMilliseconds(300);
        try
        {
            var setup = new Setup(SpeakAll);
            var lines = Channel.CreateUnbounded<string>();
            lines.Writer.TryWrite(Reply);
            var reading = Task.Run(() => setup.Reader.ReadLines(lines.Reader, () => setup.Started++, setup.Progress, default));
            using var limit = new CancellationTokenSource(Limit);
            while (setup.Servers.Count == 0) await Task.Delay(10, limit.Token);
            await setup.Servers[0].Disposed.Task.WaitAsync(Limit);
            lines.Writer.TryWrite(Reply);
            lines.Writer.Complete();
            Assert.Null(await reading.WaitAsync(Limit));
            Assert.Equal((2, 1), (setup.Servers.Count, setup.Started));
            await setup.Servers[1].Disposed.Task.WaitAsync(Limit);
        }
        finally { CodexReadAloud.IdleTimeout = previous; }
    }

    [Fact]
    public async Task WithoutASessionTheErrorComesOnceTheReplyIsFinished()
    {
        var setup = new Setup(SpeakAll, new TimeoutException());
        var lines = Channel.CreateUnbounded<string>();
        lines.Writer.TryWrite("I'll check.");
        var reading = Task.Run(() => setup.Reader.ReadLines(lines.Reader, () => setup.Started++, setup.Progress, default));
        await Task.Delay(200);
        Assert.False(reading.IsCompleted);
        lines.Writer.TryWrite(Reply);
        lines.Writer.Complete();
        Assert.Equal(Failed, await reading.WaitAsync(Limit));
        Assert.Equal(0, setup.Started);
    }

    [Fact]
    public async Task ProgressFollowsTheWordsThatWereHeardNotTheOnesReceived()
    {
        var more = new TaskCompletionSource();
        var setup = new Setup((server, call, _) =>
        {
            void Say(string words) => server.Notify("thread/realtime/transcript/delta", new { threadId = "voice", role = "assistant", delta = words });
            Say("Turn left.");
            for (var i = 0; i < 50; i++) call.Play(0.5f);
            Say(" Then");
            for (var i = 0; i < 50; i++) call.Play(0.5f);
            more.Task.Wait(Limit);
            server.Notify("thread/realtime/transcript/done", new { threadId = "voice", role = "assistant", text = Reply });
        });
        var lines = Channel.CreateUnbounded<string>();
        lines.Writer.TryWrite(Reply);
        lines.Writer.Complete();
        var reading = Task.Run(() => setup.Reader.ReadLines(lines.Reader, () => setup.Started++, setup.Progress, default));
        using var limit = new CancellationTokenSource(Limit);
        while (setup.Output.Written.Count < 100 * 960) await Task.Delay(10, limit.Token);
        await Task.Delay(250);
        lock (setup.Heard) Assert.All(setup.Heard, h => Assert.Equal((Reply, 0.0), h));
        setup.Output.Played = 1.5;
        while (true) { lock (setup.Heard) if (setup.Heard[^1].Fraction > 0) break; await Task.Delay(10, limit.Token); }
        lock (setup.Heard) Assert.Equal("Turn left. Then".Length / (double)Reply.Length, setup.Heard[^1].Fraction, 3);
        more.SetResult();
        Assert.Null(await reading.WaitAsync(Limit));
    }

    [Theory]
    [InlineData("Turn left. Then stop.", "Turn| left|.| Then", "Turn left. Then")]
    [InlineData("先去桥边，然后停下。", "先去|桥边,|然后", "先去桥边，然后")]
    [InlineData("At 7:45 the gate opens.", "At| seven| forty|-five| the| gate", "At 7:45 the gate")]
    [InlineData("Use `Ctrl+C` to copy.", "Use| control| C| to", "Use `Ctrl+C` to")]
    [InlineData("Wait for the guard.", "Hello", "")]
    public void ThePositionSurvivesNumbersAndSymbolsSpokenAsWords(string text, string words, string expected)
    {
        var position = new SpokenPosition(text);
        foreach (var word in words.Split('|')) position.Advance(word);
        Assert.Equal(expected, text[..position.Characters]);
    }

    [Fact]
    public void LongRepliesAreSplitAtSentencesWithoutLosingText()
    {
        var text = string.Join(" ", Enumerable.Range(0, 200).Select(i => $"This is sentence number {i}."));
        var passages = CodexReadAloud.Passages(text);
        Assert.True(passages.Count > 1);
        Assert.All(passages, p => Assert.InRange(p.Length, 1, CodexReadAloud.LongestPassage));
        Assert.Equal(text, string.Join(" ", passages));
    }
}

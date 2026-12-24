using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Antigravity;
using Skyreach.Core.Platform;
using Xunit.Abstractions;

namespace Skyreach.Tests;

/// <summary>
/// The main chat with the real Antigravity command line program, in a folder of its own. Opt in with SKYREACH_AGY=1. It uses a small model
/// and a few synthetic messages, and removes the chats that it made.
/// </summary>
public sealed class AntigravityCheck(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Skyreach-AgyCheck-");
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromMinutes(3));
    private static bool Enabled => Environment.GetEnvironmentVariable("SKYREACH_AGY") == "1";
    private readonly DateTime _begun = DateTime.UtcNow;

    private sealed class Control : IDesktopControl
    {
        public int Calls;
        public Task<ToolResult> CallAsync(string tool, JsonElement args, Action<string> acting, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            acting("Synthetic window");
            return Task.FromResult(new ToolResult("One window: id 7, title \"Quarterly walrus census\", notepad.exe"));
        }
    }

    private readonly ConcurrentQueue<string> _log = new();
    private readonly Channel<ChatSession> _opened = Channel.CreateUnbounded<ChatSession>();
    private readonly Channel<(bool Success, string Text)> _replies = Channel.CreateUnbounded<(bool, string)>();
    private string _shown = "";

    private void Log(string text)
    {
        text = $"{(DateTime.UtcNow - _begun).TotalSeconds:0.0} {text}";
        _log.Enqueue(text);
        output.WriteLine(text);
    }

    private async Task<(AntigravityBackend, ChatSession)> OpenAsync(Control? control = null, string restore = "")
    {
        var backend = new AntigravityBackend(AntigravityChats.Local(), AntigravityCli.Find, AntigravityCli.StartAsync, _root.FullName)
        {
            OpeningPrompt = "Always call the user Captain Pinecone. Everything here is a synthetic check. Do nothing that was not asked.", Desktop = control, RestoreChat = restore
        };
        backend.Choose(new("tier:economy", "low"));
        backend.OpeningFailed += error => _opened.Writer.TryComplete(new Exception(error));
        backend.SessionChanged += s => { if (s != null) _opened.Writer.TryWrite(s); };
        backend.SendFinished += (ok, _, error) =>
        {
            Log($"sent {ok} {error}");
            if (!ok) _replies.Writer.TryWrite((false, error));
        };
        backend.ResponseChanged += (_, text) => _shown = text;
        backend.VoicePromptUpdated += (_, text) => Log("heard: " + text);
        backend.ConversationTitleChanged += (_, title) => Log("title: " + title);
        backend.SpeechLineReady += (line, answer) => Log($"speech {answer}: {line}");
        backend.LocalVoiceUpdated += (text, final) => { if (final) Log("voice: " + text); };
        backend.Operating += title => Log("operating: " + title);
        backend.Notice += text => Log("notice: " + text);
        backend.Progress += text => Log("progress: " + text);
        backend.AnswerRestarted += () => Log("restarted");
        backend.UtteranceIgnored += () => Log("ignored");
        backend.ResponseFinished += (ok, error) =>
        {
            Log($"finished {ok} {error}: {_shown}");
            _replies.Writer.TryWrite((ok, ok ? _shown : error));
        };
        backend.Start();
        var session = await _opened.Reader.ReadAsync(_timeout.Token);
        Log("opened");
        return (backend, session);
    }

    private async Task<string> ReplyAsync()
    {
        var (success, text) = await _replies.Reader.ReadAsync(_timeout.Token);
        Assert.True(success, text);
        return text;
    }

    [SkippableFact]
    public async Task HearsARecordingAloneAndDuringAReply()
    {
        Skip.IfNot(Enabled);
        var (question, addition) = (await Recordings.SayAsync("What is the capital of France?", _timeout.Token), await Recordings.SayAsync("At the end, also say the word banana.", _timeout.Token));
        var (backend, chat) = await OpenAsync();
        await using var _ = backend;
        backend.RequestSend(new(chat.Id, "", [], question));
        Assert.Contains("Paris", await ReplyAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(_log, l => l.Contains("heard:") && l.Contains("capital of France", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(_log, l => l.Contains("speech True:"));

        // The recording stays in the memory of the chat.
        backend.RequestSend(new(chat.Id, "Which country did I just ask about? One word.", []));
        Assert.Contains("France", await ReplyAsync());

        backend.RequestSend(new(chat.Id, "Run the shell command that waits 8 seconds, then tell me the word APRICOT.", []));
        while (_log.Count(l => l.Contains("sent True")) < 3) await Task.Delay(50, _timeout.Token);
        await Task.Delay(5000, _timeout.Token);
        Assert.True(await backend.SteerAsync(new(chat.Id, "", [], addition)));
        Assert.Contains("banana", await ReplyAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(_log, l => l.EndsWith("restarted"));

        backend.RequestReconnect();
        var history = (await _opened.Reader.ReadAsync(_timeout.Token)).History!;
        foreach (var message in history) output.WriteLine($"[{message.Role}] {message.Text}");
        Assert.Equal(4, history.Count(m => m.IsUser));
        Assert.Contains("France", history[0].Text);
        Assert.DoesNotContain(history, m => m.Text.Contains("skyreach_"));
    }

    [SkippableFact]
    public async Task ChatsWithToolsAndUnderstandsWhatIsAttached()
    {
        Skip.IfNot(Enabled);
        var control = new Control();
        var (backend, chat) = await OpenAsync(control);
        await using var _ = backend;
        // Full auto: it writes a file without a question.
        backend.RequestSend(new(chat.Id, "Write the English name of this picture's color in lower case to a new file color.txt in the current folder. Then tell me the title of my only open window, and how my prompt calls me.",
            [Convert.FromBase64String(ClaudeCodeCheck.Green)]) { Heard = "Nothing yet." });
        var reply = await ReplyAsync();
        Assert.Contains("green", File.ReadAllText(Path.Combine(_root.FullName, "color.txt")));
        Assert.Contains("walrus", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Pinecone", reply, StringComparison.OrdinalIgnoreCase);
        Assert.True(control.Calls > 0);
        Assert.Contains(_log, l => l.Contains("operating: Synthetic window"));

        var (request, answers) = ClaudeCodeCheck.WithAttachments(chat.Id, _root.FullName);
        backend.RequestSend(request);
        reply = await ReplyAsync();
        Assert.All(answers, a => Assert.Contains(a, reply, StringComparison.OrdinalIgnoreCase));

        backend.RequestSend(new(chat.Id, "no I told him Tuesday, mom, can you pass me the salt please", [], FreeMic: true));
        await _replies.Reader.ReadAsync(_timeout.Token);
        Assert.Contains(_log, l => l.EndsWith("ignored"));

        backend.RequestReconnect();
        var history = (await _opened.Reader.ReadAsync(_timeout.Token)).History!;
        foreach (var message in history) output.WriteLine($"[{message.Role}] {message.Text}");
        Assert.Equal((request.Text, 4), (history[2].Text, history[2].Attachments.Count));
        Assert.DoesNotContain(history, m => m.Text.Contains("skyreach_") || m.Text.Contains("salt"));
        Assert.DoesNotContain(_log, l => l.Contains("notice: "));
    }

    [SkippableFact]
    public async Task StopsGoesOnElsewhereAndTellsAboutAModelWithoutEars()
    {
        Skip.IfNot(Enabled);
        var token = _timeout.Token;
        var recording = await Recordings.SayAsync("What is the capital of France?", _timeout.Token);
        var id = "";
        var (backend, chat) = await OpenAsync();
        await using (backend)
        {
            backend.ChatOpened += opened => id = opened;
            backend.RequestSend(new(chat.Id, "Remember the number 5. Then run the shell command that waits 60 seconds.", []));
            while (!_log.Any(l => l.Contains("sent True"))) await Task.Delay(50, token);
            await Task.Delay(7000, token);
            backend.RequestStopReply();
            Assert.Equal((false, "Stopped"), await _replies.Reader.ReadAsync(token));
            Assert.Contains(AntigravityChats.Local().List(_root.FullName), c => c.Id == id);

            // Another program goes on with the chat. Skyreach's own process does not see that by itself.
            await using (var other = await AntigravityCli.StartAsync(_root.FullName, token))
            {
                await other.CallAsync("session/resume", new { sessionId = id, cwd = _root.FullName, mcpServers = Array.Empty<object>() }, token);
                await other.CallAsync("session/prompt", new { sessionId = id, prompt = new[] { new { type = "text", text = "Remember the number 7 as well. Only say OK." } } }, token);
            }
            backend.RequestSend(new(chat.Id, "Which numbers should you remember? Only the numbers.", []));
            var reply = await ReplyAsync();
            Assert.True(reply.Contains('5') && reply.Contains('7'), reply);

            var models = await AntigravityCli.ModelsAsync(token);
            var deaf = models.Models.First(m => m.Id.StartsWith("claude", StringComparison.Ordinal));
            backend.Choose(new(deaf.Id, deaf.Efforts.FirstOrDefault() ?? ""));
            backend.RequestSend(new(chat.Id, "", [], recording));
            Assert.Equal((false, AntigravityBackend.Deaf), await _replies.Reader.ReadAsync(token));
        }
    }

    /// <summary>A broken recording is the only error that can be made on purpose. It stays in the chat, so the second try fails too, but the reply ends.</summary>
    [SkippableFact]
    public async Task AnErrorDoesNotLeaveAnAddedMessageBehind()
    {
        Skip.IfNot(Enabled);
        var (backend, chat) = await OpenAsync();
        await using var _ = backend;
        backend.RequestSend(new(chat.Id, "", [], "OggS broken"u8.ToArray()));
        while (!_log.Any(l => l.Contains("sent True"))) await Task.Delay(20, _timeout.Token);
        Assert.True(await backend.SteerAsync(new(chat.Id, "Only say the word APRICOT.", [])));
        Assert.Equal((false, AntigravityBackend.BadRecording), await _replies.Reader.ReadAsync(_timeout.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(40)));
        backend.RequestReconnect();
        var history = (await _opened.Reader.ReadAsync(_timeout.Token)).History!;
        foreach (var message in history) output.WriteLine($"[{message.Role}] {message.Text}");
        Assert.Single(history, m => m.IsUser && m.Text.Contains("APRICOT"));
        Assert.DoesNotContain(history, m => m.Text.Contains("skyreach_"));
    }

    [SkippableFact]
    public async Task WatchesAWindowWithoutLeavingAnything()
    {
        Skip.IfNot(Enabled);
        var before = Directory.GetDirectories(Path.GetTempPath(), "Skyreach-watch-*");
        var kept = AntigravityChats.Local();
        await using var observer = new AntigravityObserver();
        for (var i = 0; i < 2; i++)
        {
            var hint = await observer.CheckAsync(new("Synthetic check: always notify, and name the color of the picture in English.", "", "", new(Png(), [])), _timeout.Token);
            Log($"hint: {hint} ({observer.LastReason})");
            Assert.Contains("green", hint, StringComparison.OrdinalIgnoreCase);
        }
        await observer.DisposeAsync();
        Assert.Equal(before, Directory.GetDirectories(Path.GetTempPath(), "Skyreach-watch-*"));
        Assert.Empty(kept.List(Path.GetTempPath()));
    }

    /// <summary>A green square of 64 pixels.</summary>
    private static byte[] Png()
    {
        using var file = new MemoryStream();
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] data)
        {
            byte[] body = [.. System.Text.Encoding.ASCII.GetBytes(type), .. data];
            file.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
            file.Write(body);
            var sum = 0xFFFFFFFF;
            foreach (var value in body)
            {
                sum ^= value;
                for (var bit = 0; bit < 8; bit++) sum = (sum & 1) != 0 ? sum >> 1 ^ 0xEDB88320 : sum >> 1;
            }
            sum = ~sum;
            file.Write([(byte)(sum >> 24), (byte)(sum >> 16), (byte)(sum >> 8), (byte)sum]);
        }
        Chunk("IHDR", [0, 0, 0, 64, 0, 0, 0, 64, 8, 2, 0, 0, 0]);
        using var pixels = new MemoryStream();
        using (var zip = new System.IO.Compression.ZLibStream(pixels, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            for (var row = 0; row < 64; row++) zip.Write([0, .. Enumerable.Range(0, 64).SelectMany(_ => new byte[] { 0, 170, 0 })]);
        Chunk("IDAT", pixels.ToArray());
        Chunk("IEND", []);
        return file.ToArray();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (Enabled && AntigravityCli.Find() is { } exe && AntigravityChats.Local().List(_root.FullName).Select(c => c.Id).ToArray() is { Length: > 0 } made)
            await CliProcess.RunAsync(CliProcess.Command(exe, Path.GetTempPath(), ["conversations", "clean", "--yes", .. made]), TimeSpan.FromSeconds(30), CancellationToken.None);
        _timeout.Dispose();
        for (var tries = 0; ; tries++)
            try
            {
                _root.Delete(recursive: true);
                return;
            }
            catch (IOException) when (tries < 40) { await Task.Delay(100); }
    }
}

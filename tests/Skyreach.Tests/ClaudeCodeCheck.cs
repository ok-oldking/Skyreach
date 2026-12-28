using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;
using Xunit.Abstractions;

namespace Skyreach.Tests;

/// <summary>
/// The main chat with the real Claude Code, in a folder of its own. Opt in with SKYREACH_CLAUDE=1. It uses a small model and a few
/// synthetic messages, and removes the chats that it made.
/// </summary>
public sealed class ClaudeCodeCheck(ITestOutputHelper output) : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Skyreach-ClaudeCheck-");
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromMinutes(3));
    private static bool Enabled => Environment.GetEnvironmentVariable("SKYREACH_CLAUDE") == "1";
    internal const string Green = "UklGRiIAAABXRUJQVlA4TBYAAAAvf8AfAAfQ/4j+hwFICP//KxH9T/0D";

    private sealed class Control : IDesktopControl
    {
        public int Calls;
        public string Windows = "One window: id 7, title \"Quarterly walrus census\", notepad.exe";
        public Task<ToolResult> CallAsync(string tool, JsonElement args, Action<string> acting, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            acting("Synthetic window");
            return Task.FromResult(new ToolResult(Windows));
        }
    }

    private async Task<ModelChoice> SmallAsync() => new((await ClaudeCli.ModelsAsync(ClaudeCli.Find()!, _timeout.Token)).Models.First(m => m.Id.Contains("haiku")).Id);

    private readonly ConcurrentQueue<string> _log = new();
    private readonly Channel<ChatSession> _opened = Channel.CreateUnbounded<ChatSession>();
    private readonly Channel<string> _replies = Channel.CreateUnbounded<string>();
    private string _shown = "";

    private async Task<(ClaudeCodeBackend, ChatSession)> OpenAsync(Control control)
    {
        var started = DateTime.UtcNow;
        void Log(string text)
        {
            text = $"{(DateTime.UtcNow - started).TotalSeconds:0.0} {text}";
            _log.Enqueue(text);
            output.WriteLine(text);
        }
        var backend = new ClaudeCodeBackend(ClaudeSessions.Local(), ClaudeCli.Find, folder: _root.FullName) { OpeningPrompt = "Always call the user Captain Pinecone.", Desktop = control };
        backend.Choose(await SmallAsync());
        backend.OpeningFailed += error => _opened.Writer.TryComplete(new Exception(error));
        backend.SessionChanged += s => { if (s != null) _opened.Writer.TryWrite(s); };
        backend.SendFinished += (ok, _, error) =>
        {
            Log($"sent {ok} {error}");
            if (!ok) _replies.Writer.TryComplete(new Exception(error));
        };
        backend.ResponseChanged += (_, text) => _shown = text;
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
            if (ok) _replies.Writer.TryWrite(_shown);
            else if (error != "Stopped") _replies.Writer.TryComplete(new Exception(error));
        };
        backend.Start();
        return (backend, await _opened.Reader.ReadAsync(_timeout.Token));
    }

    /// <summary>One of each kind, with something to find out about each of them.</summary>
    internal static (ChatRequest Request, string[] Answers) WithAttachments(string session, string folder)
    {
        string Word() => "w" + Random.Shared.Next(10000, 99999);
        var (inFile, inFolder, inText) = (Word(), Word(), Word());
        File.WriteAllText(Path.Combine(folder, "synthetic notes.txt"), "The code word is " + inFile);
        Directory.CreateDirectory(Path.Combine(folder, "synthetic 文件夹"));
        File.WriteAllText(Path.Combine(folder, "synthetic 文件夹", inFolder + ".txt"), "");
        var green = Convert.FromBase64String(Green);
        return (new(session, "Synthetic check, nothing else to do. Answer in one line: the colour of the picture, the code word in the attached file, the name of the only file in the attached folder, and the code word in the pasted text.", [green])
        {
            Attachments = [new(AttachmentKind.Image, "Image 1") { Picture = green }, new(AttachmentKind.File, "synthetic notes.txt", Path.Combine(folder, "synthetic notes.txt")),
                new(AttachmentKind.Folder, "synthetic 文件夹", Path.Combine(folder, "synthetic 文件夹")), new(AttachmentKind.Text, "Pasted text 1", Text: "Log\nThe code word is " + inText + "\nEnd")]
        }, ["green", inFile, inFolder, inText]);
    }

    [SkippableFact]
    public async Task UnderstandsWhatIsAttached()
    {
        Skip.IfNot(Enabled);
        var (backend, chat) = await OpenAsync(new Control());
        await using (backend)
        {
            var (request, answers) = WithAttachments(chat.Id, _root.FullName);
            backend.RequestSend(request);
            var reply = await _replies.Reader.ReadAsync(_timeout.Token);
            Assert.All(answers, a => Assert.Contains(a, reply, StringComparison.OrdinalIgnoreCase));
            backend.RequestReconnect();
            var question = (await _opened.Reader.ReadAsync(_timeout.Token)).History![0];
            Assert.Equal((request.Text, 4), (question.Text, question.Attachments.Count));
        }
    }

    [SkippableFact]
    public async Task ChoosesTheWindowToWatchFromTheOpenOnes()
    {
        Skip.IfNot(Enabled);
        var (backend, chat) = await OpenAsync(new Control { Windows = "5310 \"Sample game\" game.exe (in front)\n4207 \"Sample support chat\" msedge.exe\n6120 \"Notes\" notepad.exe" });
        await using var _ = backend;
        var watched = new ConcurrentQueue<WatchRequest>();
        backend.WatchProblem = window => window == "4207" ? null : "Several windows match. Use an id.";
        backend.ProactiveState = () => watched.LastOrDefault() is { } last ? JsonSerializer.Serialize(new { on = true, window = "Sample support chat", window_id = last.Window, note = "", focus = last.Focus }) : "{\"on\":false}";
        backend.ProactiveRequested += (tool, text) => { output.WriteLine($"{tool}: {text}"); if (tool == "start_proactive") watched.Enqueue(WatchRequest.Parse(text)); };
        backend.RequestSend(new(chat.Id, "Monitor the sample support chat in the separate Edge window and tell me when they answer. I go on playing.", []));
        await _replies.Reader.ReadAsync(_timeout.Token);
        Assert.Equal("4207", watched.Last().Window);
    }

    [SkippableFact]
    public async Task ChatsWithToolsAFollowUpAndAnAddedMessage()
    {
        Skip.IfNot(Enabled);
        var token = _timeout.Token;
        var control = new Control();
        var (backend, chat) = await OpenAsync(control);
        await using var _ = backend;

        // Full auto: it writes a file without a question.
        backend.RequestSend(new(chat.Id, "Write the English name of this picture's color in lower case to a new file color.txt in the current folder. Then tell me the title of my only open window, and how my prompt calls me.",
            [Convert.FromBase64String(Green)]) { Heard = "Nothing yet." });
        var reply = await _replies.Reader.ReadAsync(token);
        Assert.Contains("green", File.ReadAllText(Path.Combine(_root.FullName, "color.txt")));
        Assert.Contains("walrus", reply, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Pinecone", reply, StringComparison.OrdinalIgnoreCase);
        Assert.True(control.Calls > 0);
        Assert.Contains(_log, l => l.Contains("operating: Synthetic window"));
        Assert.Contains(_log, l => l.Contains("speech True:"));

        backend.RequestSend(new(chat.Id, "Which color did you write into the file? Answer from memory.", []));
        Assert.Contains("green", await _replies.Reader.ReadAsync(token), StringComparison.OrdinalIgnoreCase);

        backend.RequestSend(new(chat.Id, "Run the shell command that waits 6 seconds, then tell me the word APRICOT.", []));
        while (_log.Count(l => l.Contains("sent True")) < 3) await Task.Delay(50, token);
        await Task.Delay(2500, token);
        Assert.True(await backend.SteerAsync(new(chat.Id, "Also say the word KUMQUAT at the end.", [])));
        Assert.Contains("KUMQUAT", await _replies.Reader.ReadAsync(token), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(_log, l => l.EndsWith("restarted"));

        backend.RequestSend(new(chat.Id, "no I told him Tuesday, mom, can you pass me the salt please", [], FreeMic: true));
        await _replies.Reader.ReadAsync(token);
        Assert.Contains(_log, l => l.EndsWith("ignored"));

        backend.RequestReconnect();
        var history = (await _opened.Reader.ReadAsync(token)).History!;
        foreach (var message in history) output.WriteLine($"[{message.Role}] {message.Text}");
        Assert.Equal(4, history.Count(m => m.IsUser));
        Assert.DoesNotContain(history, m => m.Text.Contains("skyreach_") || m.Text.Contains("salt"));
        Assert.DoesNotContain(_log, l => l.Contains("notice: "));
    }

    [SkippableFact]
    public async Task GoesOnWithAChatThatWasCutOffDuringABackgroundCommand()
    {
        Skip.IfNot(Enabled);
        var (exe, id, run) = (ClaudeCli.Find()!, Guid.NewGuid().ToString(), new ModelRun((await SmallAsync()).Model, "", "", "", []));
        using (var cut = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token))
        {
            var calls = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClaudeCli.FollowAsync(ClaudeCli.WorkCommand(exe, _root.FullName, id, "Synthetic check", run),
                ClaudeCli.Input(new("", "First run the shell command that waits 40 seconds with run_in_background. Then, in a separate call, run one that waits 30 seconds in the foreground.", [])),
                new ClaudeInput(), row =>
                {
                    if (row.Str("type") == "assistant") calls += row.Prop("message").Items("content").Count(p => p.Str("type") == "tool_use");
                    if (calls >= 2) cut.CancelAfter(1500);
                    return false;
                }, cut.Token));
        }
        var answer = "";
        await ClaudeCli.RunAsync(ClaudeCli.WorkCommand(exe, _root.FullName, id, null, run), new("", "Only say the word APRICOT. Run nothing.", []) { More = new() }, id,
            () => { }, text => answer = text, _timeout.Token);
        output.WriteLine(answer);
        Assert.Contains("APRICOT", answer);
    }

    private string InBackground(int seconds) => $"Start exactly this with the Bash tool and run_in_background, then end your turn at once without waiting or checking: sleep {seconds}; echo ok > done.txt . " +
        "Answer with the word STARTED. When you are told later that it has ended, answer with the word PELICAN.";

    [SkippableFact]
    public async Task AnswersWhileACommandRunsInTheBackground()
    {
        Skip.IfNot(Enabled);
        var token = _timeout.Token;
        var (backend, chat) = await OpenAsync(new Control());
        await using var _ = backend;
        var late = Channel.CreateUnbounded<string>();
        backend.LateAnswer += (message, speech) =>
        {
            output.WriteLine($"late: {message.Text} | {speech}");
            late.Writer.TryWrite(message.Text);
        };
        var stopped = false;
        backend.BackgroundStopped += () => stopped = true;
        var marker = Path.Combine(_root.FullName, "done.txt");
        backend.RequestSend(new(chat.Id, InBackground(25), []));
        await _replies.Reader.ReadAsync(token);
        Assert.True(backend.WorksInBackground);
        foreach (var word in new[] { "KUMQUAT", "APRICOT" })
        {
            backend.RequestSend(new(chat.Id, $"Only say the word {word}. Run nothing.", [], FreeMic: false));
            Assert.Contains(word, await _replies.Reader.ReadAsync(token));
            Assert.False(File.Exists(marker));
        }
        backend.RequestSend(new(chat.Id, "Write an essay of 900 words about whales. Use no tools for work.", []));
        await Task.Delay(2500, token);
        Assert.True(backend.TryInterruptReply());
        while (!_log.Any(l => l.Contains("finished False Stopped"))) await Task.Delay(50, token);
        backend.RequestSend(new(chat.Id, "Forget the essay, I do not want it any more. Only say the word MANGO.", []));
        Assert.Contains("MANGO", await _replies.Reader.ReadAsync(token));
        output.WriteLine($"shortened: {await backend.CompactAsync()}, context {backend.ContextTokens}");
        Assert.True(backend.WorksInBackground);
        Assert.False(File.Exists(marker));
        Assert.Contains("PELICAN", await late.Reader.ReadAsync(token));
        Assert.True(File.Exists(marker));
        Assert.False(stopped);
        while (backend.OwnsRunningTask) await Task.Delay(100, token);
        backend.RequestReconnect();
        foreach (var message in (await _opened.Reader.ReadAsync(token)).History!) output.WriteLine($"[{message.Role}] {message.Text}");
    }

    [SkippableFact]
    public async Task StopEndsACommandInTheBackground()
    {
        Skip.IfNot(Enabled);
        var token = _timeout.Token;
        var (backend, chat) = await OpenAsync(new Control());
        await using var _ = backend;
        var stopped = new TaskCompletionSource();
        backend.BackgroundStopped += () => stopped.TrySetResult();
        backend.RequestSend(new(chat.Id, InBackground(18), []));
        await _replies.Reader.ReadAsync(token);
        Assert.True(backend.WorksInBackground);
        backend.RequestStopReply();
        await stopped.Task.WaitAsync(token);
        Assert.False(backend.OwnsRunningTask);
        backend.RequestSend(new(chat.Id, "Only say the word KUMQUAT. Run nothing.", []));
        Assert.Contains("KUMQUAT", await _replies.Reader.ReadAsync(token));
        await Task.Delay(TimeSpan.FromSeconds(18), token);
        Assert.False(File.Exists(Path.Combine(_root.FullName, "done.txt")));
    }

    [SkippableFact]
    public async Task LooksAtAWindowInTime()
    {
        Skip.IfNot(Enabled);
        await using var observer = new ClaudeObserver();
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var hint = await observer.CheckAsync(new("Tell me as soon as the window is one plain color.", "", "", new(png, [])), _timeout.Token);
        output.WriteLine($"{clock.Elapsed.TotalSeconds:0.0} s: {hint} ({observer.LastReason})");
        Assert.NotNull(hint);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20));
    }

    public void Dispose()
    {
        _timeout.Dispose();
        // Only what this check made: the name of its temporary folder is new each time.
        var name = string.Concat(_root.FullName.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'));
        var chats = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects", name);
        if (Directory.Exists(chats)) Directory.Delete(chats, recursive: true);
        _root.Delete(recursive: true);
    }
}

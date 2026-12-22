using LiveAI.Core.Chat;
using LiveAI.Platform.Windows;

namespace LiveAI.App.Tests;

/// <summary>Opt-in: set LIVEAI_TEST_STEER=1. Speaks to the real Codex while it works in a new chat, which is archived afterwards.</summary>
public class SteerCheck(Xunit.Abstractions.ITestOutputHelper log)
{
    [SkippableFact]
    public Task SpeechJoinsTheTaskWithoutStoppingIt()
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_TEST_STEER") != "1");
        return Task.WhenAll(CheckAsync("Also put the word BANANA in your final answer.", false), CheckAsync("the of seven whilst a blue then the", true));
    }

    [SkippableFact]
    public async Task IgnoredSpeechIsDeletedFromTheChat()
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_TEST_STEER") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var threadId = "";
        await using var server = await CodexAppServer.StartAsync(timeout.Token, new WindowsDesktop().FindBundledCodex());
        async Task<string> SavedAsync() => (await server.CallAsync("thread/turns/list", new { threadId, itemsView = "full", limit = 10, sortDirection = "desc" }, timeout.Token)).GetRawText();
        try
        {
            await using var chat = new CodexAppServerBackend(new WindowsDesktop().FindBundledCodex) { EnablePresentation = true, OpeningPrompt = "Reply concisely." };
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<(bool, string)> done = new();
            var dropped = 0;
            ChatSession? session = null;
            chat.ChatOpened += id => threadId = id;
            chat.SessionChanged += s => { if (s != null) { session = s; opened.TrySetResult(); } };
            chat.SendFinished += (sent, _, message) => { if (!sent) done.TrySetResult((false, message)); };
            chat.UtteranceIgnored += () => dropped++;
            chat.ResponseFinished += (success, message) => done.TrySetResult((success, message));
            chat.Start();
            await opened.Task.WaitAsync(timeout.Token);
            async Task SayAsync(string text, bool freeMic)
            {
                done = new(TaskCreationOptions.RunContinuationsAsynchronously);
                chat.RequestSend(new ChatRequest(session!.Id, text, [], FreeMic: freeMic));
                Assert.Equal((true, ""), await done.Task.WaitAsync(timeout.Token));
            }
            // Also as the very first message, which leaves an empty chat behind.
            await SayAsync("the of seven whilst a blue then the", true);
            Assert.Equal(1, dropped);
            await SayAsync("LiveAI deletion check. Answer with the word APPLE.", false);
            await SayAsync("uh nineteen of the under but lamp so", true);
            Assert.Equal(2, dropped);
            var saved = await SavedAsync();
            log.WriteLine($"saved characters={saved.Length}");
            Assert.Contains("APPLE", saved);
            Assert.DoesNotContain("whilst a blue", saved);
            Assert.DoesNotContain("nineteen of", saved);
            await SayAsync("Which word did you answer with before?", false);
            Assert.Contains("Which word", await SavedAsync());
        }
        finally
        {
            if (threadId.Length > 0) await server.CallAsync("thread/archive", new { threadId }, CancellationToken.None);
        }
    }

    /// <summary>A second app server stands in for Codex Desktop and keeps the chat open.</summary>
    [SkippableFact]
    public async Task SpeechJoinsTheReplyWhenAnotherAppHasTheChatOpen()
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_TEST_STEER") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var find = new WindowsDesktop().FindBundledCodex;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var other = await CodexAppServer.StartAsync(timeout.Token, find());
        other.Notified += (method, _) => { if (method == "turn/completed") ended.TrySetResult(); };
        Directory.CreateDirectory(LocalProjects.CodexFolder);
        var original = (await other.CallAsync("thread/start", new { cwd = LocalProjects.CodexFolder }, timeout.Token)).Prop("thread").Str("id");
        var current = original;
        try
        {
            await other.CallAsync("turn/start", new { threadId = original, input = new[] { new { type = "text", text = "LiveAI copy check. Remember the word HERON. Reply only OK." } } }, timeout.Token);
            await ended.Task.WaitAsync(timeout.Token);
            await using var chat = new CodexAppServerBackend(find) { EnablePresentation = true, OpeningPrompt = "Reply concisely.", RestoreChat = original };
            var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            var done = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reply = "";
            chat.ChatOpened += id => current = id;
            chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
            chat.SendFinished += (sent, _, message) => { if (!sent) done.TrySetResult((false, message)); };
            chat.ResponseChanged += (_, text) => { if (text.Length > 0) reply = text; };
            chat.ResponseFinished += (success, message) => done.TrySetResult((success, message));
            chat.Start();
            var session = await opened.Task.WaitAsync(timeout.Token);
            Assert.Equal(original, current);
            chat.RequestSend(new ChatRequest(session.Id, "Run this PowerShell command once and wait for it: Start-Sleep -Seconds 12. Then answer with the word you were asked to remember.", [], FreeMic: true));
            while (!chat.OwnsRunningTask && !done.Task.IsCompleted) await Task.Delay(100, timeout.Token);
            await Task.Delay(3000, timeout.Token);
            Assert.True(await chat.SteerAsync(new ChatRequest(session.Id, "Also put the word BANANA in your final answer.", [], FreeMic: true)));
            Assert.True(await chat.SteerAsync(new ChatRequest(session.Id, "And the word CHERRY too.", [], FreeMic: true)));
            Assert.False(done.Task.IsCompleted);
            var (success, error) = await done.Task.WaitAsync(timeout.Token);
            log.WriteLine($"success={success} error={error} copied={current != original} reply={reply}");
            Assert.True(success, error);
            Assert.NotEqual(original, current);
            Assert.All(new[] { "HERON", "BANANA", "CHERRY" }, word => Assert.Contains(word, reply));
        }
        finally
        {
            foreach (var id in new[] { current, original }.Distinct()) await other.CallAsync("thread/archive", new { threadId = id }, CancellationToken.None);
        }
    }

    private async Task CheckAsync(string said, bool ignored)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var threadId = "";
        try
        {
            await using var chat = new CodexAppServerBackend(new WindowsDesktop().FindBundledCodex) { EnablePresentation = true, OpeningPrompt = "Reply concisely." };
            var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            var done = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reply = "";
            var dropped = false;
            ChatSession? session = null;
            chat.ChatOpened += id => threadId = id;
            chat.SessionChanged += s => { if (s != null) { session = s; opened.TrySetResult(s); } };
            chat.OpeningFailed += message => opened.TrySetException(new Exception(message));
            chat.SendFinished += (sent, _, message) => { if (!sent) done.TrySetResult((false, message)); };
            chat.ResponseChanged += (_, text) => { if (text.Length > 0) reply = text; };
            chat.UtteranceIgnored += () => dropped = true;
            chat.ResponseFinished += (success, message) => done.TrySetResult((success, message));
            chat.Start();
            await opened.Task.WaitAsync(timeout.Token);
            chat.RequestSend(new ChatRequest(session!.Id, "LiveAI steering check. Run this PowerShell command once and wait for it: Start-Sleep -Seconds 12. Then answer with the word APPLE.", []));
            while (!chat.OwnsRunningTask && !done.Task.IsCompleted) await Task.Delay(100, timeout.Token);
            if (done.Task.IsCompleted) Assert.Fail($"Ended early: {await done.Task}");
            await Task.Delay(5000, timeout.Token);
            Assert.True(await chat.SteerAsync(new ChatRequest(session.Id, said, [], FreeMic: true)));
            var (success, error) = await done.Task.WaitAsync(timeout.Token);
            log.WriteLine($"success={success} error={error} ignored={dropped} reply={reply}");
            Assert.True(success, error);
            Assert.Equal(ignored, dropped);
            Assert.Contains("APPLE", reply);
            Assert.Equal(!ignored, reply.Contains("BANANA"));
        }
        finally
        {
            if (threadId.Length > 0)
            {
                log.WriteLine($"Archiving {threadId}");
                await using var server = await CodexAppServer.StartAsync(CancellationToken.None, new WindowsDesktop().FindBundledCodex());
                await server.CallAsync("thread/archive", new { threadId }, CancellationToken.None);
            }
        }
    }
}

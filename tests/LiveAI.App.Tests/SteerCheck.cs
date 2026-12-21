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

    private async Task CheckAsync(string said, bool ignored)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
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
            chat.SessionChanged += s => { if (s != null) session = s; if (s?.IsManaged == true) opened.TrySetResult(s); };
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

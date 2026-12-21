using LiveAI.Core.Chat;
using LiveAI.Platform.Windows;

namespace LiveAI.App.Tests;

/// <summary>Opt-in: set LIVEAI_TEST_REVIEW=1. Runs a harmless command that needs approval in two new chats, which are archived afterwards.</summary>
public class ReviewCheck(Xunit.Abstractions.ITestOutputHelper log)
{
    [SkippableFact]
    public Task CodexReviewsCommandsOnlyWhileTheSettingIsOn()
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_TEST_REVIEW") != "1");
        return Task.WhenAll(CheckAsync(true), CheckAsync(false));
    }

    private async Task CheckAsync(bool on)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var threadId = "";
        try
        {
            // The draft starts with the opposite, so this also covers a change of the setting.
            await using (var chat = new CodexAppServerBackend(new WindowsDesktop().FindBundledCodex) { EnablePresentation = true, OpeningPrompt = "Reply concisely.", AutoReview = !on })
            {
                var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
                var done = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
                var reply = "";
                chat.ChatOpened += id => threadId = id;
                chat.SessionChanged += s => { if (s?.IsManaged == true) opened.TrySetResult(s); };
                chat.OpeningFailed += message => opened.TrySetException(new Exception(message));
                chat.SendFinished += (sent, _, message) => { if (!sent) done.TrySetResult((false, message)); };
                chat.ResponseChanged += (_, text) => { if (text.Length > 0) reply = text; };
                chat.ResponseFinished += (success, message) => done.TrySetResult((success, message));
                chat.Start();
                var session = await opened.Task.WaitAsync(timeout.Token);
                chat.AutoReview = on;
                chat.RequestSend(new ChatRequest(session.Id, "LiveAI approval check. Run this exact PowerShell command once with escalated permissions (outside the sandbox), justification \"read-only check of the tool version\": git --version. "
                    + "Then reply with only its output, or only the word DENIED if the request was refused. Do not try another way.", []));
                var (success, error) = await done.Task.WaitAsync(timeout.Token);
                log.WriteLine($"on={on} success={success} error={error} reply={reply}");
                Assert.True(success, error);
                Assert.Contains(on ? "git version" : "DENIED", reply);
            }
            // What any other app, such as Codex Desktop, gets when it opens the chat.
            await using var other = await CodexAppServer.StartAsync(timeout.Token, new WindowsDesktop().FindBundledCodex());
            var opened2 = await other.CallAsync("thread/resume", new { threadId, excludeTurns = true }, timeout.Token);
            log.WriteLine($"on={on} saved={opened2.Str("approvalsReviewer")}");
            Assert.Equal(on ? "auto_review" : "user", opened2.Str("approvalsReviewer"));
        }
        finally
        {
            if (threadId.Length > 0)
            {
                await using var server = await CodexAppServer.StartAsync(CancellationToken.None, new WindowsDesktop().FindBundledCodex());
                await server.CallAsync("thread/archive", new { threadId }, CancellationToken.None);
                log.WriteLine($"Archived {threadId}");
            }
        }
    }
}

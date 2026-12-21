using LiveAI.Core.Chat;
using LiveAI.Platform.Windows;

namespace LiveAI.App.Tests;

/// <summary>Opt-in: set LIVEAI_TEST_REVIEW=1. Runs a harmless command that needs approval in three new chats, which are archived afterwards.</summary>
public class ReviewCheck(Xunit.Abstractions.ITestOutputHelper log)
{
    [SkippableFact]
    public Task CommandsFollowTheApprovalSetting()
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_TEST_REVIEW") != "1");
        return Task.WhenAll(CheckAsync("review"), CheckAsync("ask"), CheckAsync("all"));
    }

    private async Task CheckAsync(string mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var threadId = "";
        try
        {
            // The draft starts with the opposite, so this also covers a change of the setting.
            await using (var chat = new CodexAppServerBackend(new WindowsDesktop().FindBundledCodex) { EnablePresentation = true, OpeningPrompt = "Reply concisely.", Approvals = mode == "ask" ? "review" : "ask" })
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
                chat.Approvals = mode;
                // With full access there is nothing to request. The sandbox would block the network.
                chat.RequestSend(new ChatRequest(session.Id, mode == "all"
                    ? "LiveAI approval check. Run this exact PowerShell command once: curl.exe -s -o NUL -w \"HTTP%{http_code}\" https://example.com. Then reply with only its output."
                    : "LiveAI approval check. Run this exact PowerShell command once with escalated permissions (outside the sandbox), justification \"read-only check of the tool version\": git --version. "
                    + "Then reply with only its output, or only the word DENIED if the request was refused. Do not try another way.", []));
                var (success, error) = await done.Task.WaitAsync(timeout.Token);
                log.WriteLine($"on={mode} success={success} error={error} reply={reply}");
                Assert.True(success, error);
                Assert.Contains(mode switch { "all" => "HTTP200", "review" => "git version", _ => "DENIED" }, reply);
            }
            // What any other app, such as Codex Desktop, gets when it opens the chat.
            await using var other = await CodexAppServer.StartAsync(timeout.Token, new WindowsDesktop().FindBundledCodex());
            var opened2 = await other.CallAsync("thread/resume", new { threadId, excludeTurns = true }, timeout.Token);
            log.WriteLine($"on={mode} saved={opened2.Str("approvalsReviewer")} {opened2.Str("approvalPolicy")} {opened2.Prop("sandbox").Str("type")}");
            if (mode == "all") Assert.Equal(("never", "dangerFullAccess"), (opened2.Str("approvalPolicy"), opened2.Prop("sandbox").Str("type")));
            else Assert.Equal(mode == "review" ? "auto_review" : "user", opened2.Str("approvalsReviewer"));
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

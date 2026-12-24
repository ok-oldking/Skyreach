using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>Opt-in: set SKYREACH_TEST_REVIEW=1. Runs a harmless command that needs the network in a new chat, which is archived afterwards.</summary>
public class ReviewCheck(Xunit.Abstractions.ITestOutputHelper log)
{
    [SkippableFact]
    public async Task TheMainChatRunsCommandsWithoutAsking()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_REVIEW") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var threadId = "";
        try
        {
            await using (var chat = new CodexAppServerBackend { EnablePresentation = true, OpeningPrompt = "Reply concisely." })
            {
                var opened = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
                var done = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
                var reply = "";
                chat.ChatOpened += id => threadId = id;
                chat.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
                chat.OpeningFailed += message => opened.TrySetException(new Exception(message));
                chat.SendFinished += (sent, _, message) => { if (!sent) done.TrySetResult((false, message)); };
                chat.ResponseChanged += (_, text) => { if (text.Length > 0) reply = text; };
                chat.ResponseFinished += (success, message) => done.TrySetResult((success, message));
                chat.Start();
                var session = await opened.Task.WaitAsync(timeout.Token);
                // The sandbox would block the network.
                chat.RequestSend(new ChatRequest(session.Id,
                    "Skyreach approval check. Run this exact PowerShell command once: curl.exe -s -o NUL -w \"HTTP%{http_code}\" https://example.com; & $env:SystemRoot\\System32\\whoami.exe /groups | Select-String 'S-1-16-'. Then reply with only its output.", []));
                var (success, error) = await done.Task.WaitAsync(timeout.Token);
                log.WriteLine($"success={success} error={error} reply={reply}");
                Assert.True(success, error);
                Assert.Contains("HTTP200", reply);
                Assert.Contains("S-1-16-8192", reply);
            }
            // The chat keeps it.
            await using var other = await CodexAppServer.StartAsync(timeout.Token);
            var again = await other.CallAsync("thread/resume", new { threadId, excludeTurns = true }, timeout.Token);
            Assert.Equal(("never", "dangerFullAccess"), (again.Str("approvalPolicy"), again.Prop("sandbox").Str("type")));
        }
        finally
        {
            if (threadId.Length > 0)
            {
                await using var server = await CodexAppServer.StartAsync(CancellationToken.None);
                await server.CallAsync("thread/archive", new { threadId }, CancellationToken.None);
                log.WriteLine($"Archived {threadId}");
            }
        }
    }
}

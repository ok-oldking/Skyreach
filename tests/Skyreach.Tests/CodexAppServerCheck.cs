using Skyreach.Core.Chat;
using Xunit.Abstractions;

namespace Skyreach.Tests;

/// <summary>
/// Sends one message to a real local Codex chat through <c>codex app-server</c>.
/// Set SKYREACH_CODEX_APP_THREAD to the ID of a throwaway chat, or SKYREACH_CODEX_LOCAL_PROJECT=1
/// to start a chat in a local Skyreach test project.
/// </summary>
public class CodexAppServerCheck(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    [SkippableFact]
    public async Task SendsToARealCodexChat()
    {
        var threadId = Environment.GetEnvironmentVariable("SKYREACH_CODEX_APP_THREAD");
        Skip.If(string.IsNullOrWhiteSpace(threadId));
        await CheckAsync((chat, sessionId) => chat.OpenRecentChat(sessionId, new RecentChat("", threadId, false)));
    }

    [SkippableFact]
    public async Task UnderstandsWhatIsAttached()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_CODEX_LOCAL_PROJECT") != "1");
        var folder = Directory.CreateTempSubdirectory("Skyreach-CodexCheck-");
        try
        {
            await CheckAsync((chat, _) =>
            {
                chat.OpeningPrompt = "Reply concisely.";
                chat.OpenChat(chat.ProviderId);
            }, session => ClaudeCodeCheck.WithAttachments(session, folder.FullName));
        }
        finally { folder.Delete(recursive: true); }
    }

    [SkippableFact]
    public async Task StartsARealCodexChat()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_CODEX_LOCAL_PROJECT") != "1");
        await CheckAsync((chat, _) =>
        {
            chat.OpeningPrompt = "Reply concisely.";
            chat.OpenChat(chat.ProviderId);
        });
    }

    private async Task CheckAsync(Action<CodexAppServerBackend, string> open, Func<string, (ChatRequest Request, string[] Answers)>? ask = null)
    {
        await using var chat = new CodexAppServerBackend();
        var sessions = new List<ChatSession>();
        var opened = new SemaphoreSlim(0);
        chat.SessionChanged += session => { if (session != null) { lock (sessions) sessions.Add(session); opened.Release(); } };
        string? failure = null;
        chat.OpeningFailed += message => { failure = message; opened.Release(); };
        chat.Start();
        Assert.True(await opened.WaitAsync(Timeout));
        Assert.Null(failure);
        open(chat, sessions[^1].Id);
        Assert.True(await opened.WaitAsync(Timeout));
        Assert.Null(failure);
        var session = sessions[^1];
        if (chat.OpeningPrompt != null) Assert.Equal(chat.SkyreachProject(), session.Project);
        output.WriteLine($"Opened {session.Title} with {session.History?.Count} messages");

        var done = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = "";
        chat.SendFinished += (sent, _, message) => { if (!sent) done.TrySetResult((false, message)); };
        chat.ResponseChanged += (status, text) => { if (text.Length > 0) reply = text; };
        chat.ResponseFinished += (success, message) => done.TrySetResult((success, message));
        var started = DateTime.UtcNow;
        var word = $"SKYREACH-{Random.Shared.Next(1000, 9999)}";
        var (request, answers) = ask?.Invoke(session.Id) ?? (new ChatRequest(session.Id, $"Skyreach app-server backend check. Reply with exactly: {word}", []), [word]);
        chat.RequestSend(request);
        var (success, message) = await done.Task.WaitAsync(Timeout);
        output.WriteLine($"{(DateTime.UtcNow - started).TotalSeconds:F1}s success={success} message={message} reply={reply}");
        Assert.True(success, message);
        Assert.All(answers, a => Assert.Contains(a, reply, StringComparison.OrdinalIgnoreCase));
        chat.RequestReconnect();
        Assert.True(await opened.WaitAsync(Timeout));
        output.WriteLine(string.Join(" | ", sessions[^1].History!.Select(m => $"{m.Role}: {m.Text} [{Attachment.Names(m.Attachments)}]")));
    }
}

using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;

namespace LiveAI.Tests;

public sealed class ChatProviderTests
{
    [Fact]
    public void OnlyCodexIsOfferedAsTheMainChat()
    {
        // Claude Code and Antigravity take tasks from LiveAI. That does not make them main chats.
        Assert.Equal([ChatProviders.Codex], ChatProviders.All);
        Assert.Same(ChatProviders.Codex, ChatProviders.Default);
        Assert.Null(ChatProviders.Find(ClaudeCodeBackend.Id));
        Assert.Null(ChatProviders.Find("antigravity"));
        Assert.Null(ChatProviders.Find(null));
    }

    [Fact]
    public void SavedChatsKeepTheirKeyInTheSettingsFile()
    {
        var settings = new AppSettings();
        ChatProviders.Codex.SaveChat(settings, "thread-1");
        settings.Normalize();
        Assert.Equal("thread-1", settings.CodexChat);
        Assert.Equal("thread-1", ChatProviders.Codex.SavedChat(settings));
    }

    [Fact]
    public async Task CodexKeepsAllItsFeatures()
    {
        await using var codex = new CodexAppServerBackend();
        Assert.IsAssignableFrom<IModelPicker>(codex);
        Assert.IsAssignableFrom<ISteeringChat>(codex);
        Assert.IsAssignableFrom<IRecoveringChat>(codex);
        Assert.IsAssignableFrom<IAudioChat>(codex);
        Assert.IsAssignableFrom<IEarlySpeechChat>(codex);
        Assert.IsAssignableFrom<ICodexVoiceChat>(codex);
        Assert.IsAssignableFrom<IToolChat>(codex);
        Assert.IsAssignableFrom<IProactiveChat>(codex);
        Assert.IsAssignableFrom<IApprovalChat>(codex);
        Assert.IsAssignableFrom<IReviewedToolsChat>(codex);
        Assert.Equal(new ChatProject(LocalProjects.CodexFolder, ChatProject.ManagedName, "Codex"), codex.LiveAIProject());
        await using var observer = codex.CreateObserver(".");
        Assert.IsType<CodexObserver>(observer);
    }

    [Fact]
    public async Task ClaudeCodeTellsWhenItConnectsAndRunsAReply()
    {
        var root = Directory.CreateTempSubdirectory("LiveAI-ProviderTests-");
        try
        {
            var release = new TaskCompletionSource();
            await using var claude = new ClaudeCodeBackend(new ClaudeSessions(root.FullName, []), () => "unused", async (_, _, _, sent, _, _) =>
            {
                sent();
                await release.Task;
            });
            var opened = new TaskCompletionSource<ChatSession>();
            var running = new TaskCompletionSource();
            var done = new TaskCompletionSource();
            claude.SessionChanged += s => { if (s != null) opened.TrySetResult(s); };
            claude.SendFinished += (_, _, _) => running.TrySetResult();
            claude.ResponseFinished += (_, _) => done.TrySetResult();
            var wait = TimeSpan.FromSeconds(10);
            Assert.True(claude.IsConnecting);
            Assert.False(claude.OwnsRunningTask);
            claude.Start();
            var session = await opened.Task.WaitAsync(wait);
            claude.RequestSend(new(session.Id, "Question?", []));
            await running.Task.WaitAsync(wait);
            Assert.False(claude.IsConnecting);
            Assert.True(claude.OwnsRunningTask);
            release.SetResult();
            await done.Task.WaitAsync(wait);
            Assert.False(claude.OwnsRunningTask);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task AFailedConnectionIsNoLongerConnecting()
    {
        var root = Directory.CreateTempSubdirectory("LiveAI-ProviderTests-");
        try
        {
            await using var claude = new ClaudeCodeBackend(new ClaudeSessions(root.FullName, []), () => null);
            var failed = new TaskCompletionSource<string>();
            claude.OpeningFailed += error => failed.TrySetResult(error);
            claude.Start();
            Assert.Equal(ClaudeCli.Missing, await failed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(claude.IsConnecting);
        }
        finally { root.Delete(true); }
    }
}

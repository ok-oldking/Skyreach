using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;

namespace Skyreach.Tests;

public sealed class ChatProviderTests
{
    [Fact]
    public void CodexClaudeCodeAndAntigravityAreOfferedAsTheMainChat()
    {
        Assert.Equal([ChatProviders.Codex, ChatProviders.ClaudeCode, ChatProviders.Antigravity], ChatProviders.All);
        Assert.Same(ChatProviders.Codex, ChatProviders.Default);
        Assert.Same(ChatProviders.ClaudeCode, ChatProviders.Find(ClaudeCodeBackend.Id));
        Assert.Same(ChatProviders.Antigravity, ChatProviders.Find("antigravity"));
        Assert.Null(ChatProviders.Find("unknown"));
        Assert.Null(ChatProviders.Find(null));
    }

    [Fact]
    public void EachProviderKeepsItsOwnChatAndModel()
    {
        var settings = new AppSettings();
        ChatProviders.Codex.SaveChat(settings, "thread");
        ChatProviders.Codex.SaveModel!(settings, new("tier:flagship", "high"));
        Assert.Null(ChatProviders.ClaudeCode.SavedModel!(settings));
        ChatProviders.ClaudeCode.SaveChat(settings, "session");
        ChatProviders.ClaudeCode.SaveModel!(settings, new("", "low"));
        Assert.Null(ChatProviders.Antigravity.SavedModel!(settings));
        ChatProviders.Antigravity.SaveChat(settings, "conversation");
        ChatProviders.Antigravity.SaveModel!(settings, new("tier:economy", ""));
        settings.DefaultProvider = ClaudeCodeBackend.Id;
        settings.Normalize();
        Assert.Equal(ClaudeCodeBackend.Id, settings.DefaultProvider);
        Assert.Equal("conversation", ChatProviders.Antigravity.SavedChat(settings));
        Assert.Equal(new ModelChoice("tier:economy", ""), ChatProviders.Antigravity.SavedModel!(settings));
        Assert.Equal(("thread", "session"), (ChatProviders.Codex.SavedChat(settings), ChatProviders.ClaudeCode.SavedChat(settings)));
        Assert.Equal(new ModelChoice("tier:flagship", "high"), ChatProviders.Codex.SavedModel!(settings));
        Assert.Equal(new ModelChoice("", "low"), ChatProviders.ClaudeCode.SavedModel!(settings));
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
        Assert.IsAssignableFrom<IReviewedToolsChat>(codex);
        Assert.Equal(new ChatProject(LocalProjects.CodexFolder, ChatProject.ManagedName, "Codex"), codex.SkyreachProject());
        await using var observer = codex.CreateObserver(".");
        Assert.IsType<CodexObserver>(observer);
    }

    [Fact]
    public async Task ClaudeCodeHasTheFeaturesThatItsCommandLineSupports()
    {
        await using var claude = new ClaudeCodeBackend();
        Assert.IsAssignableFrom<IModelChoiceChat>(claude);
        Assert.IsAssignableFrom<ISteeringChat>(claude);
        Assert.IsAssignableFrom<IRecoveringChat>(claude);
        Assert.IsAssignableFrom<IEarlySpeechChat>(claude);
        Assert.IsAssignableFrom<IToolChat>(claude);
        Assert.IsAssignableFrom<IProactiveChat>(claude);
        Assert.IsAssignableFrom<IReviewedToolsChat>(claude);
        // It takes no sound, and Codex can only read its own chats aloud.
        ILocalChatBackend chat = claude;
        Assert.False(chat is IAudioChat or ICodexVoiceChat);
        Assert.NotEqual(LocalProjects.CodexFolder, claude.SkyreachProject().Id);
        Assert.True(LocalProjects.IsManaged(claude.SkyreachProject()));
    }

    [Fact]
    public async Task AntigravityAlsoHearsRecordings()
    {
        await using var chat = ChatProviders.Antigravity.CreateChat(new SettingsStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")));
        Assert.True(chat is IModelChoiceChat and ISteeringChat and IRecoveringChat and IAudioChat and IEarlySpeechChat and IToolChat and IProactiveChat and IReviewedToolsChat);
        // It makes no sound, and Codex can only read its own chats aloud.
        Assert.False(chat is ICodexVoiceChat);
        Assert.DoesNotContain(chat.SkyreachProject().Id, new[] { LocalProjects.CodexFolder, LocalProjects.DefaultFolder });
        Assert.True(LocalProjects.IsManaged(chat.SkyreachProject()));
    }

    [Fact]
    public async Task AFailedConnectionIsNoLongerConnecting()
    {
        var root = Directory.CreateTempSubdirectory("Skyreach-ProviderTests-");
        try
        {
            await using var claude = new ClaudeCodeBackend(new ClaudeSessions(root.FullName), () => null);
            var failed = new TaskCompletionSource<string>();
            claude.OpeningFailed += error => failed.TrySetResult(error);
            claude.Start();
            Assert.Equal(ClaudeCli.Missing, await failed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(claude.IsConnecting);
        }
        finally { root.Delete(true); }
    }
}

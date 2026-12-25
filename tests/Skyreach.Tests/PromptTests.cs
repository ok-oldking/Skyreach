using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;

namespace Skyreach.Tests;

public class PromptTests
{
    [Theory]
    [InlineData(null, true, true)]
    [InlineData("{}", true, true)]
    [InlineData("{\"pc_control\":false}", false, true)]
    [InlineData("{\"agent_tasks\":false}", true, false)]
    [InlineData("{\"pc_control\":false,\"agent_tasks\":false}", false, false)]
    public void ChatToolsDefaultOnAndRespectSavedChoices(string? json, bool pcControl, bool agentTasks)
    {
        var folder = Directory.CreateTempSubdirectory("skyreach-chat-tools-");
        try
        {
            var path = Path.Combine(folder.FullName, "config.json");
            if (json != null) File.WriteAllText(path, json);
            var store = new SettingsStore(path);
            Assert.Equal(pcControl, store.Settings.PcControl);
            Assert.Equal(agentTasks, store.Settings.AgentTasks);
            store.SaveNow();
            var saved = new SettingsStore(path).Settings;
            Assert.Equal(pcControl, saved.PcControl);
            Assert.Equal(agentTasks, saved.AgentTasks);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("en", "silently infer", "progress updates", "parentheses", "gameplay", "writing", "read-only")]
    [InlineData("zh", "不复述听错的词", "进度更新", "括号", "游戏", "写作", "查进度只读")]
    public void DefaultAdaptsToTheTaskAndHandlesDictationSilently(string language, params string[] expected)
    {
        Assert.All(expected, phrase => Assert.Contains(phrase, ChatPrompt.Default(language)));
    }

    [Theory]
    [InlineData("chatgpt")]
    [InlineData("gemini")]
    [InlineData("codex-desktop")]
    public void OnlyCodexProfilesResumeTheirSavedThreadOnUpgrade(string provider)
    {
        var settings = new AppSettings { DefaultProvider = provider, CodexChat = "saved", PlayingBackend = "web" };
        settings.Normalize();
        Assert.Equal(CodexAppServerBackend.Id, settings.DefaultProvider);
        Assert.Equal(provider == "codex-desktop" ? "saved" : "", settings.CodexChat);
        Assert.Equal("none", settings.PlayingBackend);
    }

    [Fact]
    public void OnlyWholeUserMessagesCountAsEvidence()
    {
        ChatMessage[] history = [new("assistant", "Test"), new("user", "Can you explain Test?"), new("user", "My\n  prompt")];
        Assert.False(PromptHistory.Matches(history, "Test"));
        Assert.True(PromptHistory.Matches(history, "My prompt"));
        Assert.False(PromptHistory.Matches(history, "My prompt!"));
    }
}

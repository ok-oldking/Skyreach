using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;

namespace LiveAI.Tests;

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
        var folder = Directory.CreateTempSubdirectory("liveai-chat-tools-");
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
        var settings = new AppSettings { Language = language };
        Assert.All(expected, phrase => Assert.Contains(phrase, settings.Instructions));
        Assert.Equal(settings.BasePrompt, settings.Instructions);
    }

    [Theory]
    [InlineData("custom", "请用中文回答。")]
    [InlineData("none", "")]
    [InlineData("default", null)]
    [InlineData("missing", null)]
    public void MigratesOneSelectionAndKeepsTheOldLibraryForRecovery(string selection, string? expected)
    {
        var folder = Directory.CreateTempSubdirectory("liveai-prompts-");
        try
        {
            var path = Path.Combine(folder.FullName, "config.json");
            File.WriteAllText(path, """
                {"language":"zh","default_provider":"gemini","chat_destination":"old","chat_window":"old",
                 "prompts":{"zh":{"selected_id":"SELECT","items":[
                    {"id":"default","name":"默认","text":"Previous default"},
                    {"id":"custom","name":"Mine","text":"请用中文回答。现在只需回复“准备好了”。"}]},
                  "en":{"selected_id":"a","items":[{"id":"a","name":"Another","text":"Keep this"}]}}}
                """.Replace("SELECT", selection));
            var store = new SettingsStore(path);
            Assert.Equal(expected, store.Settings.Prompt);
            Assert.Equal(expected ?? ChatPrompt.Default("zh"), store.Settings.Instructions);
            store.Settings.Prompt = "First line\nSecond line";
            store.Settings.Language = "en";
            store.SaveNow();
            var loaded = new SettingsStore(path);
            Assert.Equal("First line\nSecond line", loaded.Settings.Instructions);
            Assert.Equal(CodexAppServerBackend.Id, loaded.Settings.DefaultProvider);
            Assert.Contains("Keep this", loaded.Settings.LegacyPrompts!.Value.ToString());
            Assert.DoesNotContain("chat_destination", File.ReadAllText(path));
            Assert.DoesNotContain("chat_window", File.ReadAllText(path));
            loaded.Settings.Prompt = null;
            loaded.SaveNow();
            Assert.Equal(ChatPrompt.Default("en"), new SettingsStore(path).Settings.Instructions);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void OnlyExplicitSidebarRequestsOpenDesktopAcrossRestartsAndPromptEdits()
    {
        var folder = Directory.CreateTempSubdirectory("liveai-prompts-");
        try
        {
            var path = Path.Combine(folder.FullName, "config.json");
            var root = Path.Combine(folder.FullName, "A B #默认", "LiveAI");
            var file = Path.Combine(root, "AGENTS.md");
            var links = new List<string>();
            var store = new SettingsStore(path);
            var first = new CodexWorkspace(store, links.Add) { Folder = root };
            store.Settings.Prompt = "First instruction";
            first.SyncPrompt();
            store.SaveNow();
            Assert.Contains("First instruction", File.ReadAllText(file));
            var loaded = new SettingsStore(path);
            var second = new CodexWorkspace(loaded, links.Add) { Folder = root };
            second.SyncPrompt();
            loaded.Settings.Prompt = "Second instruction";
            second.SyncPrompt();
            Assert.Empty(links);
            Assert.Contains("Second instruction", File.ReadAllText(file));
            Assert.DoesNotContain("First instruction", File.ReadAllText(file));
            loaded.Settings.Prompt = "";
            second.SyncPrompt();
            Assert.False(File.Exists(file));
            Assert.Empty(links);
            second.AddToSidebar();
            Assert.Equal("codex://new?path=" + Uri.EscapeDataString(root), Assert.Single(links));
            second.AddToSidebar();
            Assert.Equal(2, links.Count);
            File.WriteAllText(file, "Personal instructions");
            Assert.Throws<IOException>(second.SyncPrompt);
            Assert.Equal("Personal instructions", File.ReadAllText(file));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void FailedDesktopLaunchCanBeRetried()
    {
        var folder = Directory.CreateTempSubdirectory("liveai-prompts-");
        try
        {
            var store = new SettingsStore(Path.Combine(folder.FullName, "config.json"));
            var attempts = 0;
            var workspace = new CodexWorkspace(store, _ =>
            {
                if (++attempts == 1) throw new IOException();
            }) { Folder = folder.FullName };
            Assert.Throws<IOException>(() => workspace.AddToSidebar());
            workspace.SyncPrompt();
            Assert.Equal(1, attempts);
            workspace.AddToSidebar();
            Assert.Equal(2, attempts);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("chatgpt")]
    [InlineData("gemini")]
    [InlineData("claude-code")]
    [InlineData("codex-desktop")]
    public void OnlyCodexProfilesResumeTheirSavedThreadOnUpgrade(string provider)
    {
        var settings = new AppSettings { DefaultProvider = provider, CodexChat = "saved", Prompt = "Keep it short.", PlayingBackend = "web" };
        settings.Normalize();
        Assert.Equal(CodexAppServerBackend.Id, settings.DefaultProvider);
        Assert.Equal(provider == "codex-desktop" ? "saved" : "", settings.CodexChat);
        Assert.Equal("Keep it short.", settings.Prompt);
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

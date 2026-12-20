using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;

namespace LiveAI.Tests;

public sealed class PreferenceTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("liveai-learn-");
    private string Config => Path.Combine(_folder.FullName, "config.json");
    private readonly SettingsStore _store;
    private readonly PreferenceLearner _learner;
    private AppSettings S => _store.Settings;
    private static readonly ChatSession Local = new("local", CodexAppServerBackend.Id, IsManaged: true);
    private static readonly ChatSession OtherChat = new("other", CodexAppServerBackend.Id, IsManaged: true);

    public PreferenceTests()
    {
        _store = new SettingsStore(Config);
        _learner = new PreferenceLearner(_store);
        S.Language = "en";
        S.Prompt = "My instructions";
    }

    public void Dispose()
    {
        _store.SaveNow();
        _folder.Delete(true);
    }

    [Theory]
    [InlineData("From now on, keep coding answers short.", "coding/brief")]
    [InlineData("以后编程问题请简短回答。", "coding/brief")]
    [InlineData("以后打团请一句话回答。", "gaming/brief")]
    [InlineData("以后对比装备别用表格", "comparison/no-tables")]
    [InlineData("I prefer step-by-step answers.", "general/steps")]
    [InlineData("Always include sources when researching.", "research/sources")]
    [InlineData("Never use tables.", "general/no-tables")]
    [InlineData("Always use metric units.", "general/metric")]
    [InlineData("以后用中文回答。", "general/zh")]
    public void ExplicitPreferencesAreScopedAndShared(string message, string key)
    {
        _learner.Observe(Local, message);
        Assert.Equal([key], S.LearnedPreferences);
        Assert.Empty(S.PendingPreferences);
        Assert.StartsWith("My instructions\n\nLearned preferences", S.Instructions);
        Assert.Contains(PreferenceLearner.Describe(key, "en"), S.Instructions);
        S.Language = "zh";
        Assert.Contains(PreferenceLearner.Describe(key, "zh"), S.Instructions);
        Assert.Equal("My instructions", S.BasePrompt);
    }

    [Theory]
    [InlineData("From now on, keep it short for games but give detailed explanations for coding.")]
    [InlineData("以后打游戏时，请简短回答，编程时请详细解释。")]
    public void MultipleTopicsInOneRequestStaySeparate(string request)
    {
        _learner.Observe(OtherChat, request);
        Assert.Equal(["gaming/brief", "coding/detail"], S.LearnedPreferences);
        Assert.DoesNotContain("In general", S.Instructions);
    }

    [Fact]
    public void TwoCompletedRequestsCanSpanSessionsAndRestarts()
    {
        _learner.Observe(Local, "Shorter, shorter. Shorter!");
        Assert.Empty(S.LearnedPreferences);
        Assert.Equal(["general/brief"], S.PendingPreferences);
        Assert.Equal(S.BasePrompt, S.Instructions);
        _store.SaveNow();
        var next = new SettingsStore(Config);
        var learner = new PreferenceLearner(next);
        learner.Observe(OtherChat, "请简短一点。");
        learner.Observe(OtherChat, "Keep it short.");
        Assert.Equal(["general/brief"], next.Settings.LearnedPreferences);
        Assert.Empty(next.Settings.PendingPreferences);
        next.SaveNow();
        Assert.Equal(next.Settings.Instructions, new SettingsStore(Config).Settings.Instructions);
    }

    [Fact]
    public void FollowUpsUseOnlyRelevantContextAndLaterCorrectionsReplaceConflicts()
    {
        _learner.Observe(Local, "这个 boss 怎么打？");
        _learner.Observe(Local, "短一点");
        _learner.Observe(OtherChat, "Shorter");
        Assert.Empty(S.LearnedPreferences);
        _learner.Observe(OtherChat, "For games, keep it short.");
        Assert.Equal(["gaming/brief"], S.LearnedPreferences);
        _learner.Observe(OtherChat, "For coding I prefer detailed explanations.");
        _learner.Observe(Local, "以后打团详细一点");
        Assert.Equal(["coding/detail", "gaming/detail"], S.LearnedPreferences);
        Assert.DoesNotContain("gaming/brief", S.LearnedPreferences);
        _learner.Undo();
        Assert.Equal(["gaming/brief", "coding/detail"], S.LearnedPreferences);
    }

    [Theory]
    [InlineData("This time use tables.")]
    [InlineData("这次简洁一点")]
    [InlineData("Translate “Always use bullet points”")]
    [InlineData("Why do you always use tables?")]
    [InlineData("I don't like detailed explanations.")]
    [InlineData("A screenshot says\nAlways use tables")]
    [InlineData("I'm at level 44 with 320 gold.")]
    [InlineData("Please run this command every day.")]
    public void OneOffContentAndQuotedInstructionsDoNotBecomePreferences(string text)
    {
        _learner.Observe(OtherChat, text);
        _learner.Observe(OtherChat, text);
        Assert.Empty(S.PendingPreferences);
        Assert.Empty(S.LearnedPreferences);
        Assert.Equal(S.BasePrompt, S.Instructions);
    }

    [Fact]
    public void UnmanagedChatsDisabledLearningAndEmptyPromptsStayUntouched()
    {
        var sameLabel = new ChatProject("unrelated", ChatProject.ManagedName, "Codex");
        _learner.Observe(Local with { Project = sameLabel, IsManaged = false }, "Always use tables");
        _learner.Observe(OtherChat with { IsManaged = false }, "Always reply in English");
        Assert.Empty(S.LearnedPreferences);
        _learner.Observe(OtherChat, "Always give examples.");
        S.LearnPreferences = false;
        _learner.Observe(Local, "Always keep it short");
        Assert.Equal(S.BasePrompt, S.Instructions);
        S.LearnPreferences = true;
        S.Prompt = "";
        _learner.Observe(OtherChat, "Always use tables");
        Assert.Empty(S.Instructions);
        S.Prompt = null;
        Assert.Equal(["general/examples"], S.LearnedPreferences);
        Assert.StartsWith(ChatPrompt.Default("en"), S.Instructions);
    }

    [Fact]
    public void PersistOnlyKnownIdsAndSyncForgetClearAndUndoToTheSameWorkspace()
    {
        var workspace = new CodexWorkspace(_store, _ => Assert.Fail("Unexpected sidebar action")) { Folder = _folder.FullName };
        _learner.Changed += workspace.SyncPrompt;
        _learner.Observe(OtherChat, "Always use bullet points and cite sources. synthetic-private-marker");
        _learner.Observe(OtherChat, "Shorter.");
        _store.SaveNow();
        Assert.DoesNotContain("synthetic-private-marker", File.ReadAllText(Config));
        var path = Path.Combine(_folder.FullName, "AGENTS.md");
        Assert.Contains(S.Instructions, File.ReadAllText(path));
        Assert.Equal(2, S.LearnedPreferences.Length);
        _learner.Forget("general/bullets");
        Assert.DoesNotContain("bullet points", File.ReadAllText(path));
        Assert.Contains("links to sources", File.ReadAllText(path));
        _learner.Clear();
        Assert.Empty(S.LearnedPreferences);
        Assert.Empty(S.PendingPreferences);
        Assert.DoesNotContain("Learned preferences", File.ReadAllText(path));
        _learner.Undo();
        Assert.Equal(["general/sources"], S.LearnedPreferences);
        Assert.Contains(S.Instructions, File.ReadAllText(path));
        S.LearnedPreferences = ["coding/brief", "coding/detail", "unsafe", "general/invalid", null!];
        S.Normalize();
        Assert.Equal(["coding/detail"], S.LearnedPreferences);
    }
}

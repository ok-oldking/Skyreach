using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;

namespace Skyreach.Tests;

public sealed class AgentModelsTests
{
    private static JsonElement Claude(string value, string resolved, string name) => JsonSerializer.SerializeToElement(new { value, resolvedModel = resolved, displayName = name, supportedEffortLevels = new[] { "low" } });

    [Fact]
    public void ClaudeTiersAreFableOpusAndSonnetAndNeverHaiku()
    {
        var models = AgentModels.Claude([Claude("default", "claude-opus-5-6", "Default"), Claude("opus", "claude-opus-5-6", "Opus 5.6"), Claude("sonnet", "claude-sonnet-5-6", "Sonnet 5.6"),
            Claude("fable", "claude-fable-5-2", "Fable 5.2"), Claude("haiku", "claude-haiku-5-5", "Haiku 5.5"), Claude("claude-opus-5-6", "claude-opus-5-6", "Opus 5.6")]);
        Assert.Equal(["Fable 5.2", "Opus 5.6", "Sonnet 5.6"], AgentModels.TierNames.Select(t => models.Tiers[t].Name));
        // A picked model is saved with its version, not with the name that follows new ones.
        Assert.Equal(["claude-opus-5-6", "claude-sonnet-5-6", "claude-fable-5-2", "claude-haiku-5-5"], models.Models.Select(m => m.Id));
        var without = AgentModels.Claude([Claude("opus", "claude-opus-5-6", "Opus 5.6"), Claude("haiku", "claude-haiku-5-5", "Haiku 5.5")]);
        Assert.Equal([AgentModels.Balanced], without.Tiers.Keys);
        Assert.Throws<AgentError>(() => without.Resolve(new("tier:economy"), "Claude Code"));
    }

    [Fact]
    public void ChoicesAreSavedAndOldSettingsHaveNone()
    {
        var folder = Directory.CreateTempSubdirectory("skyreach-models-");
        try
        {
            var path = Path.Combine(folder.FullName, "config.json");
            File.WriteAllText(path, """{"claude_approvals":"all","approvals":"ask"}""");
            var old = new SettingsStore(path);
            var s = old.Settings;
            Assert.All([s.CodexTaskModel, s.CodexTaskEffort, s.ClaudeTaskModel, s.ClaudeTaskEffort, s.AntigravityTaskModel, s.AntigravityTaskEffort], v => Assert.Equal("", v));
            // Only side chats start with a fast model, also after an update.
            Assert.Equal(AgentTasks.DefaultSideModel, new ModelChoice(s.SideChatModel, s.SideChatEffort));
            old.Update(c => (c.SideChatModel, c.SideChatEffort) = ("", "low"));
            old.Update(c => (c.CodexTaskModel, c.CodexTaskEffort, c.ClaudeTaskModel, c.AntigravityTaskModel, c.AntigravityTaskEffort) = ("tier:economy", "low", "claude-opus-5-5", "gemini-4-neon", "xhigh"));
            old.SaveNow();
            // The tier is saved, not the model it stands for today.
            Assert.Contains("\"codex_task_model\": \"tier:economy\"", File.ReadAllText(path));
            var again = new SettingsStore(path).Settings;
            Assert.Equal(("", "low"), (again.SideChatModel, again.SideChatEffort));
            Assert.Equal(("tier:economy", "low", "claude-opus-5-5", "", "gemini-4-neon", "xhigh"),
                (again.CodexTaskModel, again.CodexTaskEffort, again.ClaudeTaskModel, again.ClaudeTaskEffort, again.AntigravityTaskModel, again.AntigravityTaskEffort));
        }
        finally { folder.Delete(recursive: true); }
    }
}

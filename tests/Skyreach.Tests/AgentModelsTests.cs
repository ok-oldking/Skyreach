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
            Assert.All([s.CodexModel, s.ClaudeModel, s.AntigravityModel], Assert.Null);
            // Only side chats start with a fast model, also after an update.
            Assert.Equal(AgentTasks.DefaultSideModel, s.SideChatChoice("claude"));
            old.Update(c => c.SideChatModels["codex@extra"] = new("tier:balanced", "low"));
            old.Update(c => (c.CodexModel, c.CodexEffort, c.ClaudeModel, c.AntigravityModel, c.AntigravityEffort) = ("tier:economy", "low", "claude-opus-5-5", "gemini-4-neon", "xhigh"));
            old.SaveNow();
            // The tier is saved, not the model it stands for today.
            Assert.Contains("\"codex_model\": \"tier:economy\"", File.ReadAllText(path));
            var again = new SettingsStore(path).Settings;
            Assert.Equal(new ModelChoice("tier:balanced", "low"), again.SideChatChoice("codex@extra"));
            Assert.Equal(new ModelChoice("tier:economy", "medium"), again.SideChatChoice("codex"));
            File.WriteAllText(path, """{"side_chat_model":"gpt-6.2-astra","side_chat_effort":""}""");
            var migrated = new SettingsStore(path).Settings;
            Assert.Equal(AgentTasks.DefaultSideModel, migrated.SideChatChoice("codex"));
            Assert.Equal(AgentTasks.DefaultSideModel, migrated.SideChatChoice("antigravity"));
            File.WriteAllText(path, """{"side_chat_model":"tier:balanced","side_chat_effort":"low"}""");
            Assert.Equal(new ModelChoice("tier:balanced", "low"), new SettingsStore(path).Settings.SideChatChoice("codex"));
            Assert.Equal(("tier:economy", "low", "claude-opus-5-5", "", "gemini-4-neon", "xhigh"),
                (again.CodexModel, again.CodexEffort, again.ClaudeModel, again.ClaudeEffort, again.AntigravityModel, again.AntigravityEffort));
        }
        finally { folder.Delete(recursive: true); }
    }
}

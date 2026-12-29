using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class AgentStepTests
{
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    [Theory]
    [InlineData("Bash", """{"command":"cd /e/projects/x && dotnet test\n  --no-build","description":"Run tests"}""", "Bash: dotnet test --no-build")]
    [InlineData("PowerShell", """{"command":"Get-Process"}""", "PowerShell: Get-Process")]
    [InlineData("Edit", """{"file_path":"E:\\projects\\x\\AgentTools.cs"}""", "Edit: AgentTools.cs")]
    [InlineData("Grep", """{"pattern":"sleep"}""", "Grep: sleep")]
    [InlineData("mcp__ok-use__list_windows", "{}", "ok-use: list_windows")]
    [InlineData("TodoWrite", "{}", "TodoWrite")]
    public void ClaudeCodesToolsBecomeOneShortLine(string tool, string input, string text) =>
        Assert.Equal(text, AgentSteps.OfTool(tool, JsonSerializer.Deserialize<JsonElement>(input)));

    [Fact]
    public void ALongCommandIsCut() => Assert.Equal(90, AgentSteps.OfTool("Bash", Json(new { command = new string('x', 500) })).Length);

    [Theory]
    [InlineData("\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\" -Command 'dotnet build'", "Shell: dotnet build")]
    [InlineData("powershell.exe -NoProfile -Command \"cd C:\\x; git status\"", "Shell: git status")]
    [InlineData("bash -lc 'npm test'", "Shell: npm test")]
    [InlineData("git status", "Shell: git status")]
    public void CodexCommandsLoseTheShellAroundThem(string command, string text)
    {
        var steps = new AgentSteps();
        steps.Codex(Json(new { type = "commandExecution", command }));
        Assert.Equal(text, steps.Now!.Text);
        steps.Codex(Json(new { type = "reasoning" }));
        Assert.Equal(text, steps.Now!.Text);
    }

    [Fact]
    public void OnlyWhatTheAgentDoesIsProgress()
    {
        var steps = new AgentSteps();
        Assert.Null(steps.Now);
        steps.Claude(Json(new { type = "assistant", timestamp = "2026-01-01T12:00:00Z", message = new { content = new[] { new { type = "tool_use", name = "Bash", input = new { command = "sleep 598" } } } } }));
        // Claude Code repeats this while the command runs.
        steps.Claude(Json(new { type = "tool_progress", tool_name = "Bash", timestamp = "2026-01-01T12:06:00Z" }));
        var noon = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new("Bash: sleep 598", noon), steps.Now);
        Assert.Null(steps.Now!.Stalled(noon.AddMinutes(4.9)));
        Assert.Equal(TimeSpan.FromMinutes(5), steps.Now.Stalled(noon.AddMinutes(5)));
        steps.Claude(Json(new { type = "user", timestamp = "2026-01-01T12:10:00Z", message = new { content = new[] { new { type = "tool_result" } } } }));
        Assert.Equal(new("Bash: sleep 598", noon.AddMinutes(10)), steps.Now);
    }

    [Fact]
    public void EveryTaskIsToldNotToSleep()
    {
        Assert.Contains(AgentTools.LongWaits, TaskOutcome.Request("Fix it"));
        Assert.Contains("Do not wait with long or repeated sleep commands", AgentTools.LongWaits);
        Assert.Contains("nohup", AgentTools.LongWaits);
        Assert.Contains("stop and report what is done, what you wait for and how to check it", AgentTools.LongWaits);
    }
}

using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class AgentStepTests
{
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    [Theory]
    [InlineData("Bash", """{"command":"cd /e/projects/x && dotnet test\n  --no-build","description":"Run  the\ntests"}""", "Run the tests")]
    [InlineData("Bash", """{"command":"cd /e/projects/x && dotnet test\n  --no-build","description":" "}""", "Bash: dotnet test --no-build")]
    [InlineData("Agent", """{"description":"Find the callers","prompt":"Look for all of them"}""", "Find the callers")]
    [InlineData("TaskCreate", """{"subject":"Add tests","description":"Everything about them"}""", "TaskCreate: Add tests")]
    [InlineData("mcp__tracker__create", """{"description":"The text of an issue"}""", "tracker: create")]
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

    private static readonly DateTime Noon = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static JsonElement Call(int second, params (string Id, string About)[] calls) => Json(new { type = "assistant", timestamp = Noon.AddSeconds(second),
        message = new { content = calls.Select(c => new { type = "tool_use", id = c.Id, name = "Bash", input = new { command = "x", description = c.About } }) } });
    private static JsonElement Answer(int second, string id) => Json(new { type = "user", timestamp = Noon.AddSeconds(second), message = new { content = new[] { new { type = "tool_result", tool_use_id = id } } } });

    [Fact]
    public void ClaudeCodesStepsHaveTheirTimesAndRunUntilTheirResultComes()
    {
        var steps = new AgentSteps();
        Assert.Empty(steps.Latest);
        steps.Claude(Call(0, ("a", "Build"), ("b", "Look around")));
        steps.Claude(Answer(5, "b"));
        steps.Claude(Json(new { type = "assistant", timestamp = Noon.AddSeconds(6), message = new { content = new[] { new { type = "text", text = "My own words" } } } }));
        Assert.Equal([new("a", "Build", Noon, null, true), new("b", "Look around", Noon, Noon.AddSeconds(5), false)], steps.Latest);
        Assert.Equal([TimeSpan.FromSeconds(65), TimeSpan.FromSeconds(5)], steps.Latest.Select(s => s.Took(Noon.AddSeconds(65))!.Value));
        steps.Claude(Answer(70, "a"));
        Assert.Equal(new("a", "Build", Noon, Noon.AddSeconds(70), false), steps.Latest[0]);
        // What never told its end does not run after the turn.
        steps.Claude(Call(80, ("c", "Wait")));
        steps.Claude(Json(new { type = "result" }));
        Assert.Equal(new("c", "Wait", Noon.AddSeconds(80), null, false), steps.Latest[2]);
        Assert.Null(steps.Latest[2].Took(Noon.AddHours(1)));
    }

    [Fact]
    public void OnlyTheLatestStepsAreKeptAndARunningOneStays()
    {
        var steps = new AgentSteps();
        steps.Claude(Call(0, ("long", "Long")));
        for (var i = 1; i <= 30; i++)
        {
            steps.Claude(Call(i, ($"{i}", $"Step {i}")));
            steps.Claude(Answer(i, $"{i}"));
        }
        Assert.Equal(["Long", .. Enumerable.Range(22, 9).Select(i => $"Step {i}")], steps.Latest.Select(s => s.Text));
        Assert.True(steps.Latest[0].Runs);
        // One that was dropped does not come back as the latest.
        steps.Claude(Call(40, ("3", "Step 3")));
        Assert.DoesNotContain(steps.Latest, s => s.Id == "3");
    }

    [Fact]
    public void CodexStepsUseItsTimesAndARepeatedItemIsNoProgress()
    {
        var steps = new AgentSteps();
        var at = new DateTimeOffset(Noon).ToUnixTimeMilliseconds();
        object Command(string id, string status, int? took = null) => new { type = "commandExecution", id, command = "dotnet build", status, durationMs = took };
        steps.Codex(Json(Command("a", "inProgress")), Json(new { startedAtMs = at }), false, Noon.AddDays(1));
        Assert.Equal([new("a", "Shell: dotnet build", Noon, null, true)], steps.Latest);
        steps.Codex(Json(Command("a", "failed", 9)), Json(new { completedAtMs = at + 3000 }), true, Noon.AddDays(1));
        Assert.Equal([new("a", "Shell: dotnet build", Noon, Noon.AddSeconds(3), false)], steps.Latest);
        // Older versions tell only how long it took.
        steps.Codex(Json(Command("b", "completed", 4000)), seen: Noon.AddSeconds(10));
        Assert.Equal((Noon.AddSeconds(6), Noon.AddSeconds(10)), (steps.Latest[1].Started, steps.Latest[1].Ended));
        steps.Codex(Json(Command("c", "completed")));
        Assert.Equal(new("c", "Shell: dotnet build", null, null, false), steps.Latest[2]);
        var now = steps.Now;
        steps.Codex(Json(Command("a", "failed", 9)));
        steps.Codex(Json(Command("b", "inProgress")));
        Assert.Same(now, steps.Now);
        Assert.DoesNotContain(steps.Latest, s => s.Runs);
        steps.Codex(Json(new { type = "agentMessage", id = "text", text = "My own words" }));
        Assert.Equal(3, steps.Latest.Count);
    }

    [Theory]
    [InlineData("""[{"type":"read","name":"a.cs","path":"C:\\x\\a.cs"},{"type":"read","name":"b.cs"}]""", "Read: a.cs, b.cs")]
    [InlineData("""[{"type":"search","query":"Step","path":"src"},{"type":"listFiles","path":null}]""", "Search: Step · List files")]
    [InlineData("""[{"type":"read","name":"a.cs"},{"type":"unknown"}]""", "Shell: run it")]
    [InlineData("[]", "Shell: run it")]
    public void WhatACodexCommandOnlyLooksAtIsTold(string actions, string text)
    {
        var steps = new AgentSteps();
        steps.Codex(Json(new { type = "commandExecution", id = "a", command = "run it", commandActions = JsonSerializer.Deserialize<JsonElement>(actions) }));
        Assert.Equal(text, steps.Now!.Text);
    }

    [Theory]
    [InlineData("""{"title":"Read a.cs","kind":"read"}""", "Read a.cs")]
    [InlineData("""{"name":"run_command","rawInput":{"CommandLine":"dotnet test","toolSummary":"Running the tests"}}""", "Running the tests")]
    [InlineData("""{"name":"run_command","rawInput":{"CommandLine":"dotnet test"}}""", "Shell: dotnet test")]
    [InlineData("""{"title":"dotnet test","kind":"execute","rawInput":{"description":"Run the tests"}}""", "Run the tests")]
    [InlineData("""{"title":"create","kind":"other","rawInput":{"description":"The text of an issue"}}""", "create")]
    [InlineData("""{"name":"run_command"}""", "run_command")]
    public void AcpStepsRunUntilTheyAreCompleted(string call, string text)
    {
        var steps = new AgentSteps();
        var update = JsonSerializer.Deserialize<Dictionary<string, object>>(call)!;
        (update["sessionUpdate"], update["toolCallId"], update["status"]) = ("tool_call", "a", "in_progress");
        steps.Acp(Json(update));
        Assert.Equal((text, true), (steps.Latest.Single().Text, steps.Latest.Single().Runs));
        Assert.Equal(text, steps.Now!.Text);
        steps.Acp(Json(new { sessionUpdate = "tool_call_update", toolCallId = "a", status = "in_progress" }));
        Assert.True(steps.Latest.Single().Runs);
        steps.Acp(Json(new { sessionUpdate = "tool_call_update", toolCallId = "a", status = "failed" }));
        Assert.True(steps.Latest.Single() is { Runs: false, Started: not null, Ended: not null } done && done.Text == text);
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

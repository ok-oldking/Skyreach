using System.Text.Json.Nodes;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Guide;

namespace Skyreach.Tests;

/// <summary>Rules about when a task is sent belong to the app. They leave the shared AGENTS.md once and do not come back.</summary>
public sealed class DispatchRulesTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("skyreach-dispatch-rules-");
    private string FilePath => Path.Combine(_folder.FullName, "AGENTS.md");
    private string StatePath => Path.Combine(_folder.FullName, "guide.json");
    private string Backup => Path.Combine(_folder.FullName, "agents-before-dispatch-rules.md");

    public void Dispose() => _folder.Delete(true);

    private UserGuide Open()
    {
        var store = new SettingsStore(Path.Combine(_folder.FullName, "config.json"));
        if (store.IsFirstRun) store.Settings.Language = "en";
        var guide = new UserGuide(store, TimeProvider.System);
        store.SaveNow();
        return guide;
    }

    /// <summary>As an older version left it, which knew nothing of this.</summary>
    private void Old(Action<JsonObject>? change = null)
    {
        var state = JsonNode.Parse(File.ReadAllText(StatePath))!.AsObject();
        foreach (var name in state.Select(p => p.Key).Where(k => k.Equals("NoDispatchRules", StringComparison.OrdinalIgnoreCase) || k.Equals("no_dispatch_rules", StringComparison.OrdinalIgnoreCase)).ToList()) state.Remove(name);
        change?.Invoke(state);
        File.WriteAllText(StatePath, state.ToJsonString());
    }

    private static string Name(JsonObject state, string name) => state.Select(p => p.Key).First(k => k.Replace("_", "").Equals(name, StringComparison.OrdinalIgnoreCase));

    [Theory]
    [InlineData("Keep task dispatch voice-controlled. The dispatch countdown defaults to 20 seconds.")]
    [InlineData("Send clear tasks immediately and confirm larger tasks before dispatch.")]
    [InlineData("Auto-send safe tasks after 30 seconds.")]
    [InlineData("Dispatch risky tasks only after manual confirmation.")]
    [InlineData("任务派发由语音控制，待发送倒计时默认 20 秒。")]
    [InlineData("需求明确的任务直接发送，较大的任务先确认再派发。")]
    [InlineData("任务不明确时等 120 秒再自动发送。")]
    [InlineData("Skyreach 排队中尚未执行的任务始终允许编辑，不显示倒计时。")]
    public void ARuleAboutSendingTasksIsFound(string text) => Assert.True(DispatchRules.In(text));

    [Theory]
    [InlineData("Reconfirm high-risk actions by message before they run.")]
    [InlineData("Ask for approval before you delete files.")]
    [InlineData("Send emails only after I confirm them.")]
    [InlineData("Skyreach Desktop task tabs are Running, Needs you, Queue and Completed.")]
    [InlineData("Queued tasks that have not started can always be edited.")]
    [InlineData("The game shows a countdown of 20 seconds before each round.")]
    [InlineData("发布前先确认版本号。")]
    [InlineData("回答尽量简短，默认用中文。")]
    [InlineData("Run the tests before you commit.")]
    public void OtherInstructionsAreNot(string text) => Assert.False(DispatchRules.In(text));

    [Fact]
    public void OnlyTheSentencesAboutSendingGo()
    {
        Assert.Equal("Keep replies short.", DispatchRules.Without("Keep replies short. Send clear tasks immediately."));
        const string code = "# Countdown for task dispatch\n```\nsend the task immediately\n```\n<!-- Send clear tasks immediately. -->\n";
        Assert.Equal(code, DispatchRules.WithoutIn(code));
        Assert.Equal("- One\r\n- Two\r\n", DispatchRules.WithoutIn("- One\r\n- Auto-send safe tasks after 30 seconds.\r\n- Two\r\n"));
    }

    [Fact]
    public void AnExistingInstallLosesOnlyTheseRulesAndARestartDoesNotBringThemBack()
    {
        var guide = Open();
        Assert.Null(guide.FromAgent("add", "preferences", "Answer in short sentences.", "", "global"));
        // Handwritten, with rules among it.
        var text = File.ReadAllText(FilePath);
        text = text.Replace("- Answer in short sentences.", "- Answer in short sentences.\n- Send clear tasks immediately and confirm larger tasks before dispatch.");
        Assert.Contains("confirm larger tasks", text);
        text = text.TrimEnd() + "\n\n# Mine\n\n* Never touch   the `vault` folder.\n* Auto-send safe tasks after 30 seconds.\n* Send emails only after I confirm them.\n";
        File.WriteAllText(FilePath, text);
        Old(state =>
        {
            state[Name(state, "ProjectRules")] = new JsonArray("Skyreach 排队中尚未执行的任务始终允许编辑，不显示倒计时。", "In App, run the linter.");
            state[Name(state, "Dropped")] = new JsonArray("任务派发由语音控制，待发送倒计时默认 20 秒。", "use tabs");
        });

        guide = Open();
        var now = File.ReadAllText(FilePath);
        Assert.DoesNotContain("immediately and confirm", now);
        Assert.DoesNotContain("Auto-send", now);
        Assert.Contains("- Answer in short sentences.", now);
        Assert.Contains("* Never touch   the `vault` folder.\n* Send emails only after I confirm them.", now.Replace("\r\n", "\n"));
        Assert.Equal(["In App, run the linter."], guide.ProjectRules);
        Assert.Contains("use tabs", File.ReadAllText(StatePath));
        var state = JsonNode.Parse(File.ReadAllText(StatePath))!.AsObject();
        Assert.Equal(["use tabs"], state[Name(state, "Dropped")]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(text, File.ReadAllText(Backup));
        Assert.DoesNotContain("Auto-send", guide.Compose());

        // Undo and more restarts do not write them back, and nothing else changes.
        guide = Open();
        Assert.Equal(now, File.ReadAllText(FilePath));
        guide.Undo();
        Assert.DoesNotContain("Auto-send", File.ReadAllText(FilePath));
        Assert.DoesNotContain("confirm larger tasks", File.ReadAllText(FilePath));
        now = File.ReadAllText(FilePath);
        Assert.Contains("`vault`", now);
        Open();
        Assert.Equal(now, File.ReadAllText(FilePath));
    }

    [Fact]
    public void AnInstallWithoutSuchRulesStaysAsItIs()
    {
        var guide = Open();
        Assert.Null(guide.FromAgent("add", "preferences", "Answer in short sentences.", "", "global"));
        var (text, entries) = (File.ReadAllText(FilePath), guide.History.Count);
        Old();
        guide = Open();
        Assert.Equal(text, File.ReadAllText(FilePath));
        Assert.Equal(entries, guide.History.Count);
        Assert.False(File.Exists(Backup));
    }

    [Theory]
    [InlineData("global")]
    [InlineData("project")]
    public void TheAgentCannotAddSuchARule(string scope)
    {
        var guide = Open();
        var text = File.ReadAllText(FilePath);
        Assert.Contains("Skyreach itself decides", guide.FromAgent("add", "projects", "Auto-send safe tasks after 30 seconds.", "", scope));
        Assert.Equal(text, File.ReadAllText(FilePath));
        Assert.Empty(guide.ProjectRules);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("zh")]
    public void WhatSkyreachWritesItselfHasNoSuchRule(string language)
    {
        Assert.DoesNotContain(ChatPrompt.Default(language).Split('\n'), DispatchRules.In);
        Assert.DoesNotContain(AgentTools.Instructions.Split('\n'), line => line.Contains("countdown", StringComparison.OrdinalIgnoreCase));
        Open();
        Assert.DoesNotContain(File.ReadAllText(FilePath).Split('\n'), DispatchRules.In);
    }
}

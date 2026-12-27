using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;

namespace Skyreach.Tests;

public sealed partial class AgentTasksTests
{
    [Fact]
    public async Task MainSidePermissionFollowsTheResolvedInitiatorAndAccount()
    {
        var store = new SettingsStore(Path.Combine(_state, "permissions.json"));
        store.Update(s =>
        {
            s.SidePermissions["codex"] = new() { ["gpt-6.10-sol"] = new(false, true) };
            s.SidePermissions["codex@work"] = new() { ["gpt-6.10-sol"] = new(true, false) };
            s.SideChatModels["codex"] = new("tier:economy", "low");
        });
        store.SaveNow();
        var saved = new SettingsStore(Path.Combine(_state, "permissions.json")).Settings;
        await using var tasks = Tasks(new Codex(_wow));
        tasks.SetPermissions(saved.SidePermissions);
        tasks.Choose("codex", new("tier:balanced"));
        Assert.Equal(new SidePermission(false, true), saved.SidePermissions["codex"]["gpt-6.10-sol"]);
        Assert.Equal("low", saved.SideChatChoice("codex").Effort);
        var blocked = await Call(tasks, AgentTools.Send, new { project = "side", message = "Read", model = "gpt-6-luna" });
        Assert.True(blocked.Error);
        Assert.Contains("disabled", blocked.Text);
        Assert.True((await Call(tasks, ScheduleTools.Save, Sample(project: "side"))).Error);
        Assert.Empty(tasks.Snapshot());
        tasks.MainModel = () => "gpt-6-luna";
        Assert.True(await tasks.MainSideAllowedAsync("codex", default));
        tasks.MainModel = () => "gpt-6.10-sol";
        Assert.True(await tasks.MainSideAllowedAsync("codex@work", default));
        Assert.False(await tasks.MainSideAllowedAsync("codex", default));
        Assert.True((await tasks.NewLookup("codex@work", tasks.MainModel, default).AskAsync("Find", default)).Error);
    }

    [Fact]
    public async Task ProjectLookupIsPrivateBoundedAndCannotRecurse()
    {
        var codex = new Codex(_wow) { RunsHere = true };
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        CodexMcpHost? host = null;
        async Task<JsonElement> Rpc(string method, object parameters)
        {
            using var response = await http.PostAsJsonAsync(host!.Url, new { jsonrpc = "2.0", id = 1, method, @params = parameters });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).Prop("result");
        }
        var calls = new List<(string App, string? Model, string? Level)>();
        await using var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state)
        {
            ConnectPc = async (_, tools, _) =>
            {
                host = tools;
                var launch = new ProcessStartInfo();
                tools.ConfigureProcess(launch);
                http.DefaultRequestHeaders.Authorization = new("Bearer", launch.Environment[CodexMcpHost.TokenVariable]);
                var list = await Rpc("tools/list", new { });
                Assert.Equal(ProjectLookup.Tool, Assert.Single(list.Items("tools")).Str("name"));
                return codex;
            },
            ResearchOverride = (app, run, prompt, _) =>
            {
                calls.Add((app, run?.Id, run?.Effort));
                return Task.FromResult("private answer");
            }
        };
        tasks.Choose("codex", new("tier:balanced", "high"));
        tasks.ChooseSide("codex", new("tier:economy", "low"));
        tasks.SetPermissions(new() { ["codex"] = new() { ["gpt-6.10-sol"] = new(false, true) } });
        var sent = await Call(tasks, AgentTools.Send, new { project = _wow, app = "codex", message = "Investigate" });
        Assert.False(sent.Error, sent.Text);
        tasks.ChatApp = "claude";
        Task<JsonElement> Ask(string thread, string name = ProjectLookup.Tool) =>
            Rpc("tools/call", new { name, arguments = new { question = "Find the spec" }, _meta = new { threadId = thread } });
        Assert.True((await Ask("wrong")).Bool("isError"));
        Assert.True((await Ask(NewId, AgentTools.Send)).Bool("isError"));
        Assert.Contains("private answer", (await Ask(NewId)).GetRawText());
        Assert.Equal(("codex", "gpt-6-luna", "low"), Assert.Single(calls));
        tasks.SetPermissions(new());
        Assert.True((await Ask(NewId)).Bool("isError"));
        tasks.SetPermissions(new() { ["codex"] = new() { ["gpt-6.10-sol"] = new(true, true) } });
        Assert.False((await Ask(NewId)).Bool("isError"));
        Assert.True((await Ask(NewId)).Bool("isError"));
        Assert.Equal(2, calls.Count);
        Assert.Single(tasks.Snapshot());
        Assert.Null(tasks.NextReport());
        codex.Status = "completed";
        Assert.DoesNotContain("private answer", (await ReportAsync(tasks)).Text);
    }

    [Theory]
    [InlineData("claude", "claude-sonnet-5-6", "medium")]
    [InlineData("antigravity", "gemini-4-neon-medium", "")]
    public void ProjectLookupChildrenHaveNoParentTools(string app, string model, string level)
    {
        var command = AgentTasks.ResearchCommand(app, "test.exe", _state, new(model, model, model, level, []));
        Assert.False(command.Environment.ContainsKey(CodexMcpHost.TokenVariable));
        Assert.DoesNotContain("--mcp-config", command.ArgumentList);
        Assert.DoesNotContain("--dangerously-skip-permissions", command.ArgumentList);
        Assert.Contains(model, command.ArgumentList);
        if (app == "claude")
        {
            Assert.Contains("--strict-mcp-config", command.ArgumentList);
            Assert.Contains("WebSearch,WebFetch", command.ArgumentList);
            Assert.Contains(level, command.ArgumentList);
        }
        else
        {
            Assert.Contains("--sandbox", command.ArgumentList);
            Assert.Contains("plan", command.ArgumentList);
        }
    }

    [Fact]
    public async Task ProjectLookupHonorsActualVariantAndParentCancellation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        await using var tasks = new AgentTasks(_ => throw new AgentError("No Codex"), _state)
        {
            ResearchOverride = async (_, _, _, token) =>
            {
                started.SetResult();
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
                return "late";
            }
        };
        var lookup = tasks.NewLookup("antigravity", () => "gemini-4-neon-high", stop.Token);
        Assert.True((await lookup.AskAsync("Check", default)).Error);
        tasks.SetPermissions(new() { ["antigravity"] = new() { ["gemini-4-neon"] = new(false, true) } });
        lookup.ReportedModel = () => "gemini-4-carbon-low";
        Assert.True((await lookup.AskAsync("Check", default)).Error);
        lookup.ReportedModel = () => "gemini-4-neon-medium";
        var pending = lookup.AskAsync("Check", default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True((await lookup.AskAsync("Concurrent", default)).Error);
        stop.Cancel();
        Assert.True((await pending.WaitAsync(TimeSpan.FromSeconds(3))).Error);
    }
}

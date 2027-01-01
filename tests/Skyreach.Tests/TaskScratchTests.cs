using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed partial class AgentTasksTests
{
    private sealed class ScratchProbe(string path) : IScratchDirectory
    {
        public string DirectoryPath => path;
        public bool Removed;
        public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Remove(Func<bool> stillAllowed)
        {
            Assert.True(stillAllowed());
            Assert.False(Removed);
            Removed = true;
        }
        public void Dispose() => Closed.TrySetResult();
    }

    [Theory]
    [InlineData("done", true)]
    [InlineData("attention", false)]
    [InlineData("waiting", false)]
    [InlineData("failed", false)]
    [InlineData("unclear", false)]
    [InlineData("deliverable", false)]
    public async Task ProjectScratchUsesPrivateTaskToolsAndOnlyCleansVerifiedSuccess(string outcome, bool remove)
    {
        var codex = new Codex(_wow) { RunsHere = true };
        var directories = new List<ScratchProbe>();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        CodexMcpHost? host = null;
        async Task<JsonElement> Rpc(string method, object parameters)
        {
            using var response = await http.PostAsJsonAsync(host!.Url, new { jsonrpc = "2.0", id = 1, method, @params = parameters });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).Prop("result");
        }
        Task<JsonElement> Tool(string name, object arguments, string threadId = NewId) =>
            Rpc("tools/call", new { name, arguments, _meta = new { threadId } });

        await using var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(codex), _state)
        {
            AllowSideChats = false,
            CreateScratch = (project, scope) =>
            {
                Assert.Equal(_wow, project);
                var directory = new ScratchProbe(Path.Combine(project, $"{scope}-{directories.Count}"));
                directories.Add(directory);
                return directory;
            },
            ConnectPc = async (_, tools, _) =>
            {
                host = tools;
                var launch = new ProcessStartInfo();
                tools.ConfigureProcess(launch);
                http.DefaultRequestHeaders.Authorization = new("Bearer", launch.Environment[CodexMcpHost.TokenVariable]);
                var list = await Rpc("tools/list", new { });
                Assert.Equal([TaskScratch.Allocate, TaskScratch.Release, TaskScratch.Keep], list.Items("tools").Select(t => t.Str("name")));
                return codex;
            }
        };
        tasks.Choose("codex", new("tier:balanced", "high"));
        var sent = await Call(tasks, AgentTools.Send, new { project = _wow, app = "codex", message = "Build" });
        Assert.False(sent.Error, sent.Text);
        var config = codex.Called("thread/start")!.Value.Prop("config").Prop("mcp_servers").Prop("skyreach");
        Assert.Contains(TaskScratch.Release, config.Items("enabled_tools").Select(t => t.GetString()));
        Assert.True((await Tool(TaskScratch.Allocate, new { scope = "temp" }, "other")).Bool("isError"));
        Assert.True((await Tool(TaskScratch.Allocate, new { scope = "../.cache" })).Bool("isError"));
        Assert.True((await Tool(TaskScratch.Allocate, new { scope = "temp", path = _wow })).Bool("isError"));
        Assert.Empty(directories);
        async Task<string> Allocate(string scope)
        {
            var result = await Tool(TaskScratch.Allocate, new { scope });
            Assert.False(result.Bool("isError"), result.GetRawText());
            using var data = JsonDocument.Parse(result.Items("content").Single().Str("text"));
            Assert.Equal(directories[^1].DirectoryPath, data.RootElement.Str("path"));
            return data.RootElement.Str("handle");
        }

        var handle = await Allocate("temp");
        Assert.True((await Tool(TaskScratch.Release, new { handle }, "other")).Bool("isError"));
        Assert.False(directories[0].Removed);
        Assert.False((await Tool(TaskScratch.Release, new { handle })).Bool("isError"));
        Assert.True(directories[0].Removed);
        Assert.True((await Tool(TaskScratch.Release, new { handle })).Bool("isError"));
        var keep = await Allocate("project_cache");
        Assert.False((await Tool(TaskScratch.Keep, new { handle = keep })).Bool("isError"));
        Assert.True((await Tool(TaskScratch.Release, new { handle = keep })).Bool("isError"));
        await Allocate("project_cache");
        var final = directories[2];
        Assert.Contains("ProjectCache", final.DirectoryPath);
        Assert.False(final.Removed);
        codex.Answer = outcome switch
        {
            "deliverable" => $"Output .cache/{Path.GetFileName(final.DirectoryPath)}/report.txt\nSKYREACH: done | Built",
            "unclear" => "Probably done",
            "failed" => "Failure evidence",
            _ => $"Build result\nSKYREACH: {outcome} | Task result"
        };
        codex.Status = outcome == "failed" ? "failed" : "completed";
        await final.Closed.Task.WaitAsync(Timeout);
        Assert.False(directories[1].Removed);
        Assert.Equal(remove, final.Removed);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("changed")]
    [InlineData("inactive")]
    public void ScratchAuthorityExpiresWithTheOwningDispatch(string reason)
    {
        var probe = new ScratchProbe(Path.Combine(_wow, "scratch"));
        var active = true;
        using var scratch = new TaskScratch(_wow, (_, _) => probe, () => active);
        var result = scratch.Call(TaskScratch.Allocate, Json(new { scope = "temp" }), default);
        using var data = JsonDocument.Parse(result.Text);
        var release = Json(new { handle = data.RootElement.Str("handle") });
        if (reason == "inactive") active = false;
        if (reason == "changed") scratch.Complete("done", () => _state);
        Assert.True(scratch.Call(TaskScratch.Release, release, new CancellationToken(reason == "cancelled")).Error);
        scratch.Dispose();
        Assert.True(probe.Closed.Task.IsCompleted);
        Assert.False(probe.Removed);
        Assert.True(scratch.Call(TaskScratch.Release, release, default).Error);
    }

    [Theory]
    [InlineData(".cache/shared")]
    [InlineData(".cache/skyreach-123")]
    [InlineData("$env:TEMP/skyreach-123")]
    public async Task ScratchLookingDeletionStillNeedsTheUser(string path)
    {
        await using var run = await new SafeRun(this).StartAsync();
        await run.LeftToUser(run.Ask($"Remove-Item -LiteralPath '{path}' -Recurse -Force"), CommandConcern.Deleting);
    }
}

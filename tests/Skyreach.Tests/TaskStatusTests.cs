using System.Diagnostics;
using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Local scheduling and delivery boundaries.</summary>
public sealed class TaskStatusTests : QueuedAgents
{
    private const string Done = "All 12 tests pass.\nSKYREACH: done | The work is done.";
    private static readonly TurnFailure Broken = new(false, "server_error", Settled: true, Untouched: false);

    public TaskStatusTests()
    {
        Git("init", "-q", "-b", "master");
        File.AppendAllText(Path.Combine(_project, ".git", "config"), "[user]\n\tname = Test\n\temail = test@localhost\n[core]\n\tautocrlf = false\n[commit]\n\tgpgsign = false\n");
        Write("shared.txt", "one\ntwo\nthree\nfour\nfive\nsix\nseven\n");
        Commit("Start");
        foreach (var file in Directory.EnumerateFiles(Path.Combine(_project, ".git"), "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
    }

    public override void Dispose()
    {
        // A Git process that Skyreach cancelled can still hold the folder for a moment.
        for (var tries = 0; ; tries++)
            try
            {
                // An earlier try can have removed a part of it already.
                if (Path.Combine(_project, ".git") is var git && Directory.Exists(git))
                    foreach (var file in Directory.EnumerateFiles(git, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                base.Dispose();
                return;
            }
            catch (Exception error) when (tries < 50 && error is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
    }

    private void Git(params string[] arguments)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = _project, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    private void Write(string file, string text) => File.WriteAllText(Path.Combine(_project, file), text);
    private void Commit(string message) { Git("add", "-A"); Git("commit", "-q", "-m", message); }

    private Task<string> Edit(AgentTasks tasks, string message, string app = "claude", string after = "", string acceptance = "") =>
        SendAsync(tasks, new { project = _project, app, message, summary = message, dispatch = "immediate", after, acceptance });

    private static Task<ToolResult> InReport(AgentTasks tasks, string tool, object args) => tasks.AskAsync(tool, Json(args), false, default);

    [Fact]
    public async Task FailedWorkOnlyHoldsItsDependentWhenTheCheckoutIsSafe()
    {
        await using var tasks = Tasks(Account("claude"));
        var failed = await Edit(tasks, "Fails");
        var linked = await Edit(tasks, "Linked", after: failed);
        await Edit(tasks, "Independent");
        (await RunAsync(1)).Fail("The compiler crashed.", Broken);
        var next = await RunAsync(2);
        Assert.Equal("Independent", next.Message);
        Assert.Contains("Fails", View(tasks, linked).Blocked);
        Assert.Contains("compiler crashed", tasks.NextReport()!.Text);
        Assert.True((await InReport(tasks, AgentTools.Send, new { continues = failed, message = "Retry" })).Error);
        next.Finish(Done);
    }

    [Fact]
    public async Task DirtyFailureKeepsTheCheckoutAndCannotBeReleasedByAReport()
    {
        await using var tasks = Tasks(Account("claude"));
        var failed = await Edit(tasks, "Fails");
        var next = await Edit(tasks, "Next");
        var run = await RunAsync(1);
        Write("half.txt", "half\n");
        run.Fail("The compiler crashed.", Broken);
        await UntilAsync(() => tasks.NextReport() != null);
        Assert.Contains("half.txt", View(tasks, next).Blocked);
        Assert.True((await InReport(tasks, AgentTools.Order, new { id = failed, action = "resume" })).Error);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task TenLocalResultsSurviveRestartWithoutReportsOrJudgment()
    {
        var ids = new List<string>();
        await using (var tasks = Tasks(Account("claude")))
        {
            tasks.Conversation = "origin";
            for (int i = 1; i <= 10; ++i)
            {
                ids.Add(await Edit(tasks, "Test " + i));
                (await RunAsync(i)).Finish(Done);
                await UntilAsync(() => tasks.NextReport() != null);
                var report = tasks.NextReport()!;
                Assert.Equal("origin", report.Conversation);
                Assert.Equal(ids[^1], report.Id);
                Assert.DoesNotContain("review", report.Text);
                Assert.Equal("All 12 tests pass.", report.Body);
                tasks.Reported(report.Id);
                Assert.Null(tasks.NextReport());
            }
        }
        await using var again = Tasks(Account("claude"));
        again.Start();
        Assert.Null(again.NextReport());
        foreach (var id in ids) Assert.Contains("All 12", (await Call(again, AgentTools.Status, new { id })).Text);
    }

    [Fact]
    public async Task MissingLegacyPrerequisiteOnlyHoldsItsOwnTask()
    {
        string blocked, key;
        await using (var original = Tasks(Account("claude")))
        {
            var draft = await SendAsync(original, new { project = _project, app = "claude", message = "draft", summary = "Draft", dispatch = "confirm" });
            key = View(original, draft).ProjectKey;
            Assert.True(original.SetQueuePaused(key, true));
            blocked = await Edit(original, "blocked");
            await Edit(original, "free");
            Assert.True(await original.StopTaskAsync(draft));
        }
        File.WriteAllText(Path.Combine(_state, "task-status.json"),
            JsonSerializer.Serialize(new { Needs = new Dictionary<string, string> { [blocked] = "missing" } }));
        await using var tasks = Tasks(Account("claude"));
        tasks.Start();
        Assert.Contains("missing", View(tasks, blocked).Blocked);
        Assert.True(tasks.SetQueuePaused(key, false));
        await UntilAsync(() => !_runs.IsEmpty || tasks.NextReport() != null);
        Assert.True(!_runs.IsEmpty, tasks.NextReport()?.Text);
        var run = await RunAsync(1);
        Assert.Equal("free", run.Message);
        Assert.Contains("missing", View(tasks, blocked).Blocked);
        Assert.False(View(tasks, blocked).Parallel?.Possible);
        Assert.False(View(tasks, blocked).CanResumeProject);
        run.Finish(Done);
        Assert.True(tasks.ResumeProject(blocked));
        var released = await RunAsync(2);
        Assert.Equal("blocked", released.Message);
        released.Finish(Done);
    }

    [Fact]
    public async Task DeliveredFailureCanContinueOnceInTheOriginalChat()
    {
        await using var tasks = Tasks(Account("claude"));
        var id = await Edit(tasks, "Fails");
        var first = await RunAsync(1);
        first.Fail("The compiler crashed.", Broken);
        await UntilAsync(() => tasks.NextReport() != null);
        tasks.Reported(id);
        Assert.False(View(tasks, id).CanRetry);
        var again = await SendAsync(tasks, new { chat = first.Chat, message = "Go on", continues = id });
        var resumed = await RunAsync(2);
        Assert.Equal(first.Chat, resumed.Chat);
        Assert.Equal("Go on", resumed.Message);
        Assert.DoesNotContain(tasks.Snapshot(), t => t.Id == id);
        Assert.Equal(AgentTaskStage.Working, View(tasks, again).Stage);
        resumed.Finish(Done);
    }

    private const string Target = "https://github.com/owner/repo/actions/runs/42";
    private sealed class PublicCheck : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal("https://api.github.com/repos/owner/repo/actions/runs/42", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { html_url = Target, id = 42, status = "completed", conclusion = "success" }))
            });
        }
    }

    [Fact]
    public async Task OnlyExplicitPublicChecksSurviveRestartAndReportOnce()
    {
        var check = new PublicCheck();
        using var client = new HttpClient(check);
        AgentTasks Open() => new(_ => Task.FromResult<ICodexAppServer>(new NoCodex()), _state, _clock) { RunClient = client };
        var args = new { action = "track", id = Target };
        await using (var tasks = Open())
        {
            tasks.Conversation = "source";
            Assert.True((await InReport(tasks, AgentTools.Order, args)).Error);
            tasks.CheckPublicEvents();
            Assert.Equal(0, check.Calls);
            Assert.False((await Call(tasks, AgentTools.Order, args)).Error);
            Assert.False((await Call(tasks, AgentTools.Order, args)).Error);
        }
        await using var again = Open();
        again.CheckPublicEvents();
        await UntilAsync(() => again.NextReport() != null);
        var report = again.NextReport()!;
        Assert.Equal("source", report.Conversation);
        Assert.Contains(Target, report.Body);
        again.Reported(report.Id);
        Assert.Null(again.NextReport());
        Assert.Equal(1, check.Calls);
    }

    private sealed class PublicPages(Dictionary<string, object> pages) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(pages.TryGetValue(request.RequestUri!.AbsoluteUri, out var page)
                ? new HttpResponseMessage { Content = new StringContent(JsonSerializer.Serialize(page)) } : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    /// <summary>A release counts once as many files as asked for are uploaded, or all of them when no number was given.</summary>
    [Theory]
    [InlineData("release", true)]
    [InlineData("no release", false)]
    [InlineData("draft", false)]
    [InlineData("file missing", false, 4, 3)]
    [InlineData("file uploading", false, 4, 3, 1)]
    [InlineData("extra unfinished file", true, 4, 4, 1)]
    [InlineData("extra uploaded files", true, 1, 2, 1)]
    [InlineData("none uploaded", false, 1, 0, 1)]
    [InlineData("largest minimum", true, 99, 99, 1)]
    [InlineData("no minimum, still uploading", false, null, 4, 1)]
    [InlineData("no minimum, all uploaded", true, null, 4)]
    [InlineData("no minimum, no assets", true, null, 0)]
    [InlineData("merged", true)]
    [InlineData("not merged", false)]
    [InlineData("run succeeded", true)]
    [InlineData("run cancelled", false)]
    public async Task APublicCheckReportsOnlyAResultThatIsThere(string state, bool settled, int? minimum = 4, int uploaded = 4, int unfinished = 0)
    {
        const string repo = "https://github.com/owner/repo", api = "https://api.github.com/repos/owner/repo", later = repo + "/actions/runs/99";
        object Run(int id, string conclusion) => new { id, status = "completed", conclusion, html_url = $"{repo}/actions/runs/{id}" };
        var files = Enumerable.Range(0, uploaded + unfinished).Select(i => new { name = "f" + i, state = i < unfinished ? "starter" : "uploaded" });
        var pages = new Dictionary<string, object>
        {
            [api + "/actions/runs/42"] = Run(42, state == "run cancelled" ? "cancelled" : "success"),
            [api + "/actions/runs/99"] = Run(99, "success"),
            [api + "/pulls/7"] = new { number = 7, state = "closed", merged = state != "not merged", html_url = repo + "/pull/7" },
            [api + "/releases/tags/v0.6.1"] = new { tag_name = "v0.6.1", draft = state == "draft", published_at = "2026-12-28T03:55:47Z", html_url = repo + "/releases/tag/v0.6.1", assets = files }
        };
        if (state == "no release") pages.Remove(api + "/releases/tags/v0.6.1");
        var target = state.Contains("merged") ? repo + "/pull/7" : state.StartsWith("run") ? Target : repo + "/releases/tag/v0.6.1" + (minimum == null ? "" : $" | {minimum}");
        using var client = new HttpClient(new PublicPages(pages));
        await using var tasks = new AgentTasks(_ => Task.FromResult<ICodexAppServer>(new NoCodex()), _state, _clock) { RunClient = client };
        Assert.True((await Call(tasks, AgentTools.Order, new { action = "track", id = "https://example.com/mirror" })).Error);
        // Checked in this order, so a report about the second one shows that the first one was looked at and is still open.
        foreach (var id in new[] { target, later }) Assert.False((await Call(tasks, AgentTools.Order, new { action = "track", id })).Error);
        tasks.CheckPublicEvents();
        await UntilAsync(() => tasks.NextReport() != null);
        Assert.Contains(settled ? target : later, tasks.NextReport()!.Body);
    }

    [Fact]
    public async Task TheLookAtUnfinishedChangesEndsWithSkyreach()
    {
        var tasks = Tasks(Account("claude"));
        await Edit(tasks, "Fails");
        var run = await RunAsync(1);
        // A slow filter keeps Git busy in the project.
        File.WriteAllText(Path.Combine(_project, ".git", "info", "attributes"), "* filter=slow\n");
        Git("config", "filter.slow.clean", "touch .git/looking; sleep 2; cat");
        Write("shared.txt", "half\n");
        run.Fail("The compiler crashed.", Broken);
        await UntilAsync(() => File.Exists(Path.Combine(_project, ".git", "looking")));
        Assert.Null(tasks.NextReport());
        await tasks.DisposeAsync();
        // The report waits for the look, so that has ended too.
        Assert.NotNull(tasks.NextReport());
    }

}

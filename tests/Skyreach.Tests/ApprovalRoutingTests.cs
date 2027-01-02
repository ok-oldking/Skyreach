using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed partial class AgentTasksTests
{
    private const string Build = ".cache/build-53111680637";
    private const string Cleanup = "Remove-Item -LiteralPath '" + Build + "' -Recurse -Force";

    [Theory]
    [InlineData(Cleanup, CommandConcern.Deleting)]
    [InlineData("git reset --hard", CommandConcern.Deleting)]
    [InlineData("Set-Content notes.txt overwrite", CommandConcern.Deleting)]
    [InlineData("git push", CommandConcern.Publishing)]
    [InlineData("Get-Content ../outside", CommandConcern.Outside)]
    [InlineData("Start-Process demo", CommandConcern.Code)]
    [InlineData("sudo test", CommandConcern.Administrator)]
    [InlineData("npm install", CommandConcern.Installing)]
    [InlineData("stripe billing", CommandConcern.Payment)]
    [InlineData("Stop-Process demo", CommandConcern.System)]
    [InlineData("Unrecognized-Command", CommandConcern.Unknown)]
    internal async Task LocalConcernsStillGetOneReviewBeforeOnePrompt(string script, CommandConcern reason)
    {
        await using var run = await new SafeRun(this).StartAsync();
        var prompts = 0;
        run.Tasks.NeedsUser += (_, _) => Interlocked.Increment(ref prompts);
        var pending = run.Ask(script);
        await run.Guardian.Called.Task.WaitAsync(Timeout);
        Assert.Null(run.Tasks.NextReport());
        Assert.Equal(0, prompts);
        var duplicate = LocalCommand(run.LastId, SafeCommandTests.Shown(script));
        Assert.Null(await run.Codex.Reviews.ReplyAsync(duplicate));
        await run.Assess();
        var report = await run.LeftToUser(pending, reason);
        Assert.True((await report.Check!.Task).Assessment!.Permits);
        Assert.Null(await run.Codex.Reviews.ReplyAsync(duplicate));
        Assert.Equal("cancel", await SafeRun.Decision(run.Codex.Reviews.ReplyAsync(LocalCommand(100, SafeCommandTests.Shown(script)))));
        Assert.Null(run.Tasks.NextReport());
        Assert.Equal((1, 1), (prompts, run.Guardian.Count));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("timeout")]
    [InlineData("error")]
    [InlineData("withdraw")]
    [InlineData("changed callback")]
    [InlineData("disabled then enabled")]
    [InlineData("access revoked")]
    public async Task ApprovalRoutingNeverReassessesOrAcceptsLateResults(string scenario)
    {
        var clock = new HandClock(DateTimeOffset.UtcNow);
        var limit = TimeSpan.FromSeconds(12);
        await using var run = await new SafeRun(this).StartAsync(limit: limit, clock: clock);
        var pending = run.Ask("Get-Content notes.txt");
        var id = await run.Guardian.Called.Task.WaitAsync(Timeout);
        switch (scenario)
        {
            case "missing": run.Guardian.Response.SetResult(Json(new { callId = id })); break;
            case "timeout": clock.Advance(limit); break;
            case "error": run.Guardian.Response.SetException(new IOException()); break;
            case "disabled then enabled":
                run.Tasks.ApproveSafeCommands = false;
                run.Tasks.ApproveSafeCommands = true;
                run.Guardian.Respond(id);
                break;
            default:
                if (scenario == "withdraw") run.Codex.Reviews.Close();
                else if (scenario == "access revoked") run.Tasks.Allow(false);
                else Assert.Null(await run.Codex.Reviews.ReplyAsync(LocalCommand(run.LastId, SafeCommandTests.Shown(Cleanup))));
                if (scenario == "withdraw") Assert.Null(await pending.WaitAsync(Timeout));
                else Assert.Equal("cancel", await SafeRun.Decision(pending));
                run.Guardian.Respond(id);
                Assert.Null(run.Tasks.NextReport());
                return;
        }
        var report = await run.LeftToUser(pending, scenario == "disabled then enabled" ? CommandConcern.Changed : CommandConcern.Unavailable, null);
        Assert.True(report.Check!.Task.IsCompletedSuccessfully);
        if (scenario == "timeout") run.Guardian.Respond(id);
        Assert.False(pending.IsCompleted);
        run.Tasks.AnswerCommand(report, false);
        Assert.Equal("cancel", await SafeRun.Decision(pending));
        Assert.Equal(1, run.Guardian.Count);
        Assert.Null(run.Tasks.NextReport());
    }

    /// <summary>A test folder with such a random name once made every approval test in it wait for a review that rightly never came.</summary>
    [Theory]
    [InlineData("store.pfx")]
    [InlineData("vd0kejv1.key")]
    public async Task AFolderNamedLikeAKeyFileIsLeftToTheUserWithoutAReview(string name)
    {
        Assert.DoesNotContain('.', _root.Name);
        await using var run = await new SafeRun(this).StartAsync();
        var request = LocalCommand(1, SafeCommandTests.Shown("Get-Content notes.txt"));
        Assert.False(SafeCommand.Sensitive(new(request.Prop("id"), request.Prop("params"))));
        var data = request.Prop("params").Deserialize<Dictionary<string, JsonElement>>()!;
        data["cwd"] = Json(Directory.CreateDirectory(Path.Combine(_wow, name)).FullName);
        await run.LeftToUser(run.Codex.Reviews.ReplyAsync(Json(new { id = 1, method = CodexCommandReview.Method, @params = data })), CommandConcern.Secrets);
        Assert.Equal(0, run.Guardian.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApprovalRoutingKeepsCredentialsLocal(bool automatic)
    {
        await using var run = await new SafeRun(this).StartAsync(automatic);
        var pending = run.Ask("Write-Output 'Authorization: Bearer synthetic-only'");
        var report = await ReportAsync(run.Tasks);
        run.Tasks.Reported(report.Id);
        Assert.Null((await report.Check!.Task.WaitAsync(Timeout)).Assessment);
        Assert.Equal(automatic, report.CommandReview!.Contains(SafeCommand.Explain(CommandConcern.Secrets)));
        Assert.Equal(0, run.Guardian.Count);
        run.Tasks.AnswerCommand(report, false);
        Assert.Equal("cancel", await SafeRun.Decision(pending));
    }

    [Theory]
    [InlineData("replaced server")]
    [InlineData("revoked")]
    [InlineData("new input")]
    [InlineData("wrong command")]
    [InlineData("negative")]
    public async Task ApprovalRoutingCannotReuseAStaleTestGrant(string scenario)
    {
        await using var run = await new SafeRun(this).StartAsync();
        var task = run.Tasks.Snapshot().Single().Id;
        Assert.Contains("may run this once", run.Tasks.AuthorizeTest("session", task, "tcp 31234"));
        if (scenario == "replaced server") run.Guardian = new Guardian();
        var command = LocalTestOperation.Parse(_wow, "tcp 31234")!.Invocation(LocalTestOperation.Shells[0]);
        var pending = run.Codex.Reviews.ReplyAsync(LocalCommand(1, scenario == "wrong command" ? command + "; exit" : command));
        await run.Guardian.Called.Task.WaitAsync(Timeout);
        Assert.Null(run.Tasks.NextReport());
        if (scenario == "revoked") run.Tasks.AuthorizeTest("session", task, "off");
        if (scenario == "new input") run.Inputs++;
        await run.Assess(scenario == "negative" ? "deny" : "allow");
        var report = await run.LeftToUser(pending, scenario == "negative" ? CommandConcern.Risk : CommandConcern.Changed);
        Assert.False((await report.Check!.Task).Automatic);
        Assert.Equal(1, run.Guardian.Count);
        Assert.Null(run.Tasks.NextReport());
    }

    [Theory]
    [InlineData("approved")]
    [InlineData("switch order")]
    [InlineData("preexisting")]
    [InlineData("failed creation")]
    [InlineData("other turn")]
    [InlineData("identity changed")]
    [InlineData("contents changed")]
    [InlineData("mixed")]
    [InlineData("wildcard")]
    [InlineData("other path")]
    public async Task ATemporaryBuildIsApprovedByItsProofAloneAndEverythingElseGoesToTheReview(string scenario)
    {
        string identity = "original", tree = "inventory";
        var (changing, looks) = (false, 0);
        var dir = Path.Combine(_wow, Build);
        Directory.CreateDirectory(Path.Combine(_wow, ".cache"));
        if (scenario == "preexisting") Directory.CreateDirectory(dir);
        await using var run = await new SafeRun(this).StartAsync(inspect: (path, all) => !all ? identity : changing ? tree + ++looks : tree);
        void Event(bool done) => run.Codex.Notify(done ? "item/completed" : "item/started", new
        {
            threadId = ChatId, turnId = scenario == "other turn" ? "other" : "own",
            item = new
            {
                type = "commandExecution", id = "create", cwd = _wow,
                command = SafeCommandTests.Shown($"New-Item -ItemType Directory -Path '{Build}'"),
                status = done ? "completed" : "inProgress", exitCode = scenario == "failed creation" ? 1 : 0,
                aggregatedOutput = scenario == "failed creation" ? "New-Item: An item with the specified name already exists." : ""
            }
        });
        Event(false);
        // A harmless callback is a barrier in the same provider event stream.
        var before = run.Ask("Get-Location");
        await run.Assess();
        Assert.Equal("accept", await SafeRun.Decision(before));
        Directory.CreateDirectory(dir);
        Event(true);
        var script = scenario switch
        {
            "switch order" => $"Remove-Item -Recurse -Force -LiteralPath '{Build}'",
            "mixed" => Cleanup + "; Remove-Item notes.txt",
            "wildcard" => Cleanup.Replace("637", "*"),
            "other path" => Cleanup.Replace("637", "638"),
            _ => Cleanup
        };
        // The same barrier again, so that the proof is complete before anything changes.
        before = run.Ask("Get-Location");
        await run.Assess();
        Assert.Equal("accept", await SafeRun.Decision(before));
        if (scenario == "identity changed") identity = "replacement";
        if (scenario == "contents changed") changing = true;
        var pending = run.Ask(script);
        if (scenario is "approved" or "switch order")
        {
            Assert.Equal("accept", await SafeRun.Decision(pending));
            Assert.False(run.Guardian.Called.Task.IsCompleted);
            Assert.Null(run.Tasks.NextReport());
            // The proof is gone with the first answer.
            pending = run.Ask(script);
        }
        // A clear yes of the main chat does not replace the proof.
        await run.Assess();
        await run.LeftToUser(pending, scenario == "contents changed" ? CommandConcern.Changed : CommandConcern.Deleting);
        Assert.True(Directory.Exists(dir));
    }
}

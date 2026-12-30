using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;

namespace Skyreach.Tests;

/// <summary>Several agents in one repository, with real Git in repositories that only live as long as a test.</summary>
[Collection("Codex waits")]
public sealed partial class ParallelWorkTests : IDisposable
{
    private const string Second = "codex@second";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-parallel-");
    private readonly string _project, _state;
    private readonly IDisposable _accounts;
    private readonly ConcurrentQueue<Run> _runs = new();
    private readonly Other _claude, _antigravity;
    private readonly Codex _codex, _second;

    private static readonly ConcurrentQueue<string> Warnings = new();

    static ParallelWorkTests()
    {
        Skyreach.Core.Diagnostics.Log.Written += (level, message) =>
        {
            if (level >= Skyreach.Core.Diagnostics.LogLevel.Warning) Warnings.Enqueue(message);
        };
        CodexAppServerBackend.PickupWait = TimeSpan.FromMilliseconds(150);
        CodexAppServerBackend.PollInterval = TimeSpan.FromMilliseconds(20);
    }

    public ParallelWorkTests()
    {
        _project = _root.CreateSubdirectory("projects").CreateSubdirectory("app").FullName;
        _state = _root.CreateSubdirectory("state").FullName;
        var profile = _root.CreateSubdirectory("profile");
        foreach (var name in new[] { ".codex", ".codex-second" }) File.WriteAllText(Path.Combine(profile.CreateSubdirectory(name).FullName, "config.toml"), "");
        _accounts = CodexAccounts.UseForTest(profile.FullName, Path.Combine(profile.FullName, ".codex"));
        (_claude, _antigravity) = (new("claude", "Claude Code", _project, _runs), new("antigravity", "Antigravity", _project, _runs));
        (_codex, _second) = (new("codex", _project, _runs), new(Second, _project, _runs));

        Git(_project, "init", "-q", "-b", "main");
        foreach (var (name, value) in new[] { ("user.name", "Test"), ("user.email", "test@localhost"), ("core.autocrlf", "false"), ("commit.gpgsign", "false") }) Git(_project, "config", name, value);
        Write(_project, "shared.txt", "one\ntwo\nthree\nfour\nfive\nsix\nseven\neight\nnine\n");
        Write(_project, "old.txt", "old\n");
        Write(_project, ".gitignore", "*.secret\n");
        Git(_project, "add", "-A");
        Git(_project, "commit", "-q", "-m", "Start");
    }

    public void Dispose()
    {
        _accounts.Dispose();
        // Git makes its objects read-only.
        foreach (var file in _root.EnumerateFiles("*", SearchOption.AllDirectories)) file.Attributes = FileAttributes.Normal;
        _root.Delete(recursive: true);
    }

    /// <summary>With automatic merging off. <see cref="Merging"/> has it on.</summary>
    private AgentTasks Tasks()
    {
        var tasks = new AgentTasks((account, _) => Task.FromResult<ICodexAppServer>(account.IsDefault ? _codex : _second), _state, TimeProvider.System, _claude, _antigravity)
        {
            ConnectPc = (account, tools, _) =>
            {
                tools.Listed.TrySetResult();
                return Task.FromResult<ICodexAppServer>(account.IsDefault ? _codex : _second);
            }
        };
        Assert.Null(tasks.SetAutoMerge(false));
        return tasks;
    }

    private static string Git(string folder, params string[] arguments)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, string.Join(' ', arguments) + ": " + errors.Result);
        return output.Trim();
    }

    private static void Write(string folder, string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
        File.WriteAllText(Path.Combine(folder, file), text);
    }

    private static string ReadFile(string folder, string file) => File.ReadAllText(Path.Combine(folder, file)).Replace("\r\n", "\n");
    private static void Change(string folder, string from, string to) => Write(folder, "shared.txt", ReadFile(folder, "shared.txt").Replace(from + "\n", to + "\n"));
    private static Task<ToolResult> Call(AgentTasks tasks, string tool, object args, bool maySend = true) => tasks.CallAsync(tool, JsonSerializer.SerializeToElement(args), maySend, default);
    private static JsonElement Details(ToolResult result) => JsonSerializer.Deserialize<JsonElement>(result.Text[(result.Text.LastIndexOf('\n') + 1)..]);

    private static async Task<string> SendAsync(AgentTasks tasks, object args)
    {
        var sent = await Call(tasks, AgentTools.Send, args);
        Assert.False(sent.Error, sent.Text);
        return Details(sent).Str("id");
    }

    private Task<string> NewAsync(AgentTasks tasks, string app, string message) => SendAsync(tasks, new { project = _project, app, message, when = "now", summary = message });

    private static async Task UntilAsync(Func<bool> done, string what)
    {
        for (var until = DateTime.UtcNow + Timeout; !done(); await Task.Delay(20)) Assert.True(DateTime.UtcNow < until, "Timed out: " + what + "\n" + string.Join('\n', Warnings.TakeLast(10)));
    }

    private async Task<Run> StartedAsync(string message)
    {
        await UntilAsync(() => _runs.Any(r => r.Message == message), message + " starts");
        return _runs.Last(r => r.Message == message);
    }

    private readonly Dictionary<string, string> _reports = [];

    private async Task<string> ReportAsync(AgentTasks tasks, string id)
    {
        await UntilAsync(() =>
        {
            while (tasks.NextReport() is { } next)
            {
                tasks.Reported(next.Id);
                _reports[next.Id] = next.Text;
            }
            return _reports.ContainsKey(id);
        }, "report of " + id);
        return _reports[id];
    }

    private async Task<(bool Done, string Text)> IntegrateAsync(AgentTasks tasks, string id, string verify = "git --version", string conflicts = "stop")
    {
        var sent = await Call(tasks, AgentTools.Integrate, new { id, verify, conflicts });
        Assert.False(sent.Error, sent.Text);
        var task = Details(sent).Str("id");
        var text = await ReportAsync(tasks, task);
        return (text.Contains("\"state\": \"completed\""), text);
    }

    [Fact]
    public async Task DifferentAgentsAndAccountsWorkInOneRepositoryAtTheSameTime()
    {
        Write(_project, "mine.txt", "not committed\n");
        Change(_project, "five", "five of the user");
        var before = Git(_project, "rev-parse", "HEAD");
        await using var tasks = Tasks();
        var a = await NewAsync(tasks, "claude", "A");
        var first = await StartedAsync("A");
        Change(first.Folder, "one", "one by Claude, half done");

        string[] others = [await NewAsync(tasks, "codex", "B"), await NewAsync(tasks, Second, "C"), await NewAsync(tasks, "antigravity", "D")];
        Run[] runs = [first, await StartedAsync("B"), await StartedAsync("C"), await StartedAsync("D")];
        Assert.Equal(["claude", "codex", Second, "antigravity"], runs.Select(r => r.App));
        Assert.All(runs, r => Assert.False(r.Done.Task.IsCompleted));
        Assert.Equal(_project, first.Folder);
        Assert.Equal(4, runs.Select(r => r.Folder).Distinct().Count());
        Assert.Equal(4, runs.Select(r => Git(r.Folder, "branch", "--show-current")).Distinct().Count());
        foreach (var run in runs.Skip(1))
        {
            // What the user had not committed is there. What the first task has half done is not.
            Assert.Equal("not committed\n", ReadFile(run.Folder, "mine.txt"));
            Assert.Contains("five of the user", ReadFile(run.Folder, "shared.txt"));
            Assert.DoesNotContain("Claude", ReadFile(run.Folder, "shared.txt"));
            Assert.Contains("worktree of its own", run.Whole);
            Assert.Equal(before, Git(run.Folder, "rev-parse", "HEAD"));
        }
        Assert.DoesNotContain("worktree of its own", first.Whole);

        Change(runs[1].Folder, "three", "three by Codex");
        File.Delete(Path.Combine(runs[1].Folder, "old.txt"));
        Change(runs[2].Folder, "seven", "seven by the second account");
        Write(runs[2].Folder, "new folder/näw.txt", "new\n");
        Git(runs[2].Folder, "add", "-A");
        Git(runs[2].Folder, "commit", "-q", "-m", "On its own branch");
        Change(runs[3].Folder, "nine", "nine by Antigravity");
        foreach (var run in runs.Skip(1)) run.Finish();
        foreach (var id in others) Assert.Contains("not in the project's folder", await ReportAsync(tasks, id));
        Assert.DoesNotContain("Codex", ReadFile(_project, "shared.txt"));

        // All three are asked for at once. They wait for the task that still works in the project, and then go one by one.
        var integrations = new List<string>();
        foreach (var id in others) integrations.Add(Details(await Call(tasks, AgentTools.Integrate, new { id, verify = "git --version" })).Str("id"));
        await Task.Delay(300);
        Assert.DoesNotContain("Codex", ReadFile(_project, "shared.txt"));
        Change(first.Folder, "one by Claude, half done", "one by Claude");
        first.Finish();
        await ReportAsync(tasks, a);
        foreach (var id in integrations) Assert.Contains("\"state\": \"completed\"", await ReportAsync(tasks, id));

        Assert.Equal("one by Claude\ntwo\nthree by Codex\nfour\nfive of the user\nsix\nseven by the second account\neight\nnine by Antigravity\n", ReadFile(_project, "shared.txt"));
        Assert.Equal("new\n", ReadFile(_project, "new folder/näw.txt"));
        Assert.False(File.Exists(Path.Combine(_project, "old.txt")));
        // No commit and nothing staged in the project, and every worktree is still there.
        Assert.Equal(before, Git(_project, "rev-parse", "HEAD"));
        Assert.Equal("main", Git(_project, "branch", "--show-current"));
        Assert.Equal("", Git(_project, "diff", "--cached", "--name-only"));
        Assert.All(runs, r => Assert.True(Directory.Exists(r.Folder)));
    }

    [Fact]
    public async Task ManySessionsOfOneAgentAreKeptApartAlsoFromASubfolderAndForTheUserTheyAreOneProject()
    {
        Write(_project, "part/x.txt", "x\n");
        await using var tasks = Tasks();
        // All at once, so that nothing but Skyreach keeps them in order.
        await Task.WhenAll(Enumerable.Range(0, 4).Select(i => NewAsync(tasks, "claude", "S" + i)));
        var part = Path.Combine(_project, "part");
        _codex.Projects.Add(part);
        await SendAsync(tasks, new { project = part, app = "codex", message = "Sub", when = "now", summary = "Sub" });
        var runs = new List<Run>();
        for (var i = 0; i < 4; i++) runs.Add(await StartedAsync("S" + i));
        runs.Add(await StartedAsync("Sub"));
        Assert.Equal(5, runs.Select(r => Git(r.Folder, "rev-parse", "--show-toplevel")).Distinct().Count());
        Assert.Single(runs, r => r.Folder == _project);
        Assert.Equal("part", Path.GetFileName(runs[4].Folder));
        Assert.Equal("x\n", ReadFile(runs[4].Folder, "x.txt"));
        Assert.All(tasks.Snapshot(), t => Assert.Contains(t.Project, new[] { "app", "part" }));
        var found = await Call(tasks, AgentTools.Find, new { });
        Assert.DoesNotContain(RepoWorktrees.Holder, found.Text);
        foreach (var run in runs) run.Finish();
    }

    [Fact]
    public async Task EveryAgentIsToldToCommitWhatItChecked()
    {
        await using var tasks = Tasks();
        var apps = new[] { "claude", "antigravity", "codex", Second };
        var ids = new List<string>();
        foreach (var app in apps) ids.Add(await NewAsync(tasks, app, "Edit with " + app));
        var runs = new List<Run>();
        foreach (var app in apps) runs.Add(await StartedAsync("Edit with " + app));
        // The first one works in the project, the others in worktrees of their own.
        Assert.Contains(runs, r => r.Folder == _project);
        Assert.Contains(runs, r => r.Folder != _project);
        foreach (var run in runs) run.Finish();
        await ReportAsync(tasks, ids[0]);
        // A chat that goes on gets it again: its first message can be long gone.
        await SendAsync(tasks, new { chat = runs[0].Chat, message = "And this", when = "now", summary = "And this" });
        runs.Add(await StartedAsync("And this"));
        Assert.All(runs, r => Assert.Single(Regex.Matches(r.Whole, Regex.Escape(CommitNote.Text))));
        // The line for Skyreach stays the last thing that the agent reads.
        Assert.All(runs, r => Assert.True(r.Whole.IndexOf(CommitNote.Text, StringComparison.Ordinal) < r.Whole.IndexOf("SKYREACH:", StringComparison.Ordinal)));
        runs[^1].Finish();
    }

    [Fact]
    public async Task ReadingStartsAtOnceInTheProject()
    {
        await using var tasks = Tasks();
        await NewAsync(tasks, "claude", "Edit");
        var edit = await StartedAsync("Edit");
        await SendAsync(tasks, new { project = _project, app = "codex", message = "Explain", when = "now", summary = "Explain", work = "read" });
        var read = await StartedAsync("Explain");
        Assert.False(edit.Done.Task.IsCompleted);
        Assert.Equal(_project, read.Folder);
        Assert.Contains("only reads", read.Whole);
        Assert.DoesNotContain(CommitNote.Text, read.Whole);
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(_project)!, RepoWorktrees.Holder)));
        edit.Finish();
        read.Finish();
    }

    [Fact]
    public async Task WorkStaysInItsWorktreeWhenItGoesOnAfterARestartAndWithAnotherAgent()
    {
        string failed, place;
        await using (var tasks = Tasks())
        {
            await NewAsync(tasks, "claude", "First");
            (await StartedAsync("First")).Finish();
            await NewAsync(tasks, "claude", "Blocks");
            var blocks = await StartedAsync("Blocks");
            failed = await NewAsync(tasks, "claude", "Big");
            var big = await StartedAsync("Big");
            place = big.Folder;
            Assert.NotEqual(_project, place);
            Write(place, "half.txt", "half\n");
            big.Finish("It broke.");
            await ReportAsync(tasks, failed);
            blocks.Finish();
        }
        await using var later = Tasks();
        later.Start();
        // The same chat, and after that a new one of another agent.
        var again = await SendAsync(later, new { chat = "claude-Big", message = "Go on", when = "now", summary = "Go on", continues = failed });
        var run = await StartedAsync("Go on");
        Assert.Equal(place, run.Folder);
        run.Finish("It broke again.");
        await ReportAsync(later, again);
        var handed = await SendAsync(later, new { project = _project, app = Second, message = "Take over", when = "now", summary = "Take over", continues = again });
        var taken = await StartedAsync("Take over");
        Assert.Equal((Second, place), (taken.App, taken.Folder));
        Assert.Equal("half\n", ReadFile(taken.Folder, "half.txt"));
        taken.Finish();
        await ReportAsync(later, handed);
        Assert.True((await IntegrateAsync(later, handed)).Done);
        Assert.Equal("half\n", ReadFile(_project, "half.txt"));
    }

    [Fact]
    public async Task WhatBuildsOnATaskWaitsAndGetsItsFiles()
    {
        await using var tasks = Tasks();
        await NewAsync(tasks, "claude", "Main");
        var main = await StartedAsync("Main");
        var feature = await NewAsync(tasks, "codex", "Feature");
        var work = await StartedAsync("Feature");
        await SendAsync(tasks, new { project = _project, app = "antigravity", message = "Review", when = "now", summary = "Review", work = "read", after = feature });
        var fix = await Call(tasks, AgentTools.Send, new { project = _project, app = "claude", message = "Fix", when = "now", summary = "Fix", same_work_as = feature });
        Assert.Contains($"waiting for task {feature}", fix.Text);
        await Task.Delay(300);
        Assert.DoesNotContain(_runs, r => r.Message is "Review" or "Fix");

        work.Finish();
        var next = await StartedAsync("Fix");
        Assert.Equal(work.Folder, next.Folder);
        await Task.Delay(300);
        // The review reads the same files, so it never runs beside the fix.
        Assert.DoesNotContain(_runs, r => r.Message == "Review");
        next.Finish();
        var review = await StartedAsync("Review");
        Assert.Equal(work.Folder, review.Folder);
        review.Finish();
        main.Finish();
    }

    [Fact]
    public async Task AChatInTheProjectWaitsForItsTurnAlsoAfterARestartAndCanBeStopped()
    {
        string waits;
        await using (var tasks = Tasks())
        {
            await NewAsync(tasks, "claude", "Works");
            await StartedAsync("Works");
            waits = await SendAsync(tasks, new { chat = _codex.Existing, message = "Old chat", when = "now", summary = "Old chat" });
            var stopped = await SendAsync(tasks, new { chat = "antigravity-old", message = "Never", when = "now", summary = "Never" });
            Assert.Contains("Stopped it", (await Call(tasks, AgentTools.Stop, new { id = stopped })).Text);
            Assert.DoesNotContain(_runs, r => r.Message is "Old chat" or "Never");
        }
        Assert.DoesNotContain(_runs, r => r.Message == "Old chat");
        await using var later = Tasks();
        later.Start();
        await StartedAsync("Works");
        await Task.Delay(300);
        Assert.DoesNotContain(_runs, r => r.Message == "Old chat");
        _runs.First(r => r.Message == "Works").Finish();
        var run = await StartedAsync("Old chat");
        Assert.Equal(_project, run.Folder);
        run.Finish();
        await ReportAsync(later, waits);
        Assert.Single(_runs, r => r.Message == "Old chat");
        Assert.DoesNotContain(_runs, r => r.Message == "Never");
    }

    private async Task<(string Id, Run Run)> ApartAsync(AgentTasks tasks, string app, string message)
    {
        await NewAsync(tasks, "claude", "Blocks " + message);
        var blocks = await StartedAsync("Blocks " + message);
        var id = await NewAsync(tasks, app, message);
        var run = await StartedAsync(message);
        Assert.NotEqual(_project, run.Folder);
        blocks.Finish();
        return (id, run);
    }

    [Fact]
    public async Task AConflictStopsAndLosesNothing()
    {
        await using var tasks = Tasks();
        var (id, run) = await ApartAsync(tasks, "codex", "Change");
        Change(run.Folder, "two", "two by the task");
        Write(run.Folder, "extra.txt", "extra\n");
        run.Finish();
        await ReportAsync(tasks, id);
        Change(_project, "two", "two by the user");
        Change(_project, "eight", "eight by the user");
        var (mine, theirs) = (ReadFile(_project, "shared.txt"), ReadFile(run.Folder, "shared.txt"));

        var stopped = await IntegrateAsync(tasks, id);
        Assert.False(stopped.Done);
        Assert.Contains("conflict with the project in: shared.txt", stopped.Text);
        Assert.Equal((mine, theirs), (ReadFile(_project, "shared.txt"), ReadFile(run.Folder, "shared.txt")));
        Assert.False(File.Exists(Path.Combine(_project, "extra.txt")));

        Assert.Contains("now marked in the worktree", (await IntegrateAsync(tasks, id, conflicts: "mark")).Text);
        Assert.Equal(mine, ReadFile(_project, "shared.txt"));
        var marked = ReadFile(run.Folder, "shared.txt");
        Assert.All(new[] { "<<<<<<< ", "two by the task", "two by the user", "eight by the user" }, part => Assert.Contains(part, marked));
        Assert.Contains("still marked", (await IntegrateAsync(tasks, id)).Text);

        Write(run.Folder, "shared.txt", mine.Replace("two by the user", "two by both"));
        Assert.True((await IntegrateAsync(tasks, id)).Done);
        Assert.Equal(mine.Replace("two by the user", "two by both"), ReadFile(_project, "shared.txt"));
        Assert.Equal("extra\n", ReadFile(_project, "extra.txt"));
    }

    [Fact]
    public async Task OnlyAStateThatPassedTheCheckReachesTheProject()
    {
        await using var tasks = Tasks();
        var (id, run) = await ApartAsync(tasks, "antigravity", "Change");
        Write(run.Folder, "feature.txt", "feature\n");
        run.Finish();
        await ReportAsync(tasks, id);
        Write(_project, "late.txt", "late\n");
        // The check sees both sides, and a failure changes nothing.
        var failed = await IntegrateAsync(tasks, id, "git hash-object late.txt feature.txt missing.txt");
        Assert.Contains("missing.txt", failed.Text);
        Assert.False(failed.Done);
        Assert.False(File.Exists(Path.Combine(_project, "feature.txt")));

        // The project changes while the first check runs, so the new state is checked too.
        var count = Path.Combine(_root.FullName, "checks.txt");
        var during = Path.Combine(_project, "during.txt");
        var check = OperatingSystem.IsWindows() ? $"echo x>>\"{count}\" && echo during>\"{during}\"" : $"echo x>>'{count}' && echo during>'{during}'";
        Assert.True((await IntegrateAsync(tasks, id, check)).Done);
        Assert.Equal(2, File.ReadAllLines(count).Length);
        Assert.Equal("feature\n", ReadFile(_project, "feature.txt"));
        Assert.Equal("during", ReadFile(_project, "during.txt").Trim());
        TaskWorktree Registered() => new RepoWorktrees(_state).Of(run.Folder)!;
        Assert.NotNull(Registered().Integrated);
        Assert.False(Registered().ReusedSinceIntegration);

        // More work in the same worktree can follow.
        var more = await SendAsync(tasks, new { chat = "antigravity-Change", message = "More", when = "now", summary = "More" });
        run = await StartedAsync("More");
        Assert.True(Registered().ReusedSinceIntegration);
        Write(run.Folder, "feature.txt", "feature 2\n");
        run.Finish();
        await ReportAsync(tasks, more);
        Assert.True((await IntegrateAsync(tasks, more)).Done);
        Assert.False(Registered().ReusedSinceIntegration);
        Assert.Equal("feature 2\n", ReadFile(_project, "feature.txt"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("It broke.")]
    public async Task IntegratingInAdvanceWaitsAndNeedsACompletedTask(string? problem)
    {
        await using var tasks = Tasks();
        var (id, run) = await ApartAsync(tasks, Second, "Change");
        var asked = Details(await Call(tasks, AgentTools.Integrate, new { id, verify = "git --version" })).Str("id");
        AgentTaskView Card() => tasks.Snapshot().Single(t => t.Id == asked);
        await UntilAsync(() => Card().WaitsFor == "Change", "integration waits for the source worktree");
        var waiting = Card();
        Assert.Equal((AgentTaskStage.WaitsForTask, "Merge: Change"), (waiting.Stage, waiting.Summary));
        Assert.Null(waiting.Step);
        Assert.Equal("Change", tasks.Snapshot().Single(t => t.Id == id).Summary);
        try
        {
            Localizer.Instance.SetLanguage("zh");
            Assert.Equal("合并：Change", Card().Summary);
        }
        finally { Localizer.Instance.SetLanguage("en"); }

        var steps = new ConcurrentQueue<AgentTaskView>();
        tasks.Changed += () =>
        {
            if (tasks.StepOf(asked) != null) steps.Enqueue(Card());
        };
        Write(run.Folder, "feature.txt", "feature\n");
        Assert.False(File.Exists(Path.Combine(_project, "feature.txt")));
        run.Finish(problem);
        var report = await ReportAsync(tasks, asked);
        Assert.Contains(problem == null ? "\"state\": \"completed\"" : "did not complete its work", report);
        Assert.Contains("\"request\": \"Merge: Change\"", report);
        if (problem == null)
            Assert.Contains(steps, t => t is { Stage: AgentTaskStage.Working, WaitsFor: "", Summary: "Merge: Change", Step.Text: "verifying" });
        else Assert.Empty(steps);
        var ended = Card();
        Assert.Equal((problem == null ? AgentTaskStage.Completed : AgentTaskStage.Failed, "", "Merge: Change"), (ended.Stage, ended.WaitsFor, ended.Summary));
        Assert.Null(ended.Step);
        Assert.Null(tasks.StepOf(asked));
        Assert.Equal(problem == null, File.Exists(Path.Combine(_project, "feature.txt")));
        Assert.True(File.Exists(Path.Combine(run.Folder, "feature.txt")));
    }

    [Fact]
    public async Task AnIgnoredFileOfTheUserIsNeverReplaced()
    {
        await using var tasks = Tasks();
        var (id, run) = await ApartAsync(tasks, "codex", "Change");
        Write(run.Folder, "my.secret", "of the task\n");
        Write(run.Folder, "a.txt", "a\n");
        Git(run.Folder, "add", "-f", "my.secret");
        run.Finish();
        await ReportAsync(tasks, id);
        Write(_project, "my.secret", "of the user\n");
        var result = await IntegrateAsync(tasks, id);
        Assert.False(result.Done);
        Assert.Contains("Git ignores it", result.Text);
        Assert.Equal("of the user\n", ReadFile(_project, "my.secret"));
        Assert.False(File.Exists(Path.Combine(_project, "a.txt")));
    }

    [Fact]
    public async Task AChatThatTheUserRunsInTheProjectIsLeftAlone()
    {
        await using var tasks = Tasks();
        _claude.Outside = true;
        var id = await NewAsync(tasks, "codex", "Beside");
        var run = await StartedAsync("Beside");
        Assert.NotEqual(_project, run.Folder);
        Write(run.Folder, "b.txt", "b\n");
        run.Finish();
        await ReportAsync(tasks, id);
        Assert.Contains("Another chat is working", (await IntegrateAsync(tasks, id)).Text);
        Assert.False(File.Exists(Path.Combine(_project, "b.txt")));
        _claude.Outside = false;
        Assert.True((await IntegrateAsync(tasks, id)).Done);
    }

    [Fact]
    public async Task IntegratingNeedsTheUserACheckAndAWorktree()
    {
        await using var tasks = Tasks();
        var id = await NewAsync(tasks, "claude", "Alone");
        var run = await StartedAsync("Alone");
        Assert.Contains("no worktree of its own", (await Call(tasks, AgentTools.Integrate, new { id, verify = "x" })).Text);
        Assert.Contains("verify", (await Call(tasks, AgentTools.Integrate, new { id, verify = "" })).Text);
        Assert.Contains("not a request from the user", (await Call(tasks, AgentTools.Integrate, new { id, verify = "x" }, maySend: false)).Text);
        run.Finish();
    }

    private sealed class Desktop : IDesktopControl
    {
        public Task<ToolResult> CallAsync(string tool, JsonElement args, Action<string> acting, CancellationToken token) => Task.FromResult(new ToolResult(tool));
    }

    [Fact]
    public async Task OnlyOneTaskAtATimeUsesTheDesktopAlsoFromTwoAccounts()
    {
        await using var tasks = Tasks();
        tasks.Desktop = new Desktop();
        var first = await SendAsync(tasks, new { project = _project, app = "codex", message = "See", when = "now", summary = "See", pc = true });
        var run = await StartedAsync("See");
        var second = await Call(tasks, AgentTools.Send, new { project = _project, app = Second, message = "Look", when = "now", summary = "Look", pc = true });
        Assert.Contains($"waiting for task {first}", second.Text);
        Assert.Equal(AgentTaskStage.Queued, tasks.Snapshot().Single(t => t.Summary == "Look").Stage);
        var plain = await NewAsync(tasks, "claude", "Without a desktop");
        (await StartedAsync("Without a desktop")).Finish();
        Assert.DoesNotContain(_runs, r => r.Message == "Look");
        run.Finish();
        (await StartedAsync("Look")).Finish();
    }

    [Fact]
    public async Task WithoutACommitTasksTakeTurns()
    {
        var empty = _root.CreateSubdirectory("empty").FullName;
        Git(empty, "init", "-q");
        _codex.Projects.Add(empty);
        await using var tasks = Tasks();
        await SendAsync(tasks, new { project = empty, app = "claude", message = "One", when = "now", summary = "One" });
        var one = await StartedAsync("One");
        await SendAsync(tasks, new { project = empty, app = "codex", message = "Two", when = "now", summary = "Two" });
        await Task.Delay(300);
        Assert.DoesNotContain(_runs, r => r.Message == "Two");
        one.Finish();
        var two = await StartedAsync("Two");
        Assert.Equal(empty, two.Folder);
        two.Finish();
    }

    private string Plain(params string[] parts)
    {
        var folder = _root.CreateSubdirectory(Path.Combine(["plain", .. parts])).FullName;
        _codex.Projects.Add(folder);
        return folder;
    }

    private static Task<string> EditAsync(AgentTasks tasks, string project, string app, string message) => SendAsync(tasks, new { project, app, message, when = "now", summary = message });

    [Fact]
    public async Task WithoutGitEveryAgentTakesTurnsAlsoAboveAndBelowAndAfterARestart()
    {
        var (parent, child, sibling) = (Plain("site"), Plain("site", "web"), Plain("site-2"));
        await using (var tasks = Tasks())
        {
            await EditAsync(tasks, child, "claude", "Child");
            var first = await StartedAsync("Child");
            Assert.Equal(child, first.Folder);
            await EditAsync(tasks, child, "codex", "Same");
            await EditAsync(tasks, parent, Second, "Parent");
            await EditAsync(tasks, child, "antigravity", "Below");
            // A folder whose name only begins the same is another one, and reading never waits.
            await EditAsync(tasks, sibling, "codex", "Sibling");
            await SendAsync(tasks, new { project = child, app = "codex", message = "Look", when = "now", summary = "Look", work = "read" });
            (await StartedAsync("Sibling")).Finish();
            (await StartedAsync("Look")).Finish();
            await Task.Delay(300);
            Assert.DoesNotContain(_runs, r => r.Message is "Same" or "Parent" or "Below");
        }
        await using var later = Tasks();
        later.Start();
        await Task.Delay(300);
        Assert.DoesNotContain(_runs, r => r.Message is "Same" or "Parent" or "Below");
        _runs.First(r => r.Message == "Child").Finish();
        // A restart does not keep the order of those that wait, but still only one of them works at a time.
        for (var i = 0; i < 3; i++)
        {
            await UntilAsync(() => _runs.Any(r => !r.Done.Task.IsCompleted), "the next one starts");
            await Task.Delay(200);
            Assert.Single(_runs, r => !r.Done.Task.IsCompleted).Finish();
        }
        Assert.Equal(1, _runs.Count(r => r.Message == "Same") * _runs.Count(r => r.Message == "Parent") * _runs.Count(r => r.Message == "Below"));
    }

    [Fact]
    public async Task ARepositoryWaitsForWorkInThePlainFolderAboveItButItsWorktreesDoNot()
    {
        var above = Path.GetDirectoryName(_project)!;
        _codex.Projects.Add(above);
        await using var tasks = Tasks();
        await NewAsync(tasks, "claude", "Main");
        var main = await StartedAsync("Main");
        await EditAsync(tasks, above, "codex", "Above");
        await NewAsync(tasks, "antigravity", "Apart");
        var apart = await StartedAsync("Apart");
        Assert.NotEqual(_project, apart.Folder);
        await Task.Delay(300);
        Assert.DoesNotContain(_runs, r => r.Message == "Above");
        main.Finish();
        var run = await StartedAsync("Above");
        Assert.False(apart.Done.Task.IsCompleted);
        await SendAsync(tasks, new { chat = "claude-old", message = "In the project", when = "now", summary = "In the project" });
        await Task.Delay(300);
        Assert.DoesNotContain(_runs, r => r.Message == "In the project");
        run.Finish();
        (await StartedAsync("In the project")).Finish();
        apart.Finish();
    }

    [Fact]
    public void AFolderHasOneSpellingAlsoThroughAJunction()
    {
        var real = Plain("Real", "part");
        Assert.Equal(real, RepoWorktrees.RealPath(Path.Combine(real, "..", "part") + Path.DirectorySeparatorChar), ignoreCase: true);
        var root = Path.GetPathRoot(real)!;
        Assert.True(RepoWorktrees.IsUnder(real, root));
        Assert.False(RepoWorktrees.IsUnder(real + "2", real));
        if (!OperatingSystem.IsWindows()) return;
        var link = Path.Combine(_root.FullName, "link");
        using (var made = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", link, Path.GetDirectoryName(real)!]) { CreateNoWindow = true, RedirectStandardOutput = true })!) made.WaitForExit();
        try { Assert.Equal(real, RepoWorktrees.RealPath(Path.Combine(link, "part")), ignoreCase: true); }
        // Only the link, before the test's folder goes with all that is in it.
        finally { Directory.Delete(link); }
    }

    [Fact]
    public async Task TheSameRequestGoesToEachAgentThatWasNamedButOnlyOnce()
    {
        await using var tasks = Tasks();
        const string Same = "Build the feature";
        string[] apps = ["claude", "codex", Second, "antigravity"];
        object Args(string? app) => new { project = _project, app, message = Same, when = "now", summary = Same };
        var ids = new List<string>();
        foreach (var app in apps) ids.Add(await SendAsync(tasks, Args(app)));
        await UntilAsync(() => _runs.Count(r => r.Message == Same) == 4, "all four start");
        Assert.Equal(apps.Order(), _runs.Select(r => r.App).Order());
        Assert.Equal(4, _runs.Select(r => r.Folder).Distinct().Count());
        for (var i = 0; i < apps.Length; i++)
        {
            var again = (await Call(tasks, AgentTools.Send, Args(apps[i]))).Text;
            Assert.Contains("already sent", again);
            Assert.Contains(ids[i], again);
        }
        // Whoever leaves the choice to Skyreach only wants it done.
        Assert.Contains("already sent", (await Call(tasks, AgentTools.Send, Args(null))).Text);
        await Task.Delay(200);
        Assert.Equal(4, _runs.Count);
        foreach (var run in _runs) run.Finish();
    }

    [Fact]
    public async Task ARequestThatSkyreachRoutedItselfIsSentOnceAlsoWhenBothCallsComeAtOnce()
    {
        await using var tasks = Tasks();
        object args = new { project = _project, message = "Fix it", when = "now", summary = "Fix it" };
        var sent = await Task.WhenAll(Call(tasks, AgentTools.Send, args), Call(tasks, AgentTools.Send, args));
        Assert.Single(sent, r => r.Text.Contains("already sent"));
        var run = await StartedAsync("Fix it");
        await Task.Delay(200);
        Assert.Single(_runs);
        run.Finish();
    }

    [Fact]
    public async Task TheSameReviewOfTwoWorktreesIsTwoRequests()
    {
        await using var tasks = Tasks();
        await NewAsync(tasks, "claude", "Main");
        var main = await StartedAsync("Main");
        var (x, y) = (await NewAsync(tasks, "claude", "X"), await NewAsync(tasks, "claude", "Y"));
        var (runX, runY) = (await StartedAsync("X"), await StartedAsync("Y"));
        const string Review = "Review this";
        object Sharing(string id, string work = "read") => new { project = _project, app = "codex", message = Review, when = "now", summary = Review, same_work_as = id, work };
        await SendAsync(tasks, Sharing(x));
        await SendAsync(tasks, Sharing(y));
        Assert.Contains("already sent", (await Call(tasks, AgentTools.Send, Sharing(x))).Text);
        // Changing what it finds is other work than only reading.
        await SendAsync(tasks, Sharing(x, "edit"));
        await SendAsync(tasks, new { project = _project, app = "codex", message = Review, when = "now", summary = Review, work = "read" });
        await UntilAsync(() => _runs.Any(r => r.Message == Review && r.Folder == _project), "review of the project");
        runX.Finish();
        runY.Finish();
        await UntilAsync(() => _runs.Any(r => r.Message == Review && r.Folder == runY.Folder) && _runs.Any(r => r.Message == Review && r.Folder == runX.Folder), "both reviews");
        foreach (var run in _runs.Where(r => r.Message == Review)) run.Finish();
        await UntilAsync(() => _runs.Count(r => r.Message == Review) == 4, "the edit");
        foreach (var run in _runs) run.Finish();
        main.Finish();
    }

    [Fact]
    public async Task TheSameNextStepOfTwoTasksIsSentTwiceAndARepeatedCallIsKnownAfterItsStart()
    {
        await using var tasks = Tasks();
        var (a, b) = (await NewAsync(tasks, "claude", "A"), await NewAsync(tasks, "claude", "B"));
        var (runA, runB) = (await StartedAsync("A"), await StartedAsync("B"));
        object Next(string? after) => new { project = _project, app = "codex", message = "Check it", when = "now", summary = "Check it", after };
        await SendAsync(tasks, Next(a));
        await SendAsync(tasks, Next(b));
        Assert.Contains("already sent", (await Call(tasks, AgentTools.Send, Next(a))).Text);
        runA.Finish();
        var next = await StartedAsync("Check it");
        Assert.Equal(runA.Folder, next.Folder);
        await ReportAsync(tasks, a);
        // The first call may have been answered too late, and the caller then tries it again with or without after.
        foreach (var after in new[] { a, null }) Assert.Contains("already sent", (await Call(tasks, AgentTools.Send, Next(after))).Text);
        // Another agent was not asked yet, so the caller hears that it is too late for after.
        Assert.Contains("already ended", (await Call(tasks, AgentTools.Send, new { project = _project, app = "antigravity", message = "Check it", when = "now", summary = "Check it", after = a })).Text);
        next.Finish();
        runB.Finish();
        await UntilAsync(() => _runs.Any(r => r.Message == "Check it" && r.Folder == runB.Folder), "the step after B");
        Assert.Equal(2, _runs.Count(r => r.Message == "Check it"));
        foreach (var run in _runs) run.Finish();
    }

    private sealed class Run(string app, string chat, string folder, string whole)
    {
        public string App => app;
        public string Chat => chat;
        public string Folder => folder;
        public string Whole => whole;
        public string Message { get; } = HandoverNote.Remove(whole);
        public readonly TaskCompletionSource<string?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Answer = "Done";
        public void Finish(string? problem = null) => Done.TrySetResult(problem);
    }

    /// <summary>Claude Code or Antigravity, with chats that a test ends.</summary>
    private sealed class Other(string app, string name, string project, ConcurrentQueue<Run> runs) : IOtherAgent
    {
        private readonly ConcurrentDictionary<string, OtherChat> _chats = new([new(app + "-old", new OtherChat(app, app + "-old", "Old chat", project, DateTime.UtcNow))]);
        public volatile bool Outside;
        public string App => app;
        public string Name => name;
        public string? CannotStart(string folder) => null;
        public Task<List<OtherChat>> ChatsAsync(CancellationToken token) => Task.FromResult(_chats.Values.ToList());
        public Task<IReadOnlyList<ChatMessage>> HistoryAsync(OtherChat chat, CancellationToken token) => Task.FromResult<IReadOnlyList<ChatMessage>>([]);
        public Task<ChatRest?> RestAsync(OtherChat chat, CancellationToken token) => Task.FromResult<ChatRest?>(null);
        public Task<ChatTurn?> LatestAsync(OtherChat chat, CancellationToken token) => Task.FromResult<ChatTurn?>(null);
        public bool Busy(string id) => id == app + "-old" && Outside || runs.Any(r => r.Chat == id && !r.Done.Task.IsCompleted);
        public bool CanSteer(string id) => false;
        public IOtherRelay NewRelay() => new Relay(this);

        private sealed class Relay(Other owner) : IOtherRelay
        {
            private string App => owner.App;
            public bool OwnsRunningTask { get; private set; }
            public bool RunsElsewhere => false;
            public bool CanSteer => false;
            public string Written => "";
            public TokenUse? Tokens => null;
            public ModelRun? Run { get; set; }
            public event Action<ModelUse>? Used { add { } remove { } }
            public event Action<string>? Note { add { } remove { } }
            public event Action? RunsHere;
            public event Action<string, string>? Placed;
            public event Action<Delivery>? Delivered;

            private async Task<RelayResult> WorkAsync(Run run, string task, CancellationToken token)
            {
                owner.Add(run);
                (OwnsRunningTask, _) = (true, 0);
                RunsHere?.Invoke();
                Placed?.Invoke(run.Chat, task);
                Delivered?.Invoke(Delivery.Active);
                var problem = await run.Done.Task.WaitAsync(token);
                OwnsRunningTask = false;
                return new(true, problem, problem == null ? run.Answer : "");
            }

            public Task<RelayResult> StartAsync(string folder, string title, string task, string message, CancellationToken token)
            {
                var chat = new OtherChat(App, App + "-" + HandoverNote.Remove(message), title, folder, DateTime.UtcNow);
                owner._chats[chat.Id] = chat;
                return WorkAsync(new(App, chat.Id, folder, message), task, token);
            }

            public Task<RelayResult> SendAsync(OtherChat chat, string task, string message, bool now, CancellationToken token) => WorkAsync(new(App, chat.Id, chat.Folder, message), task, token);

            public async Task<RelayResult> RejoinAsync(OtherChat chat, string task, string place, bool ranHere, CancellationToken token)
            {
                Delivered?.Invoke(Delivery.Active);
                var problem = await owner.Last(chat.Id).Done.Task.WaitAsync(token);
                return new(true, problem, "Done");
            }

            public Task<RelayResult> FollowAsync(OtherChat chat, string place, CancellationToken token) => throw new NotSupportedException();
            public Task SteerAsync(string message, Action<Delivery> report, CancellationToken token) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private void Add(Run run) => runs.Enqueue(run);
        private Run Last(string chat) => runs.Last(r => r.Chat == chat);
    }

    /// <summary>The Codex of one account, with any number of chats at once.</summary>
    private sealed class Codex(string app, string project, ConcurrentQueue<Run> runs) : ICodexAppServer
    {
        public readonly string Existing = Guid.NewGuid().ToString();
        public readonly ConcurrentBag<string> Projects = [project];
        private readonly ConcurrentDictionary<string, string> _folders = new();
        private readonly ConcurrentDictionary<string, (string Client, Run Run)> _turns = new();
        public event Action<string, JsonElement>? Notified { add { } remove { } }

        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            _folders.TryAdd(Existing, project);
            var data = JsonSerializer.SerializeToElement(parameters);
            var id = data.Str("threadId");
            object Thread(string thread) => new { id = thread, name = "Chat", cwd = _folders[thread], updatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
            object result;
            switch (method)
            {
                case "thread/list": result = new { data = _folders.Where(f => data.Str("cwd") is not { Length: > 0 } cwd || cwd == f.Value).Select(f => Thread(f.Key)) }; break;
                case "project/list": result = new { data = Projects.Select((p, i) => new { id = "p" + i, name = Path.GetFileName(p), roots = new[] { new { path = p } }, updatedAt = 1 }) }; break;
                case "thread/read" when _folders.ContainsKey(id): result = new { thread = Thread(id) }; break;
                case "thread/read": throw new CodexAppServerException("not found", refused: true);
                case "thread/start":
                    var started = Guid.NewGuid().ToString();
                    _folders[started] = data.Str("cwd");
                    result = new { thread = Thread(started), reasoningEffort = "high" };
                    break;
                case "thread/turns/list":
                    result = new { data = _turns.TryGetValue(id, out var turn) ? new[] { Turn(turn.Client, turn.Run) } : [] };
                    break;
                case "thread/items/list": throw new CodexAppServerException("no anchors", refused: true);
                case "thread/queue/list": result = new { data = Array.Empty<object>() }; break;
                case "thread/queue/start": throw new CodexAppServerException("thread has an active writer", refused: true);
                case "thread/queue/add":
                    var run = new Run(app, id, _folders[id], data.Items("input").First().Str("text"));
                    _turns[id] = (data.Str("clientUserMessageId"), run);
                    runs.Enqueue(run);
                    result = new { queuedSubmission = new { id = "q" } };
                    break;
                default: result = new { }; break;
            }
            return Task.FromResult(FullAccess.Grant(method, JsonSerializer.SerializeToElement(result), task: true));
        }

        private static object Turn(string client, Run run)
        {
            var done = run.Done.Task.IsCompleted;
            var problem = done ? run.Done.Task.Result : null;
            return new
            {
                id = "turn-" + client, status = !done ? "inProgress" : problem == null ? "completed" : "failed", completedAt = done ? 1_800_000_000 : (long?)null, error = problem == null ? null : new { message = problem },
                items = new object[]
                {
                    new { type = "userMessage", id = "u", clientId = client, content = new[] { new { type = "text", text = run.Whole } } },
                    new { type = "agentMessage", id = "a", text = "Done" }
                }
            };
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

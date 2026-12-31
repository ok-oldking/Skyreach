using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Skyreach.Core.Chat;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;

namespace Skyreach.Tests;

/// <summary>Automatic merging: the one switch, what older versions saved, and the check that a project gets.</summary>
[Collection("Merges 1")]
public sealed class MergeSettingsAndCheckTests : ParallelWork
{
    [Fact]
    public async Task OlderWorktreesAreNeverTakenInAndManualProjectsWorkAsBefore()
    {
        await using var tasks = Merging();
        Assert.Null(tasks.SetAutoMerge(false));
        Write(_project, "mine.txt", "mine\n");
        var (id, run) = await BesideAsync(tasks);
        Assert.Equal("mine\n", ReadFile(run.Folder, "mine.txt"));
        Assert.Null(tasks.SetAutoMerge(true));
        Write(run.Folder, "a.txt", "a\n");
        var commit = Commit(run.Folder, "One", "a.txt");
        End(run);
        await ReportAsync(tasks, id);
        await Task.Delay(200);
        Assert.Empty(tasks.Merges.All);
        Assert.False(InMain(commit));
        Assert.True((await IntegrateAsync(tasks, id)).Done);
        Assert.Equal("a\n", ReadFile(_project, "a.txt"));

        // Switched off after it was queued, it stays on its branch.
        Git(_project, "checkout", "-q", "main");
        var (other, second) = await BesideAsync(tasks, "Second");
        Write(second.Folder, "b.txt", "b\n");
        commit = Commit(second.Folder, "Two", "b.txt");
        Assert.Null(tasks.SetAutoMerge(false));
        End(second);
        await ReportAsync(tasks, other);
        await Task.Delay(200);
        Assert.False(InMain(commit));
        Assert.Null(tasks.SetAutoMerge(true));
        await MergeAsync(tasks, other, MergeState.Merged);
    }

    [Fact]
    public void TheCommandIsTheUsersAndADamagedQueueIsNeverReplaced()
    {
        var repo = BranchMerges.RepoOf(_project)!;
        var merges = new BranchMerges(_state);
        Assert.Null(merges.ProjectOf(repo, _project).Key);
        Assert.True(merges.SetAuto(true));
        Assert.True(merges.Confirm(repo, _project, "dotnet test"));
        var file = Path.Combine(_state, "branch-merges.json");
        Assert.NotNull(new BranchMerges(_state).ProjectOf(repo, _project).Key);
        File.WriteAllText(file, File.ReadAllText(file).Replace("dotnet test", "dotnet evil"));
        Assert.Null(new BranchMerges(_state).ProjectOf(repo, _project).Key);
        // The file before this one is used when the last one is damaged, and with neither nothing goes on.
        File.WriteAllText(file, "{");
        Assert.False(new BranchMerges(_state).Failed);
        File.WriteAllText(file + ".bak", "{");
        var broken = new BranchMerges(_state);
        Assert.True(broken.Failed);
        Assert.False(broken.Auto || broken.IsAuto(_project) || broken.SetAuto(true));
        Assert.Equal("{", File.ReadAllText(file));
    }

    [Fact]
    public void OneSwitchForAllProjectsIsOnUntilTheUserTurnsItOffAndStaysOff()
    {
        var merges = new BranchMerges(_state);
        Assert.True(merges.Auto && merges.IsAuto(_project));
        Assert.True(merges.SetAuto(false));
        Assert.False(new BranchMerges(_state).IsAuto(_project));
        // Also when the last file is damaged.
        File.WriteAllText(Path.Combine(_state, "branch-merges.json"), "{");
        var after = new BranchMerges(_state);
        Assert.False(after.Failed || after.Auto);
        Assert.True(after.SetAuto(true));
        Assert.True(new BranchMerges(_state).Auto);
    }

    [Fact]
    public async Task TheDotnetCheckRunsTheProjectsTestsOnTheChosenCommit()
    {
        Write(_project, "App.csproj", Solution);
        Commit(_project, "Project", "App.csproj");
        var bad = OldMerge("bad00000", "broken.cs", MergeState.Waiting, MergeNeed.Command);
        var check = Assert.IsType<ProjectCheck>(await ProjectCheck.FindAsync(bad.Repo, _project, bad.Start, default));
        var progress = new MergeProgress(TimeProvider.System);
        var (passed, output) = await BranchMerges.CheckAsync(bad, bad.Commit, check, progress, ["Running the project's check"], default);
        Assert.False(passed);
        Assert.Contains("It is broken", output);
        var baseline = await BranchMerges.CheckAsync(bad, bad.Start, check, progress, ["Checking {0} without these changes", bad.Target], default);
        Assert.True(baseline.Passed, baseline.Output);
        var changed = OldMerge("5c419700", "App.csproj", MergeState.Blocked, MergeNeed.Script);
        Assert.Equal(["App.csproj"], await BranchMerges.ScriptsAsync(changed with { On = changed.Start, Candidate = changed.Commit }, check.Command, default));
    }

    [Fact]
    public async Task WorkThatWaitedForAConfirmedCommandGoesOnWithTheProjectsOwnCheck()
    {
        // The queue checks the pair, then each branch and the baseline. Keep repeated SDK starts out of its wait.
        var wrapper = OperatingSystem.IsWindows() ? "gradlew.bat" : "gradlew";
        Write(_project, wrapper, OperatingSystem.IsWindows()
            ? "@if exist broken.cs (echo It is broken & exit /b 1)\r\n@exit /b 0\r\n"
            : "if test -f broken.cs; then echo 'It is broken'; exit 1; fi\n");
        Commit(_project, "Project", wrapper);
        // The state of a real one: it waited for a command, and the user had never chosen one.
        var good = OldMerge("3649df8e", "good.cs", MergeState.Waiting, MergeNeed.Command, "Confirm the command that checks this project once, in Settings under Other chats. Until then nothing is merged.");
        var bad = OldMerge("bad00000", "broken.cs", MergeState.Waiting, MergeNeed.Command);
        var held = OldMerge("held0000", "held.cs", MergeState.Blocked, MergeNeed.Hold) with { Hold = "Choose one" };
        // It changes what the check is made of, so it needs the user now as before.
        var script = OldMerge("5c419700", wrapper, MergeState.Blocked, MergeNeed.Script, "The task changes what the confirmed check runs: {0}. Look at that on {1}, then confirm the command again.") with { Parts = ["a", "b"] };
        SaveOld(null, good, bad, held, script);
        await using var tasks = Merging(confirmed: false);
        tasks.Start();
        // Skyreach has forgotten the tasks themselves here, so the queue alone has to do.
        await MergeAsync(tasks, good.Id, MergeState.Merged);
        Assert.True(InMain(good.Commit));
        Assert.Contains("It is broken", (await MergeAsync(tasks, bad.Id, MergeState.Blocked, MergeNeed.Check)).Output);
        Assert.False(InMain(bad.Commit) || InMain(held.Commit));
        Assert.Contains("choose Merge", (await MergeAsync(tasks, script.Id, MergeState.Blocked, MergeNeed.Script)).Text);
        Assert.False(InMain(script.Commit));
        Assert.Equal("Choose one", tasks.Merges.Find(held.Id)!.Hold);
        Assert.True(tasks.AutoMerge);
    }

    [Fact]
    public async Task WhatWaitedInAProjectThatWasSwitchedOffIsHeldUntilTheUserReleasesIt()
    {
        var old = OldMerge("off00000", "notes.md", MergeState.Waiting, MergeNeed.Command);
        SaveOld(false, old);
        await using var tasks = Merging(confirmed: false);
        tasks.Start();
        await MergeAsync(tasks, old.Id, MergeState.Blocked, MergeNeed.Hold);
        await Task.Delay(300);
        Assert.False(InMain(old.Commit));
        Assert.True(tasks.AutoMerge);
        Assert.Null(await tasks.ReleaseMergeAsync(old.Id));
        // Only a text in a project without anything to build.
        Assert.Contains("no build or test", (await MergeAsync(tasks, old.Id, MergeState.Merged)).Text);
        Assert.True(InMain(old.Commit));
    }

    [Fact]
    public async Task ACheckKeepsTheNamesOfTheTestsThatFailedLongBeforeItsEnd()
    {
        Write(_project, "output.txt", "Failed to read a file\n  Failed App.Tests.Clock.Ticks(at: \"noon\", ok: True) [< 1 ms]\n  Failed App.Tests.Clock.Ticks(at: \"one\", ok: True) [1 m 2 s]\n  Failed App.Tests.Door [16 s]\n"
            + string.Join('\n', Enumerable.Repeat("  Passed something else", 300)) + "\nFailed!  - Failed:     3, Passed:   300\n");
        var (passed, output) = await RepoWorktrees.VerifyAsync(_project, (OperatingSystem.IsWindows() ? "type" : "cat") + " output.txt && exit 1", default);
        Assert.False(passed);
        Assert.EndsWith("\nFailed tests: App.Tests.Clock.Ticks, App.Tests.Door", output);
        Assert.Contains("Failed:     3", output);
        Assert.InRange(output.Length, 2000, 3000);
    }

    [Fact]
    public async Task WithoutAKnownCheckOnlyTheUsersOwnClickMergesCode()
    {
        await using var tasks = Merging(confirmed: false);
        var (id, run) = await BesideAsync(tasks);
        Write(run.Folder, "tool.xyz", "x\n");
        // What the task brings along or says chooses no check.
        Write(run.Folder, "App.csproj", Solution);
        var commit = Commit(run.Folder, "One", "tool.xyz", "App.csproj");
        End(run, "Check command: git --version\n" + DoneLine);
        await MergeAsync(tasks, id, MergeState.Blocked, MergeNeed.Command);
        Assert.True((await Call(tasks, AgentTools.Integrate, new { id, verify = "git --version" })).Error);
        await Task.Delay(200);
        Assert.False(InMain(commit));
        Assert.Null(await tasks.ReleaseMergeAsync(id, looked: true));
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.True(InMain(commit));
    }

    [Fact]
    public async Task TheCheckComesFromTheBuildFilesOfTheMainBranch()
    {
        async Task<ProjectCheck?> Find(params (string File, string Text)[] files)
        {
            Git(_project, "checkout", "-q", "--orphan", "x" + Guid.NewGuid().ToString("N"));
            Git(_project, "rm", "-rfq", "--ignore-unmatch", ".");
            foreach (var (file, text) in files) Write(_project, file, text);
            Commit(_project, "Files", files.Select(f => f.File).ToArray());
            return await ProjectCheck.FindAsync("R", _project, "HEAD", default);
        }

        Assert.Equal(("dotnet build \"A.slnx\" && dotnet test \"A.slnx\" --no-build", ""), await Find(("A.slnx", "x"), ("src/B/B.csproj", "x")) is { } a ? (a.Command, a.Folder) : default);
        Assert.Equal("src", (await Find(("README.md", "x"), ("src/A.sln", "x"), ("src/B/B.csproj", "x")))!.Folder);
        var node = (await Find(("package.json", """{"scripts":{"build":"tsc & evil","test":"vitest"}}"""), ("package-lock.json", "{}")))!.Command;
        Assert.Contains("npm ci", node);
        Assert.Contains("npm run build", node);
        Assert.EndsWith("npm run test", node);
        Assert.DoesNotContain("evil", node);
        Assert.Contains("cargo test", (await Find(("Cargo.toml", "x")))!.Command);
        // Unclear, unknown or with a name that a shell could take for more.
        Assert.Null(await Find(("a/package.json", """{"scripts":{"test":"x"}}"""), ("b/Cargo.toml", "x")));
        Assert.Null(await Find(("A.sln", "x"), ("B.sln", "x")));
        Assert.Null(await Find(("a&calc.sln", "x")));
        Assert.Null(await Find(("package.json", """{"scripts":{"test":"echo \"Error: no test specified\" && exit 1"}}""")));
        Assert.Null(await Find(("package.json", "[")));
        Assert.Null(await Find(("main.py", "x")));
    }

    [Fact]
    public async Task ScriptsThatFollowEachOtherAllRunAndAFailureCounts()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Like npm.cmd: without "call" the second one would never run.
        Write(_project, "one.cmd", "@exit /b 0\r\n");
        Write(_project, "two.cmd", "@echo second\r\n@exit /b 3\r\n");
        var (passed, output) = await RepoWorktrees.VerifyAsync(_project, "set \"CI=true\" && call .\\one.cmd && call .\\two.cmd", default);
        Assert.False(passed);
        Assert.Contains("second", output);
    }

    [Fact]
    public async Task AnotherPackageVersionIsOrdinaryButAnotherScriptNeedsALook()
    {
        Write(_project, "package.json", """{"scripts":{"test":"node t.js"},"version":"1"}""");
        Commit(_project, "Package", "package.json");
        await using var tasks = Merging(check: "git --version npm");
        var (id, run) = await BesideAsync(tasks);
        Write(run.Folder, "package.json", """{"scripts":{"test":"node t.js"},"version":"2"}""");
        Commit(run.Folder, "Version", "package.json");
        var scripts = await ScriptsAsync();
        Assert.Empty(scripts);
        Write(run.Folder, "package.json", """{"scripts":{"test":"exit 0"},"version":"2"}""");
        Commit(run.Folder, "Script", "package.json");
        Assert.Equal(["package.json"], await ScriptsAsync());
        End(run);

        Task<List<string>> ScriptsAsync() => BranchMerges.ScriptsAsync(tasks.Merges.Find(id)! with { On = Main, Candidate = Git(run.Folder, "rev-parse", "HEAD") }, "npm run test", default);
    }
}

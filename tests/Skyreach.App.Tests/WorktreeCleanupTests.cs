using System.Diagnostics;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

public sealed class WorktreeCleanupTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-clean-test-");
    private readonly TaskWorktree _work;
    private readonly string _packages, _bin, _list, _state;
    private const string Id = "1234abcd", Branch = "skyreach/" + Id;
    private const string Native = @"runtimes\win-x64\native\copy.dll";
    private readonly Clock _clock = new();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow.AddDays(1);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public WorktreeCleanupTests()
    {
        _state = _root.CreateSubdirectory("state").FullName;
        _packages = _root.CreateSubdirectory("packages").FullName;
        var project = _root.CreateSubdirectory("app").FullName;
        var top = Path.Combine(_root.FullName, RepoWorktrees.Holder, "app", Id);
        Git(project, "init", "-q", "-b", "main");
        Git(project, "config", "user.name", "Test");
        Git(project, "config", "user.email", "test@localhost");
        Git(project, "config", "commit.gpgsign", "false");
        Write(Path.Combine(project, ".gitignore"), "bin/\nobj/\n");
        Write(Path.Combine(project, "app.csproj"), "<Project />");
        Write(Path.Combine(project, "bin", "Debug", "net10.0", "tracked.dll"), "same");
        Git(project, "add", "-f", ".");
        Git(project, "commit", "-qm", "start");
        Git(project, "worktree", "add", "-qb", Branch, top);
        var snapshot = Git(top, "commit-tree", "HEAD^{tree}", "-p", "HEAD", "-m", "task snapshot");
        Git(top, "update-ref", "refs/skyreach/task/" + Id, snapshot);
        Git(top, "update-ref", "refs/skyreach/combined/" + Id, snapshot);
        _bin = Path.Combine(top, "bin", "Debug", "net10.0");
        var obj = Path.Combine(top, "obj");
        _list = Path.Combine(obj, "Debug", "net10.0", "app.csproj.FileListAbsolute.txt");
        string[] names = [Native, "same.dll", "edited.dll", "locked.dll", "tracked.dll", "staged.dll", "unlisted.dll", "new.dll"];
        foreach (var name in names)
        {
            Write(Path.Combine(_packages, "fixture", "1.0", Asset(name)), "same");
            Write(Path.Combine(_bin, name), name == "edited.dll" ? "edit" : "same");
        }
        Write(Path.Combine(_bin, "mine.dll"), "user");
        Write(Path.Combine(_bin, "notes.txt"), "keep");
        Write(Path.Combine(top, "untracked.cs"), "keep");
        Write(Path.Combine(obj, "mine.cs"), "keep");
        Write(_list, string.Join('\n', names.Where(n => n != "unlisted.dll").Append("mine.dll").Append("notes.txt")
            .Select(n => Path.Combine(_bin, n)).Append(Path.Combine(project, "bin", "Debug", "net10.0", "tracked.dll"))));
        Write(Path.Combine(obj, "project.assets.json"), JsonSerializer.Serialize(new
        {
            project = new { restore = new { projectPath = Path.Combine(top, "app.csproj"), packagesPath = _packages } },
            libraries = new Dictionary<string, object> { ["Fixture/1.0"] = new { type = "package", path = "fixture/1.0", files = names.Select(Asset) } }
        }));
        Git(top, "add", "-f", "bin/Debug/net10.0/staged.dll");
        _work = new TaskWorktree { Id = Id, Top = top, ProjectTop = project, Project = project, Folder = top, Base = snapshot,
            Repo = Path.Combine(project, ".git"), Branch = Branch, Integrated = DateTime.UtcNow.AddMinutes(1) };
        Write(Path.Combine(_work.Repo, "skyreach-integrate.lock"), "");
        File.SetLastWriteTimeUtc(Path.Combine(_bin, "new.dll"), DateTime.UtcNow.AddHours(1));
        State();
    }

    private static string Asset(string name) => name == Native ? name.Replace('\\', '/') : "lib/net10.0/" + name;
    private void State(string ended = "completed", string? attention = null, params AgentTasks.Saved[] pending)
    {
        var now = DateTime.UtcNow;
        SavedFile.Write(Path.Combine(_state, "task-worktrees.json"), new[] { _work });
        SavedFile.Write(Path.Combine(_state, "agent-tasks.json"), pending);
        SavedFile.Write(Path.Combine(_state, "interrupted-tasks.json"), new[]
        {
            new AgentTasks.Interrupted(Id, "codex", "chat", now.AddMinutes(-1), now, ended, "", "", "", _work.Project,
                "", "", null, Place: _work.Place, Attention: attention)
        });
    }

    private AgentTasks Tasks(BuildOutputCleanup? clean = null) =>
        new(_ => throw new InvalidOperationException(), _state, _clock) { CleanBuildOutputs = clean ?? Clean };

    private Task<long> Clean(TaskWorktree work, Func<Action, bool> remove, CancellationToken token) =>
        WindowsBuildOutputs.CleanAsync(work, remove, token, _packages);

    [Fact]
    public async Task RestoredAndNewlyEligibleTreesLoseOnlyProvenCopies()
    {
        await using var tasks = Tasks();
        var later = _clock.Now;
        _clock.Now = DateTimeOffset.UtcNow.AddHours(1);
        await tasks.CleanWorktreesAsync(default);
        Assert.True(File.Exists(Path.Combine(_bin, Native)));
        _clock.Now = later;
        var status = Git(_work.Top, "status", "--porcelain");
        using (File.Open(Path.Combine(_bin, "locked.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
            await tasks.CleanWorktreesAsync(default);
        Assert.False(File.Exists(Path.Combine(_bin, Native)));
        Assert.False(File.Exists(Path.Combine(_bin, "same.dll")));
        foreach (var name in new[] { "locked.dll", "mine.dll", "tracked.dll", "staged.dll", "edited.dll", "unlisted.dll", "notes.txt", "new.dll" })
            Assert.True(File.Exists(Path.Combine(_bin, name)), name);
        Assert.True(File.Exists(Path.Combine(_work.Top, "obj", "mine.cs")));
        Assert.Equal(status, Git(_work.Top, "status", "--porcelain"));
        Assert.Equal(Branch, Git(_work.Top, "branch", "--show-current"));
        Assert.Equal(_work.Base, Git(_work.Top, "rev-parse", "refs/skyreach/combined/" + Id));
        Assert.True(File.Exists(Path.Combine(_work.Project, "bin", "Debug", "net10.0", "tracked.dll")));
        await tasks.CleanWorktreesAsync(default);
        Assert.False(File.Exists(Path.Combine(_bin, "locked.dll")));
    }

    [Fact]
    public async Task StartupChecksExistingTasksAfterRestore()
    {
        var checkedTree = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var tasks = Tasks(async (work, remove, token) =>
        {
            var bytes = await Clean(work, remove, token);
            checkedTree.TrySetResult(bytes);
            return bytes;
        });
        tasks.Start();
        Assert.True(await checkedTree.Task.WaitAsync(TimeSpan.FromSeconds(15)) > 0);
        Assert.False(File.Exists(Path.Combine(_bin, Native)));
    }

    [Fact]
    public async Task WithoutGitIgnoreOrBuildEvidenceNothingIsRemoved()
    {
        await using var tasks = Tasks();
        Write(Path.Combine(_work.Top, ".gitignore"), "obj/\n");
        await tasks.CleanWorktreesAsync(default);
        Assert.True(File.Exists(Path.Combine(_bin, Native)));
        Write(Path.Combine(_work.Top, ".gitignore"), "bin/\nobj/\n");
        File.Delete(_list);
        await tasks.CleanWorktreesAsync(default);
        Assert.True(File.Exists(Path.Combine(_bin, Native)));
    }

    [Fact]
    public async Task IncompleteOrReusedWorkNeverReachesTheCleaner()
    {
        var calls = 0;
        async Task Check()
        {
            await using var tasks = Tasks((_, _, _) => { calls++; return Task.FromResult(0L); });
            await tasks.CleanWorktreesAsync(default);
            Assert.Equal(0, calls);
        }
        State("failed");
        await Check();
        State(attention: "pending");
        await Check();
        var pending = new AgentTasks.Saved("followup", "later", "", DateTime.UtcNow, false);
        foreach (var task in new[] { pending with { Integrates = Id }, pending with { Shares = Id },
                     pending with { Place = _work.Place }, pending with { Chat = "chat", ResumeAt = _clock.Now.UtcDateTime } })
        {
            State("completed", null, task);
            await Check();
        }
        State();
        File.Delete(Path.Combine(_state, "interrupted-tasks.json"));
        await Check();
        _work.Marked.Add("conflict");
        State();
        await Check();
        _work.Marked.Clear();
        _work.Integrated = null;
        State();
        await Check();
    }

    [Fact]
    public async Task ConcurrentReuseVetoesRemovalAfterVerificationStarts()
    {
        var checkedAgain = false;
        await using var tasks = Tasks((work, remove, token) =>
        {
            State("completed", null, new AgentTasks.Saved("later", "chat", "", DateTime.UtcNow, false, Place: work.Place));
            File.SetLastWriteTimeUtc(Path.Combine(_state, "agent-tasks.json"), DateTime.UtcNow.AddSeconds(5));
            checkedAgain = !remove(() => Assert.Fail("Removed after reuse"));
            return Task.FromResult(0L);
        });
        await tasks.CleanWorktreesAsync(default);
        Assert.True(checkedAgain);
    }

    [Fact]
    public async Task RejectsWrongBranchAndPrimaryCheckout()
    {
        Git(_work.Top, "switch", "-c", "different");
        await using var tasks = Tasks();
        await tasks.CleanWorktreesAsync(default);
        Assert.True(File.Exists(Path.Combine(_bin, Native)));
        _work.Top = _work.ProjectTop;
        Assert.Equal(0, await Clean(_work, _ => true, default));
    }

    [Fact]
    public async Task HonorsOtherInstancesIntegrationLockAndPreservesHardLinks()
    {
        var link = Path.Combine(_root.FullName, "copy.dll");
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/H", link, Path.Combine(_bin, Native)])
            { CreateNoWindow = true, RedirectStandardOutput = true })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        await using var tasks = Tasks();
        using (File.Open(Path.Combine(_work.Repo, "skyreach-integrate.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await tasks.CleanWorktreesAsync(default);
        Assert.True(File.Exists(Path.Combine(_bin, "same.dll")));
        await tasks.CleanWorktreesAsync(default);
        Assert.False(File.Exists(Path.Combine(_bin, "same.dll")));
        Assert.True(File.Exists(Path.Combine(_bin, Native)));
        Assert.Equal("same", File.ReadAllText(link));
    }

    [Fact]
    public async Task DoesNotFollowJunctionsEvenWithAValidManifest()
    {
        var outside = Path.Combine(_root.FullName, "outside");
        Directory.Move(_bin, outside);
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", _bin, outside])
            { CreateNoWindow = true, RedirectStandardOutput = true })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        try
        {
            await using var tasks = Tasks();
            await tasks.CleanWorktreesAsync(default);
            Assert.True(File.Exists(Path.Combine(outside, Native)));
        }
        finally { Directory.Delete(_bin); }
    }

    private static void Write(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private static string Git(string folder, params string[] args)
    {
        var info = new ProcessStartInfo("git", args) { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR" }) info.Environment.Remove(key);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error.GetAwaiter().GetResult());
        return output.Trim();
    }

    public void Dispose()
    {
        foreach (var file in _root.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            file.Attributes = FileAttributes.Normal;
        _root.Delete(true);
    }
}

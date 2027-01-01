using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

public sealed class WindowsScratchTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-scratch-test-");
    private string Project => _root.CreateSubdirectory("project").FullName;
    private string Temp => _root.CreateSubdirectory("temp").FullName;
    private WindowsScratch Allocate(ScratchScope scope = ScratchScope.Temp) => new(Project, scope, Temp, Guid.NewGuid());
    public void Dispose() => _root.Delete(true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyNewPrivateDirectoriesAreRemoved(bool cache)
    {
        var parent = cache ? Path.Combine(Project, ".cache") : Temp;
        var scope = cache ? ScratchScope.ProjectCache : ScratchScope.Temp;
        using var scratch = Allocate(scope);
        Assert.Equal(parent, Path.GetDirectoryName(scratch.DirectoryPath));
        var shared = Path.Combine(parent, "shared.txt");
        File.WriteAllText(shared, "keep");
        var nonce = Guid.NewGuid();
        var collision = Directory.CreateDirectory(Path.Combine(parent, "skyreach-" + nonce.ToString("N")));
        Assert.Throws<IOException>(() => new WindowsScratch(Project, scope, Temp, nonce));
        var sub = Directory.CreateDirectory(Path.Combine(scratch.DirectoryPath, "nested"));
        Assert.True(Assert.Single(sub.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>()).IsInherited);
        for (int i = 0; i < 160; i++) File.WriteAllText(Path.Combine(sub.FullName, $"{i}.txt"), "scratch");
        scratch.Remove(() => true);
        Assert.False(Directory.Exists(scratch.DirectoryPath));
        Assert.True(Directory.Exists(collision.FullName));
        Assert.Equal("keep", File.ReadAllText(shared));
    }

    [Fact]
    public void InvalidOrUncertainScopeDoesNotCreateAnything()
    {
        foreach (var path in new[] { "", ".", @"..\outside", Project + @"\..\project", Project + ":stream", Temp + @"\missing" })
            Assert.ThrowsAny<IOException>(() => new WindowsScratch(path, ScratchScope.ProjectCache, Temp, Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => Allocate((ScratchScope)999));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Project));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("replaced")]
    [InlineData("ancestor")]
    public void ReopeningTheSameNameDoesNotConferOwnership(string change)
    {
        using var scratch = Allocate(ScratchScope.ProjectCache);
        var original = scratch.DirectoryPath;
        var parent = Path.GetDirectoryName(original)!;
        // Windows will not rename a parent with an open descendant. Move the leaf out first.
        var moved = Path.Combine(Project, "moved");
        Directory.Move(original, moved);
        if (change == "ancestor")
        {
            Directory.Move(parent, parent + "-old");
            Directory.CreateDirectory(parent);
            Directory.Move(moved, original);
        }
        if (change == "replaced") Directory.CreateDirectory(original);
        var evidence = Path.Combine(change == "missing" ? moved : original, "keep");
        File.WriteAllText(evidence, "evidence");
        Assert.Throws<IOException>(() => scratch.Remove(() => true));
        Assert.Equal("evidence", File.ReadAllText(evidence));
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("nested")]
    [InlineData("root")]
    [InlineData("hardlink")]
    public async Task RejectsExternalLinksBeforeTouchingAnyFile(string where)
    {
        var outside = _root.CreateSubdirectory("outside").FullName;
        var evidence = Path.Combine(outside, "evidence");
        File.WriteAllText(evidence, "keep");
        using var scratch = Allocate();
        var sibling = Path.Combine(scratch.DirectoryPath, "first");
        File.WriteAllText(sibling, "keep");
        if (where == "root") Directory.Move(scratch.DirectoryPath, scratch.DirectoryPath + "-old");
        var link = where switch
        {
            "cache" => Path.Combine(Project, ".cache"),
            "root" => scratch.DirectoryPath,
            _ => Path.Combine(scratch.DirectoryPath, "link")
        };
        bool hard = where == "hardlink";
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", hard ? "/H" : "/J", link, hard ? evidence : outside])
            { CreateNoWindow = true, RedirectStandardOutput = true })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        try
        {
            if (where == "cache") Assert.Throws<IOException>(() => Allocate(ScratchScope.ProjectCache));
            else Assert.Throws<IOException>(() => scratch.Remove(() => true));
            if (where != "root") Assert.True(File.Exists(sibling));
            Assert.Equal("keep", File.ReadAllText(evidence));
            Assert.Single(Directory.EnumerateFileSystemEntries(outside));
        }
        finally { if (!hard) Directory.Delete(link); }
    }

    [Fact]
    public void OpenReaderEvenWithDeleteSharingPreventsPartialCleanup()
    {
        using var scratch = Allocate();
        var first = Path.Combine(scratch.DirectoryPath, "a");
        File.WriteAllText(first, "keep");
        var last = Path.Combine(scratch.DirectoryPath, "z");
        File.WriteAllText(last, "busy");
        using var reader = File.Open(last, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.Throws<IOException>(() => scratch.Remove(() => true));
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(last));
    }

    [Fact]
    public void RejectsSharedFileMovedInWithItsOriginalPermissions()
    {
        using var scratch = Allocate();
        var shared = Path.Combine(Temp, "shared");
        File.WriteAllText(shared, "keep");
        var moved = Path.Combine(scratch.DirectoryPath, "moved");
        File.Move(shared, moved);
        Assert.Throws<IOException>(() => scratch.Remove(() => true));
        Assert.Equal("keep", File.ReadAllText(moved));
    }

    [Fact]
    public void AdditionDuringPreflightAbortsBeforeTheFirstDeletion()
    {
        using var scratch = Allocate();
        var first = Path.Combine(scratch.DirectoryPath, "first");
        var arriving = Path.Combine(scratch.DirectoryPath, "arriving");
        File.WriteAllText(first, "keep");
        var checks = 0;
        Assert.Throws<IOException>(() => scratch.Remove(() =>
        {
            if (++checks == 3) File.WriteAllText(arriving, "new");
            return true;
        }));
        Assert.Equal("new", File.ReadAllText(arriving));
        Assert.Equal("keep", File.ReadAllText(first));
    }

    [Fact]
    public void ActiveReleaseIsNotRetriedOnceTheTaskEnds()
    {
        using var task = new TaskScratch(Project, (_, scope) => Allocate(scope), () => true);
        var result = task.Call(TaskScratch.Allocate, JsonSerializer.SerializeToElement(new { scope = "temp" }), default);
        using var json = JsonDocument.Parse(result.Text);
        var path = json.RootElement.GetProperty("path").GetString()!;
        var handle = json.RootElement.GetProperty("handle").GetString();
        var file = Path.Combine(path, "active");
        using (File.Create(file))
            Assert.True(task.Call(TaskScratch.Release, JsonSerializer.SerializeToElement(new { handle }), default).Error);
        task.Complete("done", () => Project);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void RevocationDuringPreflightLeavesTheTreeIntact()
    {
        using var scratch = Allocate();
        var file = Path.Combine(scratch.DirectoryPath, "busy");
        File.WriteAllText(file, "keep");
        var checks = 0;
        Assert.Throws<IOException>(() => scratch.Remove(() => ++checks < 3));
        Assert.Equal("keep", File.ReadAllText(file));
    }

    [Fact]
    public void HandlesArePrivateSingleUseAndNeverPaths()
    {
        using var owner = new TaskScratch(Project, (project, scope) => new WindowsScratch(project, scope, Temp, Guid.NewGuid()), () => true);
        using var other = new TaskScratch(Project, (_, scope) => Allocate(scope), () => true);
        static ToolResult Release(TaskScratch task, object args) => task.Call(TaskScratch.Release, JsonSerializer.SerializeToElement(args), default);
        var allocation = owner.Call(TaskScratch.Allocate, JsonSerializer.SerializeToElement(new { scope = "project_cache" }), default);
        Assert.False(allocation.Error, allocation.Text);
        using var json = JsonDocument.Parse(allocation.Text);
        var path = json.RootElement.GetProperty("path").GetString()!;
        var handle = json.RootElement.GetProperty("handle").GetString()!;
        Assert.True(Release(other, new { handle }).Error);
        Assert.True(Release(owner, new { handle, path }).Error);
        Assert.True(Release(owner, new { handle = path }).Error);
        Assert.True(Release(owner, new { }).Error);
        Assert.True(Directory.Exists(path));
        Assert.False(Release(owner, new { handle }).Error);
        Assert.False(Directory.Exists(path));
        Assert.True(Release(owner, new { handle }).Error);
    }
}

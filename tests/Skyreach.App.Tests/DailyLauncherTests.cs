using System.Diagnostics;

namespace Skyreach.App.Tests;

/// <summary>
/// tools/launch-daily.ps1 in a scratch repository with a stand-in for refresh-daily.ps1. Skyreach itself is never started.
/// </summary>
public sealed class DailyLauncherTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("skyreach launcher ");
    private readonly string _root;
    private readonly string _head;

    private string Repo => Path.Combine(_folder.FullName, "repo");
    private string Exe => Path.Combine(_root, "app", "Skyreach.exe");
    private string Calls => Path.Combine(_folder.FullName, "calls.txt");

    public DailyLauncherTests()
    {
        _root = Path.Combine(_folder.FullName, "daily");
        var source = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(source!.FullName, "tools", "launch-daily.ps1"))) source = source.Parent;
        Directory.CreateDirectory(Path.Combine(Repo, "tools"));
        File.Copy(Path.Combine(source.FullName, "tools", "launch-daily.ps1"), Path.Combine(Repo, "tools", "launch-daily.ps1"));
        Git("init", "-q");
        Git("-c", "user.name=test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "test");
        _head = Git("rev-parse", "HEAD").Trim();
        Refresh(0);
    }

    public void Dispose()
    {
        foreach (var file in _folder.EnumerateFiles("*", SearchOption.AllDirectories)) file.Attributes = FileAttributes.Normal; // Git objects are read-only.
        _folder.Delete(true);
    }

    private static (int Code, string Output) Start(string program, params string[] arguments)
    {
        var info = new ProcessStartInfo(program) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }

    private string Git(params string[] arguments)
    {
        var (code, output) = Start("git", ["-C", Repo, .. arguments]);
        Assert.True(code == 0, output);
        return output;
    }

    /// <summary>A refresh that notes its arguments, and installs the commit when it succeeds.</summary>
    private void Refresh(int exitCode) => File.WriteAllText(Path.Combine(Repo, "tools", "refresh-daily.ps1"), $$"""
        param([string]$Ref, [string]$Root)
        [IO.File]::AppendAllText('{{Calls}}', "$Ref|$Root")
        if ({{exitCode}} -ne 0) { exit {{exitCode}} }
        [void][IO.Directory]::CreateDirectory("$Root\app")
        [IO.File]::WriteAllText("$Root\app\Skyreach.exe", 'new')
        [IO.File]::WriteAllText("$Root\app\BUILD.txt", "commit $Ref`r`n")
        """);

    private void Install(string commit)
    {
        Directory.CreateDirectory(Path.Combine(_root, "app"));
        File.WriteAllText(Exe, "old");
        File.WriteAllLines(Path.Combine(_root, "app", "BUILD.txt"), [$"commit {commit}", "ref HEAD"]);
    }

    private (int Code, string Output) Launch() => Start("powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
        Path.Combine(Repo, "tools", "launch-daily.ps1"), "-Root", _root, "-NoStart");

    [Fact]
    public void ACurrentCopyStartsWithoutARefresh()
    {
        Install(_head);
        var (code, output) = Launch();
        Assert.True(code == 0, output);
        Assert.Contains("up to date", output);
        Assert.Contains("Ready to start", output);
        Assert.False(File.Exists(Calls));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnOldOrMissingCopyIsRefreshedFirst(bool installed)
    {
        if (installed) Install(new string('a', 40));
        var (code, output) = Launch();
        Assert.True(code == 0, output);
        Assert.Contains("Ready to start", output);
        Assert.Equal($"{_head}|{_root}", File.ReadAllText(Calls));
        Assert.Equal("new", File.ReadAllText(Exe));
    }

    [Fact]
    public void AFailedRefreshStartsTheInstalledCopy()
    {
        Install(new string('a', 40));
        Refresh(1);
        var (code, output) = Launch();
        Assert.True(code == 0, output);
        Assert.Contains("The update failed", output);
        Assert.Contains("Ready to start", output);
        Assert.Equal("old", File.ReadAllText(Exe));
    }

    [Fact]
    public void AFailedFirstInstallIsReported()
    {
        Refresh(1);
        var (code, output) = Launch();
        Assert.Equal(1, code);
        Assert.DoesNotContain("Ready to start", output);
    }

    [Fact]
    public void ARunningCopyIsLeftAlone()
    {
        Install(new string('a', 40));
        using var running = File.Open(Exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        var (code, output) = Launch();
        Assert.True(code == 0, output);
        Assert.Contains("already running", output);
        Assert.DoesNotContain("Ready to start", output);
        Assert.False(File.Exists(Calls));
    }

    [Fact]
    public void ASecondClickDuringTheBuildDoesNothing()
    {
        Install(new string('a', 40));
        using var first = File.Open(Path.Combine(_root, "launch.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var (code, output) = Launch();
        Assert.True(code == 0, output);
        Assert.Contains("already being started", output);
        Assert.DoesNotContain("Ready to start", output);
        Assert.False(File.Exists(Calls));
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Skyreach.Core.Chat;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

public sealed class DailyDesktopTests
{
    [SkippableFact]
    public void WindowsHostProvidesTheInteractiveShellForAgentLaunches()
    {
        var id = WindowsDesktop.ShellProcessId();
        Skip.If(id == 0, "No interactive Windows shell.");
        using var shell = Process.GetProcessById(id);
        using var current = Process.GetCurrentProcess();
        Assert.Equal(current.SessionId, shell.SessionId);
        Assert.Equal(id, CliProcess.ShellProcessId?.Invoke());
        using var token = CliProcess.DesktopToken();
        Assert.True(CliProcess.IsDesktopToken(token));
    }
}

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
        foreach (var script in new[] { "launch-daily.ps1", "launch-daily-admin.ps1", "daily-source.ps1" })
            File.Copy(Path.Combine(source.FullName, "tools", script), Path.Combine(Repo, "tools", script));
        Refresh(0);
        File.WriteAllText(Path.Combine(Repo, ".gitignore"), "bin/\n");
        File.WriteAllText(Path.Combine(Repo, "code.cs"), "one\n");
        Git("init", "-q");
        Commit();
        _head = Git("rev-parse", "HEAD").Trim();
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

    private void Commit()
    {
        Git("add", "--all");
        Git("-c", "user.name=test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "test");
    }

    /// <summary>A refresh that notes its arguments, and installs the working tree when it succeeds.</summary>
    private void Refresh(int exitCode) => File.WriteAllText(Path.Combine(Repo, "tools", "refresh-daily.ps1"), $$"""
        param([string]$Ref, [string]$Root)
        [IO.File]::AppendAllText('{{Calls}}', "$Ref|$Root`n")
        if ({{exitCode}} -ne 0) { exit {{exitCode}} }
        [void][IO.Directory]::CreateDirectory("$Root\app")
        [IO.File]::WriteAllText("$Root\app\Skyreach.exe", 'new')
        . "$PSScriptRoot\daily-source.ps1"
        $source = New-SourceSnapshot (Split-Path $PSScriptRoot) "$Root\snapshot"
        Remove-SourceSnapshot "$Root\snapshot"
        [IO.File]::WriteAllText("$Root\app\BUILD.txt", "commit $($source.Commit)`r`ntree $($source.Tree)`r`n")
        """);

    private void Install(string commit)
    {
        Directory.CreateDirectory(Path.Combine(_root, "app"));
        File.WriteAllText(Exe, "old");
        File.WriteAllLines(Path.Combine(_root, "app", "BUILD.txt"), [$"commit {commit}", $"tree {Git("rev-parse", "HEAD^{tree}").Trim()}", "ref HEAD"]);
    }

    private (int Code, string Output) Launch(string script = "launch-daily.ps1") => Start("powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
        Path.Combine(Repo, "tools", script), "-Root", _root, "-NoStart");

    [Theory]
    [InlineData("launch-daily.ps1", "")]
    [InlineData("launch-daily-admin.ps1", "RunAs")]
    public void OnlyTheAdministratorEntryRequestsElevationForTheApp(string script, string verb)
    {
        Install(_head);
        var probe = Path.Combine(_folder.FullName, "probe.ps1");
        File.WriteAllText(probe, """
            param($launcher, $root)
            function Start-Process($FilePath, $WorkingDirectory, $Verb) {
                Write-Output "launch|$FilePath|$WorkingDirectory|$Verb|"
            }
            & $launcher -Root $root
            exit $LASTEXITCODE
            """);
        var (code, output) = Start("powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
            "-File", probe, Path.Combine(Repo, "tools", script), _root);
        Assert.True(code == 0, output);
        Assert.Equal($"launch|{Exe}|{_root}|{verb}|", Assert.Single(output.Split('\n'), line => line.StartsWith("launch|")).Trim());
        Assert.False(File.Exists(Calls));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        FileMode disposition, uint flags, IntPtr template);

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void RefreshRecoversWithDirectoryStillOpen(bool lockApp, bool lockOutput)
    {
        Install("old");
        var app = Path.GetDirectoryName(Exe)!;
        Directory.CreateDirectory(Path.Combine(app, "pets"));
        File.WriteAllText(Path.Combine(app, "pets", "old"), "old");
        // FILE_FLAG_BACKUP_SEMANTICS opens the directory itself. Omit FILE_SHARE_DELETE
        // through the first update, any rollback, and the next shortcut launch.
        using var handle = lockApp ? CreateFile(app, 0x80000000, FileShare.ReadWrite, IntPtr.Zero,
            FileMode.Open, 0x02000000, IntPtr.Zero) : null;
        if (lockApp)
        {
            Assert.False(handle!.IsInvalid);
            var error = Assert.Throws<IOException>(() => Directory.Move(app, Path.Combine(_root, "probe")));
            Assert.Equal(32, error.HResult & 0xffff);
        }
        var source = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(source!.FullName, "tools", "refresh-daily.ps1"))) source = source.Parent;
        File.Copy(Path.Combine(source.FullName, "tools", "refresh-daily.ps1"), Path.Combine(Repo, "tools", "refresh-daily.ps1"), true);
        // Run the real swap. Substitute only publish, optionally holding a file open until refresh exits.
        File.AppendAllText(Path.Combine(Repo, "tools", "daily-source.ps1"), """

            function dotnet {
                $out = $args[[array]::IndexOf($args, '-o') + 1]
                [void][IO.Directory]::CreateDirectory($out)
                foreach ($name in 'Skyreach.exe','Skyreach.dll','Skyreach.runtimeconfig.json') {
                    [IO.File]::WriteAllText("$out\$name", 'new')
                }
                [void][IO.Directory]::CreateDirectory("$out\pets")
                [IO.File]::WriteAllText("$out\pets\new", 'new')
                if (Test-Path "$Root\hold") { $script:held = [IO.File]::OpenRead("$out\Skyreach.exe") }
                $global:LASTEXITCODE = 0
            }
            """);
        var hold = Path.Combine(_root, "hold");
        if (lockOutput)
        {
            File.WriteAllText(hold, "");
            var (code, output) = Launch();
            Assert.True(code == 0, output);
            Assert.Contains("Could not move", output);
            Assert.Contains("earlier copy was put back", output);
            Assert.Contains("Starting the installed copy", output);
            Assert.Equal("old", File.ReadAllText(Exe));
            Assert.True(File.Exists(Path.Combine(app, "pets", "old")));
            Assert.False(File.Exists(Path.Combine(app, "Skyreach.dll")));
            Assert.Empty(Directory.GetDirectories(_root, "retired-*"));
            File.Delete(hold);
        }
        var recovered = Launch();
        Assert.True(recovered.Code == 0, recovered.Output);
        if (lockApp) Assert.True(recovered.Output.Contains("Keeping the open directory"), recovered.Output);
        Assert.Equal("new", File.ReadAllText(Exe));
        Assert.True(File.Exists(Path.Combine(app, "pets", "new")));
        Assert.False(File.Exists(Path.Combine(app, "pets", "old")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(_root, "previous", "Skyreach.exe")));
        Assert.True(File.Exists(Path.Combine(_root, "previous", "pets", "old")));
        Assert.Contains("up to date", Launch().Output);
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
        Assert.Equal($"|{_root}\n", File.ReadAllText(Calls)); // No -Ref: that would leave out uncommitted changes.
        Assert.Equal("new", File.ReadAllText(Exe));
    }

    // An edit that is not staged is in the next test.
    [Theory]
    [InlineData("add")]
    [InlineData("delete")]
    [InlineData("stage")]
    [InlineData("commit")]
    [InlineData("empty commit")]
    public void AChangeIsBuiltOnce(string change)
    {
        Install(_head);
        var code = Path.Combine(Repo, "code.cs");
        if (change == "add") File.WriteAllText(Path.Combine(Repo, "neu \u00e4\u4e2d.cs"), "new\n");
        else if (change == "delete") File.Delete(code);
        else if (change != "empty commit") File.WriteAllText(code, "two\n");
        if (change == "stage") Git("add", "code.cs");
        if (change.EndsWith("commit")) Commit();
        var status = Git("status", "--porcelain");
        var objects = Git("count-objects");

        var first = Launch();
        Assert.True(first.Code == 0, first.Output);
        Assert.Contains("Updating Skyreach", first.Output);
        Assert.Equal(!change.EndsWith("commit"), first.Output.Contains("with uncommitted changes"));
        var second = Launch();
        Assert.True(second.Code == 0, second.Output);
        Assert.Contains("up to date", second.Output);
        Assert.Single(File.ReadAllLines(Calls));

        Assert.Equal(status, Git("status", "--porcelain")); // What is staged stays staged, and nothing else.
        Assert.Equal(objects, Git("count-objects"));
    }

    [Fact]
    public void AnotherEditOfAnUncommittedFileIsBuiltAgain()
    {
        Install(_head);
        foreach (var text in new[] { "two\n", "six\n" })
        {
            File.WriteAllText(Path.Combine(Repo, "code.cs"), text);
            var (code, output) = Launch();
            Assert.True(code == 0, output);
        }
        Assert.Equal(2, File.ReadAllLines(Calls).Length);
    }

    [Fact]
    public void IgnoredFilesAndFileTimesDoNotCauseABuild()
    {
        Install(_head);
        Directory.CreateDirectory(Path.Combine(Repo, "bin"));
        File.WriteAllText(Path.Combine(Repo, "bin", "out.cs"), "built");
        File.SetLastWriteTimeUtc(Path.Combine(Repo, "code.cs"), DateTime.UtcNow.AddHours(1));
        var (code, output) = Launch();
        Assert.True(code == 0, output);
        Assert.Contains("up to date", output);
        Assert.Contains("Ready to start", output);
        Assert.False(File.Exists(Calls));
    }

    [Fact]
    public void ACopyWithoutATreeIsRefreshed()
    {
        Install(_head);
        File.WriteAllLines(Path.Combine(_root, "app", "BUILD.txt"), [$"commit {_head}", "ref HEAD"]);
        var (code, output) = Launch();
        Assert.True(code == 0, output);
        Assert.Contains("Updating Skyreach", output);
    }

    [Fact]
    public void AnUnreadableSourceStartsTheInstalledCopy()
    {
        Install(_head);
        File.WriteAllText(Path.Combine(Repo, ".git", "HEAD"), "broken");
        var (code, output) = Launch();
        Assert.True(code == 0, output);
        Assert.Contains("Could not read the source", output);
        Assert.Contains("Ready to start", output);
        Assert.False(File.Exists(Calls));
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
    public async Task AWindowLeftOpenAfterAFailureDoesNotBlockTheNextStart()
    {
        Refresh(1); // Nothing is installed, so there is nothing to start without -NoStart either.
        var info = new ProcessStartInfo("powershell.exe") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(Repo, "tools", "launch-daily.ps1"), "-Root", _root })
            info.ArgumentList.Add(argument);
        using var waiting = Process.Start(info)!;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            string? line;
            do line = await waiting.StandardOutput.ReadLineAsync(limit.Token);
            while (line is not null && !line.Contains("There is no installed Skyreach"));
            Assert.NotNull(line);
            await Task.Delay(1_000, limit.Token); // It now waits for Enter.
            Assert.False(waiting.HasExited);

            Refresh(0);
            var (code, output) = Launch();
            Assert.True(code == 0, output);
            Assert.Contains("Ready to start", output);
            Assert.False(waiting.HasExited);
        }
        finally
        {
            waiting.StandardInput.Close();
            if (!waiting.WaitForExit(10_000)) { waiting.Kill(true); waiting.WaitForExit(); }
        }
    }

    [Theory]
    [InlineData("launch-daily.ps1")]
    [InlineData("launch-daily-admin.ps1")]
    public void ARunningCopyIsLeftAlone(string script)
    {
        Install(new string('a', 40));
        using var running = File.Open(Exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        var (code, output) = Launch(script);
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

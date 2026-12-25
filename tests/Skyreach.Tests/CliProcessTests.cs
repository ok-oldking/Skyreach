using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Run these as administrator too: only then does the launcher have rights to take away.</summary>
public sealed class CliProcessTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("skyreach cli-");
    public void Dispose()
    {
        // A process that has just ended can hold its folder for a moment longer.
        for (var tries = 0; ; tries++, Thread.Sleep(100))
        {
            try { _folder.Delete(recursive: true); return; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && tries < 50) { }
        }
    }

    private ProcessStartInfo PowerShell(string script)
    {
        var file = Path.Combine(_folder.FullName, $"{Guid.NewGuid():N}.ps1");
        File.WriteAllText(file, script, new System.Text.UTF8Encoding(true));
        return CliProcess.Command(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), _folder.FullName,
            "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", file);
    }

    [Fact]
    public async Task PassesInputArgumentsEnvironmentFolderAndExitCode()
    {
        var info = PowerShell("""
            [Console]::InputEncoding = [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
            $line = [Console]::In.ReadLine()
            [Console]::Out.WriteLine("$line|$($args -join '#')|$env:SKYREACH_PROBE|$((Get-Location).Path)")
            [Console]::Error.WriteLine('problem')
            exit 7
            """);
        foreach (var argument in (string[])["two words", "", """a\"b\\""", @"C:\end folder\"]) info.ArgumentList.Add(argument);
        info.Environment["SKYREACH_PROBE"] = "值=1";
        using var process = CliProcess.Start(info);
        await process.StandardInput.WriteLineAsync("你好");
        process.StandardInput.Close();
        var errors = process.StandardError.ReadToEndAsync(); // Windows PowerShell does not end before someone has read them.
        var output = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal($@"你好|two words##a\""b\\#C:\end folder\|值=1|{_folder.FullName}", output.Trim());
        Assert.Equal("problem", (await errors).Trim());
        await process.WaitForExitAsync();
        Assert.Equal(7, process.ExitCode);
    }

    /// <summary>Claude Code never got its first message while the pipe had no buffer.</summary>
    [Fact]
    public async Task AMessageLeavesBeforeTheProgramReadsIt()
    {
        using var process = CliProcess.Start(PowerShell("Start-Sleep 60"));
        try { await process.StandardInput.WriteLineAsync(new string('x', 3000)).WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { process.Kill(); }
    }

    [Fact]
    public async Task WaitingForOutputCanBeCancelledAndKillEndsWhatItStarted()
    {
        using var process = CliProcess.Start(PowerShell("""
            $child = Start-Process ping -ArgumentList '-n','60','127.0.0.1' -PassThru -WindowStyle Hidden
            [Console]::Out.WriteLine($child.Id)
            Start-Sleep 60
            """));
        using var child = Process.GetProcessById(int.Parse((await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)))!));
        using var stop = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => process.StandardOutput.ReadLineAsync(stop.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        process.Kill();
        Assert.True(process.WaitForExit(5000));
        Assert.True(child.WaitForExit(5000));
    }

    /// <summary>The program between them has ended, so nothing but the job still leads to the last one.</summary>
    private const string Orphan = """
        Set-Content middle.ps1 '(Start-Process ping -ArgumentList "-n","90","127.0.0.1" -PassThru -WindowStyle Hidden).Id | Set-Content orphan.txt'
        $middle = Start-Process powershell -WindowStyle Hidden -PassThru -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', 'middle.ps1'
        $middle.WaitForExit()
        [Console]::Out.WriteLine((Get-Content orphan.txt))
        """;

    private static async Task<Process> OrphanOf(CliProcess process) =>
        Process.GetProcessById(int.Parse((await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)))!));

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // It has ended itself.
    public async Task StoppingAnAgentEndsWhatItLeftInTheBackground(bool runs)
    {
        using var process = CliProcess.Start(PowerShell(Orphan + (runs ? "\nStart-Sleep 60" : "")), keepTree: true);
        using var orphan = await OrphanOf(process);
        if (!runs) Assert.True(process.WaitForExit(10_000));
        Assert.False(orphan.HasExited);
        process.Kill();
        Assert.True(orphan.WaitForExit(5000));
        Assert.True(process.WaitForExit(5000));
    }

    /// <summary>An agent can start an app for the user, which stays open after the task.</summary>
    [Fact]
    public async Task WhatAnAgentStartedOutlivesItWhenNobodyStopsIt()
    {
        Process orphan;
        using (var process = CliProcess.Start(PowerShell(Orphan), keepTree: true))
        {
            orphan = await OrphanOf(process);
            Assert.True(process.WaitForExit(10_000));
        }
        using (orphan)
            try { Assert.False(orphan.WaitForExit(500)); }
            finally { orphan.Kill(); }
    }

    /// <summary>What really happened: Codex and Claude Code run commands in pwsh, and Windows starts the one from the Microsoft Store outside the job.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatAStoreProgramStartedEndsOnlyWithAStoppedAgent(bool stopped)
    {
        var pwsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "pwsh.exe");
        if (!File.Exists(pwsh)) return;
        Process child;
        using (var process = CliProcess.Start(PowerShell($$"""
            Set-Content store.ps1 '(Start-Process ping -ArgumentList "-n","90","127.0.0.1" -PassThru -WindowStyle Hidden).Id | Set-Content child.txt; Start-Sleep {{(stopped ? 60 : 1)}}'
            $store = Start-Process '{{pwsh}}' -WindowStyle Hidden -PassThru -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', 'store.ps1'
            while (-not (Test-Path child.txt) -or -not (Get-Content child.txt)) { Start-Sleep -Milliseconds 100 }
            [Console]::Out.WriteLine((Get-Content child.txt))
            $store.WaitForExit()
            """), keepTree: true))
        {
            child = await OrphanOf(process);
            if (stopped) process.Kill();
            Assert.True(process.WaitForExit(15_000));
        }
        using (child)
            try { Assert.Equal(stopped, child.WaitForExit(stopped ? 5000 : 500)); }
            finally { if (!child.HasExited) child.Kill(); }
    }

    /// <summary>What really happened: a loop that Git Bash had put into the background went on after its task was stopped.</summary>
    [Fact]
    public async Task StoppingAnAgentEndsABackgroundLoopOfGitBash()
    {
        var bash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe");
        if (!File.Exists(bash)) return;
        var beat = Path.Combine(_folder.FullName, "beat.txt");
        using var process = CliProcess.Start(CliProcess.Command(bash, _folder.FullName, "-c",
            "nohup bash -c 'while true; do echo x >> beat.txt; sleep 0.3; done' >/dev/null 2>&1 & disown; echo started; sleep 0.5"), keepTree: true);
        Assert.Equal("started", await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(process.WaitForExit(10_000));
        async Task<bool> Beats()
        {
            var before = new FileInfo(beat).Length;
            await Task.Delay(1500);
            return new FileInfo(beat).Length > before;
        }
        Assert.True(await Beats());
        process.Kill();
        await Task.Delay(300);
        Assert.False(await Beats());
    }

    [Fact]
    public async Task NeitherTheProgramNorWhatItStartsHasAdministratorRights()
    {
        if (OperatingSystem.IsWindows())
        {
            // On elevated runners (e.g. GitHub Actions), %TEMP% may only grant write access to Administrators.
            var security = _folder.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
                FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            _folder.SetAccessControl(security);
        }
        using var process = CliProcess.Start(PowerShell("""
            $child = Start-Process ping -ArgumentList '-n','60','127.0.0.1' -PassThru -WindowStyle Hidden
            [IO.File]::WriteAllText((Join-Path (Get-Location).Path 'made.txt'), 'ok')
            $admin = (New-Object Security.Principal.WindowsPrincipal ([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole('Administrators')
            $write = try { [IO.File]::WriteAllText("$env:windir\skyreach-probe.txt", ''); 'yes' } catch { 'no' }
            [Console]::Out.WriteLine("$($child.Id)|$admin|$write")
            Start-Sleep 60
            """));
        try
        {
            var told = (await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)))!.Split('|');
            using var own = Process.GetProcessById(process.Id);
            using var child = Process.GetProcessById(int.Parse(told[0]));
            Assert.Equal(["False", "no"], told[1..3]);
            var made = Path.Combine(_folder.FullName, "made.txt");
            Assert.True(File.Exists(made));
            if (OperatingSystem.IsWindows())
            {
                var owner = new FileInfo(made).GetAccessControl().GetOwner(typeof(NTAccount))?.Value ?? "";
                Assert.EndsWith("\\" + Environment.UserName, owner, StringComparison.OrdinalIgnoreCase);
            }
            Assert.True(CliProcess.HasNormalRights(own.Handle));
            Assert.True(CliProcess.HasNormalRights(child.Handle));
            Assert.Equal(Environment.IsPrivilegedProcess, !CliProcess.HasNormalRights(Process.GetCurrentProcess().Handle));
        }
        finally { process.Kill(); }
    }

    [Fact]
    public async Task ShortCommandsReportTheirOutputOrNothing()
    {
        Assert.Equal((3, "hi"), await CliProcess.RunAsync(PowerShell("'hi'; exit 3"), TimeSpan.FromSeconds(30), default));
        Assert.Null(await CliProcess.RunAsync(PowerShell("Start-Sleep 60"), TimeSpan.FromSeconds(2), default));
        Assert.Null(await CliProcess.RunAsync(CliProcess.Command(Path.Combine(_folder.FullName, "none.exe"), _folder.FullName), TimeSpan.FromSeconds(2), default));
    }

    [Fact]
    public async Task RunsAnNpmShim()
    {
        var shim = Path.Combine(_folder.FullName, "tool.cmd");
        File.WriteAllText(shim, "@echo %1 %~2\r\n");
        Assert.Equal((0, "one two words"), await CliProcess.RunAsync(CliProcess.Command(shim, _folder.FullName, "one", "two words"), TimeSpan.FromSeconds(30), default));
    }
}

using System.Diagnostics;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class StorePowerShellCheck : CliProcessFixture
{
    /// <summary>What really happened: Codex and Claude Code run commands in pwsh, and Windows starts the one from the Microsoft Store outside the job.</summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatAStoreProgramStartedEndsOnlyWithAStoppedAgent(bool stopped)
    {
        Skip.If(!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("SKYREACH_TEST_STORE_PWSH") != "1",
            "Requires a Windows Store PowerShell test machine and SKYREACH_TEST_STORE_PWSH=1.");
        var pwsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "pwsh.exe");
        Assert.True(File.Exists(pwsh), $"Install Store PowerShell and enable its app execution alias at {pwsh}.");
        Process child;
        using (var process = CliProcess.Start(PowerShell($$"""
            Set-Content store.ps1 '(Start-Process ping -ArgumentList "-n","90","127.0.0.1" -PassThru -WindowStyle Hidden).Id | Set-Content child.txt; Start-Sleep {{(stopped ? 60 : 1)}}'
            # Start the Store alias directly so we can distinguish a transient launch denial
            # from a failure after the child has started. Never retry a running process.
            $info = New-Object System.Diagnostics.ProcessStartInfo
            $info.FileName = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\pwsh.exe'
            $info.Arguments = '-NoProfile -ExecutionPolicy Bypass -File store.ps1'
            $info.UseShellExecute = $false
            $info.CreateNoWindow = $true
            $info.WorkingDirectory = $PWD.Path
            try { $store = [System.Diagnostics.Process]::Start($info) }
            catch [System.ComponentModel.Win32Exception] {
                if ($_.Exception.GetBaseException().NativeErrorCode -ne 5) { throw }
                Start-Sleep -Milliseconds 250
                $store = [System.Diagnostics.Process]::Start($info)
            }
            if (-not $store) { throw 'Store PowerShell did not start.' }
            do {
                $exited = $store.HasExited
                $child = Get-Content child.txt -ErrorAction SilentlyContinue
                if ($child) { break }
                if ($exited) { throw "Store PowerShell exited with code $($store.ExitCode) before reporting the child PID." }
                Start-Sleep -Milliseconds 100
            } while ($true)
            [Console]::Out.WriteLine($child)
            $store.WaitForExit()
            """), keepTree: true))
        {
            // Dispose alone leaves the helper running if the Store launch never reports a PID.
            var errors = process.StandardError.ReadToEndAsync();
            try { child = await OrphanOf(process); }
            catch (Exception error)
            {
                process.Kill();
                throw new InvalidOperationException($"Store child startup failed. {await errors.WaitAsync(TimeSpan.FromSeconds(5))}", error);
            }
            if (stopped) process.Kill();
            Assert.True(process.WaitForExit(15_000));
        }
        using (child)
            try { Assert.Equal(stopped, child.WaitForExit(stopped ? 5000 : 500)); }
            finally { if (!child.HasExited) child.Kill(); }
    }
}

using System.Diagnostics;

namespace Skyreach.App.Tests;

/// <summary>Verifies that tools/refresh-daily.ps1 is strictly manual/offline and has no automatic restart or idle-wait exit mechanism.</summary>
public sealed class DailyRefreshTests
{
    private static string RepoRoot
    {
        get
        {
            var folder = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(folder!.FullName, "tools", "refresh-daily.ps1"))) folder = folder.Parent;
            return folder.FullName;
        }
    }

    private static (int Code, string Output) RunScript(string[] extraArgs, bool inTask = false)
    {
        var info = new ProcessStartInfo("powershell.exe")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(RepoRoot, "tools", "refresh-daily.ps1") }.Concat(extraArgs))
            info.ArgumentList.Add(arg);
        info.Environment.Remove("SKYREACH_TASK");
        if (inTask) info.Environment["SKYREACH_TASK"] = "1";
        using var process = Process.Start(info)!;
        var err = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd() + err.Result;
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    [Fact]
    public void AutomaticRestartHelperAndParametersAreRemoved()
    {
        Assert.False(File.Exists(Path.Combine(RepoRoot, "tools", "daily-exit.ps1")));

        var (code1, out1) = RunScript(["-RestartIfRunning", "-Root", "not-a-full-path"]);
        Assert.NotEqual(0, code1);
        Assert.Contains("RestartIfRunning", out1);

        var (code2, out2) = RunScript(["-IdleTimeoutSeconds", "10", "-Root", "not-a-full-path"]);
        Assert.NotEqual(0, code2);
        Assert.Contains("IdleTimeoutSeconds", out2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManualRefreshValidatesRootNormallyRegardlessOfSkyreachTaskEnv(bool inTask)
    {
        var (code, output) = RunScript(["-Root", "not-a-full-path"], inTask);
        Assert.NotEqual(0, code);
        Assert.DoesNotContain("DEFERRED", output);
        Assert.Contains("full path", output);
    }
}

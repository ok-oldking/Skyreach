using System.Diagnostics;

namespace Skyreach.App.Tests;

/// <summary>An agent with a task from Skyreach would wait for itself: Skyreach is not idle before that task ends. The script never gets to a build here, because the folder is invalid.</summary>
public sealed class RefreshInATaskTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)] // A refresh by hand does not wait for Skyreach.
    public void TheRefreshIsLeftToTheNextStart(bool restarts, bool inTask, bool deferred)
    {
        var source = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(source!.FullName, "tools", "refresh-daily.ps1"))) source = source.Parent;
        var info = new ProcessStartInfo("powershell.exe") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(source.FullName, "tools", "refresh-daily.ps1"), "-Root", "not-a-full-path" })
            info.ArgumentList.Add(argument);
        if (restarts) info.ArgumentList.Add("-RestartIfRunning");
        // These tests can run in a task themselves.
        info.Environment.Remove("SKYREACH_TASK");
        if (inTask) info.Environment["SKYREACH_TASK"] = "1";
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd() + error.Result;
        process.WaitForExit();
        Assert.Equal((deferred, deferred), (process.ExitCode == 0, output.Contains("DEFERRED")));
        Assert.Equal(!deferred, output.Contains("full path"));
    }
}

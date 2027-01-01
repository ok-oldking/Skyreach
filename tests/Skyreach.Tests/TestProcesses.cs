using System.Runtime.InteropServices;

namespace Skyreach.Tests;

/// <summary>What the programs that tests start get from the test process.</summary>
internal static class TestProcesses
{
    public static void Prepare()
    {
        if (!OperatingSystem.IsWindows()) return;
        // A program that cannot start, such as one that ends while it loads, would show a window, and the test would wait until somebody closes it. Now it ends with an error code.
        SetErrorMode(GetErrorMode() | FailCriticalErrors);
        UseGitItself();
    }

    /// <summary>The Git on the path is usually a launcher that starts the real one. That takes twice as long, and some tests call Git a hundred times.</summary>
    private static void UseGitItself()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var launcher = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(folder => File.Exists(Path.Combine(folder, "git.exe")));
        if (launcher == null || !Path.GetFileName(Path.TrimEndingDirectorySeparator(launcher)).Equals("cmd", StringComparison.OrdinalIgnoreCase)) return;
        var git = new[] { "ucrt64", "mingw64", "clangarm64" }.Select(system => Path.GetFullPath(Path.Combine(launcher, "..", system, "bin"))).FirstOrDefault(folder => File.Exists(Path.Combine(folder, "git.exe")));
        if (git != null) Environment.SetEnvironmentVariable("PATH", git + Path.PathSeparator + path);
    }

    private const uint FailCriticalErrors = 1;
    [DllImport("kernel32.dll")] private static extern uint GetErrorMode();
    [DllImport("kernel32.dll")] private static extern uint SetErrorMode(uint mode);
}

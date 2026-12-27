using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Skyreach.Core.Updates;

namespace Skyreach.App.Services;

/// <summary>Starts Skyreach again, such as after an update.</summary>
public static class AppRestart
{
    /// <summary>Passed to the new instance with this process id, so it waits for this one to go away first.</summary>
    public const string WaitPidArgument = "--wait-pid";

    /// <summary>What the new instance has to be started with, so that it uses the same settings folder.</summary>
    internal static IReadOnlyList<string> Arguments(IReadOnlyList<string> current, int pid)
    {
        List<string> arguments = [WaitPidArgument, pid.ToString()];
        for (var i = 0; i < current.Count; i++)
            if (current[i] == "--dev") arguments.Add(current[i]);
            else if (current[i] == "--config-dir" && i + 1 < current.Count) arguments.AddRange([current[i], Path.GetFullPath(current[++i])]);
        return arguments;
    }

    public static void Restart()
    {
        StartNext();
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
        else Environment.Exit(0);
    }

    /// <summary>Start the instance that takes over. It waits until this one has ended.</summary>
    public static void StartNext()
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable) || !File.Exists(executable))
            executable = Path.Combine(AppContext.BaseDirectory, AppUpdateService.AppExecutableName);

        // Keep the launcher's working directory. Descendants can outlive the replaceable app folder.
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        // The single-instance mutex is still held by this process; the new one waits for it.
        foreach (var argument in Arguments(Environment.GetCommandLineArgs(), Environment.ProcessId)) start.ArgumentList.Add(argument);
        Process.Start(start);
    }

    /// <summary>Waits for the old instance to exit, so its mutex and its files are free.</summary>
    public static void WaitForExit(int pid, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.WaitForExit(timeout);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            // Already gone.
        }
    }
}

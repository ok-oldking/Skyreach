using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Skyreach.Core;

namespace Skyreach.Tests;

internal static class TestSetup
{
    // The cross-platform test project doesn't reference the Windows desktop host.
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int id);

    /// <summary>What turns on the checks that need the installed agents.</summary>
    private static readonly string[] ChecksWithAgents =
        ["SKYREACH_CLAUDE", "SKYREACH_AGY", "SKYREACH_CHECK_DSH", "SKYREACH_CHECK_DSH_RELAY", "SKYREACH_GUIDE_CHAT", "SKYREACH_PROBE",
         "SKYREACH_CODEX_APP_THREAD", "SKYREACH_CODEX_LOCAL_PROJECT", "SKYREACH_LIVE_CODEX_ACCOUNTS", "SKYREACH_TEST_ASSESSMENT"];

    /// <summary>Keep tests out of the user's real settings and log folder.</summary>
    [ModuleInitializer]
    internal static void UseTemporaryConfigFolder()
    {
        TestProcesses.Prepare();
        if (OperatingSystem.IsWindows())
            Skyreach.Core.Chat.CliProcess.ShellProcessId = () => GetWindowThreadProcessId(GetShellWindow(), out var id) != 0 ? id : 0;
        Skyreach.Core.Chat.InstalledAgents.Hidden = !ChecksWithAgents.Any(name => Environment.GetEnvironmentVariable(name) != null);
        AppPaths.ConfigDirectory = Path.Combine(Path.GetTempPath(), "skyreach-tests");
        Skyreach.Core.Chat.CodexAccounts.Profile = Path.Combine(AppPaths.ConfigDirectory, "no-codex-accounts");
        Skyreach.Core.Chat.CodexAccounts.Reload();
        Skyreach.Core.Chat.ClaudeAccounts.Profile = Path.Combine(AppPaths.ConfigDirectory, "no-claude-accounts");
        Skyreach.Core.Chat.ClaudeAccounts.Reload();
    }
}

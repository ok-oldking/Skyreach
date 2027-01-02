using System.Collections;
using System.Runtime.CompilerServices;
using Skyreach.Core;

namespace Skyreach.App.Tests;

internal static class TestSetup
{
    /// <summary>Keep tests out of the user's real settings and log folder. The checks that are turned on by hand use its speech models.</summary>
    [ModuleInitializer]
    internal static void UseTemporaryConfigFolder()
    {
        Skyreach.Tests.TestProcesses.Prepare();
        Skyreach.Core.Chat.CliProcess.ShellProcessId = Skyreach.Platform.Windows.WindowsDesktop.ShellProcessId;
        if (!Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(name => name.StartsWith("SKYREACH_TEST_", StringComparison.OrdinalIgnoreCase)))
        {
            AppPaths.ConfigDirectory = Path.Combine(Path.GetTempPath(), "skyreach-app-tests");
            Skyreach.Core.Chat.InstalledAgents.Hidden = true;
            // Switching agent tasks in a test would switch the user's sidecar.
            Skyreach.Core.Chat.Antigravity.AntigravityStore.LocalFolder = Path.Combine(AppPaths.ConfigDirectory, "no-antigravity");
            Skyreach.Core.Chat.CodexAccounts.Profile = Path.Combine(AppPaths.ConfigDirectory, "no-codex-accounts");
            Skyreach.Core.Chat.CodexAccounts.Reload();
            Skyreach.Core.Chat.ClaudeAccounts.Profile = Path.Combine(AppPaths.ConfigDirectory, "no-claude-accounts");
            Skyreach.Core.Chat.ClaudeAccounts.Reload();
        }
    }
}

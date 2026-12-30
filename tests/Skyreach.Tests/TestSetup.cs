using System.Runtime.CompilerServices;
using Skyreach.Core;

namespace Skyreach.Tests;

internal static class TestSetup
{
    /// <summary>Keep tests out of the user's real settings and log folder.</summary>
    [ModuleInitializer]
    internal static void UseTemporaryConfigFolder()
    {
        AppPaths.ConfigDirectory = Path.Combine(Path.GetTempPath(), "skyreach-tests");
        Skyreach.Core.Chat.CodexAccounts.Profile = Path.Combine(AppPaths.ConfigDirectory, "no-codex-accounts");
        Skyreach.Core.Chat.CodexAccounts.Reload();
        Skyreach.Core.Chat.ClaudeAccounts.Profile = Path.Combine(AppPaths.ConfigDirectory, "no-claude-accounts");
        Skyreach.Core.Chat.ClaudeAccounts.Reload();
    }
}

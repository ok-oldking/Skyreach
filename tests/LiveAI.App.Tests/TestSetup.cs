using System.Collections;
using System.Runtime.CompilerServices;
using LiveAI.Core;

namespace LiveAI.App.Tests;

internal static class TestSetup
{
    /// <summary>Keep tests out of the user's real settings and log folder. The checks that are turned on by hand use its speech models.</summary>
    [ModuleInitializer]
    internal static void UseTemporaryConfigFolder()
    {
        if (!Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(name => name.StartsWith("LIVEAI_TEST_", StringComparison.OrdinalIgnoreCase)))
        {
            AppPaths.ConfigDirectory = Path.Combine(Path.GetTempPath(), "liveai-app-tests");
            // Switching agent tasks in a test would switch the user's sidecar.
            LiveAI.Core.Chat.Antigravity.AntigravityStore.LocalFolder = Path.Combine(AppPaths.ConfigDirectory, "no-antigravity");
        }
    }
}

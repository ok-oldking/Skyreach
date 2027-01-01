namespace Skyreach.Core.Chat;

/// <summary>The agent programs on this computer.</summary>
internal static class InstalledAgents
{
    /// <summary>
    /// Look as if no agent was installed. Tests set it: otherwise what they do depends on the user's accounts, and with a used-up limit
    /// a message of a test goes to another agent that really answers it.
    /// </summary>
    internal static bool Hidden { get; set; }
}

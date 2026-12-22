namespace LiveAI.Core.Platform;

/// <summary>Small OS services that have no cross-platform API in .NET.</summary>
public interface IDesktopIntegration
{
    /// <summary>Remember the app in front so focus can go back to it (e.g. after a click on the overlay).</summary>
    void RememberForegroundWindow(IReadOnlySet<nint> ownWindows);
    void RestoreForegroundWindow();
    /// <summary>The app remembered by <see cref="RememberForegroundWindow"/> (0 if none).</summary>
    nint RememberedWindow { get; }
    /// <summary>The window that has the keyboard focus now (0 if none).</summary>
    nint ForegroundWindow();

    /// <summary>Keep a window from taking focus when clicked, so the game keeps keyboard input.</summary>
    void SetNoActivate(nint window, bool enabled);

    /// <summary>Exclude a window from screenshots and screen sharing.</summary>
    void ExcludeFromCapture(nint window, bool enabled);

    /// <summary>Whether this process can read keys of elevated apps (games run as admin).</summary>
    bool IsElevated { get; }
    /// <summary>The foreground window if it belongs to an elevated process we cannot see keys from, else 0.</summary>
    nint ElevatedForegroundWindow();
    /// <summary>A window's title ("" if it has none).</summary>
    string WindowTitle(nint window);

    /// <summary>How long the user has not touched the mouse, keyboard or a game controller. Never which keys.</summary>
    TimeSpan IdleTime();

    /// <summary>The mouse position in screen pixels, for the pet's gaze.</summary>
    bool TryGetCursorPosition(out int x, out int y);
    void OpenUrl(string url);
    void OpenFolder(string path);
    /// <summary>Open the file's folder with the file selected.</summary>
    void RevealFile(string path);

    /// <summary>The app-server executable bundled with Codex Desktop, when installed.</summary>
    string? FindBundledCodex();
    /// <summary>Whether Codex Desktop, and not only the Codex CLI, is installed.</summary>
    bool HasCodexDesktop { get; }
    /// <summary>Whether Codex Desktop is open in a version that can take over a chat in the background.</summary>
    bool CodexDesktopTakesChats { get; }
    /// <summary>
    /// Ask the open Codex Desktop to run the message that waits in this chat. It shows the chat in its sidebar and does not
    /// switch to it or come to the front. False if Windows could not pass this on.
    /// </summary>
    bool WakeInCodexDesktop(string threadId);
    /// <summary>Whether Claude Desktop is open in a version that can add a Claude Code chat to its sidebar in the background.</summary>
    bool ClaudeDesktopTakesChats { get; }
    /// <summary>
    /// Ask the open Claude Desktop to add this Claude Code chat to its sidebar. It switches to the chat, but does not come to
    /// the front. It refuses a chat that is busy. False if Windows could not pass this on.
    /// </summary>
    bool ShowInClaudeDesktop(string sessionId);
    /// <summary>Whether Windows knows how to open a single chat of this app: codex, claude or antigravity.</summary>
    bool CanShowChat(string app);
    /// <summary>The user wants to see this chat, so its app comes to the front. False if Windows could not pass this on.</summary>
    bool ShowChat(string app, string chat);

    bool StartWithSystem { get; set; }

    /// <summary>
    /// End a helper process (the audio.cpp server) together with LiveAI, also when LiveAI
    /// crashes or is killed, so it does not keep holding GPU memory.
    /// </summary>
    void EndWithApp(System.Diagnostics.Process process);
}

namespace Skyreach.Core.Platform;

/// <summary>One part of a shaped window, in window-relative pixels. Right and bottom are exclusive.</summary>
public readonly record struct WindowRegionPart(int Left, int Top, int Right, int Bottom, int Radius = 0);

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

    /// <summary>Show a window above all others, also when it is minimized or lost its place. The keyboard focus stays where it is.</summary>
    void BringToFront(nint window);
    /// <summary>A window that should be on top is not: it lost that place, or a window as large as the screen is above it.</summary>
    bool IsCovered(nint window);
    /// <summary>The desktop itself or the taskbar, which is in front after Show desktop.</summary>
    bool IsDesktop(nint window);
    bool IsMinimized(nint window);
    /// <summary>Limit drawing and mouse input to the union of the overlay's visible and interactive parts.</summary>
    bool SetOverlayRegion(nint window, IReadOnlyList<WindowRegionPart> parts);
    /// <summary>Draws a window now and returns when that is done. Otherwise its picture changes a moment later than its place.</summary>
    void DrawNow(nint window);
    /// <summary>
    /// Shows a still picture (BGRA, premultiplied) above a window until it is disposed. Clicks go through it. Returns once it is on the screen, or
    /// null when that window is not there.
    /// </summary>
    IDisposable? HoldPicture(nint above, int x, int y, int width, int height, byte[] pixels);
    /// <summary>Returns once what was drawn and moved before is on the screen.</summary>
    void WaitForScreen();
    /// <summary>The user turned off the animations of Windows, for example because they make them unwell.</summary>
    bool ReducedMotion { get; }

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
    /// <summary>The user's Downloads folder, which they can have moved. It may not exist.</summary>
    string DownloadsFolder { get; }

    bool StartWithSystem { get; set; }

    /// <summary>The display adapters that are present now, with virtual ones. Can take a moment.</summary>
    IReadOnlyList<Voice.GraphicsCard> GraphicsCards();

    /// <summary>
    /// End a helper process (the audio.cpp server) together with Skyreach, also when Skyreach
    /// crashes or is killed, so it does not keep holding GPU memory.
    /// </summary>
    void EndWithApp(System.Diagnostics.Process process);
}

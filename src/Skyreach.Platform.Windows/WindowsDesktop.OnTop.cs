using System.Runtime.InteropServices;

namespace Skyreach.Platform.Windows;

/// <summary>Keeps the overlay above other windows, such as a game that fills the screen.</summary>
public sealed partial class WindowsDesktop
{
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ShowWindow(nint window, int command);

    private const nint TopMost = -1, NotTopMost = -2;
    private const uint NoSize = 1, NoMove = 2, NoActivate = 0x10, FrameChanged = 0x20, NoOwnerOrder = 0x200;
    private const int ShowNoActivate = 4;
    private const long TopMostStyle = 8;

    public void BringToFront(nint window)
    {
        if (window == 0) return;
        // Also restores a minimized window, unlike a restore without taking the focus from the game.
        if (Native.IsIconic(window)) ShowWindow(window, ShowNoActivate);
        const uint flags = NoSize | NoMove | NoActivate | NoOwnerOrder;
        // Windows can keep the topmost style and still have the window below another one. Setting it anew sorts it in again.
        SetWindowPos(window, NotTopMost, 0, 0, 0, 0, flags);
        SetWindowPos(window, TopMost, 0, 0, 0, 0, flags | FrameChanged);
    }

    public bool IsCovered(nint window) => IsCovered(window, ownCount: false);

    /// <param name="ownCount">Windows of Skyreach count as well. They may be above the overlay, such as a picture that the user opened.</param>
    internal static bool IsCovered(nint window, bool ownCount)
    {
        if (window == 0 || !Native.IsWindowVisible(window) || Native.IsIconic(window) || !Native.GetWindowRect(window, out var own)) return false;
        if (!IsTopMost(window)) return true;
        var covered = false;
        // From the top down to the window itself.
        Native.EnumWindows((other, _) =>
        {
            if (other == window) return false;
            if (!Native.IsWindowVisible(other) || Native.IsIconic(other)) return true;
            Native.GetWindowThreadProcessId(other, out var process);
            if (process == Environment.ProcessId && !ownCount) return true;
            if (!Native.GetWindowRect(other, out var rect) || rect.Left > own.Left || rect.Top > own.Top || rect.Right < own.Right || rect.Bottom < own.Bottom) return true;
            if (Native.DwmGetWindowAttribute(other, Native.DWMWA_CLOAKED, out var cloaked, 4) == 0 && cloaked != 0) return true;
            // Small topmost windows, such as menus, may be above. A game may not.
            covered = !IsTopMost(other) || FillsScreen(other, rect);
            return !covered;
        }, 0);
        return covered;
    }

    private static bool IsTopMost(nint window) => ((long)Native.GetWindowLongPtr(window, Native.GWL_EXSTYLE) & TopMostStyle) != 0;

    private static bool FillsScreen(nint window, Native.RECT rect)
    {
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        return Native.GetMonitorInfo(Native.MonitorFromWindow(window, Native.MONITOR_DEFAULTTONEAREST), ref info)
            && rect.Left <= info.rcMonitor.Left && rect.Top <= info.rcMonitor.Top && rect.Right >= info.rcMonitor.Right && rect.Bottom >= info.rcMonitor.Bottom;
    }

    public bool IsMinimized(nint window) => Native.IsIconic(window);

    public bool IsDesktop(nint window) => Native.ClassName(window) is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
}

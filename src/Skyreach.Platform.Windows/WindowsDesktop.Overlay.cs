using System.Runtime.InteropServices;
using Skyreach.Core.Platform;

namespace Skyreach.Platform.Windows;

public sealed partial class WindowsDesktop
{
    // HTTRANSPARENT only searches windows on the same thread. Exclude the gaps from
    // the HWND itself so Windows can target a window belonging to another process.
    public bool SetOverlayRegion(nint window, IReadOnlyList<WindowRegionPart> parts)
    {
        if (window == 0 || parts.Count == 0) return false;
        var region = CreateRectRgn(0, 0, 0, 0);
        if (region == 0) return false;
        try
        {
            const int RgnOr = 2;
            foreach (var part in parts)
            {
                var piece = part.Radius > 0
                    ? CreateRoundRectRgn(part.Left, part.Top, part.Right, part.Bottom, 2 * part.Radius, 2 * part.Radius)
                    : CreateRectRgn(part.Left, part.Top, part.Right, part.Bottom);
                if (piece == 0) return false;
                var result = CombineRgn(region, region, piece, RgnOr);
                Native.DeleteObject(piece);
                if (result == 0) return false;
            }
            if (SetWindowRgn(window, region, true) == 0) return false;
            region = 0; // Windows owns the region after a successful call.
            return true;
        }
        finally
        {
            if (region != 0) Native.DeleteObject(region);
        }
    }

    [LibraryImport("gdi32.dll")] private static partial nint CreateRectRgn(int left, int top, int right, int bottom);
    [LibraryImport("gdi32.dll")] private static partial nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [LibraryImport("gdi32.dll")] private static partial int CombineRgn(nint result, nint first, nint second, int mode);
    [LibraryImport("user32.dll")] private static partial int SetWindowRgn(nint window, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);
}

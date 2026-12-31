using System.Runtime.InteropServices;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using SkiaSharp;

namespace Skyreach.Platform.Windows;

/// <summary>GDI capture of displays and windows, encoded for upload.</summary>
public sealed class WindowsScreenCapture : IScreenCapture, IWindowCapture
{
    private const int MaxEdge = 1920;
    private static readonly HashSet<string> ShellClasses = ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"];

    public IReadOnlyList<CaptureSource> ListSources(IReadOnlySet<nint> excluded)
    {
        var sources = new List<CaptureSource>();
        var displays = Displays();
        for (var i = 0; i < displays.Count; i++)
        {
            var (handle, rect) = displays[i];
            var title = displays.Count == 1 ? "Whole screen" : $"Screen {i + 1}";
            sources.Add(new CaptureSource($"display:{i + 1}", CaptureKind.Display, title, handle, $"{rect.Width}×{rect.Height}"));
        }
        var windows = new List<(CaptureSource Source, int Area)>();
        var paths = new Dictionary<uint, string>();
        Native.EnumWindows((hwnd, _) =>
        {
            var source = Describe(hwnd, excluded, paths, out var area);
            if (source is not null) windows.Add((source, area));
            return true;
        }, 0);
        sources.AddRange(windows.OrderByDescending(w => w.Area).Select(w => w.Source));
        return sources;
    }

    public CaptureSource? ForegroundSource(IReadOnlySet<nint> excluded) =>
        Describe(Native.GetForegroundWindow(), excluded, new Dictionary<uint, string>(), out _);

    private static CaptureSource? Describe(nint hwnd, IReadOnlySet<nint> excluded, Dictionary<uint, string> paths, out int area)
    {
        area = 0;
        if (hwnd == 0 || excluded.Contains(hwnd) || !Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd)) return null;
        if (Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_CLOAKED, out var cloaked, 4) == 0 && cloaked != 0) return null;
        var className = Native.ClassName(hwnd);
        if (ShellClasses.Contains(className)) return null;
        var title = Native.WindowText(hwnd).Trim();
        if (title.Length == 0 || !Native.GetWindowRect(hwnd, out var rect) || rect.Width <= 0 || rect.Height <= 0) return null;
        var monitor = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (monitor == 0 || !Native.GetMonitorInfo(monitor, ref info)) return null;
        // Skip tool windows and popups: only windows covering an eighth of their screen.
        if ((long)rect.Width * rect.Height <= (long)info.rcMonitor.Width * info.rcMonitor.Height / 8) return null;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return null;
        if (!paths.TryGetValue(pid, out var path)) paths[pid] = path = Native.ProcessPath(pid);
        area = rect.Width * rect.Height;
        var executable = Path.GetFileName(path);
        // The executable and class identify the window across restarts; titles often change.
        var key = $"window:{executable.ToLowerInvariant()}|{className}";
        return new CaptureSource(key, CaptureKind.Window, title, hwnd, $"{executable} · {rect.Width}×{rect.Height}") { ProcessId = pid };
    }

    private static List<(nint Handle, Native.RECT Rect)> Displays()
    {
        var displays = new List<(nint, Native.RECT)>();
        Native.EnumDisplayMonitors(0, 0, (nint monitor, nint _, ref Native.RECT rect, nint _) =>
        {
            displays.Add((monitor, rect));
            return true;
        }, 0);
        return displays;
    }

    // Measured on 5120 x 2160: at 1920 px, models misread text of up to 18 px; at 2560 px they read it. JPEG takes a third of the time of WebP to encode.
    internal const int SnapshotEdge = 2560;
    private const int SnapshotQuality = 80;

    public async Task<byte[]?[]> CaptureSnapshotsAsync(IReadOnlyList<CaptureSource> sources, bool includeCursor, IReadOnlySet<nint> hidden, CancellationToken token)
    {
        // They are hidden only for this moment, once for all pictures.
        foreach (var window in hidden) WindowsDesktop.Exclude(window, true);
        try
        {
            await Task.Delay(50, token).ConfigureAwait(false); // The compositor applies the exclusion on its next frame.
            // A full-screen window in front shows the same pixels as its screen, so both share one picture.
            var taken = new Dictionary<Native.RECT, byte[]>();
            return await Task.Run(() => sources.Select(source =>
            {
                try
                {
                    var area = ScreenArea(source);
                    if (area is { } known && taken.TryGetValue(known, out var same)) return same;
                    var picture = CaptureSnapshot(source, includeCursor);
                    if (area is { } read) taken[read] = picture;
                    return picture;
                }
                catch (Exception error)
                {
                    Log.Warning($"Automatic screenshot of a {source.Kind} failed ({error.GetType().Name}).");
                    return null;
                }
            }).ToArray(), token).ConfigureAwait(false);
        }
        finally
        {
            foreach (var window in hidden) WindowsDesktop.Exclude(window, false);
        }
    }

    /// <summary>The part of the desktop that a picture of the source is read from, or null when the window draws itself.</summary>
    private static Native.RECT? ScreenArea(CaptureSource source) =>
        source.Kind == CaptureKind.Display ? DisplayRect(source)
        : Native.GetForegroundWindow() == source.Handle && Native.GetWindowRect(source.Handle, out var rect) ? rect : null;

    /// <summary>Lossy, which is several times smaller and faster to encode.</summary>
    private static byte[] CaptureSnapshot(CaptureSource source, bool includeCursor)
    {
        using var bitmap = source.Kind switch
        {
            CaptureKind.Display => CaptureDisplay(source, includeCursor),
            _ => CaptureWindow(source, includeCursor),
        };
        return EncodeSnapshot(bitmap);
    }

    internal static byte[] EncodeSnapshot(SKBitmap bitmap)
    {
        using var scaled = Scale(bitmap, SnapshotEdge);
        using var data = scaled.Encode(SKEncodedImageFormat.Jpeg, SnapshotQuality)
            ?? throw new InvalidOperationException("The screenshot could not be encoded");
        return data.ToArray();
    }

    private static Native.RECT DisplayRect(CaptureSource source)
    {
        var displays = Displays();
        var index = int.TryParse(source.Key.AsSpan("display:".Length), out var n) ? n - 1 : 0;
        if (index < 0 || index >= displays.Count) index = 0;
        return displays[index].Rect;
    }

    private static SKBitmap CaptureDisplay(CaptureSource source, bool includeCursor)
    {
        var rect = DisplayRect(source);
        return CaptureBitmap(0, rect.Left, rect.Top, rect.Width, rect.Height, renderFull: false,
            includeCursor ? (rect.Left, rect.Top) : null);
    }

    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(nint handle, int index, System.Text.StringBuilder name, int size, out int needed);

    public bool Available(CaptureSource source)
    {
        if (source.Kind != CaptureKind.Window || source.Handle == 0 || source.ProcessId == 0 ||
            !Native.IsWindowVisible(source.Handle) || Native.IsIconic(source.Handle)) return false;
        Native.GetWindowThreadProcessId(source.Handle, out var pid);
        if (pid != source.ProcessId || !source.Key.EndsWith("|" + Native.ClassName(source.Handle), StringComparison.Ordinal)) return false;
        if (Native.DwmGetWindowAttribute(source.Handle, Native.DWMWA_CLOAKED, out var cloaked, 4) != 0 || cloaked != 0) return false;
        var desktop = OpenInputDesktop(0, false, 1);
        if (desktop == 0) return false;
        try
        {
            var name = new System.Text.StringBuilder(128);
            return GetUserObjectInformation(desktop, 2, name, 256, out _) &&
                   name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }

    public (CaptureSource? Source, string Problem) FindWindow(string window)
    {
        WindowsDesktopControl.Info found;
        try { found = WindowsDesktopControl.Find(window.Trim()); }
        catch (DesktopException error) { return (null, error.Message); }
        if (ShellClasses.Contains(found.Type) || found.Type == "#32768") return (null, "This is a part of Windows. Choose the window of an app.");
        if (Native.IsIconic(found.Handle)) return (null, "The window is minimized. It has to be restored first. It can stay behind other windows.");
        // Unlike ListSources, this takes small windows too, because the agent named this one.
        var source = new CaptureSource($"window:{found.Program.ToLowerInvariant()}|{found.Type}", CaptureKind.Window,
            found.Title.Length > 0 ? found.Title : found.Program, found.Handle, found.Program) { ProcessId = found.Process };
        return Available(source) ? (source, "") : (null, "Skyreach cannot see this window now.");
    }

    public bool MayBeOutdated(CaptureSource source) => WindowsDesktopControl.IsPaused(source.Handle);

    public WindowFrame CaptureIsolated(CaptureSource source)
    {
        if (!Available(source) || !Native.GetWindowRect(source.Handle, out var rect) ||
            (long)rect.Width * rect.Height > 34_000_000)
            throw new InvalidOperationException("Window unavailable");
        using var bitmap = CaptureBitmap(source.Handle, 0, 0, rect.Width, rect.Height, true, null, isolated: true);
        if (!Available(source)) throw new InvalidOperationException("Window changed");
        // Protected and hardware-accelerated windows can report success with an empty surface.
        // Fail closed instead of uploading a black image or reading the desktop.
        var pixels = Sample(bitmap);
        if (IsBlank(pixels))
            throw new InvalidOperationException("The window returned a blank frame");
        using var scaled = Scale(bitmap);
        using var png = scaled.Encode(SKEncodedImageFormat.Png, 100);
        return new WindowFrame(png.ToArray(), pixels);
    }

    /// <summary>The factor between a window or screen and its screenshot.</summary>
    internal static double FrameScale(int width, int height) => Math.Min(1, MaxEdge / (double)Math.Max(1, Math.Max(width, height)));

    internal static Native.RECT? ScreenRect(int number) =>
        Displays() is var displays && number >= 1 && number <= displays.Count ? displays[number - 1].Rect : null;

    /// <summary>PNG of a window, or of the screen area when <paramref name="hwnd"/> is 0. The region is in screenshot pixels.</summary>
    internal static byte[] CaptureFrame(nint hwnd, Native.RECT rect, SKRectI? region, bool isolated = false)
    {
        if (isolated && hwnd == 0) throw new InvalidOperationException("An isolated capture requires a window.");
        using var bitmap = hwnd == 0
            ? WindowsDesktop.WithoutOwnWindows(() => CaptureBitmap(0, rect.Left, rect.Top, rect.Width, rect.Height, renderFull: false, (rect.Left, rect.Top)))
            : Render(hwnd, rect, isolated);
        using var part = region is { } area ? Crop(bitmap, area, bitmap.Width / (rect.Width * FrameScale(rect.Width, rect.Height))) : null;
        // The whole picture must have the size that the coordinates refer to, also for an app that draws itself smaller.
        var scale = FrameScale(rect.Width, rect.Height);
        using var scaled = part != null ? Scale(part) : bitmap.Resize(new SKImageInfo((int)Math.Round(rect.Width * scale), (int)Math.Round(rect.Height * scale),
            SKColorType.Bgra8888, SKAlphaType.Opaque), new SKSamplingOptions(SKCubicResampler.Mitchell));
        using var png = scaled.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private static SKBitmap Render(nint hwnd, Native.RECT rect, bool isolated)
    {
        // As in CaptureWindow: games and video can only be read from the screen, when they are in front.
        if (!isolated && Native.GetForegroundWindow() == hwnd)
            return WindowsDesktop.WithoutOwnWindows(() => CaptureBitmap(0, rect.Left, rect.Top, rect.Width, rect.Height, renderFull: false, null));
        // An app that does not know about display scaling draws itself smaller than it appears.
        var dpi = WindowsInput.DpiFactor(hwnd);
        var bitmap = CaptureBitmap(hwnd, 0, 0, Math.Max(1, (int)Math.Round(rect.Width * dpi)), Math.Max(1, (int)Math.Round(rect.Height * dpi)),
            renderFull: true, null, isolated: true);
        if (!IsBlank(Sample(bitmap))) return bitmap;
        bitmap.Dispose();
        throw new InvalidOperationException("This window only shows its picture while it is in front.");
    }

    private static SKBitmap Crop(SKBitmap bitmap, SKRectI area, double scale)
    {
        var pixels = SKRectI.Intersect(new SKRectI(0, 0, bitmap.Width, bitmap.Height), new SKRectI((int)(area.Left * scale), (int)(area.Top * scale),
            (int)Math.Ceiling(area.Right * scale), (int)Math.Ceiling(area.Bottom * scale)));
        if (pixels.Width < 1 || pixels.Height < 1) throw new InvalidOperationException("The region is outside the screenshot.");
        var result = new SKBitmap(new SKImageInfo(pixels.Width, pixels.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(result);
        canvas.DrawBitmap(bitmap, -pixels.Left, -pixels.Top);
        return result;
    }

    private static byte[] Sample(SKBitmap bitmap)
    {
        using var sample = bitmap.Resize(new SKImageInfo(32, 18, SKColorType.Bgra8888, SKAlphaType.Opaque), new SKSamplingOptions(SKCubicResampler.Mitchell));
        return sample.Bytes;
    }

    private static bool IsBlank(byte[] sample) => !sample.Where((_, i) => i % 4 != 3).Any(channel => channel != 0);

    private static SKBitmap CaptureWindow(CaptureSource source, bool includeCursor)
    {
        if (!Native.IsWindow(source.Handle) || !Native.GetWindowRect(source.Handle, out var rect))
            throw new InvalidOperationException("The selected window is no longer available");
        // A window in front is read from the screen, which works for games and video;
        // a covered one is asked to draw itself.
        if (Native.GetForegroundWindow() == source.Handle)
            return CaptureBitmap(0, rect.Left, rect.Top, rect.Width, rect.Height, renderFull: false,
                includeCursor ? (rect.Left, rect.Top) : null);
        return CaptureBitmap(source.Handle, 0, 0, rect.Width, rect.Height, renderFull: true,
            includeCursor ? (rect.Left, rect.Top) : null);
    }

    private static unsafe SKBitmap CaptureBitmap(nint hwnd, int left, int top, int width, int height, bool renderFull, (int X, int Y)? cursorOrigin, bool isolated = false)
    {
        if (width <= 0 || height <= 0) throw new InvalidOperationException($"Invalid capture size: {width}×{height}");
        var sourceDc = hwnd != 0 ? Native.GetWindowDC(hwnd) : Native.GetDC(0);
        if (sourceDc == 0) throw new InvalidOperationException("Could not read the screen");
        var memoryDc = Native.CreateCompatibleDC(sourceDc);
        var hBitmap = Native.CreateCompatibleBitmap(sourceDc, width, height);
        var previous = Native.SelectObject(memoryDc, hBitmap);
        try
        {
            var captured = renderFull && Native.PrintWindow(hwnd, memoryDc, Native.PW_RENDERFULLCONTENT);
            if (!captured && !isolated) captured = Native.BitBlt(memoryDc, 0, 0, width, height, sourceDc, left, top, Native.SRCCOPY | Native.CAPTUREBLT);
            if (!captured) throw new InvalidOperationException("The screen could not be captured");
            if (cursorOrigin is { } origin) DrawCursor(memoryDc, origin.X, origin.Y);

            var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            var header = new Native.BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<Native.BITMAPINFOHEADER>(), biWidth = width, biHeight = -height,
                biPlanes = 1, biBitCount = 32, biSizeImage = width * height * 4,
            };
            var lines = Native.GetDIBits(memoryDc, hBitmap, 0, (uint)height, (void*)bitmap.GetPixels(), ref header, 0);
            if (lines != height) { bitmap.Dispose(); throw new InvalidOperationException("The captured pixels could not be read"); }
            // GDI leaves alpha at zero; mark every pixel opaque.
            var pixels = (uint*)bitmap.GetPixels();
            for (long i = 0, count = (long)width * height; i < count; i++) pixels[i] |= 0xFF000000;
            return bitmap;
        }
        finally
        {
            Native.SelectObject(memoryDc, previous);
            Native.DeleteObject(hBitmap);
            Native.DeleteDC(memoryDc);
            Native.ReleaseDC(hwnd, sourceDc);
        }
    }

    /// <summary>Composite the visible cursor at its hotspot before scaling.</summary>
    private static void DrawCursor(nint dc, int originX, int originY)
    {
        var info = new Native.CURSORINFO { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
        if (!Native.GetCursorInfo(ref info) || (info.flags & Native.CURSOR_SHOWING) == 0 || info.hCursor == 0) return;
        var cursor = Native.CopyIcon(info.hCursor);
        if (cursor == 0) return;
        try
        {
            if (!Native.GetIconInfo(cursor, out var icon)) return;
            try
            {
                Native.DrawIconEx(dc, info.ptScreenPos.X - originX - icon.xHotspot, info.ptScreenPos.Y - originY - icon.yHotspot,
                    cursor, 0, 0, 0, 0, Native.DI_NORMAL);
            }
            finally
            {
                if (icon.hbmMask != 0) Native.DeleteObject(icon.hbmMask);
                if (icon.hbmColor != 0) Native.DeleteObject(icon.hbmColor);
            }
        }
        finally { Native.DestroyCursor(cursor); }
    }

    private static SKBitmap Scale(SKBitmap bitmap, int edge = MaxEdge)
    {
        var longest = Math.Max(bitmap.Width, bitmap.Height);
        if (longest <= edge) return bitmap.Copy();
        var factor = edge / (double)longest;
        var info = new SKImageInfo((int)Math.Round(bitmap.Width * factor), (int)Math.Round(bitmap.Height * factor), SKColorType.Bgra8888, SKAlphaType.Opaque);
        return bitmap.Resize(info, new SKSamplingOptions(SKCubicResampler.Mitchell));
    }
}

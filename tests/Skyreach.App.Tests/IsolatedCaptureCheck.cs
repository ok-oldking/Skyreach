using System.Runtime.InteropServices;
using Skyreach.Core.Platform;
using Skyreach.Platform.Windows;
using SkiaSharp;

namespace Skyreach.App.Tests;

public class IsolatedCaptureCheck
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint extended, string type, string name, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint arg);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);

    [DllImport("user32.dll")] private static extern bool UpdateWindow(nint hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();

    [DllImport("user32.dll")] private static extern uint GetSysColor(int index);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint color, byte alpha, uint flags);

    [SkippableFact]
    public void IsolatedCaptureReadsOnlyTheRequestedOffscreenWindow()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_WINDOW") != "1");
        // Two overlapping, non-activating, offscreen static controls. Never call desktop capture.
        static nint Fixture(uint style) => CreateWindowEx(0x08080080, "Static", "Skyreach test",
            0x90000000 | style, -12000, -12000, 240, 160, 0, 0, 0, 0);
        var dark = Fixture(4);
        var light = Fixture(6);
        try
        {
            Assert.NotEqual(0, dark);
            Assert.NotEqual(0, light);
            Assert.True(SetLayeredWindowAttributes(dark, 0, 255, 2));
            Assert.True(SetLayeredWindowAttributes(light, 0, 255, 2));
            UpdateWindow(dark);
            UpdateWindow(light);
            DwmFlush();
            var capture = new WindowsScreenCapture();
            var window = new CaptureSource("window:fixture|Static", CaptureKind.Window, "Synthetic", dark)
                { ProcessId = (uint)Environment.ProcessId };
            using var black = SKBitmap.Decode(capture.CaptureIsolated(window).Png);
            using var white = SKBitmap.Decode(capture.CaptureIsolated(window with { Handle = light }).Png);
            // SS_BLACKRECT and SS_WHITERECT use the current system's 3D shadow and highlight colors.
            static SKColor SystemColor(int index)
            {
                var color = GetSysColor(index);
                return new SKColor((byte)color, (byte)(color >> 8), (byte)(color >> 16));
            }
            Assert.Equal(SystemColor(21), black.GetPixel(100, 100));
            Assert.Equal(SystemColor(20), white.GetPixel(100, 100));
            Assert.False(capture.Available(window with { ProcessId = 1 }));
            Assert.False(capture.Available(window with { Kind = CaptureKind.Display }));
            ShowWindow(dark, 0);
            Assert.Throws<InvalidOperationException>(() => capture.CaptureIsolated(window));
        }
        finally
        {
            DestroyWindow(light);
            DestroyWindow(dark);
        }
    }
}

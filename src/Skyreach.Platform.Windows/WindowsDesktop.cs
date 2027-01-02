using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Security.Principal;
using Skyreach.Core.Platform;
using Microsoft.Win32;

namespace Skyreach.Platform.Windows;

public sealed partial class WindowsDesktop : IDesktopIntegration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "Skyreach";
    private nint _rememberedWindow;

    public static PlatformServices CreateServices()
    {
        Core.Chat.CliProcess.ShellProcessId = ShellProcessId;
        var audio = new WindowsAudioOutput();
        return new(new WindowsHotkeyService(), new WindowsScreenCapture(), audio, new WindowsDesktop(), new WindowsMicrophone(audio),
            WindowsVoice.Installed(), new Core.Voice.CodexReadAloud(audio), Control: new WindowsDesktopControl())
        {
            PhoneRadio = () => new WindowsPhoneRadio(), PhoneBeacon = () => new WindowsPhoneBeacon(),
            PhoneVoice = (output, deliver) => new PhoneVoice(output, deliver),
            CleanBuildOutputs = WindowsBuildOutputs.CleanAsync,
            InspectBuild = BuildOutputHandles.Inspect,
            OwnsMcpListener = McpListener.Owned
        };
    }

    internal static int ShellProcessId()
    {
        var shell = Native.GetShellWindow();
        return shell != 0 && Native.GetWindowThreadProcessId(shell, out var id) != 0 ? (int)id : 0;
    }

    public void RememberForegroundWindow(IReadOnlySet<nint> ownWindows)
    {
        var window = Native.GetForegroundWindow();
        if (window != 0 && !ownWindows.Contains(window)) _rememberedWindow = window;
    }

    public nint RememberedWindow => _rememberedWindow;

    private const uint GetClientAreaAnimation = 0x1042;
    public bool ReducedMotion => Native.SystemParametersInfo(GetClientAreaAnimation, 0, out var animates, 0) && animates == 0;

    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Time; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput info);
    [StructLayout(LayoutKind.Sequential, Size = 16)] private struct PadState { public uint Packet; }
    [DllImport("xinput1_4.dll")] private static extern uint XInputGetState(uint index, out PadState state);
    private readonly uint?[] _pads = new uint?[4];
    private long _padInput = long.MinValue;

    public TimeSpan IdleTime()
    {
        // Windows does not count controllers as input. Their packet number changes when they are used.
        for (uint i = 0; i < _pads.Length; i++)
        {
            uint? packet = null;
            try { if (XInputGetState(i, out var state) == 0) packet = state.Packet; }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { break; }
            if (packet != null && _pads[i] != null && packet != _pads[i]) _padInput = Environment.TickCount64;
            _pads[i] = packet;
        }
        var last = new LastInput { Size = 8 };
        var idle = GetLastInputInfo(ref last) ? unchecked((uint)Environment.TickCount - last.Time) : 0;
        return TimeSpan.FromMilliseconds(_padInput == long.MinValue ? idle : Math.Min(idle, Environment.TickCount64 - _padInput));
    }

    public void RestoreForegroundWindow()
    {
        if (_rememberedWindow != 0 && Native.IsWindow(_rememberedWindow)) Native.SetForegroundWindow(_rememberedWindow);
    }

    public nint ForegroundWindow() => Native.GetForegroundWindow();

    public void DrawNow(nint window)
    {
        // Without a window this would be the whole desktop. Avalonia answers a paint request with a frame of its own and waits for it.
        if (window != 0) Native.RedrawWindow(window, 0, 0, Native.RDW_INVALIDATE | Native.RDW_UPDATENOW);
    }

    // Once can end with a frame that was already on its way.
    public void WaitForScreen() { for (var i = 0; i < 2; i++) if (Native.DwmFlush() != 0) return; }

    public IDisposable? HoldPicture(nint above, int x, int y, int width, int height, byte[] pixels)
    {
        if (above == 0 || !Native.IsWindowVisible(above)) return null;
        var window = Native.CreateWindowEx(Native.WS_EX_TOPMOST | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE,
            "Static", null, Native.WS_POPUP, x, y, width, height, 0, 0, 0, 0);
        if (window == 0) return null;
        var screen = Native.GetDC(0);
        var memory = Native.CreateCompatibleDC(screen);
        var info = new Native.BITMAPINFOHEADER { biSize = Marshal.SizeOf<Native.BITMAPINFOHEADER>(), biWidth = width, biHeight = -height, biPlanes = 1, biBitCount = 32 };
        var bitmap = Native.CreateDIBSection(screen, info, 0, out var bits, 0, 0);
        var shown = false;
        if (bitmap != 0)
        {
            Marshal.Copy(pixels, 0, bits, width * height * 4);
            var before = Native.SelectObject(memory, bitmap);
            var blend = new Native.BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
            shown = Native.UpdateLayeredWindow(window, screen, new() { X = x, Y = y }, new() { X = width, Y = height }, memory, default, 0, blend, 2);
            Native.SelectObject(memory, before);
            Native.DeleteObject(bitmap);
        }
        Native.DeleteDC(memory);
        Native.ReleaseDC(0, screen);
        if (!shown) { Native.DestroyWindow(window); return null; }
        Native.ShowWindow(window, 8); // SW_SHOWNA
        WaitForScreen();
        return new HeldPicture(window);
    }

    private sealed class HeldPicture(nint window) : IDisposable
    {
        public void Dispose() => Native.DestroyWindow(window);
    }

    // Captures can overlap. The window shows up again after the last one.
    private static readonly Dictionary<nint, int> Excluded = [];

    /// <summary>Keep a window out of screenshots and screen sharing, or end that.</summary>
    internal static void Exclude(nint window, bool enabled)
    {
        lock (Excluded)
        {
            var before = Excluded.GetValueOrDefault(window);
            var after = Math.Max(0, before + (enabled ? 1 : -1));
            if (after == 0) Excluded.Remove(window);
            else Excluded[window] = after;
            if ((before == 0) != (after == 0))
                Native.SetWindowDisplayAffinity(window, after > 0 ? Native.WDA_EXCLUDEFROMCAPTURE : Native.WDA_NONE);
        }
    }

    /// <summary>Copy from the screen without Skyreach's own windows in the picture.</summary>
    internal static T WithoutOwnWindows<T>(Func<T> capture)
    {
        var own = new List<nint>();
        Native.EnumWindows((window, _) =>
        {
            Native.GetWindowThreadProcessId(window, out var process);
            if (process == Environment.ProcessId && Native.IsWindowVisible(window)) own.Add(window);
            return true;
        }, 0);
        foreach (var window in own) Exclude(window, true);
        try
        {
            if (own.Count > 0) Thread.Sleep(50); // The compositor applies the exclusion on its next frame.
            return capture();
        }
        finally { foreach (var window in own) Exclude(window, false); }
    }

    public bool IsElevated { get; } = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public nint ElevatedForegroundWindow()
    {
        if (IsElevated) return 0;
        var window = Native.GetForegroundWindow();
        if (window == 0) return 0;
        Native.GetWindowThreadProcessId(window, out var pid);
        // A process we cannot even query is almost always elevated.
        return pid != 0 && Native.IsProcessElevated(pid) is null or true && pid != Environment.ProcessId ? window : 0;
    }

    public string WindowTitle(nint window) => Native.WindowText(window);

    private ChildProcessJob? _childJob;

    public void EndWithApp(Process process)
    {
        try
        {
            _childJob ??= new ChildProcessJob();
            _childJob.Add(process);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            Skyreach.Core.Diagnostics.Log.Warning($"Could not tie process {process.Id} to Skyreach's lifetime: {error.Message}");
        }
    }

    public bool TryGetCursorPosition(out int x, out int y)
    {
        var ok = Native.GetCursorPos(out var point);
        (x, y) = (point.X, point.Y);
        return ok;
    }

    /// <summary>Opens something in the user's folder. A program that started in Skyreach's folder would lock it and block updates.</summary>
    internal static ProcessStartInfo Shell(string target, string arguments = "") => new(target, arguments)
    {
        UseShellExecute = true, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
    };

    public void OpenUrl(string url) => Process.Start(Shell(url));

    public void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(Shell("explorer.exe", $"\"{path}\""));
    }

    public void RevealFile(string path) =>
        Process.Start(Shell("explorer.exe", $"/select,\"{path}\""));

    public string DownloadsFolder
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
                if (key?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") is string raw && raw.Trim().Length > 0)
                    return Environment.ExpandEnvironmentVariables(raw).Trim();
            }
            catch (Exception) { /* Fall back to the profile's Downloads. */ }
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return profile.Length == 0 ? "" : Path.Combine(profile, "Downloads");
        }
    }

    public bool StartWithSystem
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --minimized");
            else key.DeleteValue(RunValue, throwOnMissingValue: false);
        }
    }
}

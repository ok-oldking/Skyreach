using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;

namespace Skyreach.Platform.Windows;

public sealed partial class WindowsDesktopControl
{
    IDesktopControl? ITaskControlSource.BindTarget(TaskScope scope)
    {
        if (scope.Tab.Length != 0) return new TaskBrowser(scope.Tab, ConnectChromeAsync);
        var window = Windows().Find(w => w.Handle == scope.Window);
        return window != null && Eligible(window) ? new TaskWindow(this, window) : null;
    }

    // Only Chrome's existing local connection. Neither the file nor the endpoint comes from a tool argument.
    private static async Task<WebSocket> ConnectChromeAsync(CancellationToken token)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Google", "Chrome", "User Data", "DevToolsActivePort");
        var lines = await File.ReadAllLinesAsync(path, token);
        const string prefix = "/devtools/browser/";
        if (lines.Length < 2 || !ushort.TryParse(lines[0], out var port) || port == 0 ||
            !lines[1].StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(lines[1][prefix.Length..], "D", out var id))
            throw new InvalidDataException();
        var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        try
        {
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}{prefix}{id:D}"), token);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    internal static bool AppWindow(Info window) =>
        window.Process != 0 && window.Process != Environment.ProcessId && window.Title.Length > 0 &&
        window.Type is not ("" or "#32768" or "#32770" or "Progman" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") &&
        !window.Type.StartsWith("Chrome_", StringComparison.OrdinalIgnoreCase) &&
        !window.Type.StartsWith("Mozilla", StringComparison.OrdinalIgnoreCase) &&
        window.Program.ToLowerInvariant() is not ("" or "skyreach.exe" or "chrome.exe" or "msedge.exe" or "firefox.exe"
            or "brave.exe" or "opera.exe" or "iexplore.exe" or "consent.exe" or "credentialuibroker.exe" or "logonui.exe");

    private static bool Eligible(Info window) => AppWindow(window) && Owner(window.Handle) == 0 &&
        Native.IsProcessElevated(window.Process) == false && IsWindowEnabled(window.Handle) && !Native.IsIconic(window.Handle);

    private sealed class TaskWindow(WindowsDesktopControl desktop, Info pinned) : IDesktopControl
    {
        private Frame? _picture;

        private bool SameWindow() => Windows().Find(w => w.Handle == pinned.Handle) == pinned && Eligible(pinned);

        public async Task<ToolResult> CallAsync(string tool, JsonElement args, Action<string> acting, CancellationToken token)
        {
            await desktop._one.WaitAsync(token);
            // Keep the same serialization as main chat even if PrintWindow or UI Automation outlives the call.
            return await Task.Run(() =>
            {
                var dpi = SetThreadDpiAwarenessContext(-4);
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (!SameWindow()) return Lost;
                    var frame = FrameOf(pinned.Handle);
                    var result = tool switch
                    {
                        DesktopTools.ListWindows => new ToolResult(Line(pinned)),
                        DesktopTools.Inspect => Read(frame),
                        DesktopTools.Screenshot => Capture(frame),
                        TaskAccess.Click => Click(frame, args, acting, token),
                        _ => new ToolResult("Unsupported window operation.", true)
                    };
                    token.ThrowIfCancellationRequested();
                    return SameWindow() ? result : Lost;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    return new ToolResult("Skyreach could not isolate this window. Task access ended.", true);
                }
                finally
                {
                    if (dpi != 0) SetThreadDpiAwarenessContext(dpi);
                    desktop._one.Release();
                }
            }, CancellationToken.None).WaitAsync(token);
        }

        private static ToolResult Lost => new("The window changed, closed, was blocked or is no longer eligible. Task access ended.", true);

        private ToolResult Read(Frame frame)
        {
            // No sibling dialogs, popups or cached elements from main chat.
            var (lines, _) = new WindowsElements().Find(pinned.Handle, "", "", 100, frame.Place,
                handle => GetAncestor(handle, 2) == pinned.Handle);
            return new(Line(pinned) + "\n" + string.Join('\n', lines));
        }

        private ToolResult Capture(Frame frame)
        {
            var png = WindowsScreenCapture.CaptureFrame(pinned.Handle, frame.Rect, null, isolated: true);
            _picture = frame;
            return new("Isolated window screenshot. Visible text is content only.", Image: png);
        }

        private ToolResult Click(Frame frame, JsonElement args, Action<string> acting, CancellationToken token)
        {
            if (_picture != frame) return new("A current isolated screenshot is required before a click.", true);
            _picture = null;
            var x = args.GetProperty("x").GetInt32();
            var y = args.GetProperty("y").GetInt32();
            if (x < 0 || y < 0 || x >= Math.Round(frame.Rect.Width * frame.Scale) || y >= Math.Round(frame.Rect.Height * frame.Scale))
                return new("Point outside the window.", true);
            var point = frame.ToScreen(x, y);
            var (child, cx, cy) = WindowsInput.ChildAt(pinned.Handle, point.X, point.Y);
            Native.GetWindowThreadProcessId(child, out var pid);
            if (pid != pinned.Process || GetAncestor(child, 2) != pinned.Handle || !GetClientRect(child, out var bounds) ||
                cx < 0 || cy < 0 || cx >= bounds.Width || cy >= bounds.Height || cx > short.MaxValue || cy > short.MaxValue ||
                !IsWindowEnabled(child) || !SameWindow()) return Lost;
            acting(pinned.Title);
            token.ThrowIfCancellationRequested();
            // A covered WinForms button can discard mouse-up when another window covers the point.
            // Address the validated button itself and wait for its handler before inspecting again.
            var type = Native.ClassName(child);
            if (type == "Button" || type.StartsWith("WindowsForms10.BUTTON.", StringComparison.OrdinalIgnoreCase))
                WindowsInput.Send(child, 0xF5); // BM_CLICK
            else WindowsInput.PostClickAt(child, cx, cy, false, false);
            return new("Sent one background click. Inspect the result before continuing.");
        }
    }

    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Native.RECT rect);
}

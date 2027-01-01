using System.Runtime.InteropServices;

namespace Skyreach.Platform.Windows;

/// <summary>Window messages for work in the background, and real mouse and keyboard input for a window in front.</summary>
internal static class WindowsInput
{
    public const uint WM_COMMAND = 0x111, WM_CLOSE = 0x10;
    private const uint WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_CHAR = 0x102;

    public static void Post(nint window, uint message, nint wParam, nint lParam)
    {
        if (PostMessageW(window, message, wParam, lParam)) return;
        throw new DesktopException(Marshal.GetLastPInvokeError() == 5
            ? "Windows blocks this because the app runs as administrator and Skyreach does not."
            : "The window did not accept the input.");
    }

    public static nint Send(nint window, uint message, nint wParam = 0, nint lParam = 0) =>
        SendMessageTimeoutW(window, message, wParam, lParam, 2, 2000, out var result) != 0 ? result
            : throw new DesktopException("The app did not answer. It may be busy, or run as administrator while Skyreach does not.");

    public static nint Send(nint window, uint message, nint wParam, string text)
    {
        var buffer = Marshal.StringToHGlobalUni(text);
        try { return Send(window, message, wParam, buffer); }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>Message coordinates per screen pixel: below 1 for an app that does not know about display scaling.</summary>
    public static double DpiFactor(nint window)
    {
        var own = GetDpiForWindow(window);
        var monitor = Native.MonitorFromWindow(window, Native.MONITOR_DEFAULTTONEAREST);
        return own != 0 && GetDpiForMonitor(monitor, 0, out var actual, out _) == 0 && actual != 0 ? own / (double)actual : 1;
    }

    /// <summary>The innermost control at a screen point, and the point in its own coordinates.</summary>
    public static (nint Window, int X, int Y) ChildAt(nint window, int screenX, int screenY)
    {
        for (var depth = 0; depth < 32; depth++)
        {
            var point = new Native.POINT { X = screenX, Y = screenY };
            ScreenToClient(window, ref point);
            var child = ChildWindowFromPointEx(window, point, 7); // Skip invisible, disabled and transparent.
            if (child == 0 || child == window) break;
            window = child;
        }
        var client = new Native.POINT { X = screenX, Y = screenY };
        ScreenToClient(window, ref client);
        var dpi = DpiFactor(window);
        return (window, (int)Math.Round(client.X * dpi), (int)Math.Round(client.Y * dpi));
    }

    private static nint Pack(int x, int y) => (y << 16) | (x & 0xffff);

    public static void PostClick(nint window, int x, int y, bool right, bool twice)
    {
        var (target, cx, cy) = ChildAt(window, x, y);
        PostClickAt(target, cx, cy, right, twice);
    }

    internal static void PostClickAt(nint target, int cx, int cy, bool right, bool twice)
    {
        var (down, button) = right ? (0x204u, 2) : (0x201u, 1);
        var at = Pack(cx, cy);
        Post(target, 0x200, 0, at);
        Post(target, down, button, at);
        Post(target, down + 1, 0, at);
        if (!twice) return;
        Post(target, down + 2, button, at);
        Post(target, down + 1, 0, at);
    }

    public static void PostDrag(nint window, int x, int y, int x2, int y2)
    {
        var (target, cx, cy) = ChildAt(window, x, y);
        var dpi = DpiFactor(target);
        nint At(int step) => Pack(cx + (int)((x2 - x) * dpi * step / 8), cy + (int)((y2 - y) * dpi * step / 8));
        Post(target, 0x200, 0, At(0));
        Post(target, 0x201, 1, At(0));
        for (var step = 1; step <= 8; step++)
        {
            Thread.Sleep(15);
            Post(target, 0x200, 1, At(step));
        }
        Post(target, 0x202, 0, At(8));
    }

    public static void PostScroll(nint window, int x, int y, string direction, int amount)
    {
        var (target, _, _) = ChildAt(window, x, y);
        var delta = direction is "up" or "right" ? 120 : -120;
        for (var i = 0; i < amount; i++) Post(target, direction is "left" or "right" ? 0x20Eu : 0x20Au, delta << 16, Pack(x, y));
    }

    /// <summary>The control that has the keyboard focus inside a window that need not be in front.</summary>
    public static nint FocusedControl(nint window)
    {
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        var thread = Native.GetWindowThreadProcessId(window, out _);
        return GetGUIThreadInfo(thread, ref info) && info.Focus != 0 && (info.Focus == window || IsChild(window, info.Focus)) ? info.Focus : window;
    }

    public static void PostText(nint target, string text)
    {
        foreach (var c in text.ReplaceLineEndings("\n"))
        {
            if (c == '\n') PostKey(target, 0x0D);
            else Post(target, WM_CHAR, c, 1);
        }
    }

    public static void PostKey(nint target, ushort key)
    {
        var info = (int)(MapVirtualKeyW(key, 0) << 16) | (IsExtended(key) ? 1 << 24 : 0) | 1;
        Post(target, WM_KEYDOWN, key, info);
        Post(target, WM_KEYUP, key, info | unchecked((int)0xC0000000));
    }

    private static readonly Dictionary<string, ushort> Names = new()
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["alt"] = 0x12, ["shift"] = 0x10, ["win"] = 0x5B,
        ["enter"] = 0x0D, ["return"] = 0x0D, ["tab"] = 0x09, ["esc"] = 0x1B, ["escape"] = 0x1B, ["space"] = 0x20, ["backspace"] = 0x08,
        ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
        ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28, ["printscreen"] = 0x2C, ["apps"] = 0x5D, ["plus"] = 0xBB, ["minus"] = 0xBD
    };

    /// <summary>"ctrl+shift+s" as key codes, modifiers first.</summary>
    public static (ushort[] Modifiers, ushort Key) ParseKeys(string keys)
    {
        var parts = keys.Trim().ToLowerInvariant().Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new DesktopException("Give the keys to press, such as enter or ctrl+s.");
        var codes = parts.SelectMany(Code).ToArray();
        return (codes[..^1].Distinct().ToArray(), codes[^1]);

        static ushort[] Code(string name)
        {
            if (Names.TryGetValue(name, out var code)) return [code];
            if (name.Length > 1 && name[0] == 'f' && int.TryParse(name[1..], out var number) && number is >= 1 and <= 24) return [(ushort)(0x6F + number)];
            if (name.Length == 1 && VkKeyScanW(name[0]) is var scan and not -1)
            {
                List<ushort> result = [];
                if ((scan & 0x100) != 0) result.Add(0x10);
                if ((scan & 0x200) != 0) result.Add(0x11);
                if ((scan & 0x400) != 0) result.Add(0x12);
                result.Add((ushort)(scan & 0xff));
                return [.. result];
            }
            throw new DesktopException($"Unknown key: {name}");
        }
    }

    private static bool IsExtended(ushort key) => key is >= 0x21 and <= 0x28 or 0x2D or 0x2E or 0x5B or 0x5D;

    // Real input

    public static bool Focus(nint window)
    {
        if (GetAncestor(window, 2) is var root and not 0) window = root;
        if (Native.IsIconic(window)) ShowWindowAsync(window, 9);
        // Windows lets the process that sent the last input change the window in front. An empty mouse move is enough
        // most of the time. The Alt key can open a menu in the app in front, so it comes second.
        Input[][] unlocks = [[Mouse(1)], [Key(0x12, false), Key(0x12, true)]];
        foreach (var unlock in unlocks)
        {
            if (Native.GetForegroundWindow() == window) return true;
            SendAll(unlock);
            Native.SetForegroundWindow(window);
            for (var i = 0; i < 20 && Native.GetForegroundWindow() != window; i++) Thread.Sleep(15);
        }
        return Native.GetForegroundWindow() == window;
    }

    public static void Click(int x, int y, bool right, bool twice)
    {
        SetCursorPos(x, y);
        Thread.Sleep(30);
        for (var i = 0; i < (twice ? 2 : 1); i++)
        {
            SendAll(Mouse(right ? 8u : 2u));
            Thread.Sleep(30); // Games miss a click that lasts no time.
            SendAll(Mouse(right ? 0x10u : 4u));
        }
    }

    public static void Drag(int x, int y, int x2, int y2)
    {
        SetCursorPos(x, y);
        Thread.Sleep(30);
        SendAll(Mouse(2));
        try
        {
            for (var i = 1; i <= 12; i++)
            {
                Thread.Sleep(15);
                SetCursorPos(x + (x2 - x) * i / 12, y + (y2 - y) * i / 12);
                SendAll(Mouse(1));
            }
        }
        finally { SendAll(Mouse(4)); }
    }

    public static void Scroll(int x, int y, string direction, int amount)
    {
        SetCursorPos(x, y);
        Thread.Sleep(30);
        var delta = direction is "up" or "right" ? 120 : -120;
        for (var i = 0; i < amount; i++) SendAll(Mouse(direction is "left" or "right" ? 0x1000u : 0x800u, delta));
    }

    public static void Press(ushort[] modifiers, ushort key)
    {
        SendAll([.. modifiers.Select(m => Key(m, false)), Key(key, false)]);
        Thread.Sleep(30);
        SendAll([Key(key, true), .. modifiers.Reverse().Select(m => Key(m, true))]);
    }

    /// <param name="check">Runs before every character, because the user can switch windows during a long text.</param>
    public static void Type(string text, Action check)
    {
        foreach (var c in text.ReplaceLineEndings("\n"))
        {
            check();
            if (c == '\n') Press([], 0x0D);
            else SendAll(Unicode(c, false), Unicode(c, true));
        }
    }

    /// <summary>The top-level window that real mouse input at this point would reach.</summary>
    public static nint RootAt(int x, int y) => GetAncestor(WindowFromPoint(new Native.POINT { X = x, Y = y }), 2);

    private static void SendAll(params Input[] inputs)
    {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            throw new DesktopException("Windows blocked the mouse and keyboard input.");
    }

    private static Input Mouse(uint flags, int data = 0) => new() { Data = new() { Mouse = new() { Flags = flags, Data = data } } };
    private static Input Key(ushort key, bool up) => new()
    {
        Type = 1, Data = new() { Key = new() { Key = key, Scan = (ushort)MapVirtualKeyW(key, 0), Flags = (up ? 2u : 0) | (IsExtended(key) ? 1u : 0) } }
    };
    private static Input Unicode(char c, bool up) => new() { Type = 1, Data = new() { Key = new() { Scan = c, Flags = 4u | (up ? 2u : 0) } } };

    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputData Data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputData { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyInput Key; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y, Data; public uint Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyInput { public ushort Key, Scan; public uint Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo
    { public int Size; public uint Flags; public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret; public Native.RECT CaretRect; }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint window, ref Native.POINT point);
    [DllImport("user32.dll")] private static extern nint ChildWindowFromPointEx(nint parent, Native.POINT point, uint flags);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint code, uint type);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern short VkKeyScanW(char c);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Native.POINT point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(nint window, int command);
}

/// <summary>A failure whose text tells Codex what to do next.</summary>
internal sealed class DesktopException(string message) : Exception(message);

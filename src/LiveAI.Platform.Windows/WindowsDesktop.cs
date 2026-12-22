using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Security.Principal;
using LiveAI.Core.Platform;
using Microsoft.Win32;
using Windows.Management.Deployment;

namespace LiveAI.Platform.Windows;

public sealed class WindowsDesktop : IDesktopIntegration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "LiveAI";
    private nint _rememberedWindow;

    public static PlatformServices CreateServices() => new(
        new WindowsHotkeyService(), new WindowsScreenCapture(), new WindowsAudioOutput(), new WindowsDesktop(), new WindowsMicrophone(),
        WindowsVoice.Installed(), new WindowsCodexReadAloud(), Control: new WindowsDesktopControl());

    public void RememberForegroundWindow(IReadOnlySet<nint> ownWindows)
    {
        var window = Native.GetForegroundWindow();
        if (window != 0 && !ownWindows.Contains(window)) _rememberedWindow = window;
    }

    public nint RememberedWindow => _rememberedWindow;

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

    public void SetNoActivate(nint window, bool enabled)
    {
        var style = (long)Native.GetWindowLongPtr(window, Native.GWL_EXSTYLE);
        style = enabled ? style | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW : style & ~Native.WS_EX_NOACTIVATE;
        Native.SetWindowLongPtr(window, Native.GWL_EXSTYLE, (nint)style);
    }

    // Captures can overlap. The window shows up again after the last one.
    private static readonly Dictionary<nint, int> Excluded = [];

    public void ExcludeFromCapture(nint window, bool enabled) => Exclude(window, enabled);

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

    /// <summary>Copy from the screen without LiveAI's own windows in the picture.</summary>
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
            LiveAI.Core.Diagnostics.Log.Warning($"Could not tie process {process.Id} to LiveAI's lifetime: {error.Message}");
        }
    }

    public bool TryGetCursorPosition(out int x, out int y)
    {
        var ok = Native.GetCursorPos(out var point);
        (x, y) = (point.X, point.Y);
        return ok;
    }

    public void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    public void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    public void RevealFile(string path) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });

    public string? FindBundledCodex()
    {
        // Ask Windows for the current user's registration, including installs on other drives.
        const string family = "OpenAI.Codex_2p2nqsd0c76g0";
        try
        {
            foreach (var package in new PackageManager().FindPackagesForUser("", family))
            {
                if (package.IsResourcePackage || package.IsFramework) continue;
                var file = Path.Combine(package.InstalledPath, "app", "resources", "codex.exe");
                if (File.Exists(file)) return file;
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Runtime.InteropServices.COMException)
        {
            LiveAI.Core.Diagnostics.Log.Warning($"Could not locate Codex Desktop ({error.GetType().Name}). Trying PATH.");
        }
        return null;
    }

    /// <summary>Windows shows its own prompt when no app handles a link, so check first.</summary>
    internal static bool CanOpenCodexLinks() => CanOpenLinks("codex");
    private static bool CanOpenLinks(string scheme)
    {
        using var key = Registry.ClassesRoot.OpenSubKey(scheme);
        return key?.GetValue("URL Protocol") != null;
    }

    /// <summary>Antigravity has no link to a single chat.</summary>
    internal static string? ChatLink(string app, string chat) => !Guid.TryParseExact(chat, "D", out var id) || id == Guid.Empty ? null : app switch
    {
        "codex" => $"codex://threads/{id:D}",
        "claude" => $"claude://resume?session={id:D}",
        _ => null
    };

    public bool CanShowChat(string app) => ChatLink(app, Guid.NewGuid().ToString()) != null && CanOpenLinks(app);

    public bool ShowChat(string app, string chat)
    {
        if (ChatLink(app, chat) is not { } link || !CanOpenLinks(app)) return false;
        try
        {
            OpenUrl(link);
            return true;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            LiveAI.Core.Diagnostics.Log.Warning($"Windows could not open a chat ({error.GetType().Name}).");
            return false;
        }
    }

    public bool HasCodexDesktop => CanOpenCodexLinks() || FindBundledCodex() != null;

    // The first version checked with this link. An older one could come to the front instead.
    private static readonly Version WakesChats = new(26, 1215), ShowsChats = new(19, 39161);

    public bool CodexDesktopTakesChats => CanOpenCodexLinks() && Runs("ChatGPT", TakesChats);
    public bool ClaudeDesktopTakesChats => Runs("claude", ClaudeTakesChats);

    private static bool Runs(string name, Func<string?, bool> right)
    {
        var runs = false;
        foreach (var process in Process.GetProcessesByName(name))
            using (process)
                try { runs = runs || right(process.MainModule?.FileName); }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { } // It has just closed.
        return runs;
    }

    /// <summary>After an update the old version can still be running, so its own path counts, not the installed package.</summary>
    public static bool TakesChats(string? program) => IsPackage(program, "OpenAI.Codex_", WakesChats);
    /// <summary>Claude Code itself is also called claude.exe, but does not run from the package.</summary>
    public static bool ClaudeTakesChats(string? program) => IsPackage(program, "Claude_", ShowsChats);

    private static bool IsPackage(string? program, string name, Version first) =>
        program?.Split('\\').FirstOrDefault(part => part.StartsWith(name, StringComparison.OrdinalIgnoreCase)) is { } package
        && Version.TryParse(package.Split('_')[1], out var version) && version >= first;

    public bool ShowInClaudeDesktop(string sessionId)
    {
        if (!Guid.TryParseExact(sessionId, "D", out var id)) return false;
        if (WindowsCodexReadAloud.OpenLink($"claude://resume?session={id:D}")) return true;
        LiveAI.Core.Diagnostics.Log.Warning("Windows could not pass a chat on to Claude Desktop.");
        return false;
    }

    public bool WakeInCodexDesktop(string threadId)
    {
        if (!Guid.TryParseExact(threadId, "D", out var id)) return false;
        if (WindowsCodexReadAloud.OpenLink($"codex://threads/wake/{id:D}")) return true;
        LiveAI.Core.Diagnostics.Log.Warning("Windows could not pass a chat on to Codex Desktop.");
        return false;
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

using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Voice;

namespace LiveAI.Platform.Windows;

/// <summary>Read only the matching completed reply in an already open Desktop chat.</summary>
public sealed class WindowsCodexReadAloud : ICodexReadAloud
{
    private const string Play = "Read aloud";
    private const string Stop = "Stop reading aloud";
    private const string Loading = "Loading audio…";

    public string? Read(string title, string reply, Action started, CancellationToken cancel)
    {
        // MSAA returns physical pixels. A thread inheriting system DPI would get
        // different UIA bounds on a scaled display.
        var previousDpi = SetThreadDpiAwarenessContext(-4); // PER_MONITOR_AWARE_V2
        try
        {
            var window = FindWindow();
            // Chromium freezes the accessibility tree while minimized. Even a matching
            // button can be left over from a previous turn with the same answer.
            if (window == 0 || !IsWindowEnabled(window)) return "Open this chat in Codex Desktop to use Read Aloud.";
            if (Native.IsIconic(window)) return "Restore the Codex Desktop window to use Read Aloud.";
            var automation = new CUIAutomation8();
            var root = automation.ElementFromHandle(window);
            var document = automation.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId,
                UIA_ControlTypeIds.UIA_DocumentControlTypeId);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                cancel.ThrowIfCancellationRequested();
                var doc = root.FindFirst(TreeScope.TreeScope_Descendants, document);
                if (doc != null && doc.CurrentName != title) return "Open this chat in Codex Desktop to use Read Aloud.";
                if (doc != null && FindButton(automation, doc, reply) is { } button)
                {
                    var action = FindAction(window, button, cancel);
                    if (action == null || Native.IsIconic(window) || !IsWindowEnabled(window)
                        || doc.CurrentName != title || button.CurrentName != Play || action[0] != Play)
                        return "Codex could not find the Read Aloud button for this reply.";
                    cancel.ThrowIfCancellationRequested();
                    action.DoDefaultAction(0);
                    return Follow(action, started, cancel);
                }
                // Desktop can render the action row just after app-server reports completion.
                if (attempt < 3) cancel.WaitHandle.WaitOne(150);
            }
            return "Codex could not find the Read Aloud button for this reply.";
        }
        catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException
                                      or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Warning($"Codex Read Aloud unavailable ({error.GetType().Name}).");
            return "Codex Read Aloud could not play this reply.";
        }
        finally
        {
            if (previousDpi != 0) SetThreadDpiAwarenessContext(previousDpi);
        }
    }

    private static nint FindWindow()
    {
        foreach (var name in new[] { "ChatGPT", "Codex" })
        {
            nint window = 0;
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    if (window == 0 && process.MainWindowTitle is "ChatGPT" or "Codex")
                        window = process.MainWindowHandle;
                }
            }
            if (window != 0) return window;
        }
        return 0;
    }

    private static IUIAutomationElement? FindButton(IUIAutomation automation, IUIAutomationElement doc, string reply)
    {
        var cache = automation.CreateCacheRequest();
        cache.AddProperty(UIA_PropertyIds.UIA_NamePropertyId);
        cache.AddProperty(UIA_PropertyIds.UIA_AriaRolePropertyId);
        var items = doc.FindAllBuildCache(TreeScope.TreeScope_Descendants, automation.CreateTrueCondition(), cache);
        var text = new List<string>();
        var answer = false;
        IUIAutomationElement? match = null;
        for (int i = 0, count = items.Length; i < count; i++)
        {
            var element = items.GetElement(i);
            var role = element.GetCachedPropertyValue(UIA_PropertyIds.UIA_AriaRolePropertyId) as string;
            var name = element.CachedName;
            if (role == "heading" && name is ("You said:" or "ChatGPT said:" or "Codex said:"))
            {
                match = null;
                answer = name != "You said:";
                text.Clear();
            }
            else if (role == "button" && name is (Stop or Loading)) return null;
            else if (answer && role is ("description" or "listitem" or "heading")) text.Add(name);
            else if (answer && role == "button" && name == Play)
            {
                if (Compact(string.Concat(text)) == Compact(reply)) match = element;
                answer = false;
            }
        }
        return match;

        static string Compact(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
    }

    // UIA Toggle activates the window. Use the matching MSAA object for the
    // background action, checking both its physical bounds and its accessible name.
    private static IAccessible? FindAction(nint window, IUIAutomationElement button, CancellationToken cancel)
    {
        var id = button.GetRuntimeId();
        if (id.Length < 2 || !IsChild(window, id[1])) return null;
        var bounds = button.CurrentBoundingRectangle;
        var iid = typeof(IAccessible).GUID;
        if (AccessibleObjectFromWindow(id[1], 0xfffffffc, ref iid, out var root) != 0) return null;
        var queue = new Queue<IAccessible>();
        queue.Enqueue(root);
        var timer = Stopwatch.StartNew();
        while (queue.TryDequeue(out var node) && timer.ElapsedMilliseconds < 1200)
        {
            cancel.ThrowIfCancellationRequested();
            node.Location(out int x, out int y, out int width, out int height, 0);
            if (x == bounds.left && y == bounds.top && width == bounds.right - x && height == bounds.bottom - y
                && node[0] == Play) return node;
            var cx = (bounds.left + bounds.right) / 2;
            var cy = (bounds.top + bounds.bottom) / 2;
            if (width > 0 && height > 0 && (cx < x || cy < y || cx >= x + width || cy >= y + height)) continue;
            for (int i = 1, count = node.ChildCount; i <= count; i++)
            {
                if (timer.ElapsedMilliseconds >= 1200 || queue.Count > 2000) return null;
                if (node[(object)i] is IAccessible child) queue.Enqueue(child);
            }
        }
        return null;
    }

    private static string? Follow(IAccessible action, Action started, CancellationToken cancel)
    {
        var timer = Stopwatch.StartNew();
        var playing = false;
        var loading = false;
        while (timer.Elapsed < TimeSpan.FromMinutes(20))
        {
            var state = action[0];
            if (state == Stop)
            {
                if (cancel.IsCancellationRequested)
                {
                    if (action[0] == Stop) action.DoDefaultAction(0);
                    return null;
                }
                if (!playing) started();
                playing = true;
            }
            else if (playing) return null;
            else if (state == Loading) loading = true;
            else if ((state == Play && loading) || timer.ElapsedMilliseconds > 2500)
                return "Codex Read Aloud could not play this reply.";
            // Loading cannot be cancelled until the button becomes Stop.
            if (!playing && timer.Elapsed > TimeSpan.FromSeconds(30)) return "Codex Read Aloud timed out.";
            if (cancel.IsCancellationRequested) Thread.Sleep(70);
            else cancel.WaitHandle.WaitOne(playing ? 180 : 70);
        }
        return "Codex Read Aloud timed out.";
    }

    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint value);
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(nint window, uint objectId, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible accessible);

    [ComImport, Guid("618736E0-3C3D-11CF-810C-00AA00389B71"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IAccessible
    {
        [DispId(-5001)] int ChildCount { get; }
        [DispId(-5002)] object this[object child] { get; }
        [DispId(-5003)] string this[int child] { get; }
        [DispId(-5015)] void Location(out int x, out int y, out int width, out int height, object child);
        [DispId(-5018)] void DoDefaultAction(object child);
    }
}

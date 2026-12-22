using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Voice;

namespace LiveAI.Platform.Windows;

/// <summary>Locate or open the requested Codex thread and read only its matching completed reply.</summary>
public sealed class WindowsCodexReadAloud : ICodexReadAloud
{
    // A chat that is already open needs a moment to show the finished reply.
    private static readonly TimeSpan OpenChatWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SidebarWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LinkWait = TimeSpan.FromSeconds(15);
    // Give Desktop time to leave the previous chat before trusting the page it shows.
    private static readonly TimeSpan NavigationTime = TimeSpan.FromSeconds(1.5);

    public string? Read(CodexReadTarget target, Action started, CancellationToken cancel)
    {
        // MSAA returns physical pixels. Match UIA bounds at the same scale.
        var previousDpi = SetThreadDpiAwarenessContext(-4);
        try
        {
            var automation = new CUIAutomation8();
            var document = automation.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId,
                UIA_ControlTypeIds.UIA_DocumentControlTypeId);
            var timer = Stopwatch.StartNew();
            // Titles can be renamed or shared by several chats. Only the thread ID is certain.
            var selected = false;
            var linked = false;
            var foundChat = false;
            var wait = OpenChatWait;
            nint previous = 0;
            var restored = false;
            do
            {
                cancel.ThrowIfCancellationRequested();
                var windows = DesktopWindows();
                if (previous != 0) ReturnFocus(windows, ref previous);
                foreach (var window in windows)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!IsWindowEnabled(window) || Native.IsIconic(window)) continue;
                    IAccessible? action;
                    try
                    {
                        var root = automation.ElementFromHandle(window);
                        var doc = root.FindFirst(TreeScope.TreeScope_Descendants, document);
                        if (doc == null) continue;
                        var title = doc.CurrentName;
                        if (target.Title.Length > 0 && title == target.Title) foundChat = true;
                        else if (!linked || timer.Elapsed < NavigationTime) continue;
                        var button = FindButton(automation, doc, target.Reply);
                        if (button == null) continue;
                        var name = button.CurrentName;
                        action = FindAction(window, button, cancel, name);
                        if (action == null || Native.IsIconic(window) || !IsWindowEnabled(window)
                            || doc.CurrentName != title || !CodexDesktopLabels.IsPlay(button.CurrentName) || action[0] != name)
                            continue;
                    }
                    catch (COMException)
                    {
                        // The accessibility tree can be replaced while a chat loads.
                        continue;
                    }
                    cancel.ThrowIfCancellationRequested();
                    // Do not retry after invoking the button, even if monitoring fails.
                    action.DoDefaultAction(0);
                    return Follow(action, started, cancel);
                }

                if (!linked && (timer.Elapsed >= wait || (!foundChat && !selected)))
                {
                    cancel.ThrowIfCancellationRequested();
                    // A deep link sent to a minimized Desktop can take focus. Restore it
                    // without activation first so its accessibility tree can refresh.
                    previous = Native.GetForegroundWindow();
                    if (windows.Contains(previous)) previous = 0;
                    if (!restored && windows.Count == 1 && Native.IsIconic(windows[0]))
                    {
                        restored = true;
                        var minimized = windows[0];
                        ShowWindowAsync(minimized, ShowNoActivate);
                        for (var i = 0; i < 50 && Native.IsIconic(minimized); i++)
                            if (cancel.WaitHandle.WaitOne(10)) break;
                        if (!Native.IsIconic(minimized)) SendBehindOtherWindows(minimized);
                        if (previous != 0) ReturnFocus(windows, ref previous);
                        cancel.WaitHandle.WaitOne(100);
                        continue;
                    }
                    if (!foundChat && !selected && TrySelectChat(automation, windows, target, cancel))
                    {
                        selected = true;
                        wait = SidebarWait;
                        Log.Info("Selected the reply thread in the Codex sidebar for Read Aloud.");
                    }
                    else
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (!Guid.TryParseExact(target.ThreadId, "D", out var id) || id == Guid.Empty ||
                            !WindowsDesktop.CanOpenCodexLinks() ||
                            !OpenLink($"codex://threads/{id:D}"))
                            return "Could not open this chat in Codex Desktop.";
                        linked = true;
                        wait = LinkWait;
                        Log.Info("Opening the reply thread by ID in Codex Desktop for Read Aloud.");
                    }
                    timer.Restart();
                }
                // Check for a focus change while Desktop handles the URL, without
                // querying the full accessibility tree on every tick.
                for (var i = 0; i < 10 && !cancel.WaitHandle.WaitOne(20); i++)
                    if (previous != 0 && windows.Count != 0) ReturnFocus(windows, ref previous);
            } while (!linked || timer.Elapsed < wait);
            return foundChat ? "Codex could not find the Read Aloud button for this reply."
                : "Could not open this chat in Codex Desktop.";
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

    // Selecting an already listed chat avoids the focus change that a protocol URL can cause.
    // Ignore similarly named buttons in the transcript or other projects.
    private static bool TrySelectChat(IUIAutomation automation, List<nint> windows, CodexReadTarget target,
        CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(target.Project) || string.IsNullOrWhiteSpace(target.Title)) return false;
        IUIAutomationCondition Named(string role, string name) => automation.CreateAndCondition(
            automation.CreatePropertyCondition(UIA_PropertyIds.UIA_AriaRolePropertyId, role),
            automation.CreatePropertyCondition(UIA_PropertyIds.UIA_NamePropertyId, name));
        var project = CodexDesktopLabels.ProjectChats(target.Project).Select(name => Named("list", name))
            .Aggregate(automation.CreateOrCondition);
        var chat = Named("button", target.Title);
        foreach (var window in windows)
        {
            if (Native.IsIconic(window) || !IsWindowEnabled(window)) continue;
            try
            {
                var root = automation.ElementFromHandle(window);
                var lists = root.FindAll(TreeScope.TreeScope_Descendants, project);
                if (lists.Length != 1) continue;
                var buttons = lists.GetElement(0).FindAll(TreeScope.TreeScope_Descendants, chat);
                if (buttons.Length != 1) continue;
                var button = buttons.GetElement(0);
                var action = FindAction(window, button, cancel, target.Title);
                if (action == null || action[0] != target.Title || button.CurrentName != target.Title) continue;
                cancel.ThrowIfCancellationRequested();
                action.DoDefaultAction(0);
                return true;
            }
            catch (COMException) { } // A collapsed or re-rendered sidebar no longer exposes the button.
        }
        return false;
    }

    private static void ReturnFocus(List<nint> windows, ref nint previous)
    {
        // Only undo a protocol activation of Desktop, never a switch to a third application.
        var foreground = Native.GetForegroundWindow();
        if (foreground == previous || foreground == 0) return;
        if (windows.Contains(foreground) && Native.IsWindow(previous) && !Native.IsIconic(previous))
        {
            SendBehindOtherWindows(foreground);
            Native.SetForegroundWindow(previous);
        }
        previous = 0;
    }

    private static void SendBehindOtherWindows(nint window) =>
        SetWindowPos(window, 1, 0, 0, 0, 0, 0x13); // HWND_BOTTOM, NOSIZE | NOMOVE | NOACTIVATE

    private static List<nint> DesktopWindows()
    {
        var windows = new List<nint>();
        Native.EnumWindows((window, _) =>
        {
            if (!Native.IsWindowVisible(window) || Native.WindowText(window) is not ("ChatGPT" or "Codex")) return true;
            Native.GetWindowThreadProcessId(window, out var pid);
            try
            {
                using var process = Process.GetProcessById((int)pid);
                if (process.ProcessName is "ChatGPT" or "Codex") windows.Add(window);
            }
            catch (ArgumentException) { } // Closed during enumeration.
            return true;
        }, 0);
        return windows;
    }

    private static IUIAutomationElement? FindButton(IUIAutomation automation, IUIAutomationElement doc, string reply)
    {
        var cache = automation.CreateCacheRequest();
        cache.TreeScope = TreeScope.TreeScope_Subtree;
        cache.AddProperty(UIA_PropertyIds.UIA_NamePropertyId);
        cache.AddProperty(UIA_PropertyIds.UIA_AriaRolePropertyId);
        var expected = Compact(reply);
        if (expected.Length == 0) return null;
        var text = new List<string>();
        var answer = false;
        var busy = false;
        IUIAutomationElement? match = null;
        Visit(doc.BuildUpdatedCache(cache));
        return busy ? null : match;

        void Visit(IUIAutomationElement element)
        {
            var role = element.GetCachedPropertyValue(UIA_PropertyIds.UIA_AriaRolePropertyId) as string;
            var name = element.CachedName;
            if (role == "heading" && (CodexDesktopLabels.IsUserHeading(name) || CodexDesktopLabels.IsAssistantHeading(name)))
            {
                match = null;
                answer = CodexDesktopLabels.IsAssistantHeading(name);
                text.Clear();
                return;
            }
            if (role == "button")
            {
                if (CodexDesktopLabels.IsStop(name) || CodexDesktopLabels.IsLoading(name)) busy = true;
                if (answer && CodexDesktopLabels.IsPlay(name))
                {
                    if (Compact(string.Concat(text)) == expected) match = element;
                    answer = false;
                }
                return;
            }
            // Named list items and table cells already contain their children's text.
            if (!string.IsNullOrEmpty(name) && role is "description" or "listitem" or "heading" or "link"
                or "columnheader" or "rowheader" or "gridcell" or "cell")
            {
                if (answer) text.Add(name);
                return;
            }
            var children = element.GetCachedChildren();
            for (int i = 0, count = children?.Length ?? 0; i < count && !busy; i++)
                Visit(children!.GetElement(i));
        }

        static string Compact(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
    }

    // UIA Toggle activates the window. Use the matching MSAA object for the
    // background action, checking both its physical bounds and its accessible name.
    private static IAccessible? FindAction(nint window, IUIAutomationElement button, CancellationToken cancel, string name)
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
                && node[0] == name) return node;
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
            if (CodexDesktopLabels.IsStop(state))
            {
                if (cancel.IsCancellationRequested)
                {
                    if (CodexDesktopLabels.IsStop(action[0])) action.DoDefaultAction(0);
                    return null;
                }
                if (!playing) started();
                playing = true;
            }
            else if (playing) return null;
            else if (CodexDesktopLabels.IsLoading(state)) loading = true;
            else if ((CodexDesktopLabels.IsPlay(state) && loading) || timer.ElapsedMilliseconds > 2500)
                return "Codex Read Aloud could not play this reply.";
            // Loading cannot be cancelled until the button becomes Stop.
            if (!playing && timer.Elapsed > TimeSpan.FromSeconds(30)) return "Codex Read Aloud timed out.";
            if (cancel.IsCancellationRequested) Thread.Sleep(70);
            else cancel.WaitHandle.WaitOne(playing ? 180 : 70);
        }
        return "Codex Read Aloud timed out.";
    }

    private const int ShowNoActivate = 4;
    internal static bool OpenLink(string link) => ShellExecuteW(0, "open", link, null, null, ShowNoActivate) > 32;
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint ShellExecuteW(nint window, string operation, string file, string? parameters, string? directory, int show);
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

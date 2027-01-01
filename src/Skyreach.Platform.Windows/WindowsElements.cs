using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;

namespace Skyreach.Platform.Windows;

/// <summary>
/// The controls inside windows. UI Automation finds them, but its actions bring the window to the front, so an action
/// goes through window messages for classic controls and through MSAA for the rest.
/// </summary>
internal sealed class WindowsElements
{
    private const int CacheLimit = 3000;
    private const int FirstRole = 50000;
    private static readonly string[] Roles =
    [
        "button", "calendar", "checkbox", "combobox", "edit", "link", "image", "listitem", "list", "menu", "menubar", "menuitem", "progressbar",
        "radiobutton", "scrollbar", "slider", "spinner", "statusbar", "tab", "tabitem", "text", "toolbar", "tooltip", "tree", "treeitem", "custom",
        "group", "thumb", "datagrid", "dataitem", "document", "splitbutton", "window", "pane", "header", "headeritem", "table", "titlebar", "separator"
    ];
    private static readonly HashSet<string> Interactive =
        ["button", "checkbox", "combobox", "edit", "link", "listitem", "menuitem", "radiobutton", "slider", "spinner", "tabitem", "treeitem", "dataitem", "document", "splitbutton"];
    private static readonly int[] Properties =
    [
        UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_PropertyIds.UIA_NamePropertyId, UIA_PropertyIds.UIA_AutomationIdPropertyId,
        UIA_PropertyIds.UIA_BoundingRectanglePropertyId, UIA_PropertyIds.UIA_IsEnabledPropertyId, UIA_PropertyIds.UIA_IsPasswordPropertyId,
        UIA_PropertyIds.UIA_ValueValuePropertyId, UIA_PropertyIds.UIA_RangeValueValuePropertyId, UIA_PropertyIds.UIA_IsRangeValuePatternAvailablePropertyId,
        UIA_PropertyIds.UIA_ToggleToggleStatePropertyId, UIA_PropertyIds.UIA_IsTogglePatternAvailablePropertyId,
        UIA_PropertyIds.UIA_SelectionItemIsSelectedPropertyId, UIA_PropertyIds.UIA_ExpandCollapseExpandCollapseStatePropertyId,
        UIA_PropertyIds.UIA_IsExpandCollapsePatternAvailablePropertyId
    ];

    private readonly CUIAutomation8 _automation = new();
    private readonly Dictionary<string, (IUIAutomationElement Element, nint Window)> _known = [];
    private readonly Queue<string> _order = new();
    private int _next;

    public (List<string> Lines, int Total) Find(nint window, string name, string role, int limit, Func<tagRECT, string> place, Func<nint, bool>? inWindow = null)
    {
        var condition = _automation.CreatePropertyCondition(UIA_PropertyIds.UIA_IsOffscreenPropertyId, false);
        if (role.Length > 0)
        {
            var index = Array.IndexOf(Roles, role.ToLowerInvariant().Replace(" ", "").Replace("_", ""));
            if (index < 0) throw new DesktopException("Unknown role. Use one of: " + string.Join(", ", Roles));
            condition = _automation.CreateAndCondition(condition,
                _automation.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, FirstRole + index));
        }
        if (name.Length > 0)
            condition = _automation.CreateAndCondition(condition, _automation.CreatePropertyConditionEx(UIA_PropertyIds.UIA_NamePropertyId, name,
                (PropertyConditionFlags)3)); // Ignore case, match part of the name.
        var cache = _automation.CreateCacheRequest();
        foreach (var property in Properties) cache.AddProperty(property);
        if (inWindow != null)
        {
            cache.AddProperty(UIA_PropertyIds.UIA_NativeWindowHandlePropertyId);
            cache.AddProperty(UIA_PropertyIds.UIA_ProcessIdPropertyId);
            Native.GetWindowThreadProcessId(window, out var process);
            condition = _automation.CreateAndCondition(condition,
                _automation.CreatePropertyCondition(UIA_PropertyIds.UIA_ProcessIdPropertyId, (int)process));
        }

        var filtered = role.Length > 0 || name.Length > 0;
        var found = new List<IUIAutomationElement>();
        // Browsers and Electron apps build their tree only when the first request arrives.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) Thread.Sleep(350);
            found.Clear();
            var all = _automation.ElementFromHandle(window).FindAllBuildCache(TreeScope.TreeScope_Descendants, condition, cache);
            for (int i = 0, count = all?.Length ?? 0; i < count; i++)
            {
                var element = all!.GetElement(i);
                if (inWindow != null && element.CachedNativeWindowHandle is var own && own != 0 && !inWindow(own)) continue;
                if (filtered || !string.IsNullOrWhiteSpace(element.CachedName) || Interactive.Contains(Role(element.CachedControlType)))
                    found.Add(element);
            }
            if (found.Count > (filtered ? 0 : 6) || !Native.ClassName(window).StartsWith("Chrome_")) break;
        }
        var longText = found.Count <= 3;
        return (found.Take(limit).Select(e => Remember(e, window) + " " + Describe(e, cached: true, longText, place)).ToList(), found.Count);
    }

    private string Remember(IUIAutomationElement element, nint window)
    {
        var id = "e" + ++_next;
        _known[id] = (element, window);
        _order.Enqueue(id);
        while (_order.Count > CacheLimit) _known.Remove(_order.Dequeue());
        return id;
    }

    private (IUIAutomationElement Element, nint Window) Get(string id) => _known.TryGetValue(id, out var known) ? known
        : throw new DesktopException($"Unknown element {id}. Call inspect_window again and use its ids.");

    private static string Role(int type) => type - FirstRole is >= 0 and var i && i < Roles.Length ? Roles[i] : "element";

    private static string Describe(IUIAutomationElement element, bool cached, bool longText, Func<tagRECT, string> place)
    {
        object Value(int property) => cached ? element.GetCachedPropertyValue(property) : element.GetCurrentPropertyValue(property);
        bool Is(int property) => Value(property) is true;
        static string Short(string text, int limit)
        {
            text = text.ReplaceLineEndings("\\n").Trim();
            return text.Length <= limit ? text : text[..limit] + "…";
        }

        var role = Role(cached ? element.CachedControlType : element.CurrentControlType);
        var parts = new List<string> { role };
        var name = Value(UIA_PropertyIds.UIA_NamePropertyId) as string ?? "";
        var limit = longText ? 4000 : 160;
        if (!string.IsNullOrWhiteSpace(name)) parts.Add($"\"{Short(name, limit)}\"");
        else if (Value(UIA_PropertyIds.UIA_AutomationIdPropertyId) is string { Length: > 0 } id) parts.Add("id=" + Short(id, 60));
        if (Is(UIA_PropertyIds.UIA_IsPasswordPropertyId)) parts.Add("password");
        else if (Value(UIA_PropertyIds.UIA_ValueValuePropertyId) is string { Length: > 0 } value) parts.Add($"value=\"{Short(value, limit)}\"");
        else if (Is(UIA_PropertyIds.UIA_IsRangeValuePatternAvailablePropertyId)) parts.Add($"value={Value(UIA_PropertyIds.UIA_RangeValueValuePropertyId)}");
        else if (longText && role is ("document" or "edit") && element.GetCurrentPattern(UIA_PatternIds.UIA_TextPatternId) is IUIAutomationTextPattern text)
            parts.Add($"value=\"{Short(text.DocumentRange.GetText(limit) ?? "", limit)}\"");
        if (Is(UIA_PropertyIds.UIA_IsTogglePatternAvailablePropertyId))
            parts.Add(Value(UIA_PropertyIds.UIA_ToggleToggleStatePropertyId) switch { 0 => "off", 1 => "on", _ => "mixed" });
        if (Is(UIA_PropertyIds.UIA_SelectionItemIsSelectedPropertyId)) parts.Add("selected");
        if (Is(UIA_PropertyIds.UIA_IsExpandCollapsePatternAvailablePropertyId) &&
            Value(UIA_PropertyIds.UIA_ExpandCollapseExpandCollapseStatePropertyId) is int state and (0 or 1))
            parts.Add(state == 0 ? "collapsed" : "expanded");
        if (Value(UIA_PropertyIds.UIA_IsEnabledPropertyId) is false) parts.Add("disabled");
        var bounds = cached ? element.CachedBoundingRectangle : element.CurrentBoundingRectangle;
        if (bounds.right > bounds.left && bounds.bottom > bounds.top) parts.Add(place(bounds));
        return string.Join(' ', parts);
    }

    /// <summary>The element as it is now, or null when it is gone.</summary>
    public string? Now(string id, Func<tagRECT, string> place)
    {
        try { return Describe(Get(id).Element, cached: false, longText: false, place); }
        catch (COMException) { return null; }
    }

    public (int X, int Y) Center(string id)
    {
        var bounds = Get(id).Element.CurrentBoundingRectangle;
        if (bounds.right <= bounds.left || bounds.bottom <= bounds.top) throw new DesktopException($"{id} is not visible.");
        return ((bounds.left + bounds.right) / 2, (bounds.top + bounds.bottom) / 2);
    }

    public nint WindowOf(string id) => Get(id).Window;

    /// <summary>Gives an element its window's keyboard focus without bringing the window to the front.</summary>
    public nint FocusInside(string id)
    {
        var (element, window) = Get(id);
        nint own = element.CurrentNativeWindowHandle;
        if (own != 0) return own;
        if (FindAccessible(element, window) is var (node, child)) node.accSelect(1, child);
        Thread.Sleep(100);
        return WindowsInput.FocusedControl(window);
    }

    /// <param name="paused">The page cannot confirm changes: see <see cref="WindowsDesktopControl.IsPaused"/>.</param>
    public void Act(string id, string action, string? text, bool focused, bool paused)
    {
        var (element, window) = Get(id);
        if (element.CurrentIsEnabled == 0) throw new DesktopException($"{id} is disabled.");
        if (action == "set_value" && text == null) throw new DesktopException("set_value needs text.");
        if (action == "scroll_into_view")
        {
            if (element.GetCurrentPattern(UIA_PatternIds.UIA_ScrollItemPatternId) is not IUIAutomationScrollItemPattern scroll)
                throw new DesktopException($"{id} cannot be scrolled into view. Use scroll.");
            scroll.ScrollIntoView();
            return;
        }
        if (Classic(element, action, text) || Accessible(element, window, action, text, paused)) return;
        if (!focused)
            throw new DesktopException($"{id} does not support {action} in the background. Try click on it, or repeat this step with focus.");
        Automation(element, id, action, text);
    }

    // Classic Windows controls take messages. WinForms names its classes WindowsForms10.EDIT.app….

    private bool Classic(IUIAutomationElement element, string action, string? text)
    {
        nint own = element.CurrentNativeWindowHandle;
        if (own == 0) return action == "select" && text == null && SelectInListBox(element);
        var type = Native.ClassName(own).ToLowerInvariant();
        var forms = type.StartsWith("windowsforms10.");
        if (forms) type = type.Split('.')[1];
        var style = (long)Native.GetWindowLongPtr(own, -16);
        var parent = GetParent(own);
        if (type == "button" && action is ("invoke" or "toggle" or "select"))
        {
            // BM_CLICK can bring the window to the front. A push button only has to tell its parent that it was pressed.
            var push = (style & 0xF) is 0 or 1 or >= 0xC;
            if (push && !forms && parent != 0) WindowsInput.Post(parent, WindowsInput.WM_COMMAND, GetDlgCtrlID(own) & 0xffff, own);
            else WindowsInput.Post(own, 0xF5, 0, 0);
            return true;
        }
        if (type == "combobox" && text != null && action is ("set_value" or "select"))
        {
            var edit = FindWindowExW(own, 0, null, null);
            if (action == "set_value" && (style & 3) != 3 && edit != 0)
            {
                SetText(edit, text);
                return true;
            }
            var item = WindowsInput.Send(own, 0x158, -1, text); // CB_FINDSTRINGEXACT
            if (item < 0) item = WindowsInput.Send(own, 0x14C, -1, text); // CB_FINDSTRING
            if (item < 0) throw new DesktopException($"The list has no item \"{text}\".");
            WindowsInput.Send(own, 0x14E, item); // CB_SETCURSEL
            Tell(own, 1); // CBN_SELCHANGE
            return true;
        }
        if (action != "set_value" || (type != "edit" && !type.StartsWith("richedit"))) return false;
        SetText(own, text!);
        return true;
    }

    private static void SetText(nint edit, string text)
    {
        if (((long)Native.GetWindowLongPtr(edit, -16) & 0x800) != 0) throw new DesktopException("This field is read-only.");
        var lines = text.ReplaceLineEndings("\r\n");
        // Replacing the selection tells the app about the change, as typing does. WM_SETTEXT does not in a multiline field.
        WindowsInput.Send(edit, 0xB1, 0, -1); // EM_SETSEL
        WindowsInput.Send(edit, 0xC2, 1, lines); // EM_REPLACESEL
        if (Same(ReadText(edit), text)) return;
        WindowsInput.Send(edit, 0xC, 0, lines); // WM_SETTEXT
        Tell(edit, 0x300); // EN_CHANGE
        if (!Same(ReadText(edit), text)) throw new DesktopException("The field did not take the whole text. Read it before you try again.");
    }

    private static void Tell(nint control, int notification)
    {
        var parent = GetParent(control);
        if (parent != 0) WindowsInput.Send(parent, WindowsInput.WM_COMMAND, (notification << 16) | (GetDlgCtrlID(control) & 0xffff), control);
    }

    private static string ReadText(nint control)
    {
        var length = (int)WindowsInput.Send(control, 0xE); // WM_GETTEXTLENGTH
        var buffer = Marshal.AllocHGlobal((length + 2) * 2);
        try
        {
            Marshal.WriteInt16(buffer, 0);
            WindowsInput.Send(control, 0xD, length + 1, buffer); // WM_GETTEXT
            return Marshal.PtrToStringUni(buffer) ?? "";
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static bool Same(string? actual, string expected) => (actual ?? "").ReplaceLineEndings("\n") == expected.ReplaceLineEndings("\n");

    private bool SelectInListBox(IUIAutomationElement element)
    {
        if (element.CurrentControlType != UIA_ControlTypeIds.UIA_ListItemControlTypeId) return false;
        nint list = _automation.RawViewWalker.GetParentElement(element)?.CurrentNativeWindowHandle ?? 0;
        if (list == 0 || !Native.ClassName(list).Contains("listbox", StringComparison.OrdinalIgnoreCase)) return false;
        var name = element.CurrentName ?? "";
        var item = WindowsInput.Send(list, 0x1A2, -1, name); // LB_FINDSTRINGEXACT
        if (item < 0) return false;
        // The search starts after the given row and wraps around, so a unique name leads back to the same row.
        if (WindowsInput.Send(list, 0x1A2, item, name) != item)
        {
            item = 0;
            for (var before = _automation.RawViewWalker.GetPreviousSiblingElement(element); before != null;
                 before = _automation.RawViewWalker.GetPreviousSiblingElement(before))
                if (before.CurrentControlType == UIA_ControlTypeIds.UIA_ListItemControlTypeId) item++;
            if (WindowsInput.Send(list, 0x1A2, item - 1, name) != item)
                throw new DesktopException($"Several items are named \"{name}\", and the right one was not found. Use click on it.");
        }
        var multiple = ((long)Native.GetWindowLongPtr(list, -16) & 0x808) != 0;
        if (multiple) WindowsInput.Send(list, 0x185, 1, item); // LB_SETSEL
        else WindowsInput.Send(list, 0x186, item); // LB_SETCURSEL
        Tell(list, 1); // LBN_SELCHANGE
        return true;
    }

    // Everything else: browsers, Electron, WPF, WinUI, Qt.

    private static bool Accessible(IUIAutomationElement element, nint window, string action, string? text, bool paused)
    {
        if (FindAccessible(element, window) is not var (node, child)) return false;
        switch (action)
        {
            case "set_value":
                if (node.put_accValue(child, text!) < 0) return false;
                if (paused) return true;
                if (Wait(() => element.GetCurrentPropertyValue(UIA_PropertyIds.UIA_ValueValuePropertyId) is string now && Same(now, text!) ||
                               node.get_accValue(child, out var value) >= 0 && Same(value, text!))) return true;
                throw new DesktopException("The field did not take the text. Read it before you try again.");
            case "select" when text != null:
                if (paused) throw new DesktopException("This list needs a page that can be seen. Repeat this step with focus.");
                var items = Descendants(node).Where(n => n.Node.get_accRole(n.Child, out var role) >= 0 && role is (12 or 34) &&
                    n.Node.get_accName(n.Child, out var name) >= 0 && name == text).Take(2).ToList();
                if (items.Count == 0 && element.CurrentFrameworkId == "Chrome") return TypeToSelect(element, window, node, child, text);
                if (items.Count != 1)
                    throw new DesktopException($"Could not find one item \"{text}\". Expand the list, inspect the window and select the item itself.");
                return items[0].Node.accDoDefaultAction(items[0].Child) >= 0;
            case "select" or "expand" or "collapse" when paused:
                return node.accDoDefaultAction(child) >= 0;
            case "select":
                bool Selected() => element.GetCurrentPropertyValue(UIA_PropertyIds.UIA_SelectionItemIsSelectedPropertyId) is true;
                if (Selected()) return true;
                // Choosing in a page is its default action. Lists take a selection.
                if (element.CurrentFrameworkId == "Chrome" || node.accSelect(2, child) < 0 || !Wait(Selected)) node.accDoDefaultAction(child);
                return Wait(Selected);
            case "expand" or "collapse":
                int? State() => element.GetCurrentPropertyValue(UIA_PropertyIds.UIA_ExpandCollapseExpandCollapseStatePropertyId) as int?;
                var wanted = action == "expand" ? 1 : 0;
                return State() == wanted || (node.accDoDefaultAction(child) >= 0 && Wait(() => State() == wanted));
            default:
                return node.accDoDefaultAction(child) >= 0;
        }
    }

    // A closed list in a page hides its items, and opening it brings the browser to the front. Typing an item's name picks it.
    private static bool TypeToSelect(IUIAutomationElement element, nint window, IAccessible node, object child, string text)
    {
        bool Chosen() => node.get_accValue(child, out var value) >= 0 && value == text;
        if (Chosen()) return true;
        var aria = element.GetCurrentPropertyValue(UIA_PropertyIds.UIA_AriaPropertiesPropertyId) as string ?? "";
        if (new[] { "list", "both", "inline" }.Any(kind => aria.Contains("autocomplete=" + kind)))
            throw new DesktopException("This is a search box with suggestions. Use set_value, inspect the window and invoke the suggestion.");
        node.accSelect(1, child);
        // The letters go to whatever has the focus in the page, so it must be this list.
        if (!Wait(() => element.CurrentHasKeyboardFocus != 0 || node.get_accState(child, out var state) >= 0 && state is int flags && (flags & 4) != 0))
            throw new DesktopException("Could not reach this list in the background. Repeat this step with focus, or expand it and select the item.");
        Thread.Sleep(1100); // Letters typed shortly before would count as part of the name.
        WindowsInput.PostText(WindowsInput.FocusedControl(window), text);
        return Wait(Chosen) ? true : throw new DesktopException($"The list did not switch to \"{text}\". Expand it, inspect the window and select the item itself.");
    }

    private static bool Wait(Func<bool> done)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            try { if (done()) return true; }
            catch (COMException) { return true; } // The action replaced the element.
            Thread.Sleep(40);
        } while (timer.ElapsedMilliseconds < 1000);
        return false;
    }

    /// <summary>The MSAA object with the same bounds and name.</summary>
    private static (IAccessible Node, object Child)? FindAccessible(IUIAutomationElement element, nint window)
    {
        var bounds = element.CurrentBoundingRectangle;
        if (bounds.right <= bounds.left || bounds.bottom <= bounds.top) return null;
        var name = element.CurrentName ?? "";
        int cx = (bounds.left + bounds.right) / 2, cy = (bounds.top + bounds.bottom) / 2;
        var timer = Stopwatch.StartNew();
        var hosts = new[] { WindowsInput.ChildAt(window, cx, cy).Window, window }.Distinct().ToArray();
        // Follow only the containers around the element first. A fixed page header can lie outside its container.
        foreach (var narrow in new[] { true, false })
            foreach (var host in hosts)
            {
                var iid = typeof(IAccessible).GUID;
                if (AccessibleObjectFromWindow(host, 0xfffffffc, ref iid, out var root) != 0) continue;
                var queue = new Queue<IAccessible>([root]);
                for (var seen = 0; seen < 4000 && timer.ElapsedMilliseconds < 5000 && queue.TryDequeue(out var node); seen++)
                    foreach (var (item, child) in Children(node))
                    {
                        var located = item.accLocation(out var x, out var y, out var width, out var height, child) >= 0;
                        if (located && Math.Abs(x - bounds.left) <= 2 && Math.Abs(y - bounds.top) <= 2 &&
                            Math.Abs(x + width - bounds.right) <= 3 && Math.Abs(y + height - bounds.bottom) <= 3 &&
                            (name.Length == 0 || item.get_accName(child, out var own) >= 0 && own == name)) return (item, child);
                        var around = located && cx >= x && cx < x + width && cy >= y && cy < y + height;
                        if (child is 0 && (around || !located || width == 0 || !narrow)) queue.Enqueue(item);
                    }
            }
        return null;
    }

    private static IEnumerable<(IAccessible Node, object Child)> Children(IAccessible node)
    {
        if (node.get_accChildCount(out var count) < 0 || count <= 0) yield break;
        var items = new object?[Math.Min(count, 2000)];
        if (AccessibleChildren(node, 0, items.Length, items, out var got) < 0) yield break;
        foreach (var item in items.Take(got))
            if (item is int id) yield return (node, id);
            else if (item is IAccessible child) yield return (child, 0);
    }

    private static IEnumerable<(IAccessible Node, object Child)> Descendants(IAccessible root)
    {
        var queue = new Queue<IAccessible>([root]);
        for (var seen = 0; seen < 300 && queue.TryDequeue(out var node); seen++)
            foreach (var item in Children(node))
            {
                yield return item;
                if (item.Child is 0) queue.Enqueue(item.Node);
            }
    }

    /// <summary>UI Automation's own actions. They need the window in front.</summary>
    private static void Automation(IUIAutomationElement element, string id, string action, string? text)
    {
        T? Pattern<T>(int pattern) where T : class => element.GetCurrentPattern(pattern) as T;
        switch (action)
        {
            case "set_value" when Pattern<IUIAutomationValuePattern>(UIA_PatternIds.UIA_ValuePatternId) is { CurrentIsReadOnly: 0 } value:
                value.SetValue(text!);
                return;
            case "set_value" when double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var number) &&
                                  Pattern<IUIAutomationRangeValuePattern>(UIA_PatternIds.UIA_RangeValuePatternId) is { } range:
                range.SetValue(number);
                return;
            case "expand" when Pattern<IUIAutomationExpandCollapsePattern>(UIA_PatternIds.UIA_ExpandCollapsePatternId) is { } closed:
                closed.Expand();
                return;
            case "collapse" when Pattern<IUIAutomationExpandCollapsePattern>(UIA_PatternIds.UIA_ExpandCollapsePatternId) is { } open:
                open.Collapse();
                return;
            case "select" when text == null && Pattern<IUIAutomationSelectionItemPattern>(UIA_PatternIds.UIA_SelectionItemPatternId) is { } item:
                item.Select();
                return;
            case "invoke" when Pattern<IUIAutomationInvokePattern>(UIA_PatternIds.UIA_InvokePatternId) is { } invoke:
                invoke.Invoke();
                return;
            case "invoke" or "toggle" when Pattern<IUIAutomationTogglePattern>(UIA_PatternIds.UIA_TogglePatternId) is { } toggle:
                toggle.Toggle();
                return;
        }
        throw new DesktopException($"{id} does not support {action}. Click it instead.");
    }

    [DllImport("user32.dll")] private static extern nint GetParent(nint window);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowExW(nint parent, nint after, string? type, string? title);
    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(nint window, uint objectId, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IAccessible accessible);
    [DllImport("oleacc.dll")]
    private static extern int AccessibleChildren([MarshalAs(UnmanagedType.Interface)] IAccessible container, int start, int count,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.Struct, SizeParamIndex = 2)] object?[] children, out int got);

    // Declared in vtable order. A missing property returns a failure code instead of throwing.
    [ComImport, Guid("618736E0-3C3D-11CF-810C-00AA00389B71"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IAccessible
    {
        [PreserveSig] int get_accParent([MarshalAs(UnmanagedType.IDispatch)] out object? parent);
        [PreserveSig] int get_accChildCount(out int count);
        [PreserveSig] int get_accChild(object child, [MarshalAs(UnmanagedType.IDispatch)] out object? item);
        [PreserveSig] int get_accName(object child, [MarshalAs(UnmanagedType.BStr)] out string? name);
        [PreserveSig] int get_accValue(object child, [MarshalAs(UnmanagedType.BStr)] out string? value);
        [PreserveSig] int get_accDescription(object child, [MarshalAs(UnmanagedType.BStr)] out string? description);
        [PreserveSig] int get_accRole(object child, out object? role);
        [PreserveSig] int get_accState(object child, out object? state);
        [PreserveSig] int get_accHelp(object child, [MarshalAs(UnmanagedType.BStr)] out string? help);
        [PreserveSig] int get_accHelpTopic([MarshalAs(UnmanagedType.BStr)] out string? file, object child, out int topic);
        [PreserveSig] int get_accKeyboardShortcut(object child, [MarshalAs(UnmanagedType.BStr)] out string? shortcut);
        [PreserveSig] int get_accFocus(out object? child);
        [PreserveSig] int get_accSelection(out object? children);
        [PreserveSig] int get_accDefaultAction(object child, [MarshalAs(UnmanagedType.BStr)] out string? action);
        [PreserveSig] int accSelect(int flags, object child);
        [PreserveSig] int accLocation(out int left, out int top, out int width, out int height, object child);
        [PreserveSig] int accNavigate(int direction, object start, out object? end);
        [PreserveSig] int accHitTest(int left, int top, out object? child);
        [PreserveSig] int accDoDefaultAction(object child);
        [PreserveSig] int put_accName(object child, [MarshalAs(UnmanagedType.BStr)] string name);
        [PreserveSig] int put_accValue(object child, [MarshalAs(UnmanagedType.BStr)] string value);
    }
}

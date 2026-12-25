using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Views;

public partial class OverlayWindow : Window
{
    private readonly AppHost _host = null!;
    private readonly OverlayViewModel _vm = null!;
    private readonly DispatcherTimer _autoHideTimer;
    private readonly DispatcherTimer _focusTimer;
    private readonly DispatcherTimer _geometryTimer;
    private readonly DispatcherTimer _viewTimer;
    private (int X, int Y)? _lastCursor;
    private nint _lastForeground;
    private DateTime _attentionUntil;
    // The mouse was over the full view, and then the view moved and not the mouse.
    private bool _wasInside;
    private DateTime? _leftBehindAt;
    private DateTime _stillAt;
    private double _contentWidth;
    private bool _placed;
    /// <summary>A grip drag: where it started, and the width and conversation height then.</summary>
    private sealed record ResizeDrag(PixelPoint Start, double Width, double Height, bool Horizontal, bool Vertical);
    private ResizeDrag? _resizeStart;
    private readonly MenuFlyout ModelMenu = new() { Placement = PlacementMode.BottomEdgeAlignedLeft };
    private readonly ObservableCollection<MenuItem> _modelItems = [];
    private readonly ObservableCollection<MenuItem> _recentItems = [];
    private readonly MenuFlyout RecentMenu = new() { Placement = PlacementMode.BottomEdgeAlignedLeft };

    public OverlayWindow()
    {
        InitializeComponent();
        _autoHideTimer = new DispatcherTimer();
        _autoHideTimer.Tick += (_, _) => { _autoHideTimer.Stop(); TryAutoHide(); };
        // Remember the app the user was in, so focus can go back to it after typing here.
        _focusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
        _focusTimer.Tick += (_, _) => _host?.Platform.Desktop.RememberForegroundWindow(OwnHandles());
        _geometryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _geometryTimer.Tick += (_, _) => { _geometryTimer.Stop(); SaveGeometry(); };
        _viewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _viewTimer.Tick += (_, _) => UpdateView();
    }

    public OverlayWindow(AppHost host, OverlayViewModel vm) : this()
    {
        _host = host;
        _vm = vm;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState == WindowState.Minimized) vm.StopWatching();
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty) FollowOverlay();
        };
        void FollowOverlay() => vm.OverlayShown = IsVisible && WindowState != WindowState.Minimized;
        FollowOverlay();
        DataContext = vm;
        vm.OwnWindows = OwnHandles;
        vm.RevealRequested += Reveal;
        vm.HideRequested += Hide;
        vm.HistoryChanged += () => Dispatcher.UIThread.Post(() =>
        {
            Transcript.ClearSelection();
            ReplyScroller.ScrollToEnd();
        }, DispatcherPriority.Background);
        vm.TaskTextChanged += ScrollTaskDetails;
        TaskDetails.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.Handled) return;
            e.Handled = true;
            vm.CloseTaskCommand.Execute(null);
        };
        TaskTitle.Tapped += (_, _) => vm.ToggleTaskRequestCommand.Execute(null);
        vm.PropertyChanged += (_, e) =>
        {
            // The text below gets less room. Someone who follows its end goes on seeing it.
            if (e.PropertyName == nameof(OverlayViewModel.TaskRequestOpen) && vm.TaskIsRunning && TaskTextAtEnd)
                Dispatcher.UIThread.Post(TaskScroller.ScrollToEnd, DispatcherPriority.Background);
        };
        // Once the panel has its place and height.
        vm.UsageRequested += agent => Dispatcher.UIThread.Post(() => UsageList.ContainerFromItem(agent)?.BringIntoView(), DispatcherPriority.Background);
        vm.AutoHideRequested += ScheduleAutoHide;
        AddHandler(Controls.ReplyView.LinkClickedEvent, (_, e) => _host.Platform.Desktop.OpenUrl(e.Url));
        AddHandler(Controls.ChatPictures.ViewRequestedEvent, (_, e) => ImageViewerWindow.Open(this, e.Pictures, e.Index));
        // Give focus back to the app the user typed from, but only if the overlay still has it:
        // a send can take seconds, and the user may have switched windows meanwhile.
        vm.RestoreFocusRequested += () => { if (IsActive) _host.Platform.Desktop.RestoreForegroundWindow(); };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(OverlayViewModel.ModelState) or nameof(OverlayViewModel.ModelLoadError)) BuildModelMenu();
            else if (e.PropertyName == nameof(OverlayViewModel.ComposerHint)) UpdateKeycaps();
            else if (e.PropertyName is nameof(OverlayViewModel.EndedOpen) or nameof(OverlayViewModel.HasTasks) or nameof(OverlayViewModel.ShowTasks) or nameof(OverlayViewModel.ShowEndedTasks) or nameof(OverlayViewModel.HasOpenTask) or nameof(OverlayViewModel.CompanionOpen) or nameof(OverlayViewModel.UsageOpen) && vm.IsExpanded) FitConversation();
            else if (e.PropertyName == nameof(OverlayViewModel.IsReplyPending) && vm.IsReplyPending) Transcript.ClearSelection();
            else if (e.PropertyName == nameof(OverlayViewModel.ReplyText)) ScrollReplyToEnd();
            else if (e.PropertyName == nameof(OverlayViewModel.Caption))
                FollowVoice();
        };
        Pet.CursorPosition = () => _host.Platform.Desktop.TryGetCursorPosition(out var x, out var y) ? (x, y) : null;
        Header.PointerPressed += BeginDrag;
        // Preserve room for the selector labels when the overlay is narrow.
        Header.SizeChanged += (_, e) =>
        {
            var wide = e.NewSize.Width >= 570;
            NewChatLabel.IsVisible = ModelIcon.IsVisible = wide;
            // Leave room to type.
            ModelButton.MaxWidth = wide ? 160 : 94;
            ModelButton.Padding = new Thickness(wide ? 10 : 5, 0);
        };
        Pet.PointerPressed += BeginDrag;
        // A click on the small view opens the full one, also when the mouse did not move. Its buttons take their own clicks.
        Panel.PointerPressed += (_, e) =>
        {
            if (!vm.IsSmallView || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            SetView(expanded: true, content: true);
        };
        Pet.PointerReleased += (_, _) => Pet.DragAnimation = null;
        Input.GotFocus += (_, _) => Transcript.ClearSelection();
        // Before the box itself, which takes Enter for a new line.
        Input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        Input.PastingFromClipboard += async (_, e) =>
        {
            e.Handled = true;
            await PasteAsync(Clipboard);
        };
        AddHandler(Controls.SentMessage.AttachmentClickedEvent, (_, e) => vm.ShowAttachment(e.Attachment));
        ActiveTaskItems.SizeChanged += (_, e) =>
        {
            if (!e.HeightChanged) return;
            vm.ActiveTasksHeight = e.NewSize.Height;
            if (vm.IsExpanded) FitConversation();
        };
        EndedTaskItems.SizeChanged += (_, e) =>
        {
            if (!e.HeightChanged) return;
            vm.EndedTasksHeight = e.NewSize.Height;
            if (vm.IsExpanded) FitConversation();
        };
        Composer.SizeChanged += (_, e) => { if (e.HeightChanged && vm.IsExpanded) FitConversation(); };
        // The window is not resizable by the system (that would stop it sizing to its content),
        // so the grips resize it themselves: the right edge sets the width, the top edge the
        // conversation's height (growing upward), the top-right corner both.
        WireResizeGrip(ResizeGrip, horizontal: true, vertical: false);
        WireResizeGrip(TopGrip, horizontal: false, vertical: true);
        WireResizeGrip(CornerGrip, horizontal: true, vertical: true);
        ModelButton.Flyout = ModelMenu;
        ModelMenu.ItemsSource = _modelItems;
        RecentButton.Flyout = RecentMenu;
        RecentMenu.ItemsSource = _recentItems;
        RecentMenu.Opening += (_, _) =>
        {
            BuildRecentMenu([], _vm.Session == null ? "Wait for the chat to be ready" : "Loading recent chats…");
            _vm.RefreshRecentChats();
        };
        vm.RecentChatsLoaded += BuildRecentMenu;
        ModelMenu.Opening += (_, _) => _vm.RefreshModelOptions();
        PositionChanged += (_, _) => _geometryTimer.Start();
        Resized += (_, _) =>
        {
            // A native resize during a window drag can turn off automatic height even
            // with CanResize=false. Only the conversation has a user-chosen height.
            if (SizeToContent == SizeToContent.Height) return;
            SizeToContent = SizeToContent.Height;
            InvalidateMeasure();
        };
        SizeChanged += KeepBottomEdge;
        Instance.LanguageChanged += () => Dispatcher.UIThread.Post(() =>
        {
            BuildModelMenu();
            UpdateKeycaps();
            Infrastructure.AccessibleNames.FromToolTips(this);
        }, DispatcherPriority.Background);
        BuildModelMenu();
        UpdateKeycaps();
    }

    /// <summary>Skip restoring the saved position (used when rendering snapshots off-screen).</summary>
    public bool KeepPosition { get; set; }

    public IReadOnlySet<nint> OwnHandles()
    {
        var handles = new HashSet<nint>();
        if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            foreach (var window in desktop.Windows)
                if (window.TryGetPlatformHandle()?.Handle is { } handle) handles.Add(handle);
        return handles;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (!_placed) { _placed = true; if (!KeepPosition) RestoreGeometry(); }
        if (KeepPosition)
        {
            // Windows places a no-activate window itself on first show; move it after that.
            Position = new PixelPoint(-30000, -30000);
            Dispatcher.UIThread.Post(() => Position = new PixelPoint(-30000, -30000), DispatcherPriority.Background);
        }
        Dispatcher.UIThread.Post(() => Infrastructure.AccessibleNames.FromToolTips(this), DispatcherPriority.Background);
        _focusTimer.Start();
        // Snapshots show the full view; the live overlay follows the mouse.
        if (KeepPosition) SetView(expanded: true, content: true);
        else _viewTimer.Start();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        SaveGeometry();
        base.OnClosing(e);
    }

    private bool _closed;

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _autoHideTimer.Stop();
        _focusTimer.Stop();
        base.OnClosed(e);
    }

    public new void Hide()
    {
        _vm.StopWatching();
        _focusTimer.Stop();
        base.Hide();
    }

    /// <summary>Stays hidden, because the first setup is not done.</summary>
    public bool IsHeld { get; set; }

    public void Reveal()
    {
        if (IsHeld) return;
        // A reply that ends while Skyreach quits still reports its result.
        if (_closed) return;
        _autoHideTimer.Stop();
        if (!IsVisible)
        {
            Show();
            _focusTimer.Start();
        }
    }

    private void ScheduleAutoHide(int delayMs)
    {
        if (!_vm.AutoHide) return;
        _autoHideTimer.Stop();
        _autoHideTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(delayMs, 1));
        _autoHideTimer.Start();
    }

    private void TryAutoHide()
    {
        if (!_vm.AutoHide || !IsVisible) return;
        if (!_vm.CanAutoHide || IsPointerOver || IsActive || ImageViewerWindow.IsOpen) { ScheduleAutoHide(3_000); return; }
        Hide();
    }

    // ------------------------------------------------------------------
    // Views, chosen by where the mouse is:
    // - only the pet, while the mouse is elsewhere and nothing is going on;
    // - the small view (subtitle rows, no controls) while the mouse is over the pet, and for
    //   a few seconds around anything going on (a reply, reading aloud, dictation, an error);
    // - the full view (header, conversation and composer beside the pet) once the mouse
    //   moves over the small view. It stays while the mouse is within reach of the window.

    private static readonly TimeSpan AttentionLinger = TimeSpan.FromSeconds(5);

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _autoHideTimer.Stop();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_vm.AutoHide) ScheduleAutoHide(4_000);
    }

    /// <summary>Where the mouse is and which window is in front. Tests set their own.</summary>
    internal Func<(int X, int Y)?>? CursorSource;
    internal Func<nint>? ForegroundSource;

    internal void UpdateView()
    {
        // A minimized window (Show desktop) reports no real position; changing views then
        // would move the bottom edge.
        if (!IsVisible || WindowState == WindowState.Minimized || _resizeStart is not null) return;
        var cursor = CursorSource != null ? CursorSource() : _host.Platform.Desktop.TryGetCursorPosition(out var cx, out var cy) ? (cx, cy) : ((int, int)?)null;
        var moved = cursor != _lastCursor;
        _lastCursor = cursor;
        var now = DateTime.UtcNow;
        if (_vm.NeedsAttention) _attentionUntil = now + AttentionLinger;
        var attention = now < _attentionUntil;
        // Another app became active (Alt+Tab, a taskbar click): the overlay stays on top of
        // everything, so the full view must not cover the window the user switched to.
        var foreground = ForegroundSource?.Invoke() ?? _host.Platform.Desktop.ForegroundWindow();
        var switchedAway = foreground != _lastForeground && foreground != 0 && !OwnHandles().Contains(foreground);
        _lastForeground = foreground;

        if (_vm.IsExpanded)
        {
            if (switchedAway)
            {
                Log.Info("Another window became active; leaving the full view");
                SetView(expanded: false, content: attention);
                return;
            }
            var inside = cursor is { } c && Inflated(ScreenRect(this), 0.05).Contains(new PixelPoint(c.Item1, c.Item2));
            if (KeepFullView() || inside)
            {
                (_wasInside, _leftBehindAt) = (inside, null);
                return;
            }
            // The panel became smaller and moved away from under the mouse, for example after New chat.
            if (_wasInside && !moved) _leftBehindAt = _stillAt = now;
            _wasInside = false;
            if (!moved) _stillAt = now;
            if (_leftBehindAt is { } since && now - since < TimeSpan.FromSeconds(20) && now - _stillAt < TimeSpan.FromSeconds(3)) return;
            _leftBehindAt = null;
            SetView(expanded: false, content: attention);
            if (_vm.AutoHide) ScheduleAutoHide(attention ? 5_000 : 0);
            return;
        }
        var point = cursor is { } p ? new PixelPoint(p.Item1, p.Item2) : (PixelPoint?)null;
        var overPet = point is { } at && ScreenRect(Pet).Contains(at);
        if (overPet) _overPetAt = now;
        // Expand only when the mouse moves over the small view, not when the view appears under it. Close to it is enough.
        if (point is { } over && !overPet && moved && _vm.IsContentVisible && Grown(ScreenRect(Panel), SmallViewReach).Contains(over))
        {
            SetView(expanded: true, content: true);
            return;
        }
        // On its way from the pet to the view, the mouse can be over neither for a moment.
        SetView(expanded: false, content: overPet || attention || now - _overPetAt < PetLinger);
    }

    private const double SmallViewReach = 14;
    private static readonly TimeSpan PetLinger = TimeSpan.FromMilliseconds(700);
    private DateTime _overPetAt;

    private PixelRect Grown(PixelRect rect, double by)
    {
        var d = (int)Math.Round(by * DesktopScaling);
        return new PixelRect(rect.X - d, rect.Y - d, rect.Width + 2 * d, rect.Height + 2 * d);
    }

    /// <summary>Keep the full view while a menu is open or a message is being written.</summary>
    internal bool KeepFullView() =>
        NotesInput.IsFocused || ModelMenu.IsOpen || RecentMenu.IsOpen || MoreButton.Flyout?.IsOpen == true || ImageViewerWindow.IsOpen
        || _vm.HasRecording || _vm.HasAttachments || _vm.ComposerText.Trim().Length > 0;

    private void SetView(bool expanded, bool content)
    {
        content |= expanded;
        if (expanded == _vm.IsExpanded && content == _vm.IsContentVisible) return;
        // With only the pet showing, narrow the window to it so the empty space beside it
        // does not take the clicks meant for what is underneath.
        if (!content && _vm.IsContentVisible)
        {
            _contentWidth = Width;
            MinWidth = 0;
            Width = Math.Max(Pet.Bounds.Right + 8, 60);
        }
        else if (content && !_vm.IsContentVisible)
        {
            MinWidth = 520;
            Width = Math.Clamp(_contentWidth > 0 ? _contentWidth : 700, MinWidth, MaxWidth);
        }
        if (expanded)
        {
            FitConversation();
        }
        _vm.IsContentVisible = content;
        _vm.IsExpanded = expanded;
        if (expanded) Dispatcher.UIThread.Post(() => ReplyScroller.ScrollToEnd(), DispatcherPriority.Background);
        else FollowVoice();
    }

    private void FitConversation()
    {
        // Active tasks come first: all of them are in view as long as the least of everything else fits as well.
        _vm.UsageMaxHeight = LeastUsageHeight;
        _vm.EndedTasksMaxHeight = LeastEndedHeight;
        _vm.ActiveTasksMaxHeight = Math.Max(LeastTasksHeight, FullViewRoom() + _vm.ActiveTasksRoom - LeastReplyHeight);
        // The finished ones get what the conversation can spare.
        _vm.EndedTasksMaxHeight = Math.Clamp(LeastEndedHeight + FullViewRoom() - MinReplyHeight, LeastEndedHeight, OverlayViewModel.EndedTasksLimit);
        // The panel with the limits scrolls when the tasks and the conversation need the room.
        _vm.UsageMaxHeight = OverlayViewModel.UsageHeight;
        if (_vm.UsageOpen) _vm.UsageMaxHeight = Math.Clamp(OverlayViewModel.UsageHeight + FullViewRoom() - MinReplyHeight, LeastUsageHeight, OverlayViewModel.UsageHeight);
        _vm.ReplyMaxHeight = FullReplyMaxHeight();
        // A height chosen with the top edge, else fit the conversation. A task gets the room that its text needs.
        var chosen = _vm.HasOpenTask ? 0 : _host?.Settings.ExpandedReplyHeight ?? 0;
        _vm.ReplyHeight = chosen > 0 ? Math.Min(chosen, _vm.ReplyMaxHeight) : double.NaN;
    }

    /// <summary>The full view may grow up to the top of the screen.</summary>
    private double FullReplyMaxHeight() => Math.Max(_vm.ActiveTasks.Count > 0 ? LeastReplyHeight : MinReplyHeight, FullViewRoom());

    private const double MinReplyHeight = 200, LeastUsageHeight = 220, LeastTasksHeight = 180, LeastEndedHeight = 84;
    /// <summary>What stays of the conversation when the active tasks need the room.</summary>
    private const double LeastReplyHeight = 120;

    /// <summary>What the screen leaves for the conversation. Can be too little, or less than nothing.</summary>
    private double FullViewRoom()
    {
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is not { } screen) return 520;
        var bottom = Position.Y + Bounds.Height * DesktopScaling;
        var room = (bottom - screen.WorkingArea.Y) / DesktopScaling;
        // Header, status, composer and margins take about this much.
        return room - 228 - _vm.ListRoom - Math.Max(0, Composer.Bounds.Height - 46);
    }

    /// <summary>In the small view, show the latest rows: the words being heard, or the reply while it streams.</summary>
    private void FollowVoice()
    {
        if (!_vm.IsSmallView) return;
        Dispatcher.UIThread.Post(() =>
        {
            // Without a position, start at the beginning. Otherwise the text ends at the word being heard.
            var fromStart = _vm.IsReading && _vm.SpokenText.Length > 0 && _vm.SpokenCharacters == null;
            Subtitle.Offset = new Vector(0, fromStart ? 0 : Math.Max(0, Subtitle.Extent.Height - Subtitle.Viewport.Height));
        }, DispatcherPriority.Background);
    }

    private PixelRect ScreenRect(Visual visual)
    {
        var topLeft = visual.PointToScreen(new Point(0, 0));
        var bottomRight = visual.PointToScreen(new Point(visual.Bounds.Width, visual.Bounds.Height));
        return new PixelRect(topLeft, bottomRight);
    }

    private static PixelRect Inflated(PixelRect rect, double fraction)
    {
        var dx = Math.Max(1, (int)Math.Round(rect.Width * fraction));
        var dy = Math.Max(1, (int)Math.Round(rect.Height * fraction));
        return new PixelRect(rect.X - dx, rect.Y - dy, rect.Width + 2 * dx, rect.Height + 2 * dy);
    }

    private void WireResizeGrip(Control grip, bool horizontal, bool vertical)
    {
        grip.PointerPressed += (_, e) =>
        {
            if (_vm.IsLocked || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            // Double-click the top edge to let the conversation fit its content again.
            if (vertical && e.ClickCount == 2)
            {
                _host.Store.Update(s => s.ExpandedReplyHeight = 0);
                _vm.ReplyHeight = double.NaN;
                e.Handled = true;
                return;
            }
            _resizeStart = new ResizeDrag(this.PointToScreen(e.GetPosition(this)), Bounds.Width,
                Conversation.Bounds.Height, horizontal, vertical);
            e.Pointer.Capture(grip);
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (_resizeStart is not { } drag) return;
            var at = this.PointToScreen(e.GetPosition(this));
            if (drag.Horizontal)
                Width = Math.Clamp(drag.Width + (at.X - drag.Start.X) / DesktopScaling, MinWidth, MaxWidth);
            if (drag.Vertical)
                // Dragging up makes it taller; the bottom edge stays where it is.
                _vm.ReplyHeight = Math.Clamp(drag.Height - (at.Y - drag.Start.Y) / DesktopScaling, 80, FullReplyMaxHeight());
        };
        grip.PointerReleased += (_, e) => EndResize(e.Pointer);
        grip.PointerCaptureLost += (_, _) => EndResize(null);
    }

    private void EndResize(IPointer? pointer)
    {
        if (_resizeStart is not { } drag) return;
        _resizeStart = null;
        pointer?.Capture(null);
        if (drag.Vertical && !double.IsNaN(_vm.ReplyHeight) && !_vm.HasOpenTask)
            _host.Store.Update(s => s.ExpandedReplyHeight = (int)Math.Round(_vm.ReplyHeight));
        _geometryTimer.Start();
    }

    private void BeginDrag(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (_vm.IsLocked)
        {
            if (sender == Pet) SetView(expanded: true, content: true);
            return;
        }
        // Only empty header space and the pet start a move; buttons handle their own clicks.
        if (sender == Header && e.Source is Visual source && source != Header) return;
        if (sender == Pet) Pet.DragAnimation = "running-right";
        var from = Position;
        // Returns when the button is up.
        BeginMoveDrag(e);
        Pet.DragAnimation = null;
        // A click, not a drag.
        if (sender == Pet && Position == from) SetView(expanded: true, content: true);
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            if (_vm.SendCommand.CanExecute(null)) _vm.SendCommand.Execute(null);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _host.Platform.Desktop.RestoreForegroundWindow();
        }
    }

    /// <summary>
    /// Files come first, because Explorer adds nothing else of use. Then text, because Excel and Word add a picture of it. A picture is
    /// what is left of a screenshot or of an image from a web page.
    /// </summary>
    internal async Task PasteAsync(IClipboard? clipboard)
    {
        try
        {
            using var data = clipboard == null ? null : await clipboard.TryGetDataAsync();
            if (data == null || data.Formats.Count == 0)
            {
                _vm.RefusePaste(T("There is nothing to paste."));
                return;
            }
            if (await data.TryGetFilesAsync() is { Length: > 0 } files)
            {
                var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().Where(p => p.Length > 0).ToList();
                if (paths.Count > 0) await _vm.AttachFilesAsync(paths);
                if (paths.Count < files.Length) _vm.RefusePaste(T("Some of the copied items are not files on this PC, so they were not attached. Save them to a folder and copy them from there."));
                return;
            }
            if (await data.TryGetTextAsync() is { } text && !string.IsNullOrWhiteSpace(text))
            {
                text = text.ReplaceLineEndings("\n");
                if (Services.PastedContent.IsLong(text)) await _vm.AttachTextAsync(text);
                else Input.SelectedText = text;
                return;
            }
            if (await data.TryGetBitmapAsync() is { } bitmap)
            {
                using (bitmap)
                    await _vm.AttachPictureAsync(() =>
                    {
                        using var png = new MemoryStream();
                        bitmap.Save(png, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                        return png.ToArray();
                    });
                return;
            }
            Log.Info($"Nothing that can be attached on the clipboard: {string.Join(", ", data.Formats.Select(f => f.Identifier))}");
            // Mail programs and archives offer files that exist only inside them.
            var inside = data.Formats.Any(f => f.Identifier.StartsWith("FileGroupDescriptor", StringComparison.OrdinalIgnoreCase));
            _vm.RefusePaste(inside ? T("Some of the copied items are not files on this PC, so they were not attached. Save them to a folder and copy them from there.")
                : T("Skyreach cannot attach what you copied. Copy it as text, a picture or a file instead."));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Another app can hold the clipboard or stop answering for its content.
            Log.Warning($"Could not read the clipboard ({error.GetType().Name}).");
            _vm.RefusePaste(T("Skyreach could not read the clipboard. Copy it again and try once more."));
        }
    }

    private void ScrollReplyToEnd()
    {
        if (!_vm.IsReplyPending) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!Transcript.IsSelecting) ReplyScroller.ScrollToEnd();
        }, DispatcherPriority.Background);
    }

    private bool TaskTextAtEnd => TaskScroller.Offset.Y >= TaskScroller.Extent.Height - TaskScroller.Viewport.Height - 24;

    /// <summary>Progress is read from its end and a result from its start. New progress only moves the view of someone who reads the end.</summary>
    private void ScrollTaskDetails(bool isNew)
    {
        // The new text is not laid out yet, so this is still the place in the old one.
        var atEnd = TaskTextAtEnd;
        if (isNew) TaskTranscript.ClearSelection();
        else if (!atEnd || TaskTranscript.IsSelecting) return;
        var toEnd = !isNew || _vm.TaskIsRunning;
        Dispatcher.UIThread.Post(() =>
        {
            if (toEnd) TaskScroller.ScrollToEnd();
            else TaskScroller.ScrollToHome();
        }, DispatcherPriority.Background);
    }

    private static string KeyLabel(string key) => key.Length > 0 ? key : T("Not set");

    private void UpdateKeycaps()
    {
        TalkKey.Text = KeyLabel(_host.Settings.HotkeyTalk);
        FreeMicKey.Text = KeyLabel(_host.Settings.HotkeyFreeMic);
    }

    // ------------------------------------------------------------------
    // Menus

    private void BuildRecentMenu(IReadOnlyList<RecentChat> chats, string status)
    {
        _recentItems.Clear();
        if (chats.Count == 0)
        {
            _recentItems.Add(new MenuItem { Header = T(status.Length > 0 ? status : "No recent chats"), IsEnabled = false });
            return;
        }
        _recentItems.Add(new MenuItem { Header = T("Recent chats"), IsEnabled = false });
        foreach (var chat in chats)
        {
            var label = new TextBlock { Text = chat.Title, MaxWidth = 310, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
            var item = new MenuItem { Header = label, ToggleType = MenuItemToggleType.Radio, IsChecked = chat.IsCurrent };
            ToolTip.SetTip(item, chat.Title);
            item.Click += (_, _) => _vm.OpenRecentChat(chat);
            _recentItems.Add(item);
        }
    }

    private void BuildModelMenu()
    {
        if (ModelMenu is null) return;
        _modelItems.Clear();
        var state = _vm.ModelState;
        if (state.Models.Count == 0)
        {
            _modelItems.Add(new MenuItem { Header = T(_vm.ModelLoadError.Length > 0 ? _vm.ModelLoadError : "Loading models…"), IsEnabled = false });
            return;
        }
        foreach (var model in state.Models)
        {
            var item = new MenuItem
            {
                Header = model.Badge.Length > 0 ? $"{model.Label}  ·  {model.Badge}" : AgentModelPicker.Title(model),
                IsEnabled = model.Available,
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = model.Id == state.SelectedModelId,
            };
            if (model.Description.Length > 0) ToolTip.SetTip(item, model.Description);
            if (model.Levels.Count > 0)
            {
                item.Items.Add(new MenuItem { Header = T(state.ThinkingHeader), IsEnabled = false });
                foreach (var level in model.Levels)
                {
                    var levelItem = new MenuItem
                    {
                        Header = level.Label.Length > 0 ? level.Label : level.Id.Length > 0 ? AgentModelPicker.Level(level.Id) : T("Default"),
                        ToggleType = MenuItemToggleType.Radio,
                        IsChecked = model.Id == state.SelectedModelId && level.Id == state.SelectedThinkingId,
                    };
                    if (level.Description.Length > 0) ToolTip.SetTip(levelItem, level.Description);
                    levelItem.Click += (_, _) => _vm.SelectModel(model.Id, level.Id);
                    item.Items.Add(levelItem);
                }
            }
            else item.Click += (_, _) => _vm.SelectModel(model.Id, "");
            _modelItems.Add(item);
        }
    }

    // ------------------------------------------------------------------
    // Geometry

    /// <summary>
    /// The window sizes itself to its content; keep its bottom edge where it is so it grows
    /// upward (expanding the reply, a longer reply) instead of running off the screen.
    /// </summary>
    private void KeepBottomEdge(object? sender, SizeChangedEventArgs e)
    {
        if (!e.HeightChanged || e.PreviousSize.Height <= 0 || KeepPosition || !_placed
            || WindowState == WindowState.Minimized) return;
        var delta = (int)Math.Round((e.NewSize.Height - e.PreviousSize.Height) * DesktopScaling);
        if (delta == 0) return;
        var y = Position.Y - delta;
        // Never push the top above the screen it is on.
        if (delta > 0 && (Screens.ScreenFromWindow(this) ?? Screens.Primary) is { } screen)
            y = Math.Max(y, Math.Min(screen.WorkingArea.Y, Position.Y));
        Position = new PixelPoint(Position.X, y);
    }

    private void RestoreGeometry()
    {
        var saved = _host.Settings.WindowGeometry;
        var screen = Screens.Primary;
        if (saved is [var x, var y, var w, ..] && Screens.ScreenFromPoint(new PixelPoint(x + 40, y + 40)) is not null)
        {
            Width = Math.Clamp(w / DesktopScaling, MinWidth, MaxWidth);
            // Restore the bottom edge: the saved height can differ from the height now.
            if (saved is [_, _, _, var h, ..] && h > 0 && Bounds.Height > 0)
                y += h - (int)Math.Round(Bounds.Height * DesktopScaling);
            Position = new PixelPoint(x, y);
            return;
        }
        if (screen is null) return;
        // First run: bottom centre of the primary screen, above the taskbar.
        var area = screen.WorkingArea;
        var width = (int)(Width * screen.Scaling);
        Position = new PixelPoint(area.X + (area.Width - width) / 2, area.Y + area.Height - (int)(340 * screen.Scaling));
    }

    private void SaveGeometry()
    {
        if (_host is null || !IsVisible || KeepPosition) return;
        // With only the pet showing the window is narrowed; save the width of the views.
        var width = _vm.IsContentVisible || _contentWidth <= 0 ? Bounds.Width : _contentWidth;
        var geometry = new List<int> { Position.X, Position.Y, (int)(width * DesktopScaling), (int)(Bounds.Height * DesktopScaling) };
        if (!geometry.SequenceEqual(_host.Settings.WindowGeometry)) _host.Store.Update(s => s.WindowGeometry = geometry);
    }
}

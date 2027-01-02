using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using Skyreach.Core.Localization;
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
    private readonly DispatcherTimer _trimTimer;
    private (int X, int Y)? _lastCursor;
    private nint _lastForeground;
    private DateTime _attentionUntil;
    // The mouse was over the full view, and then the view moved and not the mouse.
    private bool _wasInside;
    private DateTime? _leftBehindAt;
    private DateTime _stillAt;
    private double _contentWidth, _openedWidth = double.NaN;
    /// <summary>The width of the views that the user chose, also while a view has less room or only the pet shows.</summary>
    private double ChosenWidth => _contentWidth > 0 && (!_vm.IsContentVisible || Width == _openedWidth) ? _contentWidth : Width;
    private bool _placed;
    /// <summary>A grip drag: where it started, and the width and conversation height then.</summary>
    private sealed record ResizeDrag(PixelPoint Start, double Width, double Height, bool Horizontal, bool Vertical);
    private ResizeDrag? _resizeStart;
    private readonly MenuFlyout ModelMenu = new() { Placement = PlacementMode.BottomEdgeAlignedLeft };
    private readonly ObservableCollection<Control> _modelItems = [];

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
        _trimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _trimTimer.Tick += (_, _) => TrimHeight();
    }

    public OverlayWindow(AppHost host, OverlayViewModel vm) : this()
    {
        _host = host;
        _vm = vm;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty)
            {
                if (WindowState == WindowState.Minimized)
                {
                    if (!vm.MinimizedToTaskbar && DateTime.UtcNow < _ignoreSecondClickUntil)
                        WindowState = WindowState.Normal;
                    // Window observation must never continue without its visible indicator.
                    else vm.StopWatching();
                }
                else if (vm.MinimizedToTaskbar) ShowFull();
            }
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty) FollowOverlay();
        };
        void FollowOverlay() => vm.OverlayShown = IsVisible && WindowState != WindowState.Minimized;
        FollowOverlay();
        DataContext = vm;
        vm.OwnWindows = OwnHandles;
        MinimizeButton.Click += (_, _) => MinimizeOverlay();
        Header.SizeChanged += (_, e) => Header.Classes.Set("narrow", e.NewSize.Width < 420);
        vm.RevealRequested += Reveal;
        vm.HideRequested += Hide;
        vm.HistoryChanged += () =>
        {
            Transcript.ClearSelection();
            _readsReplyEnd = true;
            ScrollReplyToEnd();
        };
        vm.InterimReplies.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) Transcript.RefreshSelection();
        };
        vm.TaskTextChanged += ScrollTaskDetails;
        TaskDetails.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.Handled) return;
            e.Handled = true;
            vm.CloseTaskCommand.Execute(null);
        };
        // A late transcript, picture or change in available space can move the end again.
        ReplyScroller.ScrollChanged += (_, e) =>
        {
            if (e.ViewportDelta.Y == 0 && e.ExtentDelta.Y == 0)
                _readsReplyEnd = ReplyScroller.Offset.Y >= ReplyScroller.ScrollBarMaximum.Y - 1;
            else if (vm.IsExpanded && _readsReplyEnd && !Transcript.IsSelecting) ReplyScroller.ScrollToEnd();
        };
        TaskScroller.ScrollChanged += (_, e) =>
        {
            if (e.ViewportDelta.Y == 0 && e.ExtentDelta.Y == 0) _readsTaskEnd = TaskScroller.Offset.Y >= TaskScroller.ScrollBarMaximum.Y - 1;
            else if (vm.IsExpanded && vm.TaskIsRunning && _readsTaskEnd && !TaskTranscript.IsSelecting) TaskScroller.ScrollToEnd();
        };
        TaskTitle.Tapped += (_, _) => vm.ToggleTaskRequestCommand.Execute(null);
        // On the window, because the entry that opened the details has the focus, which is hidden with the list then.
        // Before the text boxes, which take these keys also when they do nothing there.
        AddHandler(KeyDownEvent, OnBackKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, e) => _heldBackKeys.Remove(e.Key), RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) => _heldBackKeys.Clear();
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            var button = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
            // The second click of a double click on Stop must not reach what comes up in its place, such as the confirmation.
            if (e.ClickCount > 1 && vm.VisibleTasks.Any(t => t.AskingStop) && e.Source is Visual pressed && TaskList.IsVisualAncestorOf(pressed)) e.Handled = true;
            if (button == PointerUpdateKind.XButton1Pressed && GoBack(e.Source) || button == PointerUpdateKind.XButton2Pressed && GoForward(e.Source)) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        vm.PropertyChanged += (_, e) =>
        {
            // The text below gets less room. Someone who follows its end goes on seeing it.
            if (e.PropertyName == nameof(OverlayViewModel.TaskRequestOpen) && vm.TaskIsRunning && TaskTextAtEnd)
                Dispatcher.UIThread.Post(TaskScroller.ScrollToEnd, DispatcherPriority.Background);
        };
        // Once the panel has its place and height.
        foreach (var part in SmallView.Children.Concat(Notices.Children).Append(TaskList)) part.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) ShapeSmallView(); };
        vm.AutoHideRequested += ScheduleAutoHide;
        var links = new Controls.LinkMenu(vm.OpenLink);
        links.Install(this);
        vm.ViewFileRequested += path =>
        {
            if (vm.MinimizedToTaskbar) return;
            if (LinkTarget.IsMarkdown(path))
            {
                var viewer = new MarkdownViewerWindow(path, links);
                TrackViewer(viewer);
                viewer.Show();
            }
            else ImageViewerWindow.OpenFile(this, vm.HasOpenTask ? TaskTranscript : Transcript, path, links);
        };
        AddHandler(Controls.ReplyView.LinkClickedEvent, (_, e) => vm.OpenLink(e.Url));
        AddHandler(Controls.ChatPictures.ViewRequestedEvent, (_, e) => ImageViewerWindow.Open(this, e.Pictures, e.Index, links));
        // Give focus back to the app the user typed from, but only if the overlay still has it:
        // a send can take seconds, and the user may have switched windows meanwhile.
        vm.RestoreFocusRequested += () => { if (!_vm.MinimizedToTaskbar && IsActive) _host.Platform.Desktop.RestoreForegroundWindow(); };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(OverlayViewModel.ModelState) or nameof(OverlayViewModel.ModelLoadError)) BuildModelMenu();
            else if (e.PropertyName == nameof(OverlayViewModel.ComposerHint)) UpdateKeycaps();
            else if (e.PropertyName == nameof(OverlayViewModel.KeepExpanded)) FollowPin();
            else if (e.PropertyName is nameof(OverlayViewModel.IsExpanded))
            {
                ActiveTaskItems.ItemTemplate = (Avalonia.Controls.Templates.IDataTemplate)Resources[!vm.IsExpanded ? "SmallTaskEntry" : "TaskEntry"]!;
                if (e.PropertyName != nameof(OverlayViewModel.IsExpanded)) return;
                FitConversation();
                ShapeSmallView();
            }
            else if (e.PropertyName is nameof(OverlayViewModel.HasConversation) or nameof(OverlayViewModel.HasOpenTask) or
                nameof(OverlayViewModel.IsDictating) or nameof(OverlayViewModel.HasRecording) or nameof(OverlayViewModel.BoxIsEmpty) or
                nameof(OverlayViewModel.HasAttachments) or nameof(OverlayViewModel.IsTakingSpeech)) FitConversation();
            else if (e.PropertyName == nameof(OverlayViewModel.IsReplyPending) && vm.IsReplyPending) Transcript.ClearSelection();
            else if (e.PropertyName == nameof(OverlayViewModel.FitsText)) ShapeSmallView();
            else if (e.PropertyName == nameof(OverlayViewModel.Caption))
                FollowVoice();
        };
        Pet.CursorPosition = () => _host.Platform.Desktop.TryGetCursorPosition(out var x, out var y) ? (x, y) : null;
        WireDrag(Header);
        WireDrag(Pet);
        Pet.ContextMenu = _audioMenu;
        _audioMenu.Opening += (_, _) => BuildAudioMenu();
        MicrophonePicker.Flyout = SceneMenu.Create(vm, MicrophonePicker, () => VirtualMicSettingsRequested?.Invoke());
        // The waveform comes and goes while others talk in a call. The button must not get narrower under a click that has begun.
        Mic.AddHandler(PointerPressedEvent, (_, _) => Mic.MinWidth = Mic.Bounds.Width, RoutingStrategies.Tunnel);
        Mic.PointerCaptureLost += (_, _) => Mic.ClearValue(MinWidthProperty);
        SetPetHeight(host.Settings.PetHeight);
        Pet.PointerWheelChanged += ZoomPet;
        ShowSide(right: false, top: false, always: true);
        PropertyChanged += (_, e) => { if (e.Property == WidthProperty) FollowWidth(); };
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(OverlayViewModel.IsContentVisible)) FollowWidth(); };
        // A click on the small view opens the full one, also when the mouse did not move. Its buttons take their own clicks.
        Panel.PointerPressed += (_, e) =>
        {
            if (!vm.IsSmallView || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            SetView(expanded: true, content: true);
        };
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(OverlayViewModel.DraftsFillChat)) PanelContent.TasksFirst = vm.DraftsFillChat; };
        Input.GotFocus += (_, _) => Transcript.ClearSelection();
        Input.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<TextPresenter>("PART_TextPresenter") is { } typed)
                typed.PropertyChanged += (_, change) => { if (change.Property == TextPresenter.PreeditTextProperty) vm.IsComposing = !string.IsNullOrEmpty(typed.PreeditText); };
        };
        // Before the box itself, which takes Enter for a new line.
        Input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        Input.PastingFromClipboard += async (_, e) =>
        {
            e.Handled = true;
            await PasteAsync(Clipboard);
        };
        AddHandler(Controls.SentMessage.AttachmentClickedEvent, (_, e) => vm.ShowAttachment(e.Attachment));
        EnableTaskReordering();
        vm.FirstDraftShown += () => Dispatcher.UIThread.Post(() =>
        {
            if (vm.VisibleTasks.FirstOrDefault(t => t.CanSend) is { } draft)
                ActiveTaskItems.ContainerFromItem(draft)?.BringIntoView();
        }, DispatcherPriority.Loaded);
        Vector listOffset = default;
        var promptVersion = 0;
        vm.PromptChanging += (wasPinned, willPin) =>
        {
            if (!wasPinned) listOffset = ActiveTaskList.Offset;
            var version = ++promptVersion;
            Dispatcher.UIThread.Post(() =>
            {
                if (_closed || version != promptVersion) return;
                // A countdown takes the place of the list too, but only a question may open the view and take the focus.
                if (vm.HasPinnedPrompt && !vm.MinimizedToTaskbar && !IsHeld) SetView(expanded: true, content: true);
                UpdateLayout();
                ActiveTaskList.Offset = willPin ? default : listOffset;
                if (!vm.HasPinnedPrompt || Input.IsFocused) return;
                // Never focus an affirmative action when a request replaces another.
                var target = vm.PermissionPanel?.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                    b.IsEffectivelyVisible && b.Content is string text &&
                    (text == Core.Localization.Localizer.T("Cancel") || text == Core.Localization.Localizer.T("Deny") ||
                     text == Core.Localization.Localizer.T("Deny and stop turn")))
                    ?? ActiveTaskItems.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsEffectivelyVisible && b.Classes.Contains("task"));
                target?.Focus();
            }, DispatcherPriority.Loaded);
        };
        PanelContent.Tasks = TaskList;
        PanelContent.Rows = ActiveTaskList;
        Conversation.SizeChanged += (_, e) => { if (e.HeightChanged) vm.FixedReplyHeight = e.NewSize.Height; };
        Transcript.SizeChanged += (_, e) => { if (e.HeightChanged && vm.IsExpanded) FitConversation(); };
        Composer.SizeChanged += (_, e) =>
        {
            // Reserve room for the draft alongside the widest recording button.
            var narrow = e.NewSize.Width < 580;
            Grid.SetColumnSpan(ComposerEntry, narrow ? 3 : 1);
            Grid.SetRow(ComposerTools, narrow ? 1 : 0);
            Grid.SetColumn(ComposerTools, narrow ? 0 : 2);
            Grid.SetColumnSpan(ComposerTools, narrow ? 3 : 1);
        };
        // The window is not resizable by the system (that would stop it sizing to its content),
        // so the grips resize it themselves. They are on the edges away from the pet (see ShowSide): one sets
        // the width, one the conversation's height, and the corner between them both.
        WireResizeGrip(ResizeGrip, horizontal: true, vertical: false);
        WireResizeGrip(TopGrip, horizontal: false, vertical: true);
        WireResizeGrip(CornerGrip, horizontal: true, vertical: true);
        AgentButton.Flyout = ModelMenu;
        ModelMenu.ItemsSource = _modelItems;
        ModelMenu.Opening += (_, _) =>
        {
            BuildModelMenu();
            _vm.RefreshModelOptions();
        };
        Deactivated += (_, _) => Controls.UsageRing.Current?.Close();
        SetValue(Controls.UsageRing.MouseProperty, MousePosition);
        PositionChanged += (_, _) => { FollowPosition(); _geometryTimer.Start(); };
        // A screen was removed, or has another size or scaling.
        Screens.Changed += (_, _) => Dispatcher.UIThread.Post(FollowScreens);
        ScalingChanged += (_, _) => Dispatcher.UIThread.Post(() => { FollowScreens(); UpdateWindowRegion(); });
        LayoutUpdated += (_, _) => UpdateWindowRegion();
        Resized += (_, _) =>
        {
            // A native resize during a window drag can turn off automatic height even
            // with CanResize=false. Only the conversation has a user-chosen height.
            if (SizeToContent == SizeToContent.Height) return;
            SizeToContent = SizeToContent.Height;
            InvalidateMeasure();
        };
        SizeChanged += (_, _) => { if (!_takingAlong) Place(); };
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
    internal bool ShowsOnlyThePet => !_vm.IsContentVisible;

    public IReadOnlySet<nint> OwnHandles()
    {
        var handles = new HashSet<nint>();
        if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            foreach (var window in desktop.Windows)
                if (window.TryGetPlatformHandle()?.Handle is { } handle) handles.Add(handle);
        return handles;
    }

    internal void ShowOnStartup(bool minimized)
    {
        if (!minimized || !_vm.AutoHide || _vm.KeepExpanded) Show();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (!_placed) { _placed = true; if (!KeepPosition) RestoreGeometry(); }
        else Place();
        if (KeepPosition)
        {
            // Windows places a no-activate window itself on first show; move it after that.
            Position = new PixelPoint(-30000, -30000);
            Dispatcher.UIThread.Post(() => Position = new PixelPoint(-30000, -30000), DispatcherPriority.Background);
        }
        Dispatcher.UIThread.Post(() => Infrastructure.AccessibleNames.FromToolTips(this), DispatcherPriority.Background);
        _focusTimer.Start();
        if (KeepPosition || _vm.KeepExpanded) SetView(expanded: true, content: true);
        if (!KeepPosition) _viewTimer.Start();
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
        _vm?.ClosePermissionHost();
        _autoHideTimer.Stop();
        _focusTimer.Stop();
        base.OnClosed(e);
    }

    private DateTime _ignoreSecondClickUntil;
    private readonly HashSet<Window> _viewers = [];
    private readonly List<Window> _hiddenViewers = [];

    internal void TrackViewer(Window viewer)
    {
        if (!_viewers.Add(viewer)) return;
        viewer.Closed += (_, _) =>
        {
            _viewers.Remove(viewer);
            _hiddenViewers.Remove(viewer);
        };
    }

    // Unlike hiding to the tray this keeps the microphone, pin and background work intact.
    internal void MinimizeOverlay()
    {
        if (_closed || IsHeld || _vm.MinimizedToTaskbar) return;
        _vm.MinimizedToTaskbar = true;
        _autoHideTimer.Stop();
        Controls.UsageRing.Current?.Close();
        ModelMenu.Hide();
        _audioMenu.Close();
        MicrophonePicker.Flyout?.Hide();
        foreach (var box in this.GetVisualDescendants().OfType<ComboBox>().Where(b => b.IsDropDownOpen).ToList())
            box.IsDropDownOpen = false;
        foreach (var viewer in _viewers.Where(v => v.IsVisible && v.WindowState != WindowState.Minimized))
        {
            _hiddenViewers.Add(viewer);
            viewer.Hide();
        }
        ShowInTaskbar = true;
        WindowState = WindowState.Minimized;
    }

    public new void Hide()
    {
        if (_vm.MinimizedToTaskbar) return;
        _vm.StopWatching();
        _vm.KeepExpanded = false;
        _focusTimer.Stop();
        base.Hide();
    }

    /// <summary>Stays hidden, because the first setup is not done.</summary>
    public bool IsHeld { get; set; }

    public void Reveal()
    {
        if (IsHeld || _vm.MinimizedToTaskbar) return;
        // A reply that ends while Skyreach quits still reports its result.
        if (_closed) return;
        _autoHideTimer.Stop();
        if (!IsVisible)
        {
            Show();
            _focusTimer.Start();
        }
        if (KeepPosition) return;
        BringToFront();
        Place();
    }

    /// <summary>The user asks for the overlay, such as in the tray. Opens the full view for a while, wherever the mouse is.</summary>
    public void ShowFull()
    {
        if (IsHeld || _closed) return;
        if (_vm.MinimizedToTaskbar)
        {
            // Native activation can restore on the first click of a double-click.
            _ignoreSecondClickUntil = DateTime.UtcNow.AddMilliseconds(800);
            _vm.MinimizedToTaskbar = false;
            WindowState = WindowState.Normal;
            ShowInTaskbar = false;
            foreach (var viewer in _hiddenViewers.ToArray()) viewer.Show();
            _hiddenViewers.Clear();
            _frontWhileMinimized = 0;
        }
        Reveal();
        if (_vm.AutoHide) ScheduleAutoHide((int)AskedLinger.TotalMilliseconds);
        // First the place of the pet, then the view beside it.
        SetView(expanded: true, content: true);
        var now = DateTime.UtcNow;
        (_openedAt, _openUntil, _attentionUntil) = (now, now + AskedLinger, now + AskedLinger);
    }

    private static readonly TimeSpan AskedLinger = TimeSpan.FromSeconds(10);
    private DateTime _openedAt, _openUntil;

    private nint Handle => TryGetPlatformHandle()?.Handle ?? 0;

    private void BringToFront()
    {
        // Without taking the focus from a game.
        _host.Platform.Desktop.BringToFront(Handle);
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
    }

    private DateTime _checkedAt;
    private nint _raisedOver, _frontWhileMinimized;

    /// <summary>
    /// The overlay has no taskbar button, so nothing else would bring it back when it is minimized, below a game or off the screen.
    /// </summary>
    private void StayVisible(nint foreground)
    {
        var now = DateTime.UtcNow;
        if (now - _checkedAt < CheckEvery) return;
        _checkedAt = now;
        var other = foreground != 0 && !OwnHandles().Contains(foreground);
        if (WindowState == WindowState.Minimized)
        {
            // Show desktop minimizes it too. It stays so until the user goes on in a window.
            var goesOn = other && !_host.Platform.Desktop.IsDesktop(foreground);
            if (goesOn && _frontWhileMinimized == foreground)
            {
                Log.Info("Restoring the minimized overlay");
                BringToFront();
                Place();
            }
            _frontWhileMinimized = goesOn ? foreground : 0;
            return;
        }
        _frontWhileMinimized = 0;
        if (!_host.Platform.Desktop.IsCovered(Handle)) _raisedOver = 0;
        // Once for each window in front, so two windows that both want to be on top do not fight.
        else if (_raisedOver != foreground || foreground == 0)
        {
            Log.Info("The overlay was below another window; bringing it to the front");
            _raisedOver = foreground;
            _host.Platform.Desktop.BringToFront(Handle);
        }
        Place();
    }

    internal TimeSpan CheckEvery = TimeSpan.FromSeconds(1);

    private void ScheduleAutoHide(int delayMs)
    {
        if (_vm.MinimizedToTaskbar || !_vm.AutoHide) return;
        _autoHideTimer.Stop();
        _autoHideTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(delayMs, 1));
        _autoHideTimer.Start();
    }

    private void TryAutoHide()
    {
        if (_vm.MinimizedToTaskbar || !_vm.AutoHide || !IsVisible) return;
        if (!_vm.CanAutoHide || IsPointerOver || Controls.UsageRing.Current != null || IsActive || ImageViewerWindow.IsOpen) { ScheduleAutoHide(3_000); return; }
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

    private (int X, int Y)? MousePosition() => CursorSource != null ? CursorSource() : _host.Platform.Desktop.TryGetCursorPosition(out var x, out var y) ? (x, y) : null;

    internal void UpdateView()
    {
        // A minimized window (Show desktop) reports no real position; changing views then
        // would move the bottom edge.
        if (_vm.MinimizedToTaskbar || !IsVisible || _resizeStart is not null || _move is not null) return;
        var foreground = ForegroundSource?.Invoke() ?? _host.Platform.Desktop.ForegroundWindow();
        if (!KeepPosition) StayVisible(foreground);
        if (WindowState == WindowState.Minimized) return;
        var cursor = MousePosition();
        var moved = cursor != _lastCursor;
        _lastCursor = cursor;
        var now = DateTime.UtcNow;
        if (_vm.NeedsAttention) _attentionUntil = now + AttentionLinger;
        var attention = now < _attentionUntil;
        // Another app became active (Alt+Tab, a taskbar click): the overlay stays on top of
        // everything, so the full view must not cover the window the user switched to.
        var switchedAway = foreground != _lastForeground && foreground != 0 && !OwnHandles().Contains(foreground);
        _lastForeground = foreground;

        if (_vm.IsExpanded)
        {
            // A click in the tray moves the focus once or twice itself.
            if (switchedAway && !_vm.KeepExpanded && now - _openedAt > TimeSpan.FromSeconds(1.5))
            {
                _openUntil = default;
                Log.Info("Another window became active; leaving the full view");
                SetView(expanded: false, content: attention);
                return;
            }
            var inside = cursor is { } c && Inflated(ScreenRect(this), 0.05).Contains(new PixelPoint(c.Item1, c.Item2));
            if (KeepFullView() || inside)
            {
                (_wasInside, _leftBehindAt) = (inside, null);
                // From here on the mouse decides.
                if (inside && _openUntil != default) _openUntil = _attentionUntil = default;
                return;
            }
            if (now < _openUntil) return;
            // The panel became smaller and moved away from under the mouse.
            if (_wasInside && !moved) _leftBehindAt = _stillAt = now;
            _wasInside = false;
            if (!moved) _stillAt = now;
            // Task rows resize as work changes. Do not hold a list open outside
            // the hover area for the conversation's resize grace period.
            if (!_vm.HasTasks && _leftBehindAt is { } since && now - since < TimeSpan.FromSeconds(20) && now - _stillAt < TimeSpan.FromSeconds(3)) return;
            _leftBehindAt = null;
            SetView(expanded: false, content: attention);
            if (_vm.AutoHide) ScheduleAutoHide(attention ? 5_000 : 0);
            return;
        }
        var point = cursor is { } p ? new PixelPoint(p.Item1, p.Item2) : (PixelPoint?)null;
        // Near an edge of the screen the pet makes room for the view. The place it comes from still counts.
        var overPet = point is { } at && (ScreenRect(Pet).Contains(at) || !KeepPosition && _placed && PetHome().Contains(at));
        if (overPet) _overPetAt = now;
        // Expand only when the mouse moves over the small view, not when the view appears under it. Close to it is enough.
        if (point is { } over && !overPet && moved && _vm.IsContentVisible && Grown(ScreenRect(Panel), SmallViewReach).Contains(over))
        {
            SetView(expanded: true, content: true);
            return;
        }
        _vm.OverSmallView = overPet || point is { } here && _vm.IsContentVisible && ScreenRect(Panel).Contains(here);
        // On its way from the pet to the view, the mouse can be over neither for a moment.
        SetView(expanded: false, content: overPet || attention || now - _overPetAt < PetLinger);
    }

    /// <summary>How far around the small view the mouse opens the full one. A pill is slim, so it makes up for that.</summary>
    private double SmallViewReach => IsPill ? 36 : 14;
    internal bool IsPill => Panel.Classes.Contains("pill");

    /// <summary>The small view has nothing to show but what free mic does.</summary>
    private void ShapeSmallView()
    {
        var notices = Notices.Children.Any(c => c.IsVisible);
        Panel.Classes.Set("pill", _vm.FitsText && SmallFreeMic.IsVisible && SmallView.Children.Count(c => c.IsVisible) == 1 && !notices && !TaskList.IsVisible);
        Notices.Classes.Set("belowTasks", TaskList.IsVisible && !_vm.IsExpanded);
        Notices.Classes.Set("empty", !notices);
    }
    private static readonly TimeSpan PetLinger = TimeSpan.FromMilliseconds(700);
    private DateTime _overPetAt;

    private PixelRect Grown(PixelRect rect, double by)
    {
        var d = (int)Math.Round(by * DesktopScaling);
        return new PixelRect(rect.X - d, rect.Y - d, rect.Width + 2 * d, rect.Height + 2 * d);
    }

    /// <summary>Keep the full view while pinned, while a menu or the usage popup is open, or while a message is being written.</summary>
    internal bool KeepFullView() =>
        _vm.HasPinnedPrompt || _vm.KeepExpanded || _vm.EditingDraft || _vm.VisibleTasks.Any(t => t.EditingAssignment) || ModelMenu.IsOpen || _audioMenu.IsOpen || MicrophonePicker.Flyout?.IsOpen == true
        || Controls.UsageRing.Current != null || ImageViewerWindow.IsOpen
        || _vm.HasRecording || _vm.HasAttachments || _vm.ComposerText.Trim().Length > 0;

    private void SetView(bool expanded, bool content)
    {
        content |= expanded;
        if (expanded || !content) _vm.OverSmallView = false;
        if (!expanded) Controls.UsageRing.Current?.Close();
        if (expanded == _vm.IsExpanded && content == _vm.IsContentVisible) return;
        using var hold = HoldPet();
        // With only the pet showing, narrow the window to it so the empty space beside it
        // does not take the clicks meant for what is underneath.
        if (!content && _vm.IsContentVisible)
        {
            _contentWidth = ChosenWidth;
            MinWidth = 0;
            Width = Pet.Width;
        }
        else if (content && !_vm.IsContentVisible)
        {
            ChooseSides();
            FitWidth();
        }
        _vm.IsContentVisible = content;
        _vm.IsExpanded = expanded;
        FollowPin();
        if (!KeepPosition && IsVisible)
        {
            // Size and place change together, so the pet stays where it is on the screen.
            UpdateLayout();
            Place();
        }
        if (expanded) ScrollReplyToEnd();
        else FollowVoice();
    }

    /// <summary>
    /// Keeps the pet in view while the window around it changes, until the result is disposed. A window changes its place at once and its picture
    /// a moment later, or the other way round, and in between the pet would flash above or below its place. So a still picture of it stands there
    /// meanwhile, and the window is empty while it moves.
    /// </summary>
    private IDisposable? HoldPet()
    {
        if (KeepPosition || !_placed || _closed || !IsVisible || WindowState == WindowState.Minimized || Pet.Bounds.Width <= 0) return null;
        var size = InPixels(Pet.Bounds.Width, Pet.Bounds.Height);
        using var picture = new RenderTargetBitmap(size, new Vector(96, 96) * DesktopScaling);
        picture.Render(Pet);
        var pixels = new byte[size.Width * size.Height * 4];
        var pinned = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { picture.CopyPixels(new PixelRect(size), pinned.AddrOfPinnedObject(), pixels.Length, size.Width * 4); }
        finally { pinned.Free(); }
        var at = Pet.PointToScreen(default);
        if (_host.Platform.Desktop.HoldPicture(Handle, at.X, at.Y, size.Width, size.Height, pixels) is not { } held) return null;
        Root.Opacity = 0;
        _host.Platform.Desktop.DrawNow(Handle);
        _host.Platform.Desktop.WaitForScreen();
        return new PetHold(this, held);
    }

    private sealed class PetHold(OverlayWindow window, IDisposable held) : IDisposable
    {
        public void Dispose()
        {
            using (held)
            {
                window.Root.Opacity = 1;
                window._host.Platform.Desktop.DrawNow(window.Handle);
                window._host.Platform.Desktop.WaitForScreen();
            }
        }
    }

    /// <summary>Not wider than the room beside the pet, which would push the pet away. The chosen width stays for another place.</summary>
    private void FitWidth()
    {
        if (_pinned != null)
        {
            FitPinned();
            return;
        }
        MinWidth = NarrowestView;
        var chosen = Math.Min(_contentWidth > 0 ? _contentWidth : 700, ScreenWidth);
        // Near the edge of the screen it gets narrower, but the pet only changes its place beside it for a width that was chosen.
        var least = chosen < NarrowView ? NarrowestView : BesideWidth;
        Width = _openedWidth = Math.Clamp(Math.Min(chosen, WidestView(least)), least, MaxWidth);
    }

    /// <summary>The size of the pinned view, without the margins around it: what it had when it was pinned, or what the user chose since.
    /// It can be smaller for a while on a screen without the room.</summary>
    private Size? _pinned;
    /// <summary>The height from the last run, for a view that is still pinned.</summary>
    private double _savedHeight;
    private const double RootMargins = 20, DefaultHeight = 600, MinExpanded = 400;
    // The existing setting stores the conversation portion, excluding the surrounding controls.
    private const double ViewChrome = 228;
    private double _automaticHeight = DefaultHeight;
    private double? _dragHeight;

    internal static double ExpandedHeight(double requested, double available = double.PositiveInfinity) =>
        Math.Min(Math.Max(0, available), Math.Max(requested > 0 ? requested : DefaultHeight, MinExpanded));

    private void FollowPin()
    {
        var pinned = _vm.KeepExpanded && _vm.IsExpanded;
        if (_closed || pinned == _pinned.HasValue) return;
        if (pinned)
        {
            UpdateLayout();
            var height = _savedHeight > 0 ? _savedHeight + RootMargins : Root.Bounds.Height + RootMargins;
            _pinned = new Size(Width, ExpandedHeight(height) - RootMargins);
            FitPinned();
        }
        else
        {
            _pinned = null;
            Root.MaxHeight = double.PositiveInfinity;
        }
        _savedHeight = 0;
        FitConversation();
        _geometryTimer.Start();
    }

    private void FitPinned()
    {
        if (_pinned is not { } size) return;
        var width = Math.Min(size.Width, ScreenWidth);
        _contentWidth = ChosenWidth;
        MinWidth = NarrowestView;
        Width = _openedWidth = Math.Clamp(width, width < NarrowView ? NarrowestView : BesideWidth, MaxWidth);
        FitConversation();
    }

    internal void FollowScreens()
    {
        if (_pinned != null) FitPinned();
        else FitConversation();
        UpdateLayout();
        Place();
    }

    private void FitConversation()
    {
        if (_closed) return;
        PanelContent.Fills = _vm.IsExpanded;
        if (!_vm.IsExpanded)
        {
            Root.MaxHeight = double.PositiveInfinity;
            return;
        }

        // Only chat content drives automatic growth. Switching lists, opening details and
        // editing a draft all share the space inside the existing window.
        if (!_vm.HasOpenTask && !_vm.IsDictating && !_vm.HasRecording && !_vm.HasAttachments && !_vm.IsTakingSpeech && _vm.BoxIsEmpty)
            _automaticHeight = Math.Max(DefaultHeight, (_vm.HasConversation ? Transcript.DesiredSize.Height : 0) + ViewChrome);
        var saved = _host.Settings.ExpandedReplyHeight;
        var requested = _pinned is { } size ? size.Height + RootMargins :
            _dragHeight ?? (saved > 0 ? saved + ViewChrome : _automaticHeight) + PetRow;
        var available = double.PositiveInfinity;
        if (!KeepPosition && _placed && ScreenAt(PetHome().Center) is { } screen)
        {
            available = Math.Floor(screen.WorkingArea.Height / DesktopScaling);
            if (_pinned == null)
                available = Math.Min(available, Math.Max(MinExpanded, Math.Floor(HeightFrom(_petOnTop, screen) / DesktopScaling)));
        }
        PanelContent.TotalHeight = ExpandedHeight(requested - PetRow, available - PetRow);
        // OverlayContent fills this space, but SizeToContent can offer less than the work area.
        Root.MaxHeight = Math.Max(0, PanelContent.TotalHeight + PetRow - RootMargins);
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

    private WindowRegionPart[] _windowRegion = [];

    private void UpdateWindowRegion()
    {
        if (_closed || !IsVisible || WindowState == WindowState.Minimized) return;
        // The fit-to-text panel can change size without resizing the window. Keep
        // the whole pet target and the transparent grips outside the panel edge.
        var scale = DesktopScaling;
        ReadOnlySpan<Control> controls = [Pet, Panel, TopGrip, CornerGrip, ResizeGrip];
        Span<WindowRegionPart> parts = stackalloc WindowRegionPart[controls.Length];
        var count = 0;
        foreach (var control in controls)
        {
            if (!control.IsVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0 ||
                control.TranslatePoint(default, this) is not { } at) continue;
            parts[count++] = new(
                (int)Math.Floor(at.X * scale), (int)Math.Floor(at.Y * scale),
                (int)Math.Ceiling((at.X + control.Bounds.Width) * scale),
                (int)Math.Ceiling((at.Y + control.Bounds.Height) * scale),
                control == Panel ? (int)Math.Round(Panel.CornerRadius.TopLeft * scale) : 0);
        }
        if (count == 0 || parts[..count].SequenceEqual(_windowRegion)) return;
        // SetWindowRgn can itself cause a layout pass.
        _windowRegion = parts[..count].ToArray();
        if (!_host.Platform.Desktop.SetOverlayRegion(Handle, _windowRegion)) _windowRegion = [];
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
                if (_pinned is { } pinned) _pinned = pinned.WithHeight(ExpandedHeight(_automaticHeight) + PetRow - RootMargins);
                FitConversation();
                e.Handled = true;
                return;
            }
            _resizeStart = new ResizeDrag(this.PointToScreen(e.GetPosition(this)), Bounds.Width,
                Root.Bounds.Height, horizontal, vertical);
            e.Pointer.Capture(grip);
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (_resizeStart is not { } drag) return;
            var at = this.PointToScreen(e.GetPosition(this));
            if (drag.Horizontal)
            {
                var wanted = Math.Clamp(drag.Width + (_petOnRight ? drag.Start.X - at.X : at.X - drag.Start.X) / DesktopScaling, MinWidth, WidestView(drag.Width));
                Width = wanted < NarrowView ? wanted : Math.Max(wanted, BesideWidth);
            }
            // Dragging away from the pet makes it taller; the edge at the pet stays where it is.
            var height = drag.Height + (_petOnTop ? at.Y - drag.Start.Y : drag.Start.Y - at.Y) / DesktopScaling;
            if (_pinned is { } pinned)
            {
                if (drag.Vertical) pinned = pinned.WithHeight(ExpandedHeight(height + RootMargins) - RootMargins);
                if (drag.Horizontal) pinned = pinned.WithWidth(Width);
                _pinned = pinned;
                FitPinned();
            }
            else if (drag.Vertical)
            {
                _dragHeight = ExpandedHeight(height + RootMargins);
                FitConversation();
            }
        };
        grip.PointerReleased += (_, e) => EndResize(e.Pointer);
        grip.PointerCaptureLost += (_, _) => EndResize(null);
    }

    private void EndResize(IPointer? pointer)
    {
        if (_resizeStart is not { } drag) return;
        _resizeStart = null;
        pointer?.Capture(null);
        if (drag.Vertical && _dragHeight != null)
            _host.Store.Update(s => s.ExpandedReplyHeight = (int)Math.Round(PanelContent.TotalHeight - ViewChrome));
        _dragHeight = null;
        _geometryTimer.Start();
    }

    /// <summary>A move of the overlay: where the mouse, the window and the pet were, and what is dragged.</summary>
    private sealed record MoveDrag((int X, int Y) Cursor, PixelPoint Position, PixelPoint Home, bool ByPet)
    {
        public int LastX { get; set; } = Cursor.X;
    }
    private MoveDrag? _move;
    private bool _moved, _takingAlong;

    /// <summary>
    /// Empty header space and the pet move the overlay. Not with the window move of Windows, which goes beyond the screen.
    /// </summary>
    private void WireDrag(Control grip)
    {
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            // Buttons handle their own clicks.
            if (grip == Header && e.Source is Visual source && source != Header) return;
            if (_vm.IsLocked)
            {
                if (grip == Pet) SetView(expanded: true, content: true);
                return;
            }
            if (MousePosition() is not { } cursor) return;
            (_move, _moved) = (new MoveDrag(cursor, Position, HomeOf(Position), grip == Pet), false);
            e.Pointer.Capture(grip);
            e.Handled = true;
        };
        grip.PointerMoved += (_, _) => MoveWithMouse();
        grip.PointerReleased += (_, e) =>
        {
            if (_move == null) return;
            MoveWithMouse();
            EndMove(clicked: true);
            e.Pointer.Capture(null);
        };
        grip.PointerCaptureLost += (_, _) => EndMove(clicked: false);
    }

    private void MoveWithMouse()
    {
        if (_move is not { } move || MousePosition() is not { } cursor) return;
        var (dx, dy) = (cursor.X - move.Cursor.X, cursor.Y - move.Cursor.Y);
        if (!_moved)
        {
            // A hand that shakes a little still clicks.
            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) < 4 * DesktopScaling) return;
            _moved = true;
            if (move.ByPet)
            {
                ChatUsageRing.Close();
                // The full view comes along. The small one is only there while the mouse rests on the pet.
                if (!_vm.IsExpanded) SetView(expanded: false, content: false);
            }
        }
        // Position follows the original grab point, but facing follows the latest horizontal step.
        if (move.ByPet && (cursor.X != move.LastX || Pet.DragAnimation is null))
        {
            var direction = cursor.X < move.LastX ? "running-left" : "running-right";
            if (Pet.DragAnimation != direction) Pet.DragAnimation = direction;
            move.LastX = cursor.X;
        }
        PixelPoint Moved(PixelPoint from) => new(from.X + dx, from.Y + dy);
        // Onto another screen once the mouse is there.
        if (ScreenAt(new PixelPoint(cursor.X, cursor.Y)) is not { } screen) return;
        _home = move.ByPet ? Inside(Moved(move.Home), PetOnlySize, screen.Bounds) : HomeOf(Inside(Moved(move.Position), WindowSize, screen.Bounds));
        // Another screen can have less room, or enough again.
        if (_pinned != null && !move.ByPet) FollowScreens();
        if (move.ByPet && _vm.IsExpanded) TakeViewAlong();
        else Place();
    }

    /// <summary>
    /// The full view goes where the pet goes, and is there as it would open there. A window changes its place and size at once, but its picture a
    /// moment later. So another picture comes first, or the pet would flash at the wrong end of the window or be cut off.
    /// </summary>
    private void TakeViewAlong()
    {
        var before = (_petOnRight, _petOnTop, WindowSize);
        var (replyAtEnd, taskAtEnd) = (IsAtEnd(ReplyScroller), _vm.TaskIsRunning && TaskTextAtEnd);
        _takingAlong = true;
        _contentWidth = ChosenWidth;
        ChooseSides();
        FitWidth();
        FitConversation();
        // The window does not get lower with the view, only once the mouse rests. The rest of it below the view is empty.
        if (Bounds.Height > MinHeight + 1) MinHeight = Bounds.Height;
        _trimTimer.Stop();
        _trimTimer.Start();
        UpdateLayout();
        // Someone who reads the end goes on seeing it with less room.
        if (replyAtEnd) ReplyScroller.ScrollToEnd();
        if (taskAtEnd) TaskScroller.ScrollToEnd();
        UpdateLayout();
        _takingAlong = false;
        Place(pictureFirst: before != (_petOnRight, _petOnTop, WindowSize));
    }

    /// <summary>Takes the empty rest of the window away, once the picture without it is there. The view can have changed since the last step.</summary>
    private void TrimHeight()
    {
        _trimTimer.Stop();
        if (_closed) return;
        _host.Platform.Desktop.DrawNow(Handle);
        MinHeight = 0;
        UpdateLayout();
        Place();
    }

    private void EndMove(bool clicked)
    {
        if (_move is not { } move) return;
        _move = null;
        Pet.DragAnimation = null;
        if (_moved)
        {
            _geometryTimer.Start();
            // There can be more or less room now.
            if (_vm.IsExpanded) FitConversation();
        }
        else if (move.ByPet && clicked) SetView(expanded: true, content: true);
    }

    /// <summary>Left, Backspace and Right that are down. Windows repeats a held key, and a repeated one does not go back or forward.</summary>
    private readonly HashSet<Key> _heldBackKeys = [];

    private void OnBackKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Back or Key.Right) || !_heldBackKeys.Add(e.Key) || e.Handled || e.KeyModifiers != KeyModifiers.None) return;
        if (e.Source is Visual source && source.FindAncestorOfType<TextBox>(includeSelf: true) is { } box && HasEffect(box, e.Key)) return;
        // The shortcuts of Skyreach work beside the window, so the same press would do two things.
        var name = e.Key switch { Key.Left => "Left", Key.Right => "Right", _ => "Backspace" };
        if (_host.HotkeyBindings().Values.Any(shortcut => _host.Platform.Hotkeys.Conflict(shortcut, name))) return;
        if (e.Key == Key.Right ? !UsesRight(e.Source) && GoForward(e.Source) : GoBack(e.Source)) e.Handled = true;
    }

    /// <summary>In the main view these change their value with the key, as they do with Left.</summary>
    private static bool UsesRight(object? source) =>
        source is Visual visual && visual.GetSelfAndVisualAncestors().Any(v => v is Slider or ComboBox or ListBox or NumericUpDown or TreeView);

    /// <summary>Whether Left, Backspace or Right moves the caret, removes text or a selection, or belongs to an input method.</summary>
    private bool HasEffect(TextBox box, Key key) =>
        box == Input && _vm.IsComposing || box.SelectionStart != box.SelectionEnd
        || (key == Key.Right ? box.CaretIndex < (box.Text?.Length ?? 0) : box.CaretIndex > 0) && !(key == Key.Back && box.IsReadOnly);

    /// <summary>From the details of a task to the conversation. False when they are not in view, or when a menu or popup got the input.</summary>
    private bool GoBack(object? source)
    {
        if (!_vm.HasOpenTask || !_vm.IsExpanded || source is Visual visual && GetTopLevel(visual) != this) return false;
        _vm.CloseTaskCommand.Execute(null);
        return true;
    }

    /// <summary>From the conversation back to the details that were open last. False in the same cases, and when there is nothing to open.</summary>
    private bool GoForward(object? source) => _vm.IsExpanded && !(source is Visual visual && GetTopLevel(visual) != this) && _vm.ReopenTask();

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
        Dispatcher.UIThread.Post(() =>
        {
            if (!_vm.IsExpanded || !_readsReplyEnd || Transcript.IsSelecting) return;
            // The end is only known once the new text has its lines.
            UpdateLayout();
            ReplyScroller.ScrollToEnd();
        }, DispatcherPriority.Background);
    }

    /// <summary>Where the last scrolling of the conversation went, whatever its size did since.</summary>
    private bool _readsReplyEnd = true, _readsTaskEnd;

    private static bool IsAtEnd(ScrollViewer scroller) => scroller.Offset.Y >= scroller.Extent.Height - scroller.Viewport.Height - 24;
    private bool TaskTextAtEnd => IsAtEnd(TaskScroller);

    /// <summary>Progress is read from its end and a result from its start. New progress only moves the view of someone who reads the end.</summary>
    private void ScrollTaskDetails(bool isNew)
    {
        // The new text is not laid out yet, so this is still the place in the old one.
        var atEnd = TaskTextAtEnd;
        if (isNew) TaskTranscript.ClearSelection();
        else if (!atEnd || TaskTranscript.IsSelecting)
        {
            _readsTaskEnd = atEnd;
            return;
        }
        var toEnd = !isNew || _vm.TaskIsRunning;
        _readsTaskEnd = toEnd;
        Dispatcher.UIThread.Post(() =>
        {
            if (toEnd) TaskScroller.ScrollToEnd();
            else TaskScroller.ScrollToHome();
        }, DispatcherPriority.Background);
    }

    private static string KeyLabel(string key) => key.Length > 0 ? HotkeyLabel.Of(key) : T("Not set");

    private void UpdateKeycaps()
    {
        TalkKey.Text = KeyLabel(_host.Settings.HotkeyTalk);
        FreeMicKey.Text = KeyLabel(_host.Settings.HotkeyFreeMic);
    }

    // ------------------------------------------------------------------
    // Menus

    private readonly ContextMenu _audioMenu = new();
    internal event Action? VirtualMicSettingsRequested;

    private void BuildAudioMenu()
    {
        _audioMenu.Items.Clear();
        _audioMenu.Items.Add(new MenuItem { Header = T("Audio device"), IsEnabled = false });
        void Add(string label, PhoneSpeech? target, bool selected, bool available)
        {
            var item = new MenuItem { Header = label, ToggleType = MenuItemToggleType.Radio,
                GroupName = "audio", IsChecked = selected, IsEnabled = available && !_vm.SwitchingAudio };
            var epoch = _vm.AudioEpoch;
            var confirm = !selected && _vm.RecordingNow;
            var choose = item;
            if (confirm)
            {
                choose = new MenuItem { Header = T("Cancel recording and switch") };
                item.Items.Add(choose);
            }
            choose.Click += (_, _) =>
            {
                if (epoch == _vm.AudioEpoch && (confirm || !_vm.RecordingNow)) _vm.SelectAudio(target);
            };
            _audioMenu.Items.Add(item);
        }
        if (!_vm.HasPhoneAudioControl) Add(T("Phone (disconnected)"), null, false, false);
        foreach (var phone in _vm.ConnectedPhones)
            Add($"{T("Phone")} · {phone.DeviceName}", phone, phone.AudioOwner == "phone", phone.SupportsRelease);
        Add(T("Computer"), null, _vm.PcAudio, _vm.PcAudio || _vm.CanSwitchAudio);
        _audioMenu.Items.Add(new Separator());
        _audioMenu.Items.Add(new MenuItem { Header = T("Settings"), Command = _vm.OpenSettingsCommand });
    }

    private void BuildModelMenu()
    {
        if (ModelMenu is null) return;
        _modelItems.Clear();
        _modelItems.Add(new MenuItem { Header = T("Agent"), IsEnabled = false });
        foreach (var provider in ChatProviders.All)
        {
            var agent = new MenuItem { Header = provider.Name, ToggleType = MenuItemToggleType.Radio, GroupName = "agent", IsChecked = provider.Id == _host.Provider.Id };
            agent.Click += (_, _) => _vm.SelectAgent(provider);
            _modelItems.Add(agent);
        }
        _modelItems.Add(new Separator());
        _modelItems.Add(new MenuItem { Header = T("Model"), IsEnabled = false });
        var state = _vm.ModelState;
        if (state.Models.Count == 0 || _vm.ModelLoadError.Length > 0)
        {
            _modelItems.Add(new MenuItem { Header = T(_vm.ModelLoadError.Length > 0 ? _vm.ModelLoadError : "Loading models…"), IsEnabled = false });
        }
        foreach (var model in state.Models)
        {
            var item = new MenuItem
            {
                Header = model.Badge.Length > 0 ? $"{model.Label}  ·  {model.Badge}" : AgentModelPicker.Title(model),
                IsEnabled = model.Available,
                ToggleType = MenuItemToggleType.Radio,
                GroupName = "model",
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

    // The pet has a place on the screen, and the views open beside it, to the side and up or down where there is room. They only move
    // the pet when they fit nowhere, and it is back at its place when they close.

    // A view as wide as a phone is the narrowest one. Below the second width the pet stands under or over the panel, which then has all of the width.
    private const double NarrowestView = 360, NarrowView = 520;
    // Beside the pet, keep at least the conversation space of a 520-wide view with a 92-wide pet.
    private double BesideWidth => NarrowView + Math.Max(0, Pet.Width - 92);

    private bool _petInRow;
    /// <summary>How much of the height the pet takes from the panel. It reaches a little over its edge.</summary>
    private double PetRow => _petInRow ? Pet.Height - 12 : 0;

    private double ScreenWidth => !KeepPosition && _placed && ScreenAt(PetHome().Center) is { } screen ? screen.Bounds.Width / DesktopScaling : double.PositiveInfinity;

    /// <summary>Moves the panel beside the pet, or above or below it. The pet keeps its corner of the window.</summary>
    private void FollowWidth()
    {
        var inRow = _vm.IsContentVisible && Width < BesideWidth;
        if (inRow == _petInRow) return;
        _petInRow = inRow;
        ShowSide(_petOnRight, _petOnTop, always: true);
        FitConversation();
    }

    private void SetPetHeight(int height)
    {
        Pet.Height = Math.Clamp(height, 70, 320);
        Pet.Width = Math.Round(Pet.Height * 0.92);
        if (_petInRow) ShowSide(_petOnRight, _petOnTop, always: true);
    }

    private void ZoomPet(object? sender, PointerWheelEventArgs e)
    {
        var at = e.GetPosition(Pet);
        if (e.Delta.Y == 0 || !new Rect(Pet.Bounds.Size).Contains(at)) return;
        e.Handled = true;
        var before = PetOnlySize;
        SetPetHeight((int)Pet.Height + Math.Sign(e.Delta.Y) * 10);
        var after = PetOnlySize;
        if (before == after) return;

        // Keep the point under the wheel fixed, even with the panel open to the left or below.
        _home = new(_home.X + (int)Math.Round((before.Width - after.Width) * at.X / Pet.Bounds.Width),
                    _home.Y + (int)Math.Round((before.Height - after.Height) * at.Y / Pet.Bounds.Height));
        if (!_vm.IsContentVisible) Width = Pet.Width;
        else
        {
            _contentWidth = ChosenWidth;
            FitWidth();
            if (_vm.IsExpanded) FitConversation();
        }
        UpdateLayout();
        Place();
        _geometryTimer.Start();
    }

    // The window with only the pet: its top left corner in screen pixels.
    private PixelPoint _home;
    private PixelPoint _placedAt;
    // The corner of the views' window with the pet: at the bottom left unless one of these is set.
    private bool _petOnRight, _petOnTop;

    private PixelSize InPixels(double width, double height) => new((int)Math.Ceiling(width * DesktopScaling), (int)Math.Ceiling(height * DesktopScaling));
    // Root adds 4 above and 16 below, less the pet's 6-pixel bottom overlap.
    private PixelSize PetOnlySize => InPixels(Pet.Width, Pet.Height + 14);
    /// <summary>What the view needs. The window can be higher while the pet is dragged.</summary>
    private PixelSize WindowSize => InPixels(Bounds.Width, Root.DesiredSize.Height);
    /// <summary>Where the window with only the pet is, for the window as it is now at a position.</summary>
    private PixelPoint HomeOf(PixelPoint position) =>
        new(position.X + (_petOnRight ? WindowSize.Width - PetOnlySize.Width : 0), position.Y + (_petOnTop ? 0 : WindowSize.Height - PetOnlySize.Height));

    /// <summary>Where the pet is while no view is open.</summary>
    private PixelRect PetHome() => new(new PixelPoint(_home.X, _home.Y + (int)(4 * DesktopScaling)), InPixels(Pet.Width, Pet.Height));

    /// <summary>How high a view beside the pet can get, in pixels.</summary>
    private int HeightFrom(bool top, Avalonia.Platform.Screen screen) => top ? screen.WorkingArea.Bottom - _home.Y : _home.Y + PetOnlySize.Height - screen.WorkingArea.Y;
    /// <summary>And how wide.</summary>
    private int WidthFrom(bool right, Avalonia.Platform.Screen screen) => right ? _home.X + PetOnlySize.Width - screen.Bounds.X : screen.Bounds.Right - _home.X;

    /// <summary>
    /// The views open to the right of the pet until its middle is past three quarters of the screen, and up unless that has too little room for a
    /// conversation. Only call it while no view is open or the pet is dragged: the pet stays where it is, but an open panel jumps to its other side.
    /// </summary>
    private void ChooseSides()
    {
        if (KeepPosition || !_placed || ScreenAt(PetHome().Center) is not { } screen) return;
        var usual = DefaultHeight * DesktopScaling;
        var past = PetHome().Center.X - (screen.Bounds.X + screen.Bounds.Width * 3 / 4);
        if (!_vm.IsContentVisible)
        {
            var (up, down) = (HeightFrom(false, screen), HeightFrom(true, screen));
            ShowSide(past > 0, top: up < usual && down > up);
            return;
        }
        // An open view jumps only when the pet is well past the limit, not back and forth with a hand that shakes there. And it does so before it
        // has to get narrower, as long as the other side has the room.
        var slack = 30 * DesktopScaling;
        bool Jumps(double here, double there, double needed, bool belongsThere) => here < needed ? there > here + slack : belongsThere && there >= needed + slack;
        ShowSide(
            _petOnRight ^ Jumps(WidthFrom(_petOnRight, screen), WidthFrom(!_petOnRight, screen), _contentWidth * DesktopScaling, _petOnRight ? past < -slack : past > slack),
            _petOnTop ^ Jumps(HeightFrom(_petOnTop, screen), HeightFrom(!_petOnTop, screen), usual, belongsThere: _petOnTop));
    }

    /// <summary>The screen at a point, or the closest one.</summary>
    private Avalonia.Platform.Screen? ScreenAt(PixelPoint point)
    {
        static long Distance(PixelRect rect, PixelPoint p)
        {
            long dx = Math.Max(0, Math.Max(rect.X - p.X, p.X - rect.Right + 1)), dy = Math.Max(0, Math.Max(rect.Y - p.Y, p.Y - rect.Bottom + 1));
            return dx * dx + dy * dy;
        }
        return Screens.All.MinBy(s => Distance(s.Bounds, point)) ?? Screens.Primary;
    }

    /// <summary>The position of a window, moved so that all of the window is on the screen.</summary>
    private static PixelPoint Inside(PixelPoint position, PixelSize size, PixelRect screen) =>
        new(Math.Max(screen.X, Math.Min(position.X, screen.Right - size.Width)), Math.Max(screen.Y, Math.Min(position.Y, screen.Bottom - size.Height)));

    /// <summary>Puts the window where the pet is at its place, all of it on the screen. It grows away from the pet.</summary>
    private void Place(bool pictureFirst = false)
    {
        if (KeepPosition || !_placed || _closed || WindowState == WindowState.Minimized || Bounds.Height <= 0) return;
        if (ScreenAt(PetHome().Center) is not { } screen) return;
        var pet = PetOnlySize;
        _home = Inside(_home, pet, screen.Bounds);
        if (!_vm.IsContentVisible) ChooseSides();
        var size = WindowSize;
        _placedAt = Inside(new(_home.X + (_petOnRight ? pet.Width - size.Width : 0), _home.Y + (_petOnTop ? 0 : pet.Height - size.Height)), size, _vm.IsExpanded ? screen.WorkingArea : screen.Bounds);
        if (Position == _placedAt) return;
        if (pictureFirst) _host.Platform.Desktop.DrawNow(Handle);
        Position = _placedAt;
    }

    /// <summary>Something else moved the window, such as Windows with a shortcut.</summary>
    private void FollowPosition()
    {
        if (KeepPosition || !_placed || _move != null || Position == _placedAt || WindowState == WindowState.Minimized) return;
        // Windows moves a minimized window first and reports the state after it. Its small title can be on the screen.
        if (_host.Platform.Desktop.IsMinimized(Handle)) return;
        var rect = new PixelRect(Position, WindowSize);
        if (!Screens.All.Any(s => s.Bounds.Intersects(rect))) return;
        _home = HomeOf(Position);
        _placedAt = Position;
    }

    /// <summary>How wide the view can get beside the pet, but at least what it is now.</summary>
    private double WidestView(double now)
    {
        if (KeepPosition || ScreenAt(PetHome().Center) is not { } screen) return MaxWidth;
        return Math.Clamp(Math.Max(WidthFrom(_petOnRight, screen) / DesktopScaling, now), MinWidth, MaxWidth);
    }

    /// <summary>The corner of the pet, with the panel beside it and the grips on the edges away from it. The pet's place on the screen does not change.</summary>
    internal void ShowSide(bool right, bool top, bool always = false)
    {
        if (!always && (right, top) == (_petOnRight, _petOnTop)) return;
        (_petOnRight, _petOnTop) = (right, top);
        var (outer, edge) = (right ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Right, top ? Avalonia.Layout.VerticalAlignment.Bottom : Avalonia.Layout.VerticalAlignment.Top);
        Root.ColumnDefinitions = new ColumnDefinitions(right ? "*,Auto" : "Auto,*");
        Root.Margin = right ? new Thickness(14, 4, 0, 16) : new Thickness(0, 4, 14, 16);
        Grid.SetColumn(Pet, right ? 1 : 0);
        Pet.VerticalAlignment = top ? Avalonia.Layout.VerticalAlignment.Top : Avalonia.Layout.VerticalAlignment.Bottom;
        Pet.Margin = right ? new Thickness(-14, 0, 0, -6) : new Thickness(0, 0, -14, -6);
        foreach (var part in new Control[] { Panel, TopGrip, CornerGrip, ResizeGrip })
        {
            Grid.SetColumn(part, right || _petInRow ? 0 : 1);
            Grid.SetColumnSpan(part, _petInRow ? 2 : 1);
        }
        Panel.Margin = _petInRow ? new Thickness(right ? 0 : 4, top ? PetRow : 8, right ? 4 : 0, top ? 0 : PetRow) : new Thickness(0, 8, 0, 0);
        Panel.Classes.Set("petOnRight", right);
        CornerGrip.HorizontalAlignment = ResizeGrip.HorizontalAlignment = outer;
        TopGrip.VerticalAlignment = CornerGrip.VerticalAlignment = edge;
        TopGrip.Margin = top ? new Thickness(24, 0, 24, -4) : new Thickness(24, 4, 24, 0);
        CornerGrip.Margin = new Thickness(right ? -4 : 0, top ? 0 : 4, right ? 0 : -4, top ? -4 : 0);
        ResizeGrip.Margin = new Thickness(right ? -4 : 0, top ? 20 + PetRow : 30, right ? 0 : -4, top ? 20 : 20 + PetRow);
        CornerGrip.Cursor = new Cursor((right, top) switch
        {
            (false, false) => StandardCursorType.TopRightCorner,
            (true, false) => StandardCursorType.TopLeftCorner,
            (false, true) => StandardCursorType.BottomRightCorner,
            _ => StandardCursorType.BottomLeftCorner
        });
    }

    private void RestoreGeometry()
    {
        if (_host.Settings.WindowGeometry is [var x, var y, var width, var height])
        {
            Width = Math.Clamp(width / DesktopScaling, MinWidth, MaxWidth);
            if (_vm.KeepExpanded) _savedHeight = height / DesktopScaling - RootMargins;
            _home = new(x, y + height - PetOnlySize.Height);
            // A version before the sides were automatic saved the window of a pet at its right end.
            if (_host.Settings.PetWasOnRight) _home = new(x + width - PetOnlySize.Width, _home.Y);
            _host.Settings.PetWasOnRight = false;
        }
        else
        {
            if (Screens.Primary is not { } screen) return;
            // First run: bottom centre of the primary screen, above the taskbar.
            var area = screen.WorkingArea;
            _home = new(area.X + (area.Width - (int)(Width * screen.Scaling)) / 2, area.Bottom - (int)(40 * screen.Scaling) - PetOnlySize.Height);
        }
        ChooseSides();
        // The old setting for the side is gone from the file with the next save, so the place has to be in it too.
        _geometryTimer.Start();
        UpdateLayout();
        Place();
    }

    private void SaveGeometry()
    {
        if (_host is null || !IsVisible || KeepPosition || !_placed || WindowState == WindowState.Minimized) return;
        // The place of the pet, as the lower left corner of a window with the size of the views.
        // A pinned view comes back with its size, whatever this screen has room for.
        var (width, height) = _pinned is { } pinned
            ? (InPixels(pinned.Width, 0).Width, InPixels(0, pinned.Height + RootMargins).Height)
            : (InPixels(ChosenWidth, 0).Width, WindowSize.Height);
        var geometry = new List<int> { _home.X, _home.Y + PetOnlySize.Height - height, width, height };
        var heightDip = (int)Pet.Height;
        if (!geometry.SequenceEqual(_host.Settings.WindowGeometry) || heightDip != _host.Settings.PetHeight)
            _host.Store.Update(s => (s.WindowGeometry, s.PetHeight) = (geometry, heightDip));
    }
}

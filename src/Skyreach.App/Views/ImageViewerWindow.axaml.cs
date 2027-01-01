using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Skyreach.App.Controls;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Views;

/// <summary>
/// Shows the pictures of a conversation, a task or a document one at a time, as large as the window allows. There is only one viewer:
/// another picture takes the place of the one in it. The wheel zooms at the pointer, dragging pans, a double click switches between
/// the fitted and the actual size, the arrow keys and the side buttons of the mouse go through the pictures, and Esc closes it.
/// </summary>
public sealed partial class ImageViewerWindow : Window
{
    private const double MinScale = 0.05, MaxScale = 16, WheelStep = 1.2;
    /// <summary>How much of the screen a new viewer takes.</summary>
    private const double ScreenShare = 0.8;
    private static readonly Cursor Move = new(StandardCursorType.SizeAll);

    private static ImageViewerWindow? _current;

    private IReadOnlyList<ChatPicture> _pictures = [];
    private int _index;
    private Bitmap? _bitmap;
    private bool _ownsBitmap;
    private Bitmap? _copying;
    private IDisposable? _copyFeedback;
    private double _scale = 1, _fitScale = 1;
    private Point _offset;
    private Point? _dragFrom;
    private bool _dragged;
    private bool _fitted = true;

    /// <summary>Whether a viewer is open; the overlay stays as it is meanwhile. A minimized one is put away.</summary>
    public static bool IsOpen => _current is { WindowState: not WindowState.Minimized };

    public ImageViewerWindow()
    {
        InitializeComponent();
        PreviousButton.Click += (_, _) => Turn(-1);
        NextButton.Click += (_, _) => Turn(1);
        ZoomOutButton.Click += (_, _) => ZoomAtCenter(1 / WheelStep);
        ZoomInButton.Click += (_, _) => ZoomAtCenter(WheelStep);
        FitButton.Click += (_, _) => Fit();
        ActualSizeButton.Click += (_, _) => SetScale(1, StageCenter());
        CopyButton.Click += async (_, _) => await CopyPictureAsync(Clipboard);
        // Their roles only tell Windows what they are, for its snap layouts. The clicks arrive here.
        MinimizeButton.Click += (_, _) => WindowState = WindowState.Minimized;
        MaximizeButton.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        CloseButton.Click += (_, _) => Close();

        // Anywhere in the window, also over a button.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            var step = e.GetCurrentPoint(this).Properties.PointerUpdateKind switch { PointerUpdateKind.XButton1Pressed => -1, PointerUpdateKind.XButton2Pressed => 1, _ => 0 };
            if (step == 0) return;
            Turn(step);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        Stage.PointerPressed += OnPressed;
        Stage.PointerMoved += OnMoved;
        Stage.PointerReleased += (_, e) =>
        {
            _dragFrom = null;
            e.Pointer.Capture(null);
        };
        Stage.PointerCaptureLost += (_, _) => _dragFrom = null;
        Stage.PointerWheelChanged += (_, e) =>
        {
            SetScale(_scale * Math.Pow(WheelStep, e.Delta.Y), e.GetPosition(Stage));
            e.Handled = true;
        };
        Stage.DoubleTapped += (_, e) =>
        {
            if (_fitted) SetScale(1, e.GetPosition(Stage)); else Fit();
        };
        Stage.SizeChanged += (_, _) => { if (_fitted) Fit(); };
        // On a screen with another scale, a pixel of the picture has another size.
        ScalingChanged += (_, _) =>
        {
            Measure();
            if (_fitted) Fit(); else Apply();
        };
    }

    /// <summary>Shows <paramref name="pictures"/> in the open viewer, or in a new one on the screen of <paramref name="owner"/>.</summary>
    internal static void Open(Window owner, IReadOnlyList<ChatPicture> pictures, int index, LinkMenu links)
    {
        if (pictures.Count == 0 || owner is OverlayWindow { DataContext: ViewModels.OverlayViewModel { MinimizedToTaskbar: true } }) return;
        if (_current is not { } viewer)
        {
            // Without an owner: it stays when the overlay hides or the document that it came from is closed.
            _current = viewer = new ImageViewerWindow();
            links.Install(viewer);
            if ((owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary) is { } screen)
            {
                var area = screen.WorkingArea;
                viewer.WindowStartupLocation = WindowStartupLocation.Manual;
                viewer.Width = Math.Max(viewer.MinWidth, area.Width * ScreenShare / screen.Scaling);
                viewer.Height = Math.Max(viewer.MinHeight, area.Height * ScreenShare / screen.Scaling);
                viewer.Position = area.Position + new PixelVector((int)(area.Width * (1 - ScreenShare) / 2), (int)(area.Height * (1 - ScreenShare) / 2));
            }
            viewer.Show();
        }
        if (owner is OverlayWindow overlay) overlay.TrackViewer(viewer);
        viewer._pictures = pictures;
        viewer.Show(Math.Clamp(index, 0, pictures.Count - 1));
        if (viewer.WindowState == WindowState.Minimized) viewer.WindowState = WindowState.Normal;
        viewer.Activate();
    }

    /// <summary>Opens a linked picture at its place in <paramref name="content"/>, or among those already in the viewer. Any other is shown alone.</summary>
    internal static void OpenFile(Window owner, Visual content, string path, LinkMenu links)
    {
        var pictures = ChatPictures.In(content).Select(p => p.Picture).ToList();
        var index = pictures.FindIndex(p => p.IsFile(path));
        if (index < 0 && _current is { } viewer)
        {
            pictures = [.. viewer._pictures];
            index = pictures.FindIndex(p => p.IsFile(path));
        }
        if (index < 0) (pictures, index) = ([new(() => new Bitmap(path), path) { IsOwned = true }], 0);
        Open(owner, pictures, index, links);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_current == this) _current = null;
        Release();
        base.OnClosed(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WindowStateProperty || MaximizeIcon is null) return;
        var maximized = WindowState == WindowState.Maximized;
        MaximizeIcon.Data = (Geometry?)this.FindResource(maximized ? "IconRestore" : "IconMaximize");
        AutomationProperties.SetName(MaximizeButton, T(maximized ? "Restore" : "Maximize"));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.Left or Key.PageUp: Turn(-1); break;
            case Key.Right or Key.PageDown or Key.Space: Turn(1); break;
            case Key.OemPlus or Key.Add: ZoomAtCenter(WheelStep); break;
            case Key.OemMinus or Key.Subtract: ZoomAtCenter(1 / WheelStep); break;
            case Key.D0 or Key.NumPad0: Fit(); break;
            case Key.D1 or Key.NumPad1: SetScale(1, StageCenter()); break;
            default: return;
        }
        e.Handled = true;
    }

    // ------------------------------------------------------------------

    private void Turn(int step)
    {
        if (_index + step >= 0 && _index + step < _pictures.Count) Show(_index + step);
    }

    private void Show(int index)
    {
        Release();
        _index = index;
        _dragFrom = null;
        var picture = _pictures[index];
        Picture.Tag = picture.Address;
        Picture.Source = _bitmap = Load(picture.Load);
        _ownsBitmap = picture.IsOwned;
        Picture.IsVisible = _bitmap is not null;
        Missing.IsVisible = _bitmap is null;
        CopyButton.IsEnabled = _bitmap is not null && _copying is null;
        Measure();
        Counter.IsVisible = PreviousButton.IsVisible = NextButton.IsVisible = _pictures.Count > 1;
        PreviousButton.IsEnabled = index > 0;
        NextButton.IsEnabled = index < _pictures.Count - 1;
        CounterText.Text = $"{index + 1} / {_pictures.Count}";
        Title = PictureName.Text = picture.Title is { Length: > 0 } title ? title : T("Picture");
        PictureSize.Text = _bitmap is null ? "" : $"   {_bitmap.PixelSize.Width} × {_bitmap.PixelSize.Height}";
        Fit();
    }

    /// <summary>A picture that was read for the viewer is not needed after it. The others belong to the conversation.</summary>
    private void Release()
    {
        ResetCopyFeedback();
        Picture.Source = null;
        if (_ownsBitmap && _bitmap != _copying) _bitmap?.Dispose();
        _bitmap = null;
    }

    internal async Task CopyPictureAsync(IClipboard? clipboard)
    {
        if (_bitmap is not { } source || _copying is not null) return;
        ResetCopyFeedback();
        _copying = source;
        var owned = _ownsBitmap;
        CopyButton.IsEnabled = false;
        Bitmap? snapshot = null;
        try
        {
            if (clipboard is not null)
            {
                // Windows requests PNG or DIB on demand, even after the viewer has released the original.
                snapshot = await Task.Run(() => source.CreateScaledBitmap(source.PixelSize, BitmapInterpolationMode.None));
                await clipboard.SetBitmapAsync(snapshot);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            snapshot?.Dispose();
            snapshot = null;
            Log.Warning($"Could not copy the picture ({error.GetType().Name}).");
        }
        finally
        {
            _copying = null;
            if (owned && source != _bitmap) source.Dispose();
            CopyButton.IsEnabled = _bitmap is not null;
        }

        if (source != _bitmap) return;
        var copied = snapshot is not null;
        if (copied) CopyIcon.Data = (Geometry?)this.FindResource("IconCheck");
        CopyButton.SetCurrentValue(ToolTip.TipProperty, copied ? T("Copied") : T("Could not copy the picture to the clipboard. Try again."));
        if (!copied) ToolTip.SetIsOpen(CopyButton, true);
        _copyFeedback = DispatcherTimer.RunOnce(ResetCopyFeedback, TimeSpan.FromSeconds(copied ? 1.5 : 4));
    }

    private void ResetCopyFeedback()
    {
        if (_copyFeedback is null) return;
        _copyFeedback.Dispose();
        _copyFeedback = null;
        ToolTip.SetIsOpen(CopyButton, false);
        CopyButton.SetCurrentValue(ToolTip.TipProperty, T("Copy picture"));
        CopyIcon.Data = (Geometry?)this.FindResource("IconCopy");
    }

    private static Bitmap? Load(Func<Bitmap?> load)
    {
        try { return load(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private void Measure()
    {
        if (_bitmap is not null) (Picture.Width, Picture.Height) = Natural(_bitmap);
    }

    /// <summary>As large as the window allows, also for a small picture.</summary>
    private void Fit()
    {
        _fitted = true;
        if (_bitmap is null || Stage.Bounds.Width <= 0 || Stage.Bounds.Height <= 0) { UpdateZoomLabel(); return; }
        var size = Natural(_bitmap);
        _scale = _fitScale = Math.Min(Stage.Bounds.Width / size.Width, Stage.Bounds.Height / size.Height);
        _offset = new Point((Stage.Bounds.Width - size.Width * _scale) / 2, (Stage.Bounds.Height - size.Height * _scale) / 2);
        Apply();
    }

    private Point StageCenter() => new(Stage.Bounds.Width / 2, Stage.Bounds.Height / 2);

    private void ZoomAtCenter(double factor) => SetScale(_scale * factor, StageCenter());

    /// <summary>Zoom so the point of the picture under <paramref name="at"/> stays there.</summary>
    private void SetScale(double scale, Point at)
    {
        if (_bitmap is null) return;
        // A tiny picture can fill the window at more than the usual limit, and a huge one at less.
        scale = Math.Clamp(scale, Math.Min(MinScale, _fitScale), Math.Max(MaxScale, _fitScale));
        var ratio = scale / _scale;
        _offset = new Point(at.X - (at.X - _offset.X) * ratio, at.Y - (at.Y - _offset.Y) * ratio);
        _scale = scale;
        _fitted = false;
        Apply();
    }

    private void Apply()
    {
        // Smooth, except for someone who zooms in to twice the size or more: they see the pixels as squares, to look at details of a screenshot.
        RenderOptions.SetBitmapInterpolationMode(Picture, !_fitted && _scale >= 2 ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality);
        // Whole screen pixels for the picture's corner keep a 100% view from smearing between pixels.
        _offset = new Point(Math.Round(_offset.X * RenderScaling) / RenderScaling, Math.Round(_offset.Y * RenderScaling) / RenderScaling);
        Picture.RenderTransform = new MatrixTransform(Matrix.CreateScale(_scale, _scale) * Matrix.CreateTranslation(_offset.X, _offset.Y));
        UpdateZoomLabel();
    }

    private void UpdateZoomLabel() => ZoomLabel.Text = _bitmap is null ? "" : $"{Math.Round(_scale * 100)}%";

    /// <summary>Where the picture is in the stage.</summary>
    internal Rect Shown => _bitmap is null ? default : new Rect(_offset, Natural(_bitmap) * _scale);

    /// <summary>
    /// The picture's size with one of its pixels on one screen pixel, so 100% is sharp also
    /// when Windows scales the display.
    /// </summary>
    private Size Natural(Bitmap bitmap) =>
        new(bitmap.PixelSize.Width / RenderScaling, bitmap.PixelSize.Height / RenderScaling);

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(Stage).Properties.IsLeftButtonPressed) return;
        _dragFrom = e.GetPosition(Stage);
        _dragged = false;
        e.Pointer.Capture(Stage);
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        var at = e.GetPosition(Stage);
        Stage.Cursor = _dragFrom is not null ? Move : Shown.Contains(at) ? ChatPictures.Hand : null;
        if (_dragFrom is not { } from || _bitmap is null) return;
        var delta = at - from;
        if (!_dragged && Math.Abs(delta.X) + Math.Abs(delta.Y) < 3) return;
        _dragged = true;
        _offset += delta;
        _dragFrom = at;
        _fitted = false;
        Apply();
    }
}

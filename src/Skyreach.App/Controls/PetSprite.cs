using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Pets;

namespace Skyreach.App.Controls;

public readonly record struct PhoneIndicator(bool Android, bool Disconnected, bool Computer, bool Switching);

/// <summary>
/// Plays a Codex-format pet. Version 2 sheets also have 16 gaze frames: while idle, the pet
/// looks toward the mouse when it moved recently and is within half a screen.
/// </summary>
public sealed class PetSprite : Control
{
    public static readonly StyledProperty<PhoneIndicator?> PhoneIndicatorProperty =
        AvaloniaProperty.Register<PetSprite, PhoneIndicator?>(nameof(PhoneIndicator));
    public PhoneIndicator? PhoneIndicator { get => GetValue(PhoneIndicatorProperty); set => SetValue(PhoneIndicatorProperty, value); }
    static PetSprite() => AffectsRender<PetSprite>(PhoneIndicatorProperty);

    public static readonly StyledProperty<string?> PetPathProperty = AvaloniaProperty.Register<PetSprite, string?>(nameof(PetPath));
    public static readonly StyledProperty<string> StateProperty = AvaloniaProperty.Register<PetSprite, string>(nameof(State), "idle");
    public static readonly StyledProperty<string> IdleModeProperty = AvaloniaProperty.Register<PetSprite, string>(nameof(IdleMode), "always");
    public static readonly StyledProperty<int> IdleSecondsProperty = AvaloniaProperty.Register<PetSprite, int>(nameof(IdleSeconds), 10);

    private readonly DispatcherTimer _timer;
    private PetInfo? _pet;
    private Bitmap? _sheet;
    private string _animation = "idle";
    private int _frame;
    private double _elapsed;
    private DateTime _lastTick = DateTime.UtcNow;
    private DateTime _idleStarted = DateTime.UtcNow;
    private (int X, int Y) _lastPointer;
    private DateTime _lastPointerMove = DateTime.MinValue;
    private int? _look;
    private int _previewRow;
    // The last two rows are a clockwise sweep of the v2 gaze poses, not timed actions.
    private static readonly int[][] PreviewDurations =
    [
        .. PetAnimations.All.Values.OrderBy(action => action.Row).Select(action => action.Durations),
        .. Enumerable.Repeat(Enumerable.Repeat(120, 8).ToArray(), 2)
    ];

    public bool PreviewActions { get; set; }

    public PetSprite()
    {
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => Tick());
    }

    public string? PetPath { get => GetValue(PetPathProperty); set => SetValue(PetPathProperty, value); }
    public string State { get => GetValue(StateProperty); set => SetValue(StateProperty, value); }
    public string IdleMode { get => GetValue(IdleModeProperty); set => SetValue(IdleModeProperty, value); }
    public int IdleSeconds { get => GetValue(IdleSecondsProperty); set => SetValue(IdleSecondsProperty, value); }

    /// <summary>Global mouse position in screen pixels; null when unknown.</summary>
    public Func<(int X, int Y)?>? CursorPosition { get; set; }

    /// <summary>Overrides <see cref="State"/> while the pet is being dragged.</summary>
    public string? DragAnimation { get; set { field = value; Animate(value ?? State); } }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Load();
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PetPathProperty && this.IsAttachedToVisualTree()) Load();
        else if (change.Property == StateProperty && DragAnimation is null) Animate(State);
        else if (change.Property == IdleModeProperty || change.Property == IdleSecondsProperty) _idleStarted = DateTime.UtcNow;
    }

    private void Load()
    {
        _previewRow = 0;
        _frame = 0;
        _elapsed = 0;
        _look = null;
        if (PreviewActions)
        {
            _sheet?.Dispose();
            _sheet = null;
            _pet = null;
        }
        var pet = PetCatalog.LoadSelected(PetPath);
        if (pet is null) { _pet = null; _sheet = null; InvalidateVisual(); return; }
        try
        {
            var sheet = new Bitmap(pet.SpritesheetPath);
            _sheet?.Dispose();
            (_pet, _sheet) = (pet, sheet);
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException)
        {
            Log.Warning($"Could not load pet {pet.SpritesheetPath}: {error.Message}");
        }
        _lastTick = DateTime.UtcNow;
        InvalidateVisual();
    }

    private void Animate(string animation)
    {
        if (!PetAnimations.All.ContainsKey(animation)) animation = "idle";
        if (animation != _animation)
        {
            _animation = animation;
            _frame = 0;
            _elapsed = 0;
            if (animation == "idle") _idleStarted = DateTime.UtcNow;
        }
        _look = null;
        InvalidateVisual();
    }

    private void Tick()
    {
        var now = DateTime.UtcNow;
        var delta = (now - _lastTick).TotalMilliseconds;
        _lastTick = now;
        if (_pet is null || !IsEffectivelyVisible) return;
        if (PreviewActions)
        {
            // After sleep or a blocked UI thread, resume instead of skipping whole actions.
            _elapsed += Math.Clamp(delta, 0, 250);
            while (_elapsed >= PreviewDurations[_previewRow][_frame])
            {
                _elapsed -= PreviewDurations[_previewRow][_frame];
                if (++_frame == PreviewDurations[_previewRow].Length)
                {
                    _frame = 0;
                    _previewRow = (_previewRow + 1) % _pet.Rows;
                }
            }
            InvalidateVisual();
            return;
        }
        _elapsed += delta;
        var durations = PetAnimations.All[_animation].Durations;
        _elapsed %= durations.Sum();
        while (_elapsed >= durations[_frame])
        {
            _elapsed -= durations[_frame];
            _frame = (_frame + 1) % durations.Length;
        }
        if (_animation == "idle" && (IdleMode == "never" || (IdleMode == "timed" && (now - _idleStarted).TotalSeconds >= IdleSeconds)))
        {
            _frame = 0;
            _elapsed = 0;
        }
        UpdateLook(now);
        InvalidateVisual();
    }

    private void UpdateLook(DateTime now)
    {
        _look = null;
        if (_pet?.SpriteVersion != 2 || _animation != "idle" || CursorPosition?.Invoke() is not { } pointer) return;
        if (pointer != _lastPointer) { _lastPointer = pointer; _lastPointerMove = now; }
        if ((now - _lastPointerMove).TotalSeconds >= 5 || TopLevel.GetTopLevel(this) is not { } top) return;
        var center = this.PointToScreen(new Point(Bounds.Width / 2, Bounds.Height / 2));
        double dx = pointer.X - center.X, dy = pointer.Y - center.Y;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        var screenHeight = top.Screens?.ScreenFromPoint(center)?.Bounds.Height ?? 1080;
        if (distance <= 0 || distance >= screenHeight / 2.0) return;
        var angle = (Math.Atan2(dx, -dy) * 180 / Math.PI + 360) % 360;
        _look = (int)(angle / 22.5 + 0.5) % 16;
    }

    internal (int Row, int Column) CurrentFrame => PreviewActions ? (_previewRow, _frame)
        : _look is { } look ? (9 + look / 8, look % 8) : (PetAnimations.All[_animation].Row, _frame);

    internal static Rect FrameSource(PetInfo pet, Bitmap sheet, int row, int column)
    {
        var (width, height) = pet.FramePixels(sheet.PixelSize.Width, sheet.PixelSize.Height);
        return new PixelRect(column * width, row * height, width, height).ToRectWithDpi(sheet.Dpi);
    }

    public override void Render(DrawingContext context)
    {
        DrawPet(context);
        if (PhoneIndicator is { } phone)
        {
            using var position = context.PushTransform(Matrix.CreateTranslation(0, Bounds.Height - 20));
            var pen = phone.Disconnected ? Offline : phone.Switching ? Switching : phone.Computer ? Computer : Mobile;
            context.DrawGeometry(null, pen, phone.Android ? Android : IPhone);
            if (phone.Disconnected) context.DrawLine(pen, new Point(2, 2), new Point(18, 18));
        }
    }

    private static readonly Geometry Android = Geometry.Parse("M4.5,4 H15.5 V18.5 H4.5 Z M4.5,7 H15.5 M7,4 L5.5,1.5 M13,4 L14.5,1.5 M10,4 V7");
    private static readonly Geometry IPhone = Geometry.Parse("M7,1.5 H13 Q15.5,1.5 15.5,4 V16 Q15.5,18.5 13,18.5 H7 Q4.5,18.5 4.5,16 V4 Q4.5,1.5 7,1.5 Z M8,3 H12");
    private static Pen Stroke(string color) => new(Brush.Parse(color), 2) { LineCap = PenLineCap.Round };
    private static readonly Pen Offline = Stroke("#94A3B8"), Switching = Stroke("#60A5FA"),
        Computer = Stroke("#FACC33"), Mobile = Stroke("#34D399");

    private void DrawPet(DrawingContext context)
    {
        if (_pet is null || _sheet is null) return;
        var (row, column) = CurrentFrame;
        var source = FrameSource(_pet, _sheet, row, column);
        // Keep the frame's aspect ratio inside our bounds, anchored at the bottom.
        var scale = Math.Min(Bounds.Width / PetInfo.FrameWidth, Bounds.Height / PetInfo.FrameHeight);
        var size = new Size(PetInfo.FrameWidth * scale, PetInfo.FrameHeight * scale);
        var target = new Rect((Bounds.Width - size.Width) / 2, Bounds.Height - size.Height, size.Width, size.Height);
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
            context.DrawImage(_sheet, source, target);
    }
}

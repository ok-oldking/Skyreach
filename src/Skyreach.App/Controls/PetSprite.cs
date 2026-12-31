using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Pets;

namespace Skyreach.App.Controls;

/// <summary>
/// Plays a Codex-format pet. Version 2 sheets also have 16 gaze frames: while idle, the pet
/// looks toward the mouse when it moved recently and is within half a screen.
/// </summary>
public sealed class PetSprite : Control
{
    public static readonly StyledProperty<string?> PetPathProperty = AvaloniaProperty.Register<PetSprite, string?>(nameof(PetPath));
    public static readonly StyledProperty<string> StateProperty = AvaloniaProperty.Register<PetSprite, string>(nameof(State), "idle");
    public static readonly StyledProperty<string> IdleModeProperty = AvaloniaProperty.Register<PetSprite, string>(nameof(IdleMode), "always");
    public static readonly StyledProperty<int> IdleSecondsProperty = AvaloniaProperty.Register<PetSprite, int>(nameof(IdleSeconds), 10);
    public static readonly DirectProperty<PetSprite, string> CurrentAnimationProperty =
        AvaloniaProperty.RegisterDirect<PetSprite, string>(nameof(CurrentAnimation), pet => pet.CurrentAnimation);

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
    private (int Direction, DateTime Started)? _returning;
    private const double ReturnMilliseconds = 165;
    private int _previewRow;
    // The last two rows are a clockwise sweep of the v2 gaze poses, not timed actions.
    private static readonly int[][] PreviewDurations =
    [
        .. PetAnimations.All.Values.OrderBy(action => action.Row).Select(action => action.Durations),
        .. Enumerable.Repeat(Enumerable.Repeat(120, 8).ToArray(), 2)
    ];

    private static readonly string[] AnimationRows = [.. PetAnimations.All.OrderBy(action => action.Value.Row).Select(action => action.Key)];

    public bool PreviewActions { get; set; }

    /// <summary>The time that the animation follows. Tests let it run faster.</summary>
    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>The animation of the frame shown: a name in <see cref="PetAnimations.All"/>, "gaze", or empty without a pet.</summary>
    public string CurrentAnimation { get; private set => SetAndRaise(CurrentAnimationProperty, ref field, value); } = "";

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
        else if (change.Property == IdleModeProperty || change.Property == IdleSecondsProperty) _idleStarted = Clock();
    }

    private void Load()
    {
        _returning = null;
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
        if (pet is null) { _pet = null; _sheet = null; Refresh(); return; }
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
        _lastTick = Clock();
        Refresh();
    }

    private void Animate(string animation)
    {
        _returning = null;
        if (!PetAnimations.All.ContainsKey(animation)) animation = "idle";
        if (animation != _animation)
        {
            _animation = animation;
            _frame = 0;
            _elapsed = 0;
            if (animation == "idle") _idleStarted = Clock();
        }
        _look = null;
        Refresh();
    }

    private void Tick()
    {
        var now = Clock();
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
            Refresh();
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
        var previous = _look;
        UpdateLook(now);
        if (_look is not null)
            _returning = null;
        else if (previous is { } direction &&
            string.Equals(_pet.Directory, PetCatalog.DefaultPetDirectory, StringComparison.OrdinalIgnoreCase))
        {
            // Settle into the first open-eyed idle pose before breathing resumes.
            _returning = (direction, now);
            _frame = 0;
            _elapsed = 0;
        }
        else if (_returning is { } turn && (now - turn.Started).TotalMilliseconds >= ReturnMilliseconds)
            _returning = null;
        Refresh();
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

    private void Refresh()
    {
        var row = CurrentFrame.Row;
        CurrentAnimation = _pet is null ? "" : row < AnimationRows.Length ? AnimationRows[row] : "gaze";
        InvalidateVisual();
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
        if (_pet is null || _sheet is null) return;
        var (row, column) = CurrentFrame;
        var source = FrameSource(_pet, _sheet, row, column);
        // Keep the frame's aspect ratio inside our bounds, anchored at the bottom.
        var scale = Math.Min(Bounds.Width / PetInfo.FrameWidth, Bounds.Height / PetInfo.FrameHeight);
        var size = new Size(PetInfo.FrameWidth * scale, PetInfo.FrameHeight * scale);
        var target = new Rect((Bounds.Width - size.Width) / 2, Bounds.Height - size.Height, size.Width, size.Height);
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
        {
            if (_returning is not { } turn)
            {
                context.DrawImage(_sheet, source, target);
                return;
            }

            // Only the bundled Navigator has this neck position and baked gaze angles.
            // The eyes recenter first. Ease the head back while keeping the suit still.
            var t = Math.Clamp((_lastTick - turn.Started).TotalMilliseconds / ReturnMilliseconds, 0, 1);
            var remaining = (1 - t) * (1 - t);
            var angle = turn.Direction * Math.PI / 8;
            var tilt = Math.Sin(angle) * 4.4 * Math.PI / 180 * remaining;
            var lift = -Math.Cos(angle) * 1.75 * scale * remaining;
            var neck = new Vector(target.Center.X, target.Y + 94 * scale);
            var transform = Matrix.CreateTranslation(-neck) * Matrix.CreateRotation(tilt)
                * Matrix.CreateTranslation(neck.X, neck.Y + lift);
            var dpi = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
            var split = Math.Round((target.Y + 97 * scale) * dpi) / dpi;
            using (context.PushClip(new Rect(0, 0, Bounds.Width, split)))
            using (context.PushTransform(transform))
                context.DrawImage(_sheet, source, target);
            using (context.PushClip(new Rect(0, split, Bounds.Width, Bounds.Height - split)))
                context.DrawImage(_sheet, source, target);
        }
    }
}

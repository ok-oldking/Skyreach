using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;

namespace Skyreach.App.Controls;

/// <summary>An icon that moves while something goes on. It costs nothing while it is still.</summary>
public abstract class LiveIcon : TemplatedControl
{
    public static readonly StyledProperty<bool> LiveProperty = AvaloniaProperty.Register<LiveIcon, bool>(nameof(Live));
    public static readonly StyledProperty<bool> ReducedMotionProperty = AvaloniaProperty.Register<LiveIcon, bool>(nameof(ReducedMotion));
    /// <summary>What it is about goes on now.</summary>
    public bool Live { get => GetValue(LiveProperty); set => SetValue(LiveProperty, value); }
    /// <summary>The user turned animations off in Windows. It then shows the same with a still picture.</summary>
    public bool ReducedMotion { get => GetValue(ReducedMotionProperty); set => SetValue(ReducedMotionProperty, value); }

    internal TimeProvider Clock = TimeProvider.System;
    private readonly DispatcherTimer _timer;
    private long _since;
    private bool _attached;

    static LiveIcon() => AffectsRender<LiveIcon>(LiveProperty, ReducedMotionProperty, ForegroundProperty);

    protected LiveIcon(TimeSpan frame)
    {
        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = frame };
        _timer.Tick += (_, _) => { if (IsEffectivelyVisible) InvalidateVisual(); };
    }

    internal bool Moves => _timer.IsEnabled;
    protected double Seconds => Moves ? Clock.GetElapsedTime(_since).TotalSeconds : 0;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Sync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        Sync();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LiveProperty || change.Property == ReducedMotionProperty) Sync();
    }

    private void Sync()
    {
        var moves = _attached && Live && !ReducedMotion;
        if (moves == _timer.IsEnabled) return;
        _since = Clock.GetTimestamp();
        _timer.IsEnabled = moves;
    }
}

/// <summary>
/// Free mic: an upright microphone with sound waves on both sides. The microphone never changes. The waves pulse while free mic can hear the
/// user, and are faint while it cannot.
/// </summary>
public sealed class FreeMicGlyph() : LiveIcon(TimeSpan.FromMilliseconds(66))
{
    internal const double Faint = 0.35, Period = 2.4;
    private static readonly Geometry Capsule = Geometry.Parse("M12.5 5.5a2.5 2.5 0 0 1 5 0v5.5a2.5 2.5 0 0 1-5 0z");
    private static readonly Geometry Cradle = Geometry.Parse("M9.6 11a5.4 5.4 0 0 0 10.8 0M15 16.4v4.1");
    private static readonly Geometry Near = Geometry.Parse("M7 3.9a6 6 0 0 0 0 5.4M23 3.9a6 6 0 0 1 0 5.4");
    private static readonly Geometry Far = Geometry.Parse("M3.2 1.9a11 11 0 0 0 0 9.4M26.8 1.9a11 11 0 0 1 0 9.4");

    /// <summary>How bright the waves are now, the near ones first.</summary>
    internal (double Near, double Far) Waves => !Live ? (Faint, Faint) : !Moves ? (1, 1) : (Pulse(Seconds), Pulse(Seconds - Period / 5));

    // It begins with full waves, which is also the still picture.
    private static double Pulse(double seconds) => Faint + (1 - Faint) * (1 + Math.Cos(seconds / Period * Math.Tau)) / 2;

    public override void Render(DrawingContext context)
    {
        using var scale = context.PushTransform(Matrix.CreateScale(Bounds.Width / 30, Bounds.Height / 24));
        var pen = new Pen(Foreground, 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        context.DrawGeometry(Foreground, pen, Capsule);
        context.DrawGeometry(null, pen, Cradle);
        var (near, far) = Waves;
        using (context.PushOpacity(near)) context.DrawGeometry(null, pen, Near);
        using (context.PushOpacity(far)) context.DrawGeometry(null, pen, Far);
    }
}

/// <summary>A ring around the arrow of the send button while a message is on its way.</summary>
public sealed class SendRing() : LiveIcon(TimeSpan.FromMilliseconds(33))
{
    private static readonly Geometry Arc = Geometry.Parse("M12 1.5a10.5 10.5 0 1 1-10.5 10.5");

    internal double Turn => Seconds % 1.1 / 1.1;

    public override void Render(DrawingContext context)
    {
        if (!Live) return;
        using var scale = context.PushTransform(Matrix.CreateScale(Bounds.Width / 24, Bounds.Height / 24));
        using var turn = context.PushTransform(Matrix.CreateTranslation(-12, -12) * Matrix.CreateRotation(Turn * Math.Tau) * Matrix.CreateTranslation(12, 12));
        context.DrawGeometry(null, new Pen(Foreground, 2, lineCap: PenLineCap.Round), Arc);
    }
}

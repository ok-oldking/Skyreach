using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Skyreach.App.Controls;

/// <summary>What is used of a limit: a ring that fills clockwise from the top, dashed while that is unknown, or a bar.</summary>
public sealed class UsageMeter : Control
{
    /// <summary>In percent, or NaN when it is unknown.</summary>
    public static readonly StyledProperty<double> UsedProperty = AvaloniaProperty.Register<UsageMeter, double>(nameof(Used), double.NaN);
    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<UsageMeter, IBrush?>(nameof(Fill));
    public static readonly StyledProperty<IBrush?> TrackProperty = AvaloniaProperty.Register<UsageMeter, IBrush?>(nameof(Track));
    public static readonly StyledProperty<double> ThicknessProperty = AvaloniaProperty.Register<UsageMeter, double>(nameof(Thickness), 3);

    public static readonly StyledProperty<bool> IsBarProperty = AvaloniaProperty.Register<UsageMeter, bool>(nameof(IsBar));

    static UsageMeter() => AffectsRender<UsageMeter>(IsBarProperty, UsedProperty, FillProperty, TrackProperty, ThicknessProperty);

    public double Used { get => GetValue(UsedProperty); set => SetValue(UsedProperty, value); }
    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public IBrush? Track { get => GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
    public double Thickness { get => GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }

    public bool IsBar { get => GetValue(IsBarProperty); set => SetValue(IsBarProperty, value); }

    public override void Render(DrawingContext context)
    {
        if (IsBar)
        {
            var round = Bounds.Height / 2;
            context.DrawRectangle(Track, null, new Rect(Bounds.Size), round, round);
            // Never shorter than a dot, so that a little use can be seen.
            if (Used > 0) context.DrawRectangle(Fill, null, new Rect(0, 0, Math.Max(Bounds.Height, Bounds.Width * Math.Min(Used, 100) / 100), Bounds.Height), round, round);
            return;
        }
        var center = new Rect(Bounds.Size).Center;
        var radius = (Math.Min(Bounds.Width, Bounds.Height) - Thickness) / 2;
        if (radius <= 0) return;
        var unknown = double.IsNaN(Used);
        context.DrawEllipse(null, new Pen(Track, Thickness, unknown ? new DashStyle([1, 0.8], 0) : null), center, radius, radius);
        if (unknown || Used <= 0) return;
        var pen = new Pen(Fill, Thickness);
        if (Used >= 100)
        {
            context.DrawEllipse(null, pen, center, radius, radius);
            return;
        }
        var angle = Used / 100 * 2 * Math.PI;
        var arc = new StreamGeometry();
        using (var draw = arc.Open())
        {
            draw.BeginFigure(center + new Vector(0, -radius), isFilled: false);
            draw.ArcTo(center + new Vector(Math.Sin(angle) * radius, -Math.Cos(angle) * radius), new Size(radius, radius), 0, Used > 50, SweepDirection.Clockwise);
            draw.EndFigure(false);
        }
        context.DrawGeometry(null, pen, arc);
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Skyreach.App.Controls;

/// <summary>Moving bars for how loud the microphone was in the last moments. The newest is on the right.</summary>
public sealed class LevelWave : Control
{
    public static readonly StyledProperty<IReadOnlyList<double>?> LevelsProperty = AvaloniaProperty.Register<LevelWave, IReadOnlyList<double>?>(nameof(Levels));
    public static readonly StyledProperty<bool> HeardProperty = AvaloniaProperty.Register<LevelWave, bool>(nameof(Heard));

    public static readonly StyledProperty<double> ShiftProperty = AvaloniaProperty.Register<LevelWave, double>(nameof(Shift), double.NaN);

    private static readonly IBrush Loud = new SolidColorBrush(Color.Parse("#4CC9F0")).ToImmutable();
    private static readonly IBrush Quiet = new SolidColorBrush(Color.Parse("#5E6E96")).ToImmutable();

    static LevelWave()
    {
        AffectsRender<LevelWave>(LevelsProperty, HeardProperty, ShiftProperty);
        ClipToBoundsProperty.OverrideDefaultValue<LevelWave>(true);
    }

    /// <summary>From 0 to 1.</summary>
    public IReadOnlyList<double>? Levels { get => GetValue(LevelsProperty); set => SetValue(LevelsProperty, value); }
    /// <summary>It is loud enough for speech.</summary>
    public bool Heard { get => GetValue(HeardProperty); set => SetValue(HeardProperty, value); }

    /// <summary>For bars that glide: how far they are on the way to the next place, from 0 to 1. The newest then comes in from outside. NaN for bars that jump.</summary>
    public double Shift { get => GetValue(ShiftProperty); set => SetValue(ShiftProperty, value); }

    public override void Render(DrawingContext context)
    {
        if (Levels is not { Count: > 0 } levels) return;
        var glides = !double.IsNaN(Shift) && levels.Count > 1;
        // Keep the bars distinct on compact recording buttons.
        var first = glides ? Math.Max(0, levels.Count - 1 - Math.Max(1, (int)(Bounds.Width / 4))) : 0;
        var step = Bounds.Width / (glides ? levels.Count - 1 - first : levels.Count);
        var start = glides ? -Shift * step : 0;
        var width = Math.Max(1, step * 0.6);
        for (var i = first; i < levels.Count; i++)
        {
            // Silence is a row of dots, so it is clear where the bars will be.
            var height = Math.Max(width, Math.Clamp(levels[i], 0, 1) * Bounds.Height);
            context.DrawRectangle(Heard ? Loud : Quiet, null, new RoundedRect(new Rect(start + (i - first) * step + (step - width) / 2, (Bounds.Height - height) / 2, width, height), width / 2));
        }
    }
}

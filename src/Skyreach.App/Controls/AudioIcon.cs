using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Skyreach.App.ViewModels;

namespace Skyreach.App.Controls;

/// <summary>Shared 24-unit outline glyphs for the audio picker and its menu.</summary>
public sealed class AudioIcon : TemplatedControl
{
    public static readonly StyledProperty<AudioIconKind> KindProperty =
        AvaloniaProperty.Register<AudioIcon, AudioIconKind>(nameof(Kind));
    public AudioIconKind Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }

    private const string Speaker = "M4 9.5v5h3.5L12 18.5v-13L7.5 9.5z ";
    private static readonly Dictionary<AudioIconKind, Geometry> Shapes = new()
    {
        [AudioIconKind.Microphone] = Geometry.Parse("M9 6a3 3 0 0 1 6 0v5a3 3 0 0 1-6 0z M5.5 11.5a6.5 6.5 0 0 0 13 0M12 18v3"),
        [AudioIconKind.PcMic] = Geometry.Parse("M11.5 15.5H4a2 2 0 0 1-2-2V5.5a2 2 0 0 1 2-2h13a2 2 0 0 1 2 2v2.5M5.5 20h6M8.5 15.5v4.5 M15.8 12.3a1.8 1.8 0 0 1 3.6 0v2.4a1.8 1.8 0 0 1-3.6 0z M13.6 15a4 4 0 0 0 8 0M17.6 19v2.2"),
        [AudioIconKind.PhoneMic] = Geometry.Parse("M12 21H6a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h6a2 2 0 0 1 2 2v3M8 18h2 M15.8 12.3a1.8 1.8 0 0 1 3.6 0v2.4a1.8 1.8 0 0 1-3.6 0z M13.6 15a4 4 0 0 0 8 0M17.6 19v2.2"),
        [AudioIconKind.Cable] = Geometry.Parse("M9 3v5M15 3v5M6.5 8h11v3.5a5.5 5.5 0 0 1-11 0zM12 17v4"),
        [AudioIconKind.Speaker] = Geometry.Parse(Speaker + "M15.5 9a4.2 4.2 0 0 1 0 6M18.3 6.5a8 8 0 0 1 0 11"),
        [AudioIconKind.Muted] = Geometry.Parse(Speaker + "M16 9.5l5 5M21 9.5l-5 5"),
        [AudioIconKind.Headphones] = Geometry.Parse("M4 15v-3a8 8 0 0 1 16 0v3 M3 16q0-2 2-2h.5q2 0 2 2v2.5q0 2-2 2H5q-2 0-2-2z M21 16q0-2-2-2h-.5q-2 0-2 2v2.5q0 2 2 2h.5q2 0 2-2z"),
        [AudioIconKind.PhoneSpeaker] = Geometry.Parse("M3 5q0-2 2-2h6q2 0 2 2v14q0 2-2 2H5q-2 0-2-2z M7 18h2M16 9.5a4 4 0 0 1 0 5M18.8 7a8 8 0 0 1 0 10")
    };

    static AudioIcon() => AffectsRender<AudioIcon>(KindProperty, ForegroundProperty);

    public override void Render(DrawingContext context)
    {
        using var scale = context.PushTransform(Matrix.CreateScale(Bounds.Width / 24, Bounds.Height / 24));
        context.DrawGeometry(null, new Pen(Foreground, 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), Shapes[Kind]);
    }
}

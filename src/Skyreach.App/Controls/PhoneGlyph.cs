using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Skyreach.App.Controls;

public readonly record struct PhoneIndicator(bool Android, bool Disconnected, bool Computer, bool Switching);

public sealed class PhoneGlyph : Control
{
    public static readonly StyledProperty<PhoneIndicator> IndicatorProperty =
        AvaloniaProperty.Register<PhoneGlyph, PhoneIndicator>(nameof(Indicator));
    public PhoneIndicator Indicator { get => GetValue(IndicatorProperty); set => SetValue(IndicatorProperty, value); }
    static PhoneGlyph() => AffectsRender<PhoneGlyph>(IndicatorProperty, IsEffectivelyEnabledProperty);

    private static readonly Geometry Android = Geometry.Parse("M4.5,4 H15.5 V18.5 H4.5 Z M4.5,7 H15.5 M7,4 L5.5,1.5 M13,4 L14.5,1.5 M10,4 V7");
    private static readonly Geometry IPhone = Geometry.Parse("M7,1.5 H13 Q15.5,1.5 15.5,4 V16 Q15.5,18.5 13,18.5 H7 Q4.5,18.5 4.5,16 V4 Q4.5,1.5 7,1.5 Z M8,3 H12");
    private static Pen Stroke(string color) => new(Brush.Parse(color), 2) { LineCap = PenLineCap.Round };
    private static readonly Pen Disabled = Stroke("#94A3B8"), Active = Stroke("#60A5FA");
    private static readonly Geometry Windows = Geometry.Parse("M2,2 H9 V9 H2 Z M11,2 H18 V9 H11 Z M2,11 H9 V18 H2 Z M11,11 H18 V18 H11 Z");

    public override void Render(DrawingContext context)
    {
        var phone = Indicator;
        var pen = !IsEffectivelyEnabled || phone.Disconnected || phone.Switching ? Disabled : Active;
        if (phone.Computer) context.DrawGeometry(pen.Brush, null, Windows);
        else context.DrawGeometry(null, pen, phone.Android ? Android : IPhone);
        if (phone.Switching)
            foreach (int y in new[] { 6, 10, 14 }) context.DrawEllipse(pen.Brush, null, new Point(10, y), 1.4, 1.4);
    }
}

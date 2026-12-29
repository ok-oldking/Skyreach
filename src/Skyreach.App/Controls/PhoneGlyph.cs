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
    static PhoneGlyph() => AffectsRender<PhoneGlyph>(IndicatorProperty);

    private static readonly Geometry Android = Geometry.Parse("M4.5,4 H15.5 V18.5 H4.5 Z M4.5,7 H15.5 M7,4 L5.5,1.5 M13,4 L14.5,1.5 M10,4 V7");
    private static readonly Geometry IPhone = Geometry.Parse("M7,1.5 H13 Q15.5,1.5 15.5,4 V16 Q15.5,18.5 13,18.5 H7 Q4.5,18.5 4.5,16 V4 Q4.5,1.5 7,1.5 Z M8,3 H12");
    private static Pen Stroke(string color) => new(Brush.Parse(color), 2) { LineCap = PenLineCap.Round };
    private static readonly Pen Offline = Stroke("#94A3B8"), Switching = Stroke("#60A5FA"),
        Computer = Stroke("#FACC33"), Mobile = Stroke("#34D399");

    public override void Render(DrawingContext context)
    {
        var phone = Indicator;
        var pen = phone.Disconnected ? Offline : phone.Switching ? Switching : phone.Computer ? Computer : Mobile;
        context.DrawGeometry(null, pen, phone.Android ? Android : IPhone);
        if (phone.Disconnected) context.DrawLine(pen, new Point(2, 2), new Point(18, 18));
    }
}

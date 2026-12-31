using Avalonia;
using Avalonia.Controls;

namespace Skyreach.App.Controls;

/// <summary>Keep the strip outside the scrolling viewport. Measure actual presenters, including margins.</summary>
public sealed class TaskRows : ScrollViewer
{
    protected override Type StyleKeyOverride => typeof(ScrollViewer);
    internal static int Cap(double height) => height switch { < 520 => 2, < 640 => 3, < 760 => 4, _ => 5 };
    private int _limit = int.MaxValue;
    internal int RowLimit
    {
        get => _limit;
        set
        {
            if (_limit == value) return;
            _limit = value;
            InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        if (_limit == int.MaxValue || Content is not ItemsControl items) return size;
        double rows = 0;
        for (var i = 0; i < Math.Min(_limit, items.ItemCount); i++)
        {
            if (items.ContainerFromIndex(i) is not { } item) break;
            var next = rows + item.DesiredSize.Height;
            if (next > size.Height + 0.01) break;
            rows = next;
        }
        return rows > 0 && rows < size.Height ? base.MeasureOverride(availableSize.WithHeight(rows)) : size;
    }
}

/// <summary>Marker, two lines of text, actions, time, ring and arrow. Only wrap actions when the title would disappear.</summary>
public sealed class TaskCardPanel : Panel
{
    private const double Gap = 8;
    private bool _wrap;
    private double _line;

    protected override Size MeasureOverride(Size availableSize)
    {
        var space = availableSize.WithHeight(double.PositiveInfinity);
        foreach (var i in new[] { 0, 2, 3, 4 }) Children[i].Measure(space);
        var room = availableSize.Width - Children[0].DesiredSize.Width - Gap - LinksWidth - TimeWidth;
        _wrap = ActionsWidth > 0 && room - ActionsWidth < 78;
        Children[1].Measure(space.WithWidth(Math.Max(0, room - (_wrap ? 0 : ActionsWidth))));
        _line = Children.Where((_, i) => !_wrap || i != 2).Max(c => c.DesiredSize.Height);
        return new Size(availableSize.Width, _line + (_wrap ? Children[2].DesiredSize.Height + 4 : 0));
    }

    private double ActionsWidth => Children[2].DesiredSize.Width is > 0 and var w ? w + Gap : 0;
    private double TimeWidth => Children[3].DesiredSize.Width is > 0 and var w ? w + Gap : 0;
    private double LinksWidth => Math.Max(56, Children[4].DesiredSize.Width) + Gap;

    protected override Size ArrangeOverride(Size finalSize)
    {
        var left = Children[0].DesiredSize.Width;
        var links = finalSize.Width - LinksWidth;
        var time = links - TimeWidth;
        var actions = time - (_wrap ? 0 : ActionsWidth);
        Children[0].Arrange(new Rect(0, 0, left, _line));
        Children[1].Arrange(new Rect(left + Gap, 0, Math.Max(0, actions - left - Gap), _line));
        Children[2].Arrange(_wrap ? new Rect(0, _line + 4, finalSize.Width, Children[2].DesiredSize.Height)
            : new Rect(actions + Gap, 0, Children[2].DesiredSize.Width, _line));
        Children[3].Arrange(new Rect(time + Gap, 0, Children[3].DesiredSize.Width, _line));
        Children[4].Arrange(new Rect(finalSize.Width - Children[4].DesiredSize.Width, 0, Children[4].DesiredSize.Width, _line));
        return finalSize;
    }
}

using Avalonia;
using Avalonia.Controls;

namespace Skyreach.App.Controls;

/// <summary>Keep the strip outside the scrolling viewport. Measure actual presenters, including margins.</summary>
public sealed class TaskRows : ScrollViewer
{
    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // A constrained viewport can keep its desired size while the text inside grows.
        if (change.Property == ExtentProperty && _limit != int.MaxValue) InvalidateMeasure();
    }

    private const double Title = 56;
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
        var most = Math.Min(_limit, items.ItemCount);
        for (var i = 0; i < most; i++)
        {
            if (items.ContainerFromIndex(i) is not { } item) break;
            var next = rows + item.DesiredSize.Height;
            var room = Math.Min(size.Height, availableSize.Height);
            if (next > room + 0.01)
            {
                // A tall one, such as a draft, shows at least its title when that fits.
                if (room - rows >= Title) return size;
                break;
            }
            rows = next;
        }
        return rows > 0 && rows < size.Height ? base.MeasureOverride(availableSize.WithHeight(rows)) : size;
    }
}

/// <summary>Each tab gets its label and action width first. Share the remaining space,
/// shrinking only the labels (inside their Viewboxes) if the strip is crowded.</summary>
public sealed class TaskTabStrip : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(availableSize.WithWidth(double.PositiveInfinity));
        return new Size(Math.Min(availableSize.Width, Children.Sum(c => c.DesiredSize.Width)), Children.Max(c => c.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var tabs = Children.Where(c => c.IsVisible).ToArray();
        if (tabs.Length == 0) return finalSize;
        var extra = (finalSize.Width - tabs.Sum(c => c.DesiredSize.Width)) / tabs.Length;
        double left = 0;
        foreach (var tab in tabs)
        {
            var width = Math.Max(0, tab.DesiredSize.Width + extra);
            tab.Arrange(new Rect(left, 0, width, finalSize.Height));
            left += width;
        }
        return finalSize;
    }
}

/// <summary>Lay out the second line at its natural width, trimming long names before the
/// clock and leaving room for a blocker. The clock follows the text even on wide cards.
/// When it is crowded, the clock goes before a stall or a reason loses its words.</summary>
public sealed class TaskCardLine : Panel
{
    private bool _clock = true;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(availableSize.WithWidth(double.PositiveInfinity));
        var (project, fields, time, alert, note) = (Children[0], Children[1], Children[2], Children[3], Children[4]);
        _clock = alert.DesiredSize.Width + note.DesiredSize.Width <= 0 || Children.Sum(c => c.DesiredSize.Width) <= availableSize.Width;
        // It keeps its place in the tree, so that the next measure can bring it back.
        time.Opacity = _clock ? 1 : 0;
        time.Measure(availableSize);
        alert.Measure(availableSize);
        var clock = _clock ? time.DesiredSize.Width : 0;
        var room = Math.Max(0, availableSize.Width - clock - alert.DesiredSize.Width);
        var limit = Math.Max(0, room - Math.Min(note.DesiredSize.Width, room * 0.6));
        // A long folder name cannot push the running account off the card. Beside a stall or a reason, both only stay recognizable.
        var reserve = Math.Min(fields.DesiredSize.Width, Math.Min(150, limit * (_clock ? 0.8 : 0.55)));
        project.Measure(availableSize.WithWidth(Math.Max(0, limit - reserve)));
        fields.Measure(availableSize.WithWidth(Math.Max(0, limit - project.DesiredSize.Width)));
        note.Measure(availableSize.WithWidth(Math.Max(0, room - project.DesiredSize.Width - fields.DesiredSize.Width)));
        return new Size(Children.Sum(c => c.DesiredSize.Width) - (_clock ? 0 : time.DesiredSize.Width), Children.Max(c => c.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double left = 0;
        foreach (var child in Children)
        {
            child.Arrange(new Rect(left, 0, child.DesiredSize.Width, finalSize.Height));
            if (_clock || child != Children[2]) left += child.DesiredSize.Width;
        }
        return finalSize;
    }
}

/// <summary>Marker, two lines of text, actions, ring and arrow. Only wrap actions when the title would disappear, or on a card
/// as narrow as on a phone when they would cut the text.</summary>
public sealed class TaskCardPanel : Panel
{
    private const double Gap = 8, Phone = 345, OneIcon = 40;
    private bool _narrow;
    private bool _wrap;
    private double _line;

    protected override Size MeasureOverride(Size availableSize)
    {
        var space = availableSize.WithHeight(double.PositiveInfinity);
        foreach (var i in new[] { 0, 2, 3 }) Children[i].Measure(space);
        _narrow = availableSize.Width < Phone;
        var room = availableSize.Width - Children[0].DesiredSize.Width - Gap - LinksWidth;
        // Leave the selected account and the timer readable before dispatch.
        var minText = DataContext is ViewModels.TaskItem { CanSend: true } ? 280 : DataContext is ViewModels.TaskItem { IsRunning: true } ? 156 : 78;
        _wrap = ActionsWidth > 0 && room - ActionsWidth < minText;
        if (!_wrap && _narrow && ActionsWidth > OneIcon)
        {
            Children[1].Measure(Size.Infinity);
            _wrap = Children[1].DesiredSize.Width > room - ActionsWidth;
        }
        Children[1].Measure(space.WithWidth(Math.Max(0, room - (_wrap ? 0 : ActionsWidth))));
        _line = Children.Where((_, i) => !_wrap || i != 2).Max(c => c.DesiredSize.Height);
        return new Size(availableSize.Width, _line + (_wrap ? Children[2].DesiredSize.Height + 4 : 0));
    }

    private double ActionsWidth => Children[2].DesiredSize.Width is > 0 and var w ? w + Gap : 0;
    // Cards with and without a ring line up, unless the room is needed for the text.
    private double LinksWidth => Math.Max(_narrow ? 0 : 56, Children[3].DesiredSize.Width) + Gap;

    protected override Size ArrangeOverride(Size finalSize)
    {
        var left = Children[0].DesiredSize.Width;
        var links = finalSize.Width - LinksWidth;
        var actions = links - (_wrap ? 0 : ActionsWidth);
        Children[0].Arrange(new Rect(0, 0, left, _line));
        Children[1].Arrange(new Rect(left + Gap, 0, Math.Max(0, actions - left - Gap), _line));
        Children[2].Arrange(_wrap ? new Rect(0, _line + 4, finalSize.Width, Children[2].DesiredSize.Height)
            : new Rect(actions + Gap, 0, Children[2].DesiredSize.Width, _line));
        Children[3].Arrange(new Rect(finalSize.Width - Children[3].DesiredSize.Width, 0, Children[3].DesiredSize.Width, _line));
        return finalSize;
    }
}

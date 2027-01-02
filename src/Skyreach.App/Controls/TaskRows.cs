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
        if (change.Property == ExtentProperty) InvalidateMeasure();
        if (change.Property == OffsetProperty || change.Property == ViewportProperty) ClipRows();
    }

    internal const double LargestCard = 340;
    public static readonly StyledProperty<double> CardRoomProperty = AvaloniaProperty.Register<TaskRows, double>(nameof(CardRoom), LargestCard);
    /// <summary>How high one card may be that scrolls by itself.</summary>
    public double CardRoom { get => GetValue(CardRoomProperty); set => SetValue(CardRoomProperty, value); }

    /// <summary>How many cards at the top wait for the user. As many of them as possible are in view, whatever their height.</summary>
    private static int Pending(ItemsControl items) =>
        items.ItemsView.TakeWhile(i => i is ViewModels.PermissionRow or ViewModels.TaskItem { IsPinned: true }).Count();

    // Only the visible portion of the first card counts. Never expose a sliver of
    // another one during wheel, keyboard, drag or touch scrolling between rows.
    private void ClipRows()
    {
        if (Content is not ItemsControl items) return;
        if (Pending(items) > 0)
        {
            items.Clip = null;
            return;
        }
        var bottom = 0d;
        var count = 0;
        for (var i = 0; i < items.ItemCount && count < _limit; i++)
        {
            if (items.ContainerFromIndex(i) is not { } row) break;
            bottom += row.DesiredSize.Height;
            if (bottom > Offset.Y + 0.01) count++;
        }
        items.Clip = bottom < Offset.Y + Viewport.Height - 0.01 && count == _limit
            ? new Avalonia.Media.RectangleGeometry(new Rect(0, 0, Viewport.Width, bottom)) : null;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        ClipRows();
        return size;
    }

    internal static int Cap(double height) => height switch { < 520 => 2, < 640 => 3, _ => 4 };
    private int _limit = 4;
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
        if (Content is not ItemsControl items) return size;
        // Keep the extent and viewport stable as cards scroll. The last page
        // must also fit without a fifth card or ScrollToEnd loses its anchor.
        var room = Math.Min(size.Height, availableSize.Height);
        var heights = new List<double>();
        for (var i = 0; i < items.ItemCount; i++)
            if (items.ContainerFromIndex(i) is { } item) heights.Add(item.DesiredSize.Height);
        if (heights.Count == 0) return size;
        if (Pending(items) is > 0 and var pending)
        {
            // All of them with at least one of the other tasks, and no cut card unless they need all the room.
            var (high, whole) = (0d, 0);
            foreach (var height in heights.Take(Math.Max(_limit, pending + 1)))
            {
                if (high + height > room + 0.01) break;
                high += height;
                whole++;
            }
            if (whole < Math.Min(pending, heights.Count)) high = room;
            return high > 0 && high < size.Height ? base.MeasureOverride(availableSize.WithHeight(high)) : size;
        }
        var span = heights.Take(_limit).Sum();
        var cap = span;
        for (var i = _limit; i < heights.Count; ++i)
        {
            span += heights[i] - heights[i - _limit];
            cap = Math.Min(cap, span);
        }
        var rows = 0d;
        foreach (var height in heights.Take(_limit))
        {
            if (rows + height > Math.Min(room, cap) + 0.01) break;
            rows += height;
        }
        // One oversized card must remain scrollable, including all its actions.
        var target = rows > 0 ? rows : Math.Min(room, cap);
        return target > 0 && target < size.Height ? base.MeasureOverride(availableSize.WithHeight(target)) : size;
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

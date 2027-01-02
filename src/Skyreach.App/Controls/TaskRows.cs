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
    }

    internal const double LargestCard = 340;
    public static readonly StyledProperty<double> CardRoomProperty = AvaloniaProperty.Register<TaskRows, double>(nameof(CardRoom), LargestCard);
    /// <summary>How high one card may be that scrolls by itself.</summary>
    public double CardRoom { get => GetValue(CardRoomProperty); set => SetValue(CardRoomProperty, value); }

    /// <summary>How many cards at the top wait for the user. As many of them as possible are in view, whatever their height.</summary>
    private static int Pending(ItemsControl items) =>
        items.ItemsView.TakeWhile(i => i is ViewModels.PermissionRow or ViewModels.TaskItem { IsPinned: true }).Count();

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
        // The leading rows set the height once, independently of the scroll offset.
        // Let the viewport show partial rows as they pass through either edge.
        var pending = Pending(items);
        var count = Math.Min(items.ItemCount, Math.Max(_limit, pending + 1));
        var height = 0d;
        for (var i = 0; i < count; i++)
        {
            if (items.ContainerFromIndex(i) is not { } row) return size;
            var next = height + row.DesiredSize.Height;
            if (next > size.Height + 0.01)
            {
                // Leave the available room to an oversized card or pending requests.
                if (i == 0 || i < pending) return size;
                break;
            }
            height = next;
        }
        return height > 0 && height < size.Height ? base.MeasureOverride(availableSize.WithHeight(height)) : size;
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
        // Why a task holds up others matters more than the whole name of its project.
        var limit = Math.Max(0, room - Math.Min(note.DesiredSize.Width, room * (DataContext is ViewModels.TaskItem { IsBlocker: true, IsEnded: true } ? 0.85 : 0.6)));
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

/// <summary>Marker, two lines of text, actions, ring and arrow. Wrap controls only when they leave too little room for text.</summary>
public sealed class TaskCardPanel : Panel
{
    private const double Gap = 8, TitleGap = 10, Phone = 345;
    private bool _narrow;
    private bool _wrap;
    private double _line;

    protected override Size MeasureOverride(Size availableSize)
    {
        var space = availableSize.WithHeight(double.PositiveInfinity);
        foreach (var i in new[] { 0, 2, 3 }) Children[i].Measure(space);
        _narrow = availableSize.Width < Phone;
        var room = availableSize.Width - Children[0].DesiredSize.Width - TitleGap - LinksWidth;
        // Leave the selected account and the timer readable before dispatch.
        var minText = DataContext is ViewModels.TaskItem { CanSend: true } ? 280 : DataContext is ViewModels.TaskItem { IsRunning: true } ? 156 : 78;
        _wrap = ActionsWidth > 0 && room - ActionsWidth < minText;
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
        Children[1].Arrange(new Rect(left + TitleGap, 0, Math.Max(0, actions - left - Gap), _line));
        Children[2].Arrange(_wrap ? new Rect(0, _line + 4, finalSize.Width, Children[2].DesiredSize.Height)
            : new Rect(actions + Gap, 0, Children[2].DesiredSize.Width, _line));
        Children[3].Arrange(new Rect(finalSize.Width - Children[3].DesiredSize.Width, 0, Children[3].DesiredSize.Width, _line));
        return finalSize;
    }
}

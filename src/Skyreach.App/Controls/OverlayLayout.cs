using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace Skyreach.App.Controls;

/// <summary>
/// A stack whose last scrolling parts get smaller first when it has less room than its content needs. In a scroller of its own, which would
/// give it any height, the limit is that room. It is higher than the limit only when its parts are as small as they may get.
/// </summary>
public class ShrinkStack : StackPanel
{
    protected override Type StyleKeyOverride => typeof(StackPanel);

    /// <summary>How small a part may get. Without it, it keeps its height.</summary>
    public static readonly AttachedProperty<double> LeastProperty = AvaloniaProperty.RegisterAttached<ShrinkStack, Control, double>("Least", double.PositiveInfinity);
    public static double GetLeast(Control control) => control.GetValue(LeastProperty);
    public static void SetLeast(Control control, double value) => control.SetValue(LeastProperty, value);

    /// <summary>How many times its least height a part keeps while the others can still get smaller.</summary>
    private const double Readable = 2.5;
    private double _limit = double.PositiveInfinity;

    /// <summary>Sets the limit, also while a parent further up is measured. The ones in between would keep their old size.</summary>
    internal void SetLimit(double limit, Layoutable top)
    {
        if (limit.Equals(_limit)) return;
        _limit = limit;
        for (Visual? part = this; part != null && part != top; part = part.GetVisualParent()) (part as Layoutable)?.InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var wanted = base.MeasureOverride(availableSize);
        var room = Math.Min(availableSize.Height, _limit);
        var over = wanted.Height - room;
        if (over <= 0) return wanted;
        // All of them stay readable as long as that is enough.
        foreach (var share in new[] { Readable, 1 })
            for (var i = Children.Count - 1; i >= 0 && over > 0; i--)
            {
                var child = Children[i];
                var height = child.DesiredSize.Height;
                var least = GetLeast(child) * share;
                if (!child.IsVisible || height <= least) continue;
                child.Measure(new Size(availableSize.Width, Math.Max(least, height - over)));
                over -= height - child.DesiredSize.Height;
            }
        return wanted.WithHeight(room + Math.Max(0, over));
    }
}

/// <summary>
/// The parts of the panel, from top to bottom. It is as high as they are, unless the panel has a height of its own: then the conversation
/// takes what the others leave, and they scroll before it gets too small.
/// </summary>
public sealed class OverlayContent : Grid
{
    protected override Type StyleKeyOverride => typeof(Grid);

    public TaskRows? Rows { get; set; }
    public double TotalHeight { get; set; }

    public static readonly StyledProperty<bool> FillsProperty = AvaloniaProperty.Register<OverlayContent, bool>(nameof(Fills));
    public bool Fills { get => GetValue(FillsProperty); set => SetValue(FillsProperty, value); }

    /// <summary>No conversation has begun, so the tasks can have its room.</summary>
    public static readonly StyledProperty<bool> TasksFirstProperty = AvaloniaProperty.Register<OverlayContent, bool>(nameof(TasksFirst));
    public bool TasksFirst { get => GetValue(TasksFirstProperty); set => SetValue(TasksFirstProperty, value); }

    static OverlayContent()
    {
        AffectsMeasure<OverlayContent>(FillsProperty, TasksFirstProperty);
        AffectsArrange<OverlayContent>(FillsProperty);
    }

    /// <summary>The tasks, in a scroller of their own in this panel.</summary>
    public ShrinkStack? Tasks { get; set; }

    private double _rest;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!Fills || double.IsInfinity(availableSize.Height))
        {
            Tasks?.SetLimit(double.PositiveInfinity, this);
            if (Rows != null) (Rows.RowLimit, Rows.CardRoom) = (4, TaskRows.LargestCard);
            return base.MeasureOverride(availableSize);
        }
        double Take(int row, double height)
        {
            var taken = 0.0;
            foreach (var child in Children)
            {
                if (GetRow(child) != row) continue;
                child.Measure(new Size(availableSize.Width, Math.Max(0, height)));
                taken = Math.Max(taken, child.DesiredSize.Height);
            }
            return taken;
        }
        var rest = availableSize.Height - Take(0, double.PositiveInfinity);
        // Measure the composer first. Its own scrollers handle attachments and long drafts.
        rest -= Take(5, Math.Max(rest - 164, 132));
        rest -= Take(4, Math.Max(0, rest - 154));
        if (Rows != null) Rows.RowLimit = TaskRows.Cap(TotalHeight);
        var room = Math.Max(0, rest - (TasksFirst ? 0 : Math.Clamp(rest - 152, 42, 126)));
        // A request has its buttons below a text that scrolls, so it must fit as a whole.
        if (Rows != null) Rows.CardRoom = Math.Clamp(room - 12, 120, TaskRows.LargestCard);
        Tasks?.SetLimit(Math.Max(0, room - Tasks.Margin.Top - Tasks.Margin.Bottom), this);
        rest -= Take(1, room);
        Take(2, _rest = Math.Max(0, rest));
        return availableSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (!Fills || double.IsInfinity(finalSize.Height)) return base.ArrangeOverride(finalSize);
        var y = 0.0;
        foreach (var child in Children.OrderBy(GetRow).Where(c => c.IsVisible).ToList())
        {
            var height = GetRow(child) == 2 ? _rest : child.DesiredSize.Height;
            child.Arrange(new Rect(0, y, finalSize.Width, height));
            y += height;
        }
        return finalSize;
    }
}

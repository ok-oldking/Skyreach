using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;

namespace Skyreach.App.Controls;

/// <summary>What a row of a page does in a window as narrow as a phone.</summary>
public static class NarrowRow
{
    /// <summary>Set on the window, for everything in it.</summary>
    public static readonly AttachedProperty<bool> IsNarrowProperty = AvaloniaProperty.RegisterAttached<Control, bool>("IsNarrow", typeof(NarrowRow), inherits: true);
    public static bool GetIsNarrow(Control control) => control.GetValue(IsNarrowProperty);
    public static void SetIsNarrow(Control control, bool value) => control.SetValue(IsNarrowProperty, value);

    /// <summary>The first part of a grid with one row gets a line of its own, above the others.</summary>
    public static readonly AttachedProperty<bool> StacksProperty = AvaloniaProperty.RegisterAttached<Grid, bool>("Stacks", typeof(NarrowRow));
    public static bool GetStacks(Grid grid) => grid.GetValue(StacksProperty);
    public static void SetStacks(Grid grid, bool value) => grid.SetValue(StacksProperty, value);

    /// <summary>The columns of a grid there, such as with less room for its labels.</summary>
    public static readonly AttachedProperty<string?> ColumnsProperty = AvaloniaProperty.RegisterAttached<Grid, string?>("Columns", typeof(NarrowRow));
    public static string? GetColumns(Grid grid) => grid.GetValue(ColumnsProperty);
    public static void SetColumns(Grid grid, string? value) => grid.SetValue(ColumnsProperty, value);
    private static readonly AttachedProperty<ColumnDefinitions?> UsualProperty = AvaloniaProperty.RegisterAttached<Grid, ColumnDefinitions?>("Usual", typeof(NarrowRow));

    static NarrowRow()
    {
        IsNarrowProperty.Changed.AddClassHandler<Grid>((grid, _) => Arrange(grid));
        StacksProperty.Changed.AddClassHandler<Grid>((grid, _) => Arrange(grid));
        ColumnsProperty.Changed.AddClassHandler<Grid>((grid, _) => Arrange(grid));
    }

    private static void Arrange(Grid grid)
    {
        var narrow = GetIsNarrow(grid);
        if (GetColumns(grid) is { } columns && narrow != (grid.GetValue(UsualProperty) != null))
        {
            var usual = grid.GetValue(UsualProperty);
            grid.SetValue(UsualProperty, narrow ? grid.ColumnDefinitions : null);
            grid.ColumnDefinitions = usual ?? new(columns);
        }
        if (!GetStacks(grid)) return;
        if (narrow == (grid.RowDefinitions.Count == 2)) return;
        grid.RowDefinitions = new(narrow ? "Auto,Auto" : "");
        grid.RowSpacing = narrow ? 6 : 0;
        for (var i = 0; i < grid.Children.Count; i++)
            if (i == 0) Grid.SetColumnSpan(grid.Children[i], narrow ? grid.ColumnDefinitions.Count : 1);
            else Grid.SetRow(grid.Children[i], narrow ? 1 : 0);
    }
}

/// <summary>The pages of a narrow window side by side, each as wide as the others. The arrow keys go through them.</summary>
public sealed class PageStrip : UniformGrid, INavigableContainer
{
    public PageStrip() => Rows = 1;

    public IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap)
    {
        var at = from is Control control ? Children.IndexOf(control) : -1;
        var next = direction switch
        {
            NavigationDirection.First => 0,
            NavigationDirection.Last => Children.Count - 1,
            NavigationDirection.Left or NavigationDirection.Up or NavigationDirection.Previous => at - 1,
            NavigationDirection.Right or NavigationDirection.Down or NavigationDirection.Next => at + 1,
            _ => at
        };
        if (wrap && Children.Count > 0) next = (next + Children.Count) % Children.Count;
        return next >= 0 && next < Children.Count ? Children[next] : null;
    }
}

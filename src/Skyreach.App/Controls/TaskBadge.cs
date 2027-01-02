using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Skyreach.App.ViewModels;

namespace Skyreach.App.Controls;

/// <summary>The same left column for a live task, an unread result and a chat report.</summary>
public sealed class TaskBadge : Border
{
    public static readonly StyledProperty<TaskMark> MarkProperty = AvaloniaProperty.Register<TaskBadge, TaskMark>(nameof(Mark));
    public static readonly StyledProperty<bool> ReducedMotionProperty = AvaloniaProperty.Register<TaskBadge, bool>(nameof(ReducedMotion));
    public TaskMark Mark { get => GetValue(MarkProperty); set => SetValue(MarkProperty, value); }
    public bool ReducedMotion { get => GetValue(ReducedMotionProperty); set => SetValue(ReducedMotionProperty, value); }
    private readonly PathIcon _icon = new() { Width = 12, Height = 12, IsHitTestVisible = false };

    public TaskBadge()
    {
        Width = Height = 24;
        CornerRadius = new(12);
        VerticalAlignment = VerticalAlignment.Center;
        Child = _icon;
        Update();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MarkProperty || change.Property == ReducedMotionProperty) Update();
    }

    private void Update()
    {
        var (glyph, color) = Mark switch
        {
            TaskMark.Completed => ("IconCheck", "SuccessBrush"),
            TaskMark.Settled => ("IconCheck", "MutedTextBrush"),
            TaskMark.Stopped => ("IconStop", "MutedTextBrush"),
            TaskMark.Failed => ("IconClose", "DangerBrush"),
            TaskMark.Attention => ("IconInfo", "AttentionBrush"),
            TaskMark.Draft => ("IconPencil", "WarningBrush"),
            TaskMark.Queued => ("IconClock", "MutedTextBrush"),
            TaskMark.Running => ("IconRun", "AccentBrush"),
            TaskMark.Checking => ("IconSearch", "AccentBrush"),
            TaskMark.Recovering => ("IconRecheck", "AccentBrush"),
            TaskMark.Blocked => ("IconAlert", "BlockerBrush"),
            _ => ("IconInfo", "AccentBrush")
        };
        _icon.Data = Application.Current?.FindResource(glyph) as Geometry;
        if (Application.Current?.FindResource(color) is ISolidColorBrush brush)
        {
            _icon.Foreground = brush;
            Background = new SolidColorBrush(Color.FromArgb(0x2E, brush.Color.R, brush.Color.G, brush.Color.B));
        }
        Classes.Set("moving", !ReducedMotion && Mark is TaskMark.Running or TaskMark.Checking or TaskMark.Recovering);
    }
}

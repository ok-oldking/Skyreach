using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;

namespace Skyreach.App.Views;

public partial class OverlayWindow
{
    private void DraftEditorOpened(object? sender, EventArgs e) => _vm.EditingDraft = true;

    private void DraftEditorClosed(object? sender, EventArgs e)
    {
        _vm.EditingDraft = false;
        _vm.RevealDraftWhenReady();
    }

    private void OnCombineTask(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TaskItem task } button) return;
        new MenuFlyout
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
            ItemsSource = task.JoinChoices.Select(c => new MenuItem { Header = c.Label, Command = task.JoinCommand, CommandParameter = c.Value }).ToList()
        }.ShowAt(button);
    }

    private void EnableTaskReordering()
    {
        string? source = null;
        Border? marker = null;
        bool after = false;

        void Mark(Border? card, bool below = false)
        {
            if (marker == card && after == below) return;
            marker?.Classes.Remove(after ? "insertAfter" : "insertBefore");
            (marker, after) = (card, below);
            marker?.Classes.Add(after ? "insertAfter" : "insertBefore");
        }

        void Locate(PointerEventArgs e)
        {
            var position = e.GetPosition(ActiveTaskList);
            if (!new Rect(ActiveTaskList.Bounds.Size).Contains(position)) { Mark(null); return; }
            var dy = position.Y < 16 ? -12 : position.Y > ActiveTaskList.Bounds.Height - 16 ? 12 : 0;
            if (dy != 0) ActiveTaskList.Offset += new Vector(0, dy);
            foreach (var card in ActiveTaskItems.GetVisualDescendants().OfType<Border>())
            {
                if (!card.Classes.Contains("task") || !card.IsEffectivelyVisible ||
                    card.DataContext is not TaskItem { Movable: true } item || item.Id == source) continue;
                var point = e.GetPosition(card);
                if (!new Rect(card.Bounds.Size).Contains(point)) continue;
                Mark(card, point.Y >= card.Bounds.Height / 2);
                return;
            }
            Mark(null);
        }

        ActiveTaskItems.PointerPressed += (_, e) =>
        {
            if (!_vm.IsExpanded || !e.GetCurrentPoint(ActiveTaskItems).Properties.IsLeftButtonPressed ||
                e.Source is not Visual visual || visual.GetSelfAndVisualAncestors().OfType<Border>()
                    .FirstOrDefault(b => b.Classes.Contains("queueHandle"))?.DataContext is not TaskItem { Movable: true } item) return;
            source = item.Id;
            e.Pointer.Capture(ActiveTaskItems);
            e.Handled = true;
        };
        ActiveTaskItems.PointerMoved += (_, e) =>
        {
            if (source != null && e.Pointer.Captured == ActiveTaskItems) Locate(e);
        };
        ActiveTaskItems.PointerReleased += (_, e) =>
        {
            if (source is not { } id || e.Pointer.Captured != ActiveTaskItems) return;
            Locate(e);
            var target = (marker?.DataContext as TaskItem)?.Id;
            var below = after;
            e.Pointer.Capture(null);
            e.Handled = true;
            if (target != null) _vm.MoveTask(id, target, below);
        };
        ActiveTaskItems.PointerCaptureLost += (_, _) =>
        {
            source = null;
            Mark(null);
        };
    }
}

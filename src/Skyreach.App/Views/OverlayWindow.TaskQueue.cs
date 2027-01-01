using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;

namespace Skyreach.App.Views;

public partial class OverlayWindow
{

    private void EditDraftRequest(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TaskItem row } button) return;
        _host.Agents.ReviewDraft(row.Id);
        var request = button.GetVisualAncestors().OfType<ContentControl>().FirstOrDefault(c => c.Classes.Contains("draftEditor"))?
            .GetVisualDescendants().OfType<TextBox>().FirstOrDefault(b => b.Classes.Contains("queuedRequest"));
        request?.Focus();
        request?.BringIntoView();
    }

    private void DraftFieldFocused(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TaskItem row } && e.Source is TextBox or ComboBox)
            _host.Agents.ReviewDraft(row.Id);
    }

    private void DraftPickerOpened(object? sender, EventArgs e)
    {
        if (sender is ComboBox box && box.GetVisualAncestors().OfType<ContentControl>()
            .FirstOrDefault(c => c.Classes.Contains("draftEditor"))?.DataContext is TaskItem row)
            _host.Agents.ReviewDraft(row.Id);
    }

    private void DraftAgentSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: TaskItem row, SelectedItem: Choice choice } box) return;
        // The binding also selects the default on first render and on snapshot refresh.
        if (!row.CanChooseAgent || choice.Value == row.SelectedAgent?.Value) return;
        row.PickAgentCommand.Execute(choice.Value);
        // A rejected change must leave the actual account selected.
        if (box.DataContext == row && box.SelectedItem != row.SelectedAgent)
            box.SetCurrentValue(ComboBox.SelectedItemProperty, row.SelectedAgent);
    }


    private void EditAssignment(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TaskItem row }) return;
        if (row.EditingAssignment) row.FinishAssignment(_host.Agents, false);
        else row.BeginAssignment(_host.Agents);
    }

    private void FinishAssignment(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TaskItem row } button) return;
        if (row.FinishAssignment(_host.Agents, button.Classes.Contains("saveAssignment")) is { } error)
            _vm.ShowError(error);
        _vm.RefreshTasks();
        _vm.RevealDraftWhenReady();
    }

    private void OnEmptyQueues(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        new MenuFlyout
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
            ItemsSource = _vm.EmptyQueues.Select(p => new MenuItem
            {
                Header = p.Label, Command = _vm.ResumeEmptyQueueCommand, CommandParameter = p.Value
            }).ToList()
        }.ShowAt(button);
    }

    private void ScrollProjects(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y == 0 || ProjectScroller.Extent.Width <= ProjectScroller.Viewport.Width) return;
        ProjectScroller.Offset -= new Vector(e.Delta.Y * 80, 0);
        e.Handled = true;
    }

    private void ProjectKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right)) return;
        _vm.StepProjectCommand.Execute(e.Key == Key.Right ? "next" : "previous");
        e.Handled = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            ProjectTabs.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.DataContext is QueueProject { Selected: true })?.Focus(NavigationMethod.Directional));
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
                // The actions can wrap below the handle. Its centre remains the drop boundary.
                var handle = card.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("queueHandle"));
                Mark(card, handle == null ? point.Y >= card.Bounds.Height / 2 : e.GetPosition(handle).Y >= handle.Bounds.Height / 2);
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

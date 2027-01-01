using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;

namespace Skyreach.App.Views;

public partial class OverlayWindow
{

    private void DraftFieldFocused(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TaskItem row } && row.CanSend &&
            (e.Source is ComboBox || e.Source is Button button && button.Classes.Contains("draftAgent")))
            _host.Agents.ReviewDraft(row.Id);
    }

    private void DraftPickerOpened(object? sender, EventArgs e)
    {
        if (sender is ComboBox box && box.GetVisualAncestors().OfType<ContentControl>()
            .FirstOrDefault(c => c.Classes.Contains("draftEditor"))?.DataContext is TaskItem row)
            _host.Agents.ReviewDraft(row.Id);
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

    // The button that was pressed goes away. The keyboard goes on with the harmless answer, and after it back to Stop.
    private void OnAskStop(object? sender, RoutedEventArgs e) => FocusBeside(sender, "keepRunning");
    private void OnKeepRunning(object? sender, RoutedEventArgs e) => FocusBeside(sender, "askStop");

    private void OnStopQuestionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || sender is not Control { DataContext: TaskItem task }) return;
        e.Handled = true;
        FocusBeside(sender, "askStop");
        _vm.KeepRunningCommand.Execute(task);
    }

    private static void FocusBeside(object? sender, string name)
    {
        if (sender is not Control control || control.FindAncestorOfType<WrapPanel>() is not { } actions) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            actions.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains(name) && b.IsEffectivelyVisible)?.Focus());
    }

    private void CardMenu(object? sender, ContextRequestedEventArgs e) => e.Handled = OpenMenu(sender);

    private void EnableHolding(object? sender, RoutedEventArgs e)
    {
        if (sender is Border card) card.SetValue(InputElement.IsHoldingEnabledProperty, true);
    }

    private void HoldCard(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState == HoldingState.Started) e.Handled = OpenMenu(sender);
    }

    private bool OpenMenu(object? sender)
    {
        if (sender is not Border { DataContext: TaskItem row } card || !_vm.VisibleTasks.Contains(row)) return false;
        var menu = new MenuFlyout();
        void Add(string label, Action action)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        var key = row.ProjectKey;
        if (row.HasQueue && !_vm.PausedProjects.Any(p => p.Key == key))
            Add(Core.Localization.Localizer.T("Pause the queue of {0}", row.Project), () => _vm.PauseQueue(key));
        var line = _vm.VisibleTasks.Where(t => t.Movable && t.ProjectKey == key).ToList();
        var index = line.IndexOf(row);
        if (index > 0) Add(Core.Localization.Localizer.T("Move up"), () => _vm.MoveTask(row.Id, line[index - 1].Id, false));
        if (index >= 0 && index + 1 < line.Count) Add(Core.Localization.Localizer.T("Move down"), () => _vm.MoveTask(row.Id, line[index + 1].Id, true));
        if (menu.Items.Count == 0) return false;
        menu.ShowAt(card);
        return true;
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
        (IPointer Pointer, TaskItem Item, Point Start)? press = null;
        Border? marker = null;
        bool after = false;

        void Mark(Border? card, bool below = false)
        {
            if (marker == card && after == below) return;
            marker?.Classes.Remove(after ? "insertAfter" : "insertBefore");
            (marker, after) = (card, below);
            marker?.Classes.Add(after ? "insertAfter" : "insertBefore");
        }

        void Locate(PointerEventArgs e, TaskItem source, bool scroll)
        {
            var position = e.GetPosition(ActiveTaskList);
            if (!_vm.IsExpanded || !source.Movable || !_vm.PresentedTasks.Contains(source) ||
                !new Rect(ActiveTaskList.Bounds.Size).Contains(position))
            {
                Mark(null);
                return;
            }
            // Hit-test the scrolled viewport, including its clip and scrollbar, independently of capture.
            var hit = ActiveTaskList.InputHitTest(position) as Visual;
            var card = hit?.GetSelfAndVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("task"));
            // The marker trades two pixels of margin for a border. The content stays still.
            if (card is { Child: { } content, DataContext: TaskItem { Movable: true } item } &&
                item != source && item.ProjectKey == source.ProjectKey)
                Mark(card, e.GetPosition(content).Y >= content.Bounds.Height / 2);
            else Mark(null);
            if (!scroll) return;
            var dy = position.Y < 16 ? -12 : position.Y > ActiveTaskList.Bounds.Height - 16 ? 12 : 0;
            if (dy != 0) ActiveTaskList.Offset += new Vector(0, dy);
        }

        // Observe the details button before it handles the press. Leave clicks, touch scrolling,
        // long presses and the card's other controls to their normal handlers.
        ActiveTaskItems.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!_vm.IsExpanded || e.Pointer.Type != PointerType.Mouse ||
                e.GetCurrentPoint(ActiveTaskItems).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed ||
                e.Source is not Visual visual) return;
            foreach (var part in visual.GetSelfAndVisualAncestors())
            {
                if (part is Button button && !button.Classes.Contains("task") ||
                    part is ComboBox or TextBox or SelectableTextBlock or ScrollViewer or Controls.UsageRing) return;
                if (part is not Border card || !card.Classes.Contains("task")) continue;
                if (card.DataContext is TaskItem { Movable: true } item)
                    press = (e.Pointer, item, e.GetPosition(ActiveTaskList));
                return;
            }
        }, RoutingStrategies.Tunnel);
        ActiveTaskItems.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (press is not { } down || down.Pointer != e.Pointer ||
                !e.GetCurrentPoint(ActiveTaskItems).Properties.IsLeftButtonPressed) return;
            if (e.Pointer.Captured != ActiveTaskItems)
            {
                Vector delta = e.GetPosition(ActiveTaskList) - down.Start;
                if (delta.Length < 5) return;
                // Taking capture cancels the button's pending click even when we return to the title.
                e.Pointer.Capture(ActiveTaskItems);
            }
            Locate(e, down.Item, scroll: true);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        ActiveTaskItems.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (press is not { } down || down.Pointer != e.Pointer) return;
            press = null;
            if (e.Pointer.Captured != ActiveTaskItems) return;
            Locate(e, down.Item, scroll: false);
            var target = (marker?.DataContext as TaskItem)?.Id;
            var below = after;
            e.Pointer.Capture(null);
            e.Handled = true;
            if (target != null) _vm.MoveTask(down.Item.Id, target, below);
        }, RoutingStrategies.Tunnel);
        ActiveTaskList.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (press?.Pointer == e.Pointer && e.Pointer.Captured != ActiveTaskItems)
                e.Pointer.Capture(null);
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape || press is not { } down) return;
            down.Pointer.Capture(null);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        ActiveTaskItems.PointerCaptureLost += (_, e) =>
        {
            if (press?.Pointer == e.Pointer) press = null;
            Mark(null);
        };
    }
}

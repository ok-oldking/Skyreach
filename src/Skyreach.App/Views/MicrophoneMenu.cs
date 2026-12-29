using System.Collections.ObjectModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Skyreach.App.ViewModels;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Views;

internal static class MicrophoneMenu
{
    internal static MenuFlyout Create(VirtualMicPanel panel, Action? openSetup = null)
    {
        var items = new ObservableCollection<Control>();
        var menu = new MenuFlyout { ItemsSource = items, Placement = PlacementMode.BottomEdgeAlignedLeft };
        menu.Opening += (_, _) =>
        {
            items.Clear();
            var epoch = panel.View.AudioEpoch;
            foreach (var input in panel.Inputs())
            {
                var item = new MenuItem
                {
                    Header = input.Label, ToggleType = MenuItemToggleType.Radio,
                    GroupName = "input", IsChecked = input.Selected, IsEnabled = input.Enabled
                };
                AutomationProperties.SetName(item, input.Label);
                item.Click += (_, _) =>
                {
                    if (epoch != panel.View.AudioEpoch) return;
                    panel.Select(input);
                    if (input.Phone != null && panel.Idle && input.Phone.VirtualError != null) openSetup?.Invoke();
                };
                items.Add(item);
            }
            if (panel.Busy)
                items.Add(new MenuItem { Header = T("Waiting for the current recording to finish…"), IsEnabled = false });
            if (panel.Requested)
            {
                var stop = new MenuItem { Header = T("Stop virtual mic"), IsEnabled = !panel.Busy };
                stop.Click += (_, _) => { if (!panel.Busy && panel.Requested && epoch == panel.View.AudioEpoch) panel.StopByUser(); };
                items.Add(new Separator());
                items.Add(stop);
            }
            if (openSetup != null)
            {
                var setup = new MenuItem { Header = T("Virtual microphone setup") };
                setup.Click += (_, _) => openSetup();
                if (!panel.Requested) items.Add(new Separator());
                items.Add(setup);
            }
        };
        return menu;
    }
}

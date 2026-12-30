using System.Collections.ObjectModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Skyreach.App.ViewModels;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Views;

internal static class MicrophoneMenu
{
    /// <summary>The overlay passes openSetup and also offers phones that record and play. Settings and setup only choose a microphone.</summary>
    internal static MenuFlyout Create(VirtualMicPanel panel, Action? openSetup = null)
    {
        var items = new ObservableCollection<Control>();
        var menu = new MenuFlyout { ItemsSource = items, Placement = PlacementMode.BottomEdgeAlignedLeft };
        menu.Opening += (_, _) =>
        {
            items.Clear();
            var epoch = panel.View.AudioEpoch;
            void Add(MicInput input, string? group)
            {
                var item = new MenuItem
                {
                    Header = input.Phone == null || input.Full ? input.Label : T("Share with other apps · {0}", input.Phone.DeviceName), ToggleType = MenuItemToggleType.Radio,
                    GroupName = "input", IsChecked = input.Selected, IsEnabled = input.Enabled
                };
                AutomationProperties.SetName(item, group == null ? input.Label : $"{group} · {input.Label}");
                var choose = item;
                if (input.Confirm && input.Enabled)
                {
                    choose = new MenuItem { Header = T("Cancel recording and switch") };
                    item.Items.Add(choose);
                }
                choose.Click += (_, _) =>
                {
                    if (epoch != panel.View.AudioEpoch) return;
                    panel.Select(input);
                    if (!input.Full && input.Phone != null && panel.Idle && input.Phone.VirtualError != null) openSetup?.Invoke();
                };
                items.Add(item);
            }
            void AddGroup(string? group, IReadOnlyList<MicInput> inputs)
            {
                if (group != null) items.Add(new MenuItem { Header = group, IsEnabled = false });
                foreach (var input in inputs) Add(input, group);
            }
            AddGroup(openSetup == null ? null : T("PC playback"), panel.Inputs());
            if (openSetup != null)
            {
                items.Add(new Separator());
                AddGroup(T("Phone recording and playback"), panel.PhoneInputs());
            }
            if (panel.Busy)
                items.Add(new MenuItem { Header = T("Waiting for the current recording to finish…"), IsEnabled = false });
            if (openSetup != null)
            {
                var setup = new MenuItem { Header = T("Virtual microphone setup") };
                setup.Click += (_, _) => openSetup();
                items.Add(new Separator());
                items.Add(setup);
            }
        };
        return menu;
    }
}

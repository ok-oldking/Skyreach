using Avalonia.Controls;
using Skyreach.App.ViewModels;

namespace Skyreach.App.Views;

/// <summary>The setup wizard, on the first run and from the settings.</summary>
public partial class SetupWindow : Window
{
    public SetupWindow() => InitializeComponent();

    public SetupWindow(SetupViewModel vm) : this()
    {
        DataContext = vm;
        MicrophonePicker.Flyout = MicrophoneMenu.Create(vm.MicPanel);
        CloseButton.Click += (_, _) => Close();
        vm.Finished += Close;
        vm.PropertyChanged += (_, e) =>
        {
            // Each page begins at its top.
            if (e.PropertyName == nameof(vm.Step)) Pages.Offset = default;
        };
        Closed += (_, _) => vm.Detach();
        // The user may come back from the settings of Windows.
        Activated += (_, _) => vm.MicrophoneWatch.Refresh();
        Opened += (_, _) =>
        {
            // A small screen shows less of a page at once, but always the buttons below it.
            if (Screens.ScreenFromWindow(this) is not { } screen) return;
            var room = screen.WorkingArea.Height / screen.Scaling - 24;
            if (Height <= room) return;
            Height = Math.Max(MinHeight, room);
            Position = new(Position.X, screen.WorkingArea.Y + (int)(12 * screen.Scaling));
        };
    }
}

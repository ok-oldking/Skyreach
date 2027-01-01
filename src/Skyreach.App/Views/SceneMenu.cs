using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Skyreach.App.Controls;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Views;

internal sealed class SceneMenu(OverlayViewModel vm, Control button, Action setup)
{
    private readonly StackPanel _rows = new() { Width = 308 };
    private readonly ScrollViewer _scroller = new();
    // Without the room above the button it covers the button instead of getting smaller.
    private readonly Flyout _flyout = new()
    {
        Placement = PlacementMode.TopEdgeAlignedRight,
        PlacementConstraintAdjustment = PopupPositionerConstraintAdjustment.FlipY | PopupPositionerConstraintAdjustment.SlideX | PopupPositionerConstraintAdjustment.SlideY
    };
    private object? _state;
    private PhoneSpeech? _probed;
    private Control? _message;
    private string _epoch = "";

    public static Flyout Create(OverlayViewModel vm, Control button, Action setup) => new SceneMenu(vm, button, setup).Build();

    /// <summary>The padding and border of the menu, and a gap to both edges of the screen.</summary>
    private const double Around = 2 * (10 + 1 + 4);
    /// <summary>Only a menu that is higher than the whole screen scrolls.</summary>
    internal static double MaxHeight(PixelRect workingArea, double scaling) => Math.Max(120, Math.Floor(workingArea.Height / scaling - Around));

    private void FitScreen()
    {
        var screens = TopLevel.GetTopLevel(button)?.Screens;
        if ((screens?.ScreenFromVisual(button) ?? screens?.Primary) is { } screen) _scroller.MaxHeight = MaxHeight(screen.WorkingArea, screen.Scaling);
    }

    private Flyout Build()
    {
        _flyout.FlyoutPresenterClasses.Add("audio");
        _scroller.Content = _rows;
        _flyout.Content = _scroller;
        _flyout.Opening += (_, _) =>
        {
            // Opens at once with what is known. To wait for the devices or VB-CABLE here would hold back the menu for up to a second, and a
            // second click meanwhile would close it as soon as it opens.
            _state = null;
            _probed = null;
            FitScreen();
            Refresh();
            vm.DevicesChanged += Refresh;
            _ = vm.ReadDevicesAsync();
        };
        _flyout.Closed += (_, _) => vm.DevicesChanged -= Refresh;
        return _flyout;
    }

    private static IBrush Brush(string key) => (IBrush)Application.Current!.FindResource(key)!;
    private static TextBlock Text(string text, double size, string brush = "TextBrush") =>
        new() { Text = text, FontSize = size, Foreground = Brush(brush), VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis };
    private static AudioIcon Icon(AudioIconKind kind, bool selected) => new()
    {
        Kind = kind, Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center,
        Foreground = Brush(selected ? "AccentBrush" : "TextBrush")
    };

    private static Grid Line(Control left, Control center, Control right, string columns = "Auto,*,Auto")
    {
        Grid.SetColumn(center, 1);
        Grid.SetColumn(right, 2);
        return new Grid { ColumnDefinitions = new(columns), ColumnSpacing = 8, Children = { left, center, right } };
    }

    private static Button Row(string name, Control content, Action click, bool selected = false, bool enabled = true)
    {
        var button = new Button { Content = content, Classes = { "audioRow" }, IsEnabled = enabled };
        if (selected) button.Classes.Add("selected");
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => { if (button.IsEnabled) click(); };
        return button;
    }

    private ToggleButton Switch(string label, bool on, bool enabled, Action toggle)
    {
        var button = new ToggleButton { Classes = { "audioSwitch" }, IsChecked = on, IsEnabled = enabled };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) =>
        {
            // A switch may need confirmation or fail. Only show the applied state.
            button.IsChecked = on;
            if (enabled) toggle();
            Refresh();
        };
        return button;
    }

    private void Header(string title, Control? label = null, Control? toggle = null)
    {
        var heading = Text(title, 14);
        heading.FontWeight = FontWeight.Bold;
        var line = Line(heading, label ?? new Panel(), toggle ?? new Panel(), "*,Auto,Auto");
        line.Margin = new Thickness(8, 3, 5, 4);
        _rows.Children.Add(line);
    }

    private void Pick(Control anchor, Func<bool, bool> apply, bool confirmed = false, bool cancels = true)
    {
        if (_message != null) _rows.Children.Remove(_message);
        if (_epoch != vm.AudioEpoch || !_rows.Children.Contains(anchor)) return;
        if (cancels && (vm.RecordingNow || vm.MicPanel.Busy) && !confirmed)
        {
            var label = T("Cancel recording and switch");
            _message = Row(label, Text(label, 13, "WarningBrush"), () => Pick(anchor, apply, true));
        }
        else
        {
            if (apply(confirmed)) { Refresh(); return; }
            _message = Text(vm.MicPanel.Busy ? T("Waiting for the current recording to finish…") : T("Device unavailable. Check the connection and try again."), 12, "WarningBrush");
            ((TextBlock)_message).TextWrapping = TextWrapping.Wrap;
        }
        _rows.Children.Insert(_rows.Children.IndexOf(anchor) + 1, _message);
        _message.BringIntoView();
    }

    private void Device(AudioDevice device, bool selected, Func<bool, bool> apply, string? reason = null, bool cancels = true)
    {
        var mark = reason != null ? Text(reason, 12, "TextBrush") : Text(selected ? "✓" : "", 14, "AccentBrush");
        mark.MaxWidth = 176;
        mark.TextWrapping = TextWrapping.Wrap;
        var line = Line(Icon(device.Icon, selected), Text(device.ShortName, 14), mark);
        Button button = null!;
        button = Row(device.Name, line, () => { if (!selected) Pick(button, apply, cancels: cancels); },
            selected, reason == null && !vm.SwitchingAudio);
        ToolTip.SetTip(button, reason == null ? device.Name : device.Name + "\n" + reason);
        _rows.Children.Add(button);
    }

    private void Sharing(PhoneSpeech? phone)
    {
        var panel = vm.MicPanel;
        var on = panel.Requested;
        var reason = phone == null ? null : panel.SetupReason(phone);
        var checking = phone != null && reason == null && !on && !panel.CableKnown;
        if (phone != null && phone != _probed) Dispatcher.UIThread.Post(CheckCable);
        _probed = phone;
        var note = reason ?? (phone == null ? T("Waiting for iPhone to connect…") : checking ? T("Checking VB-CABLE…") :
            panel.Ready ? T("iPhone mic available to other apps") : on ? panel.Status : T("Let other apps use the iPhone mic"));
        var sub = Text(note, 11, reason != null || phone == null ? "WarningBrush" : "MutedTextBrush");
        sub.TextWrapping = TextWrapping.Wrap;
        var title = T("Virtual microphone");
        var labels = new StackPanel { Spacing = 2, Children = { Text(title, 14), sub } };
        var box = new Border { Margin = new Thickness(28, 3, 0, 5), CornerRadius = new CornerRadius(7),
            BorderBrush = Brush("MenuFlyoutPresenterBorderBrush"), BorderThickness = new Thickness(1),
            Background = panel.Ready ? Brush("AudioSelectedBrush") : Brushes.Transparent };
        if (reason != null)
        {
            var link = T("Go to settings ›");
            box.Child = Row(link, Line(Icon(AudioIconKind.Cable, false), labels, Text(link, 13, "AccentBrush")),
                () => { _flyout.Hide(); setup(); });
        }
        else
        {
            var toggle = Switch(title, on, on || phone != null && !checking && !vm.SwitchingAudio,
                () => Pick(box, confirmed => vm.ToggleSharing(phone, confirmed)));
            box.Padding = new Thickness(8, 7, 5, 7);
            box.Child = Line(Icon(AudioIconKind.Cable, on), labels, toggle);
        }
        _rows.Children.Add(box);
    }

    private async void CheckCable()
    {
        await vm.MicPanel.ProbeCableAsync();
        if (_flyout.IsOpen) Refresh();
    }

    private void Refresh()
    {
        var panel = vm.MicPanel;
        var recording = vm.RecordingPhone;
        // Free mic hears something every few seconds during a call. New rows then would take the click away from the old ones.
        // The virtual microphone publishes status on a timer. Leave focus, scrolling
        // and a pending confirmation alone until a visible choice actually changes.
        object state = (vm.AudioEpoch, vm.Inputs, vm.Outputs, vm.ConnectedPhones.Count, recording,
            vm.OfflinePhone, vm.PcInput, vm.PcOutput, vm.ReadingOnPhone, vm.Narrating,
            vm.RecordingNow, panel.Requested, panel.Status, panel.Installing, panel.CableStatus, panel.CableKnown,
            recording?.Outputs, recording?.SelectedOutput, Instance.Language);
        if (state.Equals(_state)) return;
        _state = state;
        _epoch = vm.AudioEpoch;
        if (recording != _probed) _probed = null;
        _rows.Children.Clear();
        _message = null;

        Header(T("Recording"));
        if (vm.OfflinePhone)
        {
            Device(vm.RecordingDevice, true, _ => false, T("Disconnected"));
            if (vm.OfflineIPhone) Sharing(null);
        }
        foreach (var phone in vm.ConnectedPhones)
        {
            Device(vm.PhoneDevice(phone, true), phone == recording, confirmed => vm.PickInput(phone, "", confirmed),
                phone.SupportsRelease ? null : T("Update Skyreach Client on the phone."));
            if (phone == recording && phone.IsIos) Sharing(phone);
        }
        foreach (var name in vm.Inputs.Prepend(""))
            Device(AudioDevice.Input(name), recording == null && !vm.OfflinePhone && name == vm.PcInput,
                confirmed => vm.PickInput(null, name, confirmed));
        if (vm.PcInput.Length > 0 && !vm.Inputs.Contains(vm.PcInput))
            Device(AudioDevice.Input(vm.PcInput), recording == null && !vm.OfflinePhone, _ => false, T("Disconnected"));

        _rows.Children.Add(new Border { Height = 1, Background = Brush("MenuFlyoutPresenterBorderBrush"), Margin = new Thickness(0, 8) });
        var read = T("Read replies aloud");
        Header(T("Reading aloud"), Text(read, 13, "MutedTextBrush"), Switch(read, vm.Narrating, true, () => vm.SetNarration(!vm.Narrating)));
        if (vm.OfflinePhone)
            Device(vm.RecordingDevice with { Icon = AudioIconKind.PhoneSpeaker }, vm.ReadingOnPhone, _ => false, T("Disconnected"));
        foreach (var phone in vm.ConnectedPhones)
        {
            var reason = phone != recording ? T("Record with {0} first", phone.Kind) :
                panel.Requested ? T("Turn off virtual microphone first") : null;
            var device = vm.PhoneDevice(phone, false);
            if (reason != null || phone.Outputs.Count == 0)
                Device(device, phone == recording && vm.ReadingOnPhone, confirmed => vm.PickReading(phone, null, confirmed), reason);
            else
                foreach (var (id, label) in phone.Outputs)
                    Device(vm.PhoneOutput(phone, label), vm.ReadingOnPhone && phone.SelectedOutput == id,
                        confirmed => vm.PickReading(phone, id, confirmed));
        }
        void PcOutput(string id, string name) => Device(AudioDevice.Output(name), !vm.ReadingOnPhone && id == vm.PcOutput,
            confirmed => vm.PickReading(null, id, confirmed), cancels: vm.ReadingOnPhone);
        PcOutput("", T("System default"));
        foreach (var (id, name) in vm.Outputs) PcOutput(id, name);
        if (vm.PcOutput.Length > 0 && !vm.Outputs.ContainsKey(vm.PcOutput))
            Device(vm.PcSpeaker, !vm.ReadingOnPhone, _ => false, T("Disconnected"));
    }
}

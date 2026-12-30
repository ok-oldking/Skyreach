using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Views;

internal static class SceneMenu
{
    public static Flyout Create(OverlayViewModel vm, Action setup)
    {
        var rows = new StackPanel { Spacing = 4, Width = 298 };
        var flyout = new Flyout { Content = new ScrollViewer { Content = rows, MaxHeight = 450 } };
        flyout.Opening += (_, _) =>
        {
            rows.Children.Clear();
            vm.ReadDevices();
            var epoch = vm.AudioEpoch;
            var error = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
            Button Item(string label, Action run, bool enabled = true)
            {
                var button = new Button { Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis },
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                    IsEnabled = enabled, MinHeight = 32, Padding = new Thickness(9, 5) };
                AutomationProperties.SetName(button, label);
                button.Click += (_, _) => run();
                return button;
            }
            void Done(Action run) { flyout.Hide(); run(); }
            var top = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 4 };
            var stop = vm.StopVisible;
            top.Children.Add(Item(stop ? T("Stop free mic") : T("Start free mic"),
                () => Done(() => { if (stop == vm.StopVisible) vm.ToggleFreeMicCommand.Execute(null); }), stop || !vm.RecordingNow));
            var read = vm.Narrating;
            var toggle = Item(read ? T("No playback") : T("Resume reading"), () => Done(() => vm.SetNarration(!read)));
            Grid.SetColumn(toggle, 1);
            top.Children.Add(toggle);
            rows.Children.Add(top);
            rows.Children.Add(error);
            StackPanel? expanded = null;
            void Scene(string title, PhoneSpeech? phone, string target, string? input, bool selected, bool enabled)
            {
                var line = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 4 };
                var details = new StackPanel { IsVisible = false, Margin = new Thickness(14, 0, 0, 0), Spacing = 2 };
                void Pick(string? output, bool confirmed = false, bool mute = false)
                {
                    if (vm.RecordingNow && !confirmed)
                    {
                        details.Children.Clear();
                        details.Children.Add(Item(T("Cancel recording and switch"), () => Pick(output, true, mute)));
                        details.IsVisible = true;
                        return;
                    }
                    if (epoch != vm.AudioEpoch || vm.ChooseScene(phone, target, input, output, confirmed) != null)
                    {
                        error.Text = T("Device unavailable. Check the connection and try again.");
                        error.IsVisible = true;
                        return;
                    }
                    if (mute) vm.SetNarration(false);
                    flyout.Hide();
                }
                line.Children.Add(Item((selected ? "✓ " : "") + title, () => Pick(null), enabled));
                var arrow = Item("▾", () =>
                {
                    if (expanded != null && expanded != details) expanded.IsVisible = false;
                    expanded = details;
                    details.IsVisible = !details.IsVisible;
                    if (!details.IsVisible) return;
                    details.Children.Clear();
                    var mobile = target == "phone";
                    var current = mobile ? phone!.CurrentOutput : vm.PcOutput;
                    void Output(string id, string name) => details.Children.Add(Item(
                        (selected && current == id && vm.Narrating ? "✓ " : "") + name, () => Pick(id)));
                    if (!mobile)
                    {
                        if (current is { Length: > 0 } && !vm.Outputs.ContainsKey(current))
                            details.Children.Add(Item(T("Output disconnected · using system default"), () => {}, false));
                        Output("", T("System default"));
                    }
                    foreach (var (id, label) in mobile ? phone!.Outputs : vm.Outputs) Output(id, label);
                    if (details.Children.Count == 0) details.Children.Add(Item(T("Output devices unavailable"), () => {}, false));
                    details.Children.Add(Item((selected && vm.Muted ? "✓ " : "") + T("No playback"), () => Pick(null, mute: true)));
                }, enabled);
                AutomationProperties.SetName(arrow, T("Choose playback device") + " · " + title);
                ToolTip.SetTip(arrow, T("Choose playback device"));
                Grid.SetColumn(arrow, 1);
                line.Children.Add(arrow);
                rows.Children.Add(line);
                rows.Children.Add(details);
            }
            rows.Children.Add(new Separator());
            if (!vm.HasPhoneAudioControl) rows.Children.Add(Item(T("No phone connected"), () => {}, false));
            foreach (var phone in vm.ConnectedPhones)
            {
                var name = phone.Kind + (vm.ConnectedPhones.Count > 1 ? " · " + phone.DeviceName : "");
                var enabled = !vm.SwitchingAudio && phone.SupportsRelease;
                if (!phone.SupportsRelease) name += " · " + T("Update Skyreach Client on the phone.");
                Scene(T("{0} mic · PC playback", name), phone, "hybrid", null, vm.AudioOwner == phone && vm.PhoneOnPc, enabled);
                Scene(T("{0} mic · phone playback", name), phone, "phone", null, vm.AudioOwner == phone && !vm.PhoneOnPc, enabled);
            }
            rows.Children.Add(new Separator());
            rows.Children.Add(new TextBlock { Text = T("Computer") });
            foreach (var i in vm.MicPanel.Inputs().Where(i => i.Device != null))
                Scene(i.Label, null, "pc", i.Device, i.Selected, i.Enabled);
            rows.Children.Add(new Separator());
            rows.Children.Add(Item(T("Virtual microphone for other apps"), () => Done(setup)));
        };
        return flyout;
    }
}

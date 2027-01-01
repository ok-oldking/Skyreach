using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

/// <summary>The label of a shortcut follows the language. The saved and bound name does not. Keys go only to a headless window.</summary>
public partial class CompanionOverlayTests
{
    [Theory]
    [InlineData("en", "Right", "Left", "Hold Right Alt to talk")]
    [InlineData("zh", "右", "左", "按住右 Alt 说话")]
    public Task ShortcutLabelsNameTheSideInTheLanguageAndKeepTheKey(string language, string right, string left, string hold) => Run(async (host, vm, _) =>
    {
        // The window applies the saved settings a moment after each change, also the language. It has to be the one shown here.
        void Speak(string code)
        {
            host.Store.Update(s => s.Language = code);
            Localizer.Instance.SetLanguage(code);
        }
        host.Store.Update(s => s.FreeMic = false);
        Speak(language);
        var settings = new SettingsViewModel(host);
        var window = new SettingsWindow(settings) { Width = 900, Height = 900 };
        var overlay = new OverlayWindow(host, vm) { KeepPosition = true };
        try
        {
            window.Show();
            window.ShowPage("shortcuts");
            overlay.Show();
            await Drawn();
            var (talk, free) = (window.FindControl<HotkeyBox>("TalkBox")!, window.FindControl<HotkeyBox>("FreeMicBox")!);
            void Shows(string talkLabel, string freeLabel, string talkKey, string freeKey)
            {
                Assert.Equal((talkLabel, freeLabel), (talk.Content, free.Content));
                Assert.Equal((talkLabel, freeLabel), (overlay.FindControl<TextBlock>("TalkKey")!.Text, overlay.FindControl<TextBlock>("FreeMicKey")!.Text));
                Assert.Contains($"({freeLabel})", vm.MicTip);
                Assert.Equal((talkKey, freeKey), (host.Settings.HotkeyTalk, host.Settings.HotkeyFreeMic));
                Assert.Equal((talkKey, freeKey), (host.HotkeyBindings()[HotkeyAction.HoldToTalk], host.HotkeyBindings()[HotkeyAction.ToggleFreeMic]));
            }
            async Task Record(HotkeyBox box, PhysicalKey key)
            {
                box.Focus();
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                window.KeyPressQwerty(key, RawInputModifiers.None);
                window.KeyReleaseQwerty(key, RawInputModifiers.None);
                await Drawn();
            }
            Shows($"{right} Alt", $"{right} Ctrl", "Right Alt", "Right Ctrl");
            Assert.Equal(hold, vm.MicLabel);
            var setup = new SetupViewModel(host, vm);
            Assert.Equal($"{right} Alt", setup.TalkKey);
            Assert.Contains(language == "zh" ? "请按住右 Alt 说话" : "hold Right Alt to talk", setup.FreeMicHelp);
            setup.Detach();

            await Record(talk, PhysicalKey.AltLeft);
            await Record(free, PhysicalKey.ControlLeft);
            Shows($"{left} Alt", $"{left} Ctrl", "Left Alt", "Left Ctrl");
            await Record(talk, PhysicalKey.AltRight);
            await Record(free, PhysicalKey.ControlRight);
            Shows($"{right} Alt", $"{right} Ctrl", "Right Alt", "Right Ctrl");
            Assert.True(KeyCombination.TryParse(host.Settings.HotkeyTalk, out var alt) && alt.VirtualKey == 0xA5);
            Assert.True(KeyCombination.TryParse(host.Settings.HotkeyFreeMic, out var ctrl) && ctrl.VirtualKey == 0xA3);

            // The error names the key in the same way.
            await Record(free, PhysicalKey.AltRight);
            await UntilAsync(() => settings.HotkeyError.Length > 0);
            Assert.StartsWith($"{right} Alt ", settings.HotkeyError);
            Shows($"{right} Alt", $"{right} Ctrl", "Right Alt", "Right Ctrl");

            // An open window follows a change of the language.
            var other = language == "zh" ? "Right" : "右";
            Speak(language == "zh" ? "en" : "zh");
            await Drawn();
            Shows($"{other} Alt", $"{other} Ctrl", "Right Alt", "Right Ctrl");
        }
        finally
        {
            Localizer.Instance.SetLanguage("en");
            overlay.Close();
            window.Close();
            settings.Detach();
        }
    });
}

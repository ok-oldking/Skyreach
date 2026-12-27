using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Localization;

namespace Skyreach.App.Tests;

/// <summary>Mirror酱 serves users in mainland China, so only the Simplified Chinese interface offers it.</summary>
public partial class CompanionOverlayTests
{
    [Fact]
    public Task OnlySimplifiedChineseShowsTheMirrorSettings() => Run(async (host, _, _) =>
    {
        AddTheme();
        var culture = CultureInfo.CurrentUICulture;
        host.Store.Update(s => (s.CheckUpdates, s.MirrorCdk, s.Language) = (false, "synthetic", "en"));
        Localizer.Instance.SetLanguage("en");
        var settings = new SettingsViewModel(host);
        var window = new SettingsWindow(settings);
        try
        {
            window.Show();
            window.ShowPage("about");
            await Drawn();

            void Check(string system, string preference, bool shown)
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(system);
                // Windows' language is read when the preference is applied.
                if (settings.Language!.Value == preference) Localizer.Instance.SetLanguage(preference);
                else settings.Language = settings.Languages.Single(l => l.Value == preference);
                Dispatcher.UIThread.RunJobs();
                var box = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(), b => AutomationProperties.GetName(b) == "Mirror酱 CDK");
                Assert.True(box.IsEffectivelyVisible == shown, $"System {system}, preference '{preference}'");
                Assert.Equal("synthetic", settings.MirrorCdk);
                Assert.Equal("synthetic", host.Settings.MirrorCdk);
            }

            Check("en-US", "en", false);
            Check("en-US", "zh", true);
            Check("en-US", "", false);
            Check("zh-CN", "", true);
            Check("zh-CN", "en", false);
            Check("zh-TW", "", false);
            // The catalog stays the same here, only the choice becomes explicit.
            Check("zh-TW", "zh", true);
            Check("zh-TW", "", false);
            Check("zh-HK", "", false);
            Check("zh-SG", "", true);
            Check("ja-JP", "", false);
        }
        finally
        {
            CultureInfo.CurrentUICulture = culture;
            Localizer.Instance.SetLanguage("en");
            window.Close();
            settings.Detach();
        }
    });
}

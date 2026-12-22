using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LiveAI.App.Views;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Localization;

namespace LiveAI.App.Services;

/// <summary>
/// Renders the overlay and every settings page to PNG files without putting anything on
/// screen (windows open far off-screen). Run with --demo --snapshot &lt;folder&gt; to review the UI.
/// </summary>
public static class Snapshots
{
    private static readonly string[] Pages = ["general", "shortcuts", "chat", "prompts", "screenshots", "recording", "reading", "pet", "about"];

    public static async Task RenderAsync(string folder, OverlayWindow overlay, Func<SettingsWindow> openSettings, bool exitAfter, Action exit)
    {
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var language in new[] { "en", "zh" })
            {
                Localizer.Instance.SetLanguage(language);
                await Settle();
                Save(overlay, Path.Combine(folder, $"overlay-{language}.png"));
                if (overlay.DataContext is ViewModels.OverlayViewModel { HasProactiveMode: true } vm)
                {
                    var status = vm.Status;
                    vm.Status = "";
                    vm.IsReplyPending = true;
                    vm.ReplyActivity = language == "zh" ? "正在核对第二阶段的招式…" : "Checking the phase two attack pattern…";
                    vm.ChatNotice = language == "zh" ? "横扫结束后准备闪避。" : "Get ready to dodge after the sweep.";
                    await Settle();
                    Save(overlay, Path.Combine(folder, $"presentation-{language}.png"));
                    vm.ChatNotice = vm.ReplyActivity = "";
                    vm.IsReplyPending = false;
                    vm.Status = status;
                    vm.OnProactiveRequested("offer_choices", language == "zh" ? "提醒我躲开首领的大招\n指导我打得更好\n边玩边聊就好" : "Warn me before the boss's big attacks\nCoach me while I play\nJust chat along");
                    await Settle();
                    Save(overlay, Path.Combine(folder, $"choices-{language}.png"));
                    vm.ClearOfferCommand.Execute(null);
                    vm.CompanionOpen = true;
                    await Settle();
                    Save(overlay, Path.Combine(folder, $"companion-{language}.png"));
                    vm.CompanionOpen = false;
                }
                if (language == "en")
                {
                    var dialog = new CloseChoiceWindow { WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
                    dialog.Position = new PixelPoint(-30000, -30000);
                    dialog.Show();
                    await Settle();
                    Save(dialog, Path.Combine(folder, "close-dialog-en.png"));
                    dialog.Close();
                    var warning = new CloseChoiceWindow(working: true) { WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
                    warning.Position = new PixelPoint(-30000, -30000);
                    warning.Show();
                    await Settle();
                    Save(warning, Path.Combine(folder, "close-working-en.png"));
                    warning.Close();
                }
                var settings = openSettings();
                settings.Position = new PixelPoint(-30000, -30000);
                foreach (var page in Pages)
                {
                    settings.ShowPage(page);
                    await Settle();
                    Save(settings, Path.Combine(folder, $"settings-{page}-{language}.png"));
                    if (language == "zh" && page == "prompts") break;
                }
                if (exitAfter || language == "en") settings.Close();
            }
            Localizer.Instance.SetLanguage("en");
            Log.Info($"Snapshots written to {folder}");
        }
        catch (Exception error) { Log.Error("Snapshot failed", error); }
        if (exitAfter) exit();
    }

    private static async Task Settle()
    {
        // Let bindings, layout and the first animation frames run.
        for (var i = 0; i < 6; i++) await Task.Delay(120);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private static void Save(Visual visual, string path)
    {
        // One image pixel per device-independent pixel keeps the files small and easy to compare.
        var size = new PixelSize((int)Math.Ceiling(visual.Bounds.Width), (int)Math.Ceiling(visual.Bounds.Height));
        if (size.Width <= 0 || size.Height <= 0) return;
        using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
        bitmap.Render(visual);
#pragma warning disable CS0618 // The replacement overload needs encoder options we do not use.
        bitmap.Save(path);
#pragma warning restore CS0618
    }
}

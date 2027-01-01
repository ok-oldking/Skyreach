using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QRCoder;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [Theory]
    [InlineData("en", 1.0, 1366, 728)]
    [InlineData("zh", 1.25, 1920, 1020)]
    [InlineData("en", 1.5, 1920, 1008)]
    [InlineData("zh", 1.5, 1920, 1008)]
    [InlineData("en", 1.25, 1366, 718)]
    [InlineData("zh", 1.0, 1280, 680)]
    [InlineData("zh", 2.0, 1440, 864)]
    public Task PhonePairingLayout(string language, double scale, int width, int height) => Run((host, _, _) =>
    {
        Instance.SetLanguage(language);
        host.Settings.Language = language;
        host.Settings.PhoneAccess = true;
        var code = "skyreach://pair?test=" + new string('x', 350);
        using var qr = SettingsViewModel.DrawPairingCode(code);
        var settings = new SettingsViewModel(host)
        {
            PhoneReady = true,
            PhoneStatus = T("Ready for paired phones: {0}.", string.Join(T(", "), T("in this network"), T("nearby with Bluetooth"), T("elsewhere with the signaling service"))),
            PairingCode = code,
            PairingPicture = qr,
            PairingUntil = T("Works once, until {0}.", "10:25 PM")
        };
        var window = new SettingsWindow(settings) { RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.ShowPage("phone");
            window.Show();
            window.SetRenderScaling(scale);
            // The test platform keeps the pixels, so the window got smaller.
            (window.Width, window.Height) = (920, 800);
            var box = window.PairingCodeBox;
            var page = window.PhoneScroll;
            var image = page.GetVisualDescendants().OfType<Image>().Single(i => i.Source == qr);
            var cancel = page.GetVisualDescendants().OfType<Button>().Single(b => b.Command == settings.StopPairingCommand);
            void Layout()
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
            void Visible(Control control)
            {
                Assert.True(control.IsEffectivelyVisible && control.Bounds.Height > 0);
                var location = control.TranslatePoint(default, page)!.Value;
                Assert.InRange(location.X, 0, page.Viewport.Width - control.Bounds.Width + 1);
                Assert.InRange(location.Y, 0, page.Viewport.Height - control.Bounds.Height + 1);
            }
            void CheckPage()
            {
                Layout();
                Assert.Equal(default, page.Offset);
                Assert.InRange(page.ScrollBarMaximum.Y, 0, 1);
                foreach (var control in new Control[] { window.PhoneAccessSwitch, window.PhoneSignalBox, window.PhoneStatusText, image, box, cancel })
                    Visible(control);
                Assert.Equal(new Size(260, 260), image.Bounds.Size);
                Assert.Equal(code, box.Text);
                using var frame = window.CaptureRenderedFrame()!;
                CheckQrModules(frame, image.TranslatePoint(default, window)!.Value, image.Bounds.Width, scale, code);
            }

            Assert.Equal((920d, 800d, 360d, 480d), (window.Width, window.Height, window.MinWidth, window.MinHeight));
            CheckPage();
            settings.PhoneRows = [new("example", "Test phone", "Not connected · Paired 12/24/2026 · DEMO", false)];
            window.Width = 760;
            Layout();
            window.Height = 760;
            CheckPage();
            Look(window, $"phone-min-{language}-{scale}");

            settings.PairingCode = "";
            settings.PhoneQuestion = T("Let “{0}” use Skyreach on this PC?", "Test phone");
            settings.PhoneQuestionCode = "DEMO";
            Layout();
            Visible(window.AcceptPhoneButton);
            Visible(window.RefusePhoneButton);
            settings.PhoneQuestion = "";
            settings.PhoneRows = [];
            settings.CanPair = true;
            window.Width = 920;
            window.Height = 800;
            var area = new PixelRect(-width, 40, width, height);
            window.FitWorkArea(area, scale);
            Layout();
            Assert.True(area.Contains(new PixelRect(window.Position, PixelSize.FromSize(window.Bounds.Size, scale))));
            Visible(window.PairPhoneButton);
            settings.PairingCode = code;
            Layout();
            Look(window, $"phone-workarea-{language}-{scale}");
            if (height / scale >= 672) CheckPage();
            else
            {
                Assert.True(page.ScrollBarMaximum.Y > 0);
                Visible(image);
                using var frame = window.CaptureRenderedFrame()!;
                CheckQrModules(frame, image.TranslatePoint(default, window)!.Value, image.Bounds.Width, scale, code);
                page.ScrollToEnd();
                Layout();
                Visible(cancel);
            }
        }
        finally
        {
            window.Close();
            settings.Detach();
            Instance.SetLanguage("en");
        }
        return Task.CompletedTask;
    });

    // Sample every module, including the quiet zone, in the actual Skia frame.
    private static void CheckQrModules(Bitmap frame, Point origin, double side, double scale, string code)
    {
        var pixels = PetSpriteTests.Pixels(frame);
        using var qr = QRCodeGenerator.GenerateQrCode(code, QRCodeGenerator.ECCLevel.L);
        var count = qr.ModuleMatrix.Count;
        int At(double start, int i) => (int)((start + (i + 0.5) * side / count) * scale);
        for (var y = 0; y < count; y++)
        for (var x = 0; x < count; x++)
        {
            var value = pixels[4 * (At(origin.Y, y) * frame.PixelSize.Width + At(origin.X, x))];
            Assert.Equal(qr.ModuleMatrix[y][x], value < 128);
        }
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.App.Tests;

/// <summary>What the user sees of the microphone: the hint about Voice Clarity.</summary>
public partial class CompanionOverlayTests
{
    private static VoiceClarityInfo Clarity(VoiceClarityStatus status, string id = "id") => new(status, new(id, "Synthetic"), "ms-settings:sound-properties?endpointId=" + id);

    private static void Look(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("SKYREACH_LOOK") is not { Length: > 0 } folder) return;
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        window.CaptureRenderedFrame()!.Save(file, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    [Fact]
    public Task TheHintAboutVoiceClarityOnlyShowsWhatCanBeTurnedOn()
    {
        var desktop = (FakeDesktop)System.Reflection.DispatchProxy.Create<IDesktopIntegration, FakeDesktop>();
        return Run(async (host, _, _) =>
        {
            var microphone = (SyntheticMicrophone)host.Platform.Microphone;
            var asked = 0;
            var now = VoiceClarityInfo.Unknown;
            microphone.Clarity = _ => { Interlocked.Increment(ref asked); return now; };
            var model = new VoiceClarityModel(host);
            model.Refresh();
            await Task.Delay(50);
            Assert.Equal(0, asked);
            model.SetActive(true);
            foreach (var status in new[] { VoiceClarityStatus.Unknown, VoiceClarityStatus.NotSupported, VoiceClarityStatus.Off, VoiceClarityStatus.On })
            {
                now = Clarity(status);
                model.Refresh();
                await Until(() => model.Info == now);
                Assert.Equal(status == VoiceClarityStatus.Off, model.IsOff);
            }
            now = Clarity(VoiceClarityStatus.Off);
            // Without anything that the user does.
            await Until(() => model.IsOff);
            Assert.Contains("Synthetic", model.Text);
            model.OpenWindowsSettingsCommand.Execute(null);
            Assert.Equal(["ms-settings:sound-properties?endpointId=id"], desktop.Opened);
            microphone.Clarity = _ => throw new InvalidOperationException("broken");
            model.Refresh();
            await Until(() => model.Info.Status == VoiceClarityStatus.Unknown);
            model.SetActive(false);
            Assert.False(model.IsOff);
        }, p => { desktop.Real = p.Desktop; return p with { Desktop = (IDesktopIntegration)(object)desktop }; });
    }

    [Theory]
    [InlineData("en")]
    [InlineData("zh")]
    public Task TheSetupShowsTheSameHint(string language) => Run(async (host, vm, _) =>
    {
        AddTheme();
        host.Settings.Language = language;
        Localizer.Instance.SetLanguage(language);
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        microphone.Clarity = _ => Clarity(VoiceClarityStatus.Off);
        var setup = new SetupViewModel(host, vm, [host.Provider]) { FreeMic = false };
        var window = new SetupWindow(setup);
        try
        {
            window.Show();
            GoToTest(setup);
            await Until(() => setup.VoiceClarity.IsOff && microphone.Open == 1);
            await Drawn();
            Assert.Single(window.GetVisualDescendants().OfType<VoiceClarityHint>(), h => h.IsEffectivelyVisible);
            Look(window, "setup-microphone-" + language);
            // Turned on in Windows meanwhile.
            microphone.Clarity = _ => Clarity(VoiceClarityStatus.On);
            setup.VoiceClarity.Refresh();
            await Until(() => !setup.VoiceClarity.IsOff);
            microphone.Clarity = _ => Clarity(VoiceClarityStatus.Off);
            setup.BackCommand.Execute(null);
            await Until(() => microphone.Open == 0);
            Assert.False(setup.VoiceClarity.IsOff);
        }
        finally
        {
            Localizer.Instance.SetLanguage("en");
            window.Close();
        }
    }, provider: Fake(new SkilledChat()));
}

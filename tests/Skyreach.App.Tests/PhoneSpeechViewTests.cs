using Avalonia.Controls;
using Avalonia.VisualTree;
using Skyreach.App.Services;
using Skyreach.Core.Localization;
using Skyreach.Core.Platform;

namespace Skyreach.App.Tests;

/// <summary>Speech shows that it is recorded, whichever microphone hears it, and with only the pet on the screen.</summary>
public partial class CompanionOverlayTests
{
    [Theory]
    [InlineData("pc", "en")]
    [InlineData("hybrid", "zh")]
    [InlineData("phone", "zh")]
    [InlineData("phone", "en")]
    [InlineData("virtual", "zh")]
    public Task SpeechOpensTheSmallViewOnEveryRouteWithoutTheMouse(string route, string language) => OnStage(async s =>
    {
        var (host, vm) = (s.Host, s.Vm);
        host.Settings.SttBackend = "codex";
        // No time passes for the phone, or a slow run would report that nothing has come from it for five seconds.
        vm.RecordingClock = new HandClock();
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        PhoneSpeech? phone = null;
        AudioPeer? peer = null;
        try
        {
            Localizer.Instance.SetLanguage(language);
            var (recording, standby) = language == "zh" ? ("录音中", "自由麦克风") : ("Recording", "Free mic");
            if (route == "virtual") microphone.VirtualMic = new TestCable();
            if (route != "pc") (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
            if (route is "phone" or "hybrid") Assert.Null(vm.ChooseScene(phone, route, null, null));
            if (route == "virtual")
            {
                Assert.True(vm.ToggleSharing(phone, false));
                Assert.Null(phone!.SwitchAudio("released"));
                OpenVirtual(host.MicPanel, phone, peer!);
            }
            vm.ToggleFreeMicCommand.Execute(null);
            var remote = route is "phone" or "hybrid";
            void Hear(float level, int blocks = 1)
            {
                for (var i = 0; i < blocks; i++)
                    if (remote) peer!.Feed(Enumerable.Repeat(level, 320).ToArray());
                    else microphone.Samples!(Enumerable.Repeat(level, 320).ToArray());
            }
            if (!remote) await Until(() => vm.FreeMicOn && microphone.Samples != null);
            Hear(0);
            await Until(() => vm.FreeMicSelected && vm.ListeningState == "listening");
            await OnlyThePet(s);

            async Task Recording()
            {
                var at = s.Cursor;
                await Until(() => vm.IsTakingSpeech);
                await s.Look();
                Assert.True(vm.IsSmallView && vm.ShowFreeMicStatus && vm.NeedsAttention);
                Assert.Equal(at, s.Cursor);
                Assert.Equal(recording, s.Window.FindControl<TextBlock>("SmallMicText")!.Text);
                Assert.Contains("hearing", s.Window.FindControl<Border>("SmallFreeMic")!.Classes);
                Assert.Equal("waiting", vm.PetState);
                Assert.Equal(Skyreach.Core.Chat.CountdownHold.Speech, vm.CountdownHoldAt(DateTime.UtcNow));
                Assert.Null(ToolTip.GetTip(s.Pet));
                Assert.DoesNotContain(s.Window.GetVisualDescendants().OfType<Control>(), ToolTip.GetIsOpen);
            }

            // Standby and quiet noise are not speech.
            Hear(0.05f, 60);
            await Task.Delay(300);
            await s.Look();
            Assert.True(s.Window.ShowsOnlyThePet && !vm.IsTakingSpeech);

            // A sound that turns out to be too short.
            Hear(0.5f, 10);
            await Recording();
            Hear(0, 150);
            await Until(() => !vm.IsTakingSpeech);
            await s.Look();
            Assert.True(vm.FreeMicSelected && vm.ShowFreeMicStatus);
            Assert.Equal(standby, s.Window.FindControl<TextBlock>("SmallMicText")!.Text);
            if (route == "phone") await OnlyThePet(s);

            // Free mic goes off in the middle of the words.
            Hear(0.5f, 30);
            await Recording();
            vm.ToggleFreeMicCommand.Execute(null);
            Assert.False(vm.IsTakingSpeech || vm.FreeMicSelected || vm.ShowFreeMicStatus);
            await OnlyThePet(s);
        }
        finally
        {
            phone?.Dispose();
            Localizer.Instance.SetLanguage("en");
        }
    }, change: PlainSound);

    /// <summary>What was told a moment ago is gone, without any move of the mouse.</summary>
    private static async Task OnlyThePet(Stage s)
    {
        await Until(() => { s.Window.UpdateView(); return s.Window.ShowsOnlyThePet; });
        await s.Look();
        Assert.False(s.Vm.IsContentVisible);
    }

    /// <summary>Voice processing would remove the simple sounds of these tests, and nothing may depend on what this PC plays.</summary>
    private static PlatformServices PlainSound(PlatformServices services) => services with { Audio = new MenuSpeakers(), PhoneVoice = null };

    [Fact]
    public Task SpeechOfThePhoneLeavesAPinnedAHiddenAndAMinimizedViewAlone() => OnStage(async s =>
    {
        var (host, vm) = (s.Host, s.Vm);
        host.Settings.SttBackend = "codex";
        var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
        using var lifetime = phone;
        vm.ToggleFreeMicCommand.Execute(null);
        peer.Feed(new float[320]);
        await Until(() => phone.State == "listening");
        Assert.False(vm.CanAutoHide);
        async Task Speak(Action check)
        {
            for (var i = 0; i < 10; i++) peer.Feed(Enumerable.Repeat(0.5f, 320).ToArray());
            await Until(() => vm.IsTakingSpeech);
            s.Window.UpdateView();
            await Drawn();
            check();
            for (var i = 0; i < 150; i++) peer.Feed(new float[320]);
            await Until(() => !vm.IsTakingSpeech);
        }
        vm.KeepExpanded = true;
        s.Window.ShowFull();
        await s.Look();
        await Speak(() => Assert.True(vm.IsExpanded));
        await s.Look();
        Assert.True(vm.IsExpanded);
        vm.KeepExpanded = false;
        await s.Point((s.Rect.Center.X, s.Rect.Center.Y));
        await s.Point((900, 5));
        await OnlyThePet(s);

        vm.MinimizedToTaskbar = true;
        await Speak(() => Assert.False(vm.IsContentVisible));
        vm.MinimizedToTaskbar = false;

        s.Window.Hide();
        await Speak(() => Assert.False(s.Window.IsVisible));
    }, change: PlainSound);
}

using Skyreach.App.ViewModels;
using Skyreach.Core.Platform;

namespace Skyreach.App.Tests;

/// <summary>What the overlay shows and keeps while the microphone of free mic is disconnected.</summary>
public partial class CompanionOverlayTests
{
    private static async Task<SyntheticMicrophone> LoseMicrophoneAsync(Skyreach.App.Services.AppHost host, OverlayViewModel vm)
    {
        host.FreeMic.CheckEvery = TimeSpan.FromMilliseconds(20);
        var microphone = await StartFreeMicAsync(host, vm);
        await Task.Delay(100);
        microphone.Samples = null;
        microphone.Lost!();
        await Until(() => vm.StatusIsError);
        return microphone;
    }

    private static async Task ReturnAsync(SyntheticMicrophone microphone)
    {
        microphone.Connected = true;
        await Until(() => microphone.Samples != null);
        microphone.Pause(0.1);
    }

    /// <summary>Only lists the devices of this PC. No microphone is opened.</summary>
    [Fact]
    public void WindowsFindsADeviceByIdOrNameAndNeverAnother()
    {
        var windows = new Skyreach.Platform.Windows.WindowsMicrophone();
        Assert.ThrowsAny<IOException>(() => windows.Start("No such microphone"));
        Assert.False(windows.IsConnected(new("{0.0.1.00000000}.{00000000-0000-0000-0000-000000000000}", "No such microphone")));
        Assert.Throws<IOException>(() => windows.Listen(new MicrophoneDevice("gone", "No such microphone"), _ => { }, _ => { }));
        Assert.All(windows.InputDevices(), name => Assert.True(windows.IsConnected(new("moved to another port", name))));
    }

    /// <summary>Only asks Windows. No microphone is opened and no setting changes.</summary>
    [Fact]
    public void WindowsTellsAboutVoiceClarityOfExactlyTheChosenMicrophone()
    {
        var windows = new Skyreach.Platform.Windows.WindowsMicrophone();
        Assert.Equal(VoiceClarityInfo.Unknown, windows.VoiceClarity("No such microphone"));
        foreach (var name in windows.InputDevices())
        {
            var info = windows.VoiceClarity(name);
            Assert.Equal(name, info.Device!.Name);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100)) Assert.NotEqual(VoiceClarityStatus.Unknown, info.Status);
            else Assert.Equal(VoiceClarityStatus.Unknown, info.Status);
        }
    }

    [Fact]
    public Task DefaultInputMovesBetweenTurnsButNamedInputStaysPut() => Run(async (host, vm, _) =>
    {
        var mic = await StartFreeMicAsync(host, vm);
        await Until(() => host.FreeMic.LastInput != null);
        mic.DefaultInput = new("new", "Headset");
        await vm.FollowDefaultInputAsync();
        await Until(() => mic.Opened.Count == 2 && mic.Open == 1);
        Assert.Equal(["", ""], mic.Opened);
        host.Store.Update(s => s.SttInputDevice = "Synthetic");
        await Until(() => mic.Opened.Count == 3 && mic.Open == 1);
        await vm.FollowDefaultInputAsync();
        Assert.Equal(["", "", "Synthetic"], mic.Opened);
    });

    [Fact]
    public Task FreeMicWaitsForItsMicrophoneAndContinues() => Run(async (host, vm, _) =>
    {
        var microphone = await LoseMicrophoneAsync(host, vm);
        Assert.True(vm.FreeMicOn && vm.FreeMicWaiting && !vm.SpeakFreely && !vm.CanAutoHide);
        Assert.True(host.Settings.FreeMic);
        Assert.Equal("Free mic · disconnected, waiting for Synthetic", vm.FreeMicStatus);
        Assert.Equal("The microphone was disconnected. Free mic continues when Synthetic is back.", vm.Status);
        await Task.Delay(200);
        Assert.Single(microphone.Opened);

        await ReturnAsync(microphone);
        await Until(() => vm.SpeakFreely);
        Assert.Equal(("", false, "Free mic · listening"), (vm.Status, vm.StatusIsError, vm.FreeMicStatus));
        Assert.Equal(["", "again"], microphone.Opened);
        microphone.Speak(1);
        await Until(() => vm.FreeMicHearing);
    });

    [Fact]
    public Task AnotherErrorStaysWhenTheMicrophoneIsBack() => Run(async (host, vm, _) =>
    {
        var microphone = await LoseMicrophoneAsync(host, vm);
        vm.ShowError("Something else");
        await ReturnAsync(microphone);
        await Until(() => vm.SpeakFreely);
        Assert.Equal(("Something else", true), (vm.Status, vm.StatusIsError));
    });

    [Fact]
    public Task TurningFreeMicOffEndsTheWait() => Run(async (host, vm, _) =>
    {
        var microphone = await LoseMicrophoneAsync(host, vm);
        ((Hotkeys)host.Platform.Hotkeys).Tap(HotkeyAction.ToggleFreeMic);
        await Until(() => !vm.FreeMicOn);
        Assert.False(host.Settings.FreeMic);
        Assert.False(vm.StatusIsError);
        microphone.Connected = true;
        await Task.Delay(200);
        Assert.Single(microphone.Opened);
        Assert.False(vm.FreeMicOn);
    });

    [Fact]
    public Task FreeMicBlocksManualRecordingEvenWhileDisconnected() => Run(async (host, vm, _) =>
    {
        var microphone = await LoseMicrophoneAsync(host, vm);
        var warning = vm.Status;
        vm.ToggleDictationCommand.Execute(null);
        Assert.False(vm.IsDictating);
        await Task.Delay(200);
        Assert.Equal("Free mic · disconnected, waiting for Synthetic", vm.FreeMicStatus);
        // Ignoring the manual button must leave the disconnection warning intact.
        Assert.True(vm.StatusIsError);
        Assert.Equal(warning, vm.Status);
        Assert.Single(microphone.Opened);
        await ReturnAsync(microphone);
        await Until(() => vm.SpeakFreely);
        Assert.False(vm.StatusIsError);
        Assert.Null(vm.PendingAudio);
    });

    [Fact]
    public Task FreeMicThatIsOffStaysOffWhenAMicrophoneReturns() => Run(async (host, vm, _) =>
    {
        var microphone = await StartFreeMicAsync(host, vm);
        ((Hotkeys)host.Platform.Hotkeys).Tap(HotkeyAction.ToggleFreeMic);
        await Until(() => !vm.FreeMicOn);
        microphone.Connected = false;
        await Task.Delay(50);
        microphone.Connected = true;
        await Task.Delay(200);
        Assert.False(vm.FreeMicOn || vm.StatusIsError);
        Assert.Single(microphone.Opened);
    });
}

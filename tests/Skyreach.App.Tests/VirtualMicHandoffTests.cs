using Skyreach.Core.Phone;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [SkippableFact]
    public Task MicHandoffKeepsManualCaptureAndRollsBackFreeMic() => Run(async (host, vm, _) =>
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_CHECK_CABLE") != "1");
        host.Settings.SttBackend = "codex";
        using var phone = vm.CreateDesk().CreateSpeech("paired");
        var peer = new AudioPeer();
        phone.Identify("iOS", "Phone", false);
        phone.Peer = peer;
        var panel = host.MicPanel;
        panel.UseIPhone = true;
        panel.Toggle();
        Assert.False(panel.Active);
        Assert.Contains("Update", panel.Status);

        phone.SupportsVirtualMic = true;
        Assert.Null(phone.Start("current"));
        peer.Feed(new float[320]);
        await Until(() => phone.Voice["state"]!.GetValue<string>() == "listening");
        Assert.Null(phone.SwitchAudio("mic.start"));
        panel.Advance();
        Assert.True(panel.Pending && peer.AcceptsAudio && !peer.AcceptsUplink);
        Assert.Equal("phone", phone.AudioOwner);
        Assert.Equal("current", phone.Voice["turnId"]!.GetValue<string>());
        Assert.Null(phone.Stop("current", false));
        panel.Advance();
        Assert.Equal("releasing", phone.AudioOwner);
        Assert.Null(phone.SwitchAudio("released"));
        Assert.Null(phone.SwitchAudio("mic.denied"));
        Assert.Equal("phone", phone.AudioOwner);
        Assert.True(peer.AcceptsAudio && !peer.AcceptsUplink);

        Assert.Null(phone.SetFreeMic(true));
        panel.Toggle();
        Assert.False(phone.FreeMicOn);
        Assert.Null(phone.SwitchAudio("released"));
        Assert.True(phone.VirtualMicRequested);
        Assert.Null(phone.SwitchAudio("mic.background"));
        Assert.True(phone.FreeMicOn && peer.AcceptsAudio);
        Assert.Equal("phone", phone.AudioOwner);
        Assert.False(panel.Active || peer.AcceptsUplink);
        Assert.Contains("foreground", phone.VirtualError);
        phone.Peer = null;
    }, services => services with { Microphone = new WindowsMicrophone() }, Fake(new SkilledChat()));
}

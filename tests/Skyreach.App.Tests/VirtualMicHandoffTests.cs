namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [Fact]
    public Task MicHandoffKeepsManualCaptureAndRollsBackFreeMic() => Run(async (host, vm, _) =>
    {
        ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
        host.Settings.SttBackend = "codex";
        using var phone = vm.CreateDesk().CreateSpeech("paired");
        var peer = new AudioPeer();
        phone.Identify("iOS", "Phone", false);
        phone.Peer = peer;
        var panel = host.MicPanel;
        Assert.False(panel.Inputs()[0].Enabled);
        Assert.Contains("Update", panel.Inputs()[0].Label);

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
        panel.Select(panel.Inputs()[0]);
        Assert.False(phone.FreeMicOn);
        Assert.Null(phone.SwitchAudio("released"));
        Assert.True(phone.VirtualMicRequested);
        Assert.Null(phone.SwitchAudio("mic.background"));
        Assert.True(phone.FreeMicOn && peer.AcceptsAudio);
        Assert.Equal("phone", phone.AudioOwner);
        Assert.False(panel.Active || peer.AcceptsUplink);
        Assert.Contains("foreground", phone.VirtualError);
        phone.Peer = null;
    }, provider: Fake(new SkilledChat()));
}

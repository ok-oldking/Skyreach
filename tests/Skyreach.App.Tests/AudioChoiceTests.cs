using System.Text.Json;
using System.Text.Json.Nodes;
using Skyreach.Core.Configuration;
using Skyreach.Core.Platform;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    private static JsonObject Edit(string key, long serial, JsonNode value) =>
        new() { [key] = new JsonObject { ["n"] = serial, ["value"] = value } };

    private sealed class TestCable : IVirtualMicrophone
    {
        public bool FailStart { get; set; }
        public bool Active { get; private set; }
        public bool Ready { get; private set; }
        public bool Measuring => false;
        public CableLevels? Result => null;
        public string? Error => null;
        public Action<uint, uint, byte[]> StartPhone()
        {
            if (FailStart) throw new IOException("Synthetic start failure");
            Assert.False(Active);
            Active = true;
            return (_, _, _) => Ready = true;
        }
        public void Stop() => Active = Ready = false;
        public CableState ProbeCable() => CableState.Ready;
        public void Measure() => throw new NotSupportedException();
        public Task<CableState> InstallCableAsync(CancellationToken cancel) => throw new NotSupportedException();
    }

    [Fact]
    public Task AudioChoicesRestoreOnlyTheSelectedPhoneAfterDisconnectAndRestart() => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var mic = (SyntheticMicrophone)host.Platform.Microphone;
        mic.VirtualMic = new TestCable();
        var desk = vm.CreateDesk();
        using var phone = desk.CreateSpeech("selected");
        phone.Identify("iOS", "Phone", false);
        phone.SupportsVirtualMic = true;
        phone.NegotiateAudio(new());
        var peer = new AudioPeer();
        phone.Peer = peer;
        Assert.Null(phone.ApplyAudio(Edit("free", 1, true)));
        Assert.True(phone.FreeMicOn);
        Assert.Null(phone.ApplyAudio(Edit("virtual", 2, true)));
        Assert.False(phone.FreeMicOn);
        Assert.Equal("releasing", phone.AudioOwner);
        Assert.Null(phone.SwitchAudio("released"));
        var first = phone.AudioEpoch;
        Assert.True(phone.VirtualMicRequested);
        Assert.Null(phone.SwitchAudio("mic.open"));
        peer.SendMic(0, [1]);
        host.MicPanel.Advance();
        await Until(() => mic.Open == 1);
        Assert.Equal("CABLE Output (VB-Audio Virtual Cable)", Assert.Single(mic.Opened));
        phone.Peer = null;
        await Until(() => mic.Open == 0);
        Assert.False(peer.AcceptsUplink);
        var saved = JsonSerializer.Serialize(host.Settings.AudioChoices, SettingsStore.JsonOptions);
        host.Settings.AudioChoices = JsonSerializer.Deserialize<AudioChoices>(saved, SettingsStore.JsonOptions)!;
        vm.StartSavedFreeMic();
        Assert.False(vm.FreeMicOn);
        using var other = desk.CreateSpeech("other");
        other.Identify("iOS", "Phone", false);
        other.SupportsVirtualMic = true;
        other.NegotiateAudio(new());
        other.Peer = new AudioPeer();
        Assert.False(other.VirtualMicRequested || other.FreeMicOn);
        Assert.Equal("conflict", other.SwitchAudio("mic.open"));
        Assert.Equal("conflict", other.ApplyAudio(Edit("virtual", 1, true)));
        phone.NegotiateAudio(new());
        phone.Peer = new AudioPeer();
        Assert.True(phone.VirtualMicRequested);
        Assert.NotEqual(first, phone.AudioEpoch);
        Assert.Null(phone.SwitchAudio("mic.failed"));
        Assert.True(host.Settings.AudioChoices.Virtual);
        Assert.Null(phone.SwitchAudio("mic.retry"));
        Assert.True(phone.VirtualMicRequested);
        phone.Peer = null;
        host.MicPanel.StopByUser();
        phone.NegotiateAudio(Edit("virtual", 2, true));
        phone.Peer = new AudioPeer();
        Assert.False(phone.VirtualMicRequested || vm.FreeMicOn);
        Assert.False(host.Settings.AudioChoices.Virtual);
        Assert.True(host.Settings.AudioChoices.Free);
        phone.Peer = null;
        other.Peer = null;
    });

    [Fact]
    public Task AudioChoicesCancelDuringHandoffAndRecoverOnlyWhenTheCableReturns() => Run(async (host, vm, _) =>
    {
        var mic = (SyntheticMicrophone)host.Platform.Microphone;
        mic.VirtualMic = new TestCable();
        using var phone = vm.CreateDesk().CreateSpeech("paired");
        phone.Identify("iOS", "Phone", false);
        phone.SupportsVirtualMic = true;
        phone.NegotiateAudio(new());
        phone.Peer = new AudioPeer();
        Assert.Null(phone.ApplyAudio(Edit("owner", 1, "phone")));
        Assert.Null(phone.ApplyAudio(Edit("virtual", 2, true)));
        Assert.True(vm.SwitchingAudio);
        Assert.Null(phone.ApplyAudio(Edit("virtual", 3, false)));
        Assert.Null(phone.SwitchAudio("released"));
        Assert.False(phone.VirtualMicRequested || host.MicPanel.Active);
        Assert.Equal("conflict", phone.SwitchAudio("mic.open"));
        Assert.Equal("phone", host.Settings.AudioChoices.Owner);
        host.MicPanel.Probe = () => CableState.Missing;
        Assert.Null(phone.ApplyAudio(Edit("virtual", 4, true)));
        // The view does not wait for the cable, which was there the last time.
        await Until(() => !host.MicPanel.Active);
        Assert.True(host.Settings.AudioChoices.Virtual);
        host.MicPanel.Probe = () => CableState.Ready;
        Assert.Null(phone.SwitchAudio("mic.retry"));
        await Until(() => phone.VirtualMicRequested);
        Assert.Null(phone.ApplyAudio(Edit("virtual", 5, false)));
        Assert.Null(phone.SwitchAudio("mic.retry"));
        Assert.False(phone.VirtualMicRequested);
        phone.Peer = null;
    });

    [Fact]
    public Task AudioChoicesIgnoreEchoAndMergeUnacknowledgedManualChanges() => Run((host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        using var phone = vm.CreateDesk().CreateSpeech("paired");
        phone.Identify("iOS", "Phone", false);
        phone.NegotiateAudio(new());
        phone.Peer = new AudioPeer();
        Assert.False(phone.FreeMicOn);
        Assert.Null(phone.ApplyAudio(Edit("free", 1, true)));
        Assert.True(phone.FreeMicOn);
        phone.Peer = null;
        Assert.False(phone.FreeMicOn);
        Assert.True(host.Settings.AudioChoices.Free);
        phone.NegotiateAudio(new());
        phone.Peer = new AudioPeer();
        Assert.True(phone.FreeMicOn);
        phone.Peer = null;
        vm.SetFreeMic(false);
        phone.NegotiateAudio(Edit("free", 1, true));
        phone.Peer = new AudioPeer();
        Assert.False(phone.FreeMicOn);
        phone.Peer = null;
        phone.NegotiateAudio(Edit("free", 2, true));
        phone.Peer = new AudioPeer();
        Assert.True(phone.FreeMicOn);
        Assert.Null(phone.ApplyAudio(Edit("free", 3, false)));
        Assert.Null(phone.ApplyAudio(Edit("owner", 4, "pc")));
        Assert.Null(phone.SwitchAudio("released"));
        phone.Peer = null;
        phone.Identify("iOS", "Phone", false);
        phone.NegotiateAudio(new());
        phone.Peer = new AudioPeer();
        Assert.Equal("pc", phone.AudioOwner);
        Assert.False(phone.FreeMicOn || vm.FreeMicOn);
        Assert.False(host.Settings.AudioChoices.Free);
        phone.Peer = null;
        return Task.CompletedTask;
    });
}

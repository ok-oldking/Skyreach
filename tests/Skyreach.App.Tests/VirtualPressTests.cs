using System.Collections.Concurrent;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.Core.Diagnostics;

namespace Skyreach.App.Tests;

/// <summary>
/// An iPhone that is the virtual microphone and plays the replies sends a press of its talk button as a recording of its own. For that it
/// replaces the virtual microphone with an ordinary one, which it closes again afterwards.
/// </summary>
public partial class CompanionOverlayTests
{
    private static (PhoneSpeech Phone, AudioPeer Peer) PlayAsVirtual(AppHost host, OverlayViewModel vm)
    {
        host.Settings.SttBackend = "codex";
        ((SyntheticMicrophone)host.Platform.Microphone).VirtualMic = new TestCable();
        var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
        Assert.True(vm.ToggleSharing(phone, false));
        StartVirtual(vm, phone, peer);
        phone.ReportState(Phone("open"));
        Assert.Equal(("phone", true), (phone.AudioOwner, phone.VirtualMicRequested));
        return (phone, peer);
    }

    private static void OpensAgain(AppHost host, PhoneSpeech phone, AudioPeer peer, string before)
    {
        // The phone only opens its microphone for a new invitation of a PC that has the audio.
        Assert.NotEqual(before, phone.AudioEpoch);
        Assert.Equal(("pc", true, null), (phone.AudioOwner, phone.VirtualMicRequested, phone.VirtualError));
        OpenVirtual(host.MicPanel, phone, peer);
        phone.ReportState(Phone("open"));
        Assert.Equal("phone", phone.AudioOwner);
        Assert.True(host.MicPanel.Requested && peer.AcceptsUplink && !peer.AcceptsAudio);
    }

    [Theory]
    [InlineData("send")]
    [InlineData("cancel")]
    [InlineData("draft")]
    public Task APressOnTheVirtualMicrophoneIsRecordedByThePcAndTheMicrophoneOpensAgain(string end)
    {
        var chat = new SkilledChat();
        return Run(async (host, vm, _) =>
        {
            var (phone, peer) = PlayAsVirtual(host, vm);
            using var lifetime = phone;
            for (var press = 1; press <= 2; press++)
            {
                var (turn, epoch) = ($"turn{press}", phone.AudioEpoch);
                Assert.Null(phone.Prepare(turn));
                Assert.Null(phone.Start(turn));
                await Until(() => phone.State == "listening");
                Assert.Equal(turn, phone.Voice["turnId"]!.GetValue<string>());
                Assert.Equal("CABLE Output (VB-Audio Virtual Cable)", ((SyntheticMicrophone)host.Platform.Microphone).RecordedFrom);
                Assert.Equal("busy", phone.Start("another"));
                if (end == "draft") Assert.Null(phone.SceneAction(new() { ["draftTurn"] = turn }));

                // The phone closes its microphone before it says how the press ended. Until then the recording keeps its route.
                phone.ReportState(Phone("closed", reason: "input_changed"));
                host.MicPanel.Advance();
                Assert.Equal((epoch, "phone", "listening"), (phone.AudioEpoch, phone.AudioOwner, phone.State));
                Assert.Null(phone.Stop(turn, end != "cancel"));
                await Until(() => phone.State == "idle" && phone.AudioEpoch != epoch && phone.VirtualMicRequested);
                Assert.Equal(turn, phone.Voice["turnId"]!.GetValue<string>());
                Assert.Null(phone.Voice["error"]);
                OpensAgain(host, phone, peer, epoch);

                if (end == "send")
                {
                    await Until(() => chat.Sent.Count == press);
                    Assert.NotNull(chat.Sent.Last().OggOpus);
                    chat.Accept();
                    chat.Answer("Done.");
                    chat.Finish();
                    await Until(() => !vm.IsBusy);
                }
                else Assert.Empty(chat.Sent);
                Assert.Equal(end == "draft", phone.Scenes["hasDraft"]!.GetValue<bool>());
                if (end == "draft") Assert.Null(phone.SceneAction(new() { ["sendDraft"] = false }));
            }
        }, provider: Fake(chat));
    }

    [Fact]
    public async Task ARefusedPressSaysWhyAndTheVirtualMicrophoneOpensAgain()
    {
        var lines = new ConcurrentQueue<string>();
        void Record(LogLevel level, string text) { if (text.StartsWith("Phone press ", StringComparison.Ordinal)) lines.Enqueue(text); }
        string Reason() { Assert.True(lines.TryDequeue(out var line) && lines.IsEmpty); return line!.Split(' ')[3]; }
        Log.Written += Record;
        try
        {
            await Run(async (host, vm, _) =>
            {
                var (phone, peer) = PlayAsVirtual(host, vm);
                using var lifetime = phone;
                vm.StorePhoneDraft("", [1]);
                Assert.True(vm.HasRecording);
                var epoch = phone.AudioEpoch;
                Assert.Equal("busy", phone.Start("refused"));
                Assert.Equal("reason=unsent_recording", Reason());
                phone.ReportState(Phone("closed", reason: "input_changed"));
                OpensAgain(host, phone, peer, epoch);

                // A call or the end of the app is not a press. The phone opens its microphone again by itself.
                epoch = phone.AudioEpoch;
                phone.ReportState(Phone("closed", reason: "interrupted"));
                host.MicPanel.Advance();
                Assert.Equal(epoch, phone.AudioEpoch);

                host.Settings.SttBackend = "local";
                Assert.False(phone.CanListen);
                Assert.Equal("unavailable", phone.Start("no model"));
                Assert.Equal("reason=speech_unavailable", Reason());
                host.Settings.SttBackend = "codex";
                phone.Peer = null;
                Assert.Equal("unavailable", phone.Start("no audio"));
                Assert.Equal("reason=audio_not_attached", Reason());
                await Task.CompletedTask;
            }, provider: Fake(new SkilledChat()));
        }
        finally { Log.Written -= Record; }
    }

    [Fact]
    public Task AVirtualMicrophoneThatTheUserStopsDuringAPressStaysOff() => Run(async (host, vm, _) =>
    {
        var (phone, _) = PlayAsVirtual(host, vm);
        using var lifetime = phone;
        Assert.Null(phone.Start("turn"));
        await Until(() => phone.State == "listening");
        phone.ReportState(Phone("closed", reason: "input_changed"));
        Assert.Null(phone.SwitchAudio("mic.stop"));
        await Until(() => phone.State == "idle" && !vm.IsDictating);
        host.MicPanel.Advance();
        host.MicPanel.Recover();
        Assert.False(host.MicPanel.Active || host.MicPanel.Requested || phone.VirtualMicRequested);
    }, provider: Fake(new SkilledChat()));
}

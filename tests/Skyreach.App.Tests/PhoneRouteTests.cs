using System.Text.Json.Nodes;
using Skyreach.App.Services;
using Skyreach.App.ViewModels;
using Skyreach.Core.Localization;
using Skyreach.Core.Phone;
using Skyreach.Core.Platform;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

/// <summary>Changes between the phone as an ordinary and as a virtual microphone, and where the replies are read meanwhile.</summary>
public partial class CompanionOverlayTests
{
    private static PhoneState MicState(string mic, bool foreground, string? reason = null) =>
        PhoneState.Read(new() { ["foreground"] = foreground, ["mic"] = mic, ["reason"] = reason });

    /// <summary>The speakers of the PC, or the device that took their place.</summary>
    private sealed class RoutedSpeakers(Speakers pc) : IAudioOutput
    {
        public IAudioOutput? Remote
        {
            get;
            set
            {
                if (field is { } before) before.Paused = false;
                field = value;
                if (value != null) value.Paused = pc.Paused;
            }
        }
        public string SelectedDevice { get; set; } = "";
        public IReadOnlyDictionary<string, string> Devices() => new Dictionary<string, string> { ["desk"] = "Desk speakers" };
        public bool Paused
        {
            get => pc.Paused;
            set { pc.Paused = value; if (Remote is { } remote) remote.Paused = value; }
        }
        public IAudioStream Open(int sampleRate) => Remote?.Open(sampleRate) ?? pc.Open(sampleRate);
    }

    private static void StartVirtual(OverlayViewModel vm, PhoneSpeech phone, AudioPeer peer)
    {
        if (phone.AudioOwner == "releasing") Assert.Null(phone.SwitchAudio("released"));
        OpenVirtual(vm.MicPanel, phone, peer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TurningSharingOffIsOneStepForThePhoneAndFreeMicGoesOn(bool onPhone) => Run(async (host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var microphone = (SyntheticMicrophone)host.Platform.Microphone;
        microphone.VirtualMic = new TestCable();
        var clock = new HandClock();
        vm.RecordingClock = clock;
        var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
        using var lifetime = phone;
        Assert.Null(vm.ChooseScene(phone, onPhone ? "phone" : "hybrid", null, null));
        vm.ToggleFreeMicCommand.Execute(null);
        peer.Feed(new float[320]);
        await Until(() => phone.State == "listening");
        // Free mic was on before there was a saved choice.
        host.Settings.AudioChoices.Free = null;

        for (var round = 0; round < 2; round++)
        {
            Assert.True(vm.ToggleSharing(phone, false));
            StartVirtual(vm, phone, peer);
            await Until(() => vm.FreeMicOn && microphone.Open == 1);
            Assert.Equal(onPhone, vm.ReadingOnPhone);
            var opened = microphone.Opened.Count;

            var told = new List<(string Owner, bool Virtual, bool Free, bool? Choice)>();
            void Told() => told.Add((phone.AudioOwner, phone.VirtualMicRequested, phone.FreeMicOn, (bool?)phone.AudioChoices?["virtual"]));
            phone.Changed += Told;
            Assert.True(vm.ToggleSharing(phone, false));
            phone.Changed -= Told;
            // In between it would seem that the PC has the audio. The phone closes its microphone then, in the background for good.
            Assert.NotEmpty(told);
            Assert.All(told, state => Assert.Equal(("phone", false, true, false), state));
            Assert.Equal(onPhone, !phone.LocalPlayback);
            Assert.Equal(onPhone, vm.ReadingOnPhone);
            Assert.True(peer.AcceptsAudio && !peer.AcceptsUplink);
            // A late answer about the virtual microphone changes nothing.
            Assert.NotNull(phone.SwitchAudio("mic.open"));
            Assert.NotNull(phone.SwitchAudio("mic.failed"));
            Assert.True(phone.FreeMicOn && phone.AudioOwner == "phone");
            peer.Feed(new float[320]);
            await Until(() => phone.State == "listening" && vm.HearsUser);
            // The microphone of the PC does not take its place.
            await Until(() => microphone.Open == 0);
            Assert.Equal(opened, microphone.Opened.Count);
        }

        // The phone closed its microphone in the background all the same.
        phone.ReportState(MicState("closed", false, "background"));
        clock.Advance(1);
        phone.CheckInput();
        Assert.Equal("", phone.InputProblem);
        // Packets that were on their way prove nothing.
        peer.Feed(new float[320]);
        clock.Advance(3);
        phone.CheckInput();
        Assert.Equal(PhoneSpeech.Closed, phone.InputProblem);
        Assert.False(vm.HearsUser || vm.FreeMicLive);
        Assert.True(vm.FreeMicSelected && vm.StatusIsError && vm.ListeningState == "waiting" && vm.MicWaits);
        Assert.Equal("waiting", (string?)phone.Scenes["free"]);
        Assert.False((bool)phone.Voice["takingSpeech"]!);
        Assert.Null(phone.Voice["level"]);
        Assert.Contains("iPhone microphone is closed", vm.Status);
        Assert.Contains("iPhone microphone is closed", vm.MicTip);
        vm.DismissStatusCommand.Execute(null);
        Assert.Contains("iPhone microphone is closed", vm.FreeMicNotice);
        // It goes on without a click here once the phone is open again.
        phone.ReportState(MicState("open", true));
        peer.Feed(new float[320]);
        phone.CheckInput();
        Assert.Equal(("", ""), (phone.InputProblem, vm.FreeMicNotice));
        Assert.True(vm.HearsUser);
        // The phone says that it is open, but nothing arrives.
        clock.Advance(6);
        phone.CheckInput();
        Assert.Equal(PhoneSpeech.NoAudio, phone.InputProblem);
        peer.Feed(new float[320]);
        phone.CheckInput();
        Assert.Equal("", phone.InputProblem);
        Assert.False(vm.StatusIsError);

        // Off is off, and the sharing that ends then does not turn it on again.
        vm.ToggleFreeMicCommand.Execute(null);
        Assert.False(vm.FreeMicSelected || phone.FreeMicOn);
        phone.ReportState(MicState("closed", false, "manual"));
        clock.Advance(10);
        phone.CheckInput();
        Assert.Equal("", phone.InputProblem);
        Assert.True(vm.ToggleSharing(phone, false));
        StartVirtual(vm, phone, peer);
        Assert.True(vm.ToggleSharing(phone, false));
        Assert.False(vm.FreeMicSelected || phone.FreeMicOn || vm.FreeMicOn);
        await Until(() => microphone.Open == 0);
    }, provider: Fake(new SkilledChat()));

    [Fact]
    public Task AnOpenPhoneThatIsNotAllowedToRecordSaysWhatToDo() => Run((host, vm, _) =>
    {
        host.Settings.SttBackend = "codex";
        var clock = new HandClock();
        vm.RecordingClock = clock;
        var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
        using var lifetime = phone;
        try
        {
            Localizer.Instance.SetLanguage("zh");
            Assert.Null(vm.ChooseScene(phone, "phone", null, null));
            phone.ReportState(MicState("closed", true, "local.permission_denied"));
            vm.ToggleFreeMicCommand.Execute(null);
            clock.Advance(4);
            phone.CheckInput();
            Assert.Equal("请在 iPhone 设置中允许麦克风权限。", vm.Status);
            phone.ReportState(MicState("closed", true, "background"));
            Assert.Equal("自由麦克风已开启，但 iPhone 的麦克风没有打开。请在手机上打开 Skyreach Client。", vm.Status);
            // Nothing is sent to a phone that left, and nothing is opened here.
            phone.Peer = null;
            Assert.Equal("", vm.FreeMicNotice);
            Assert.True(vm.OfflineIPhone && vm.FreeMicSelected && !vm.HearsUser);
            Assert.Empty(((SyntheticMicrophone)host.Platform.Microphone).Opened);
        }
        finally { Localizer.Instance.SetLanguage("en"); }
        return Task.CompletedTask;
    }, provider: Fake(new SkilledChat()));

    [Fact]
    public async Task TheIPhoneReadsRepliesWhileItIsTheVirtualMicrophone()
    {
        var chat = new SkilledChat();
        var pc = new Speakers();
        var voice = new MixedVoice();
        try
        {
            await Run(async (host, vm, _) =>
            {
                host.Settings.SttBackend = "codex";
                host.Settings.ReadingMethod = host.Settings.PlayingBackend = "windows";
                host.ApplyVoiceSettings();
                var microphone = (SyntheticMicrophone)host.Platform.Microphone;
                microphone.VirtualMic = new TestCable();
                var clock = new HandClock();
                vm.RecordingClock = clock;
                var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
                using var lifetime = phone;
                Assert.Null(phone.SceneAction(new() { ["outputs"] = new JsonObject { ["speaker"] = "扬声器", ["bt"] = "Pods" }, ["current"] = "speaker" }));
                Assert.Null(vm.ChooseScene(phone, "hybrid", null, null));
                vm.SetNarration(true);
                vm.ToggleFreeMicCommand.Execute(null);
                Assert.True(vm.ToggleSharing(phone, false));
                StartVirtual(vm, phone, peer);
                await Until(() => microphone.Samples != null && vm.FreeMicOn);
                var panel = host.MicPanel;
                var epoch = phone.AudioEpoch;
                Assert.Equal(("pc", false), (phone.AudioOwner, vm.ReadingOnPhone));

                void InputStays()
                {
                    Assert.True(panel.Ready && panel.Requested && peer.AcceptsUplink && !peer.AcceptsAudio && vm.FreeMicOn);
                    Assert.Equal(epoch, phone.AudioEpoch);
                    Assert.Single(microphone.Opened);
                }
                var messages = 0;
                void Reply()
                {
                    Assert.Null(vm.CreateDesk().Send(new("a", $"m{messages++}", "typed"), "Question"));
                    chat.Accept();
                    chat.Answer("A synthetic reply.");
                    chat.ReadText("A synthetic reply.");
                }

                // The headset would take the microphone along.
                Assert.NotNull(vm.PhoneOutputProblem("bt"));
                Assert.False(vm.PickReading(phone, "bt", false));
                Assert.True(vm.PickReading(phone, "speaker", false));
                InputStays();
                Assert.Equal(("phone", "phone"), (phone.AudioOwner, (string?)phone.Scenes["active"]));
                Assert.True(phone.ReadAloud && vm.ReadingOnPhone && phone.VirtualMicRequested);
                Assert.Equal("iPhone", vm.ReadingDevice.Name);

                Reply();
                await Until(() => Volatile.Read(ref peer.Packets) > 0);
                // One player only.
                Assert.Empty(pc.Heard);
                Assert.Single(voice.Spoken);

                // Words interrupt it as they do on the PC.
                for (var i = 0; i < 30; i++) microphone.Samples!(Enumerable.Repeat(0.5f, 320).ToArray());
                await Until(() => vm.IsTakingSpeech && host.Platform.Audio.Paused);
                await Task.Delay(150);
                var paused = Volatile.Read(ref peer.Packets);
                await Task.Delay(200);
                Assert.Equal(paused, Volatile.Read(ref peer.Packets));
                vm.ToggleFreeMicCommand.Execute(null);
                await Until(() => !host.Platform.Audio.Paused);
                vm.ToggleFreeMicCommand.Execute(null);
                await Until(() => vm.FreeMicOn && microphone.Open == 1);
                vm.StopReading();
                chat.Finish();
                await Until(() => !vm.IsReplyPending);

                // Muted from the phone, which shows the switch of the PC now.
                phone.ReadAloud = false;
                Assert.False(vm.ReadAloud || phone.ReadAloud);
                phone.ReadAloud = true;
                Assert.True(vm.ReadAloud && phone.ReadAloud);

                // To the PC and back again. The microphone is not touched.
                Assert.True(vm.PickReading(null, "desk", false));
                Assert.Equal(("pc", "desk"), (phone.AudioOwner, host.Platform.Audio.SelectedDevice));
                Assert.Null(host.Platform.Audio.Remote);
                Assert.True(panel.Ready && peer.AcceptsUplink);
                Assert.True(vm.PickReading(phone, "speaker", false));
                Assert.Equal("phone", phone.AudioOwner);

                // The phone is away: no other loudspeaker takes its place.
                phone.Peer = null;
                Assert.True(panel.Silent && vm.ReadingOnPhone && host.Settings.AudioChoices.PhoneOutputOnVirtual);
                Assert.Null(host.Platform.Audio.Remote);
                Assert.Equal("iPhone (not connected)", vm.ReadingDevice.Description);

                // It is back with both choices. What is read meanwhile waits.
                phone.Peer = peer;
                Assert.False(panel.Silent);
                if (phone.AudioOwner == "releasing") Assert.Null(phone.SwitchAudio("released"));
                Assert.Equal("pc", phone.AudioOwner);
                Assert.True(panel.HoldsReading && host.Platform.Audio.Paused && phone.VirtualMicRequested);
                OpenVirtual(panel, phone, peer);
                Assert.Equal("phone", phone.AudioOwner);
                Assert.False(panel.HoldsReading || host.Platform.Audio.Paused);

                // A phone that loses its microphone over this keeps the microphone and not the sound.
                Assert.Null(phone.SwitchAudio("mic.failed"));
                Assert.True(panel.Requested && panel.Silent && vm.StatusIsError);
                Assert.Contains("cannot play replies", vm.Status);
                Assert.True(panel.EnableSharing(phone));
                StartVirtual(vm, phone, peer);
                Assert.Equal("phone", phone.AudioOwner);
                // Much later it has another reason.
                clock.Advance(60);
                Assert.Null(phone.SwitchAudio("mic.failed"));
                Assert.False(panel.Silent);
                Assert.True(panel.EnableSharing(phone));
                StartVirtual(vm, phone, peer);

                // Without the virtual microphone the iPhone still plays.
                Assert.True(vm.ToggleSharing(phone, false));
                Assert.True(peer.AcceptsAudio && !phone.LocalPlayback && vm.ReadingOnPhone);
                Assert.Null(host.Platform.Audio.Remote);
                Assert.False(host.Platform.Audio.Paused);
                Assert.Empty(pc.Heard);
            }, services => services with { Audio = new RoutedSpeakers(pc), SystemVoices = [voice] }, Fake(chat));
        }
        finally { pc.TurnOff(); }
    }

    [Fact]
    public void ThePcOutputHandsEverythingToTheOtherDevice()
    {
        var output = new WindowsAudioOutput { Paused = true };
        using var phone = new PhoneAudioOutput();
        ((IAudioOutput)output).Remote = phone;
        Assert.True(phone.Paused);
        output.Paused = false;
        Assert.False(phone.Paused);
        using (var stream = output.Open(24_000))
        {
            // Without a phone it is lost, and no device of the PC is opened.
            stream.Write(new float[2400]);
            Assert.Equal(24_000, stream.SampleRate);
        }
        output.Paused = true;
        ((IAudioOutput)output).Remote = null;
        Assert.True(output.Paused && !phone.Paused);
    }

    [Theory]
    [InlineData(40, 60)]
    [InlineData(120, 30)]
    // A slow network. The delay is measured up to 200 ms, as for the ordinary microphone of a phone.
    [InlineData(180, 60)]
    public void TheRawMicrophoneLosesWhatThePhoneAndThePcPlayAndKeepsThePerson(int phoneMs, int pcMs)
    {
        const long start = 10_000_000;
        (double Echo, double Person) Hear(bool filter)
        {
            using var playing = new PhoneAudioOutput();
            using var phone = new PhoneEcho(() => filter ? playing : null);
            using var processor = new LocalVoiceProcessor(echo: true, noise: true);
            phone.Process(start, new float[480]);
            static float[] Play(int frame, int pitch) => frame < 0 ? new float[480] : LocalVoiceProcessorTests.Speech(frame, pitch);
            double echo = 0, person = 0;
            var active = false;
            for (var n = 1; n < 1500; n++)
            {
                var time = start + n * 100_000L;
                // Sent to the phone ahead of its time.
                phone.Rendered.Add(time + 400_000, Play(n + 4, 197));
                processor.Speakers.Add(time, Play(n, 251));
                var (own, pc) = (Play(n - phoneMs / 10, 197), Play(n - pcMs / 10, 251));
                var talks = n >= 1200;
                var near = LocalVoiceProcessorTests.Speech(n, 123);
                var mic = new float[480];
                for (var i = 0; i < mic.Length; i++) mic[i] = own[i] * 0.4f + pc[i] * 0.2f + (talks ? near[i] : 0);
                double energy = 0;
                foreach (var sample in processor.Process(time, phone.Process(time, mic), null, "pc", hybrid: true)) energy += sample * sample;
                active |= phone.Active;
                if (talks) person += energy;
                else if (n >= 800) echo += energy;
            }
            Assert.Equal(filter, active);
            return (echo / 400, person / 300);
        }
        var (without, with) = (Hear(false), Hear(true));
        Assert.True(with.Echo < without.Echo * 0.05, $"{with.Echo} of {without.Echo}");
        Assert.True(with.Person > with.Echo * 20, $"{with.Person} over {with.Echo}");
    }
}

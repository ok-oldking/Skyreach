using Skyreach.App.ViewModels;
using Skyreach.Core.Voice;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [Theory]
    [InlineData("phone")]
    [InlineData("hybrid")]
    public async Task SettingsVoicePreviewUsesThePhoneRouteAndShownVoice(string route)
    {
        var speakers = new Speakers();
        var previous = new NamedVoice("previous");
        var selected = new NamedVoice("selected");
        try
        {
            await Run(async (host, vm, _) =>
            {
                var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
                using var lifetime = phone;
                Assert.Null(phone.SelectReader("windows:0"));
                Assert.Null(phone.SceneAction(new() { ["target"] = route }));
                Assert.False(host.PcAudio);
                var settings = new SettingsViewModel(host);
                try
                {
                    settings.WindowsVoice = settings.WindowsVoices.Single(v => v.Value == selected.Id);
                    var test = settings.TestVoiceCommand.ExecuteAsync(null);
                    Assert.True(phone.Reader["preview"]!.GetValue<bool>());
                    Assert.False(host.Voice.IsPlaying);
                    await test.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(settings.VoicePlayed, settings.VoiceStatus);
                    Assert.False(phone.Reader["preview"]!.GetValue<bool>());
                    Assert.Empty(previous.Said);
                    Assert.Contains("read replies to you", Assert.Single(selected.Said));
                    Assert.Equal(route == "phone", peer.Packets > 0);
                    Assert.Equal(route == "hybrid", speakers.Heard.Length > 0);
                }
                finally { settings.Detach(); }
            }, services => services with { Audio = speakers, SystemVoices = [previous, selected] });
        }
        finally { speakers.TurnOff(); }
    }

    [Fact]
    public async Task SettingsVoicePreviewLeavesAnActivePhoneReplyAlone()
    {
        var chat = new SkilledChat();
        var voice = new MixedVoice();
        await Run(async (host, vm, _) =>
        {
            var desk = vm.CreateDesk();
            using var phone = desk.CreateSpeech("mobile");
            var peer = new AudioPeer();
            phone.Peer = peer;
            Assert.Null(phone.SelectReader("windows:0"));
            phone.ReadAloud = true;
            var settings = new SettingsViewModel(host);
            try
            {
                const string reply = "A synthetic reply.";
                Assert.Null(desk.Send(new("mobile", "m1", "typed"), "Question"));
                chat.Accept();
                chat.Answer(reply);
                chat.ReadText(reply);
                await Until(() => peer.Packets >= 2);
                settings.TestVoiceCommand.Execute(null);
                Assert.Equal("Wait for playback to finish before testing the voice.", settings.VoiceStatus);
                Assert.False(settings.VoicePlayed);
                await Until(() => peer.Packets >= 50);
                Assert.Equal(reply, Assert.Single(voice.Spoken));
            }
            finally { settings.Detach(); }
        }, services => services with { SystemVoices = [voice] }, Fake(chat));
    }

    [Fact]
    public async Task SettingsVoicePreviewStopsOnReleaseAndCanRetryOnPc()
    {
        var speakers = new Speakers();
        try
        {
            await Run(async (host, vm, _) =>
            {
                var (phone, peer) = ConnectIPhone(vm, "a", "iPhone");
                using var lifetime = phone;
                Assert.Null(phone.SelectReader("windows:0"));
                var settings = new SettingsViewModel(host);
                try
                {
                    var test = settings.TestVoiceCommand.ExecuteAsync(null);
                    await Until(() => peer.Packets > 0);
                    Assert.Null(phone.SwitchAudio("pc"));
                    await test.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.False(settings.VoicePlayed);
                    Assert.Equal("Stopped", settings.VoiceStatus);
                    settings.TestVoiceCommand.Execute(null);
                    Assert.Equal("Wait for the audio device to finish switching.", settings.VoiceStatus);
                    Assert.Null(phone.SwitchAudio("released"));
                    Assert.True(host.PcAudio);
                    await settings.TestVoiceCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(settings.VoicePlayed, settings.VoiceStatus);
                    Assert.NotEmpty(speakers.Heard);
                }
                finally { settings.Detach(); }
            }, services => services with { Audio = speakers, SystemVoices = [new NamedVoice("voice")] });
        }
        finally { speakers.TurnOff(); }
    }

    [Fact]
    public Task SettingsVoicePreviewConfiguresShownOmniVoiceAndReportsStartupFailure() => Run(async (host, vm, _) =>
    {
        HasCard(host, "6.1");
        await PretendAudioCpp(AudioCppCatalog.Cpu.Download);
        Pretend(AudioCppCatalog.OmniVoice.Download);
        Pretend(AudioCppCatalog.QwenBase.Download);
        var (phone, _) = ConnectIPhone(vm, "a", "iPhone");
        using var lifetime = phone;
        Assert.Null(phone.SceneAction(new() { ["target"] = "hybrid" }));
        host.Settings.ReadingMethod = "audiocpp";
        host.Settings.AudiocppModel = AudioCppCatalog.OmniVoice.Key;
        host.Settings.VoiceSamplePath = Path.Combine(SpeechModels.Directory(AudioCppCatalog.Cpu.Download), "sample.wav");
        File.WriteAllBytes(host.Settings.VoiceSamplePath, []);
        host.Settings.VoiceSampleText = "Test";
        var settings = new SettingsViewModel(host);
        try
        {
            Assert.True(settings.VoiceStatusOk, settings.VoiceStatus);
            Assert.Equal(AudioCppCatalog.OmniVoice.Key, settings.VoiceModel!.Value);
            // Another selection was saved before the page could sync.
            host.Settings.AudiocppModel = AudioCppCatalog.QwenBase.Key;
            var test = settings.TestVoiceCommand.ExecuteAsync(null);
            Assert.Same(AudioCppCatalog.OmniVoice, Assert.IsType<AudioCppSpeechServer>(host.PhoneReader).Settings.Voice);
            await test.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(settings.VoicePlayed);
            Assert.Contains("local voice failed", settings.VoiceStatus, StringComparison.OrdinalIgnoreCase);
            Assert.False(phone.Reader["preview"]!.GetValue<bool>());
        }
        finally { settings.Detach(); }
    });
}

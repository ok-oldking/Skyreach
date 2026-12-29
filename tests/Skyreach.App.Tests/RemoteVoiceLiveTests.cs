using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia.Headless;
using Avalonia.VisualTree;
using NAudio.CoreAudioApi;
using Skyreach.Core.Voice;
using Skyreach.Platform.Windows;
using Xunit.Abstractions;

namespace Skyreach.App.Tests;

/// <summary>Plays through the real speakers, with the server that RemoteSpeechLiveTests in Skyreach.Tests describes.</summary>
public sealed class RemoteVoiceLiveTests(ITestOutputHelper output)
{
    /// <summary>Keeps what the aligner measured, to compare it with what was shown.</summary>
    private sealed class Watched(RemoteSpeech voice) : ISpeechSynthesizer
    {
        public readonly List<(double Seconds, IReadOnlyList<SpokenWord> Words)> Sentences = [];
        public int SampleRate => voice.SampleRate;
        public string Device => voice.Device;
        public (bool Ok, string Message) Status() => voice.Status();
        public Task EnsureStartedAsync(CancellationToken ct) => voice.EnsureStartedAsync(ct);
        public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var chunk in voice.SynthesizeAsync(text, ct)) yield return chunk;
        }
        public bool Aligns => voice.Aligns;
        public async Task<IReadOnlyList<SpokenWord>> AlignAsync(string text, float[] audio, CancellationToken ct)
        {
            var words = await voice.AlignAsync(text, audio, ct);
            Sentences.Add((audio.Length / (double)SampleRate, words));
            return words;
        }
    }

    [SkippableFact]
    public async Task EachCharacterIsShownWhenItIsHeard()
    {
        static string Get(string name) => Environment.GetEnvironmentVariable("SKYREACH_TTS_" + name) ?? "";
        Skip.If(Get("URL").Length == 0 || Get("ALIGN").Length == 0, "Needs a voice server with an aligner in SKYREACH_TTS_URL and SKYREACH_TTS_ALIGN");
        using var remote = new RemoteSpeech();
        remote.Configure(new(Get("URL"), "", Get("MODEL"), Get("VOICE"), Get("ALIGN")));
        await foreach (var _ in remote.SynthesizeAsync("你好。", default)) { }
        var watched = new Watched(remote);
        var speakers = new WindowsAudioOutput();
        using var devices = new MMDeviceEnumerator();
        using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
        var meter = device.AudioMeterInformation;
        const float audibleThreshold = 0.002f;
        Skip.If(meter.MasterPeakValue > audibleThreshold, "Something else is playing");
        using var voice = new LocalVoice(watched, speakers);
        const string text = "今天天气很好，我们一起去公园散步。花园里的花都开了，红的像火，白的像雪。";
        var clock = Stopwatch.StartNew();
        var shown = new double[text.Length];
        var count = 0;
        double audible = 0;
        var done = new TaskCompletionSource<(bool, string)>();
        voice.Progress += (_, fraction) => { for (var now = (int)Math.Round(fraction * text.Length); count < now; count++) shown[count] = clock.Elapsed.TotalSeconds; };
        voice.Completed += (ok, message) => done.TrySetResult((ok, message));
        // The reply is still being written while its first sentence is read.
        voice.Update(text[..18], false);
        voice.Update(text, true);
        while (audible == 0 && clock.Elapsed.TotalSeconds < 10)
        {
            if (meter.MasterPeakValue > audibleThreshold) audible = clock.Elapsed.TotalSeconds;
            else await Task.Delay(5);
        }
        Assert.True((await done.Task.WaitAsync(TimeSpan.FromSeconds(60))).Item1);

        var onsets = new List<(int Character, double At)>();
        var (start, from) = (0.0, 0);
        foreach (var (seconds, words) in watched.Sentences)
        {
            foreach (var word in words) onsets.Add((from = text.IndexOf(word.Text, from, StringComparison.Ordinal) + 1, start + word.Start));
            start += seconds;
        }
        // The first sound is heard at the first onset, within the grid of the aligner.
        var begin = audible - onsets[0].At;
        var late = onsets.Select(o => shown[o.Character - 1] - begin - o.At).Order().ToList();
        output.WriteLine($"first sound after {audible * 1000:F0} ms; {late.Count} characters are shown {late.Average() * 1000:F0} ms after their sound on average, median {late[late.Count / 2] * 1000:F0}, from {late[0] * 1000:F0} to {late[^1] * 1000:F0} ms");
        Assert.InRange(late[late.Count / 2], -0.15, 0.2);
    }
}

public partial class CompanionOverlayTests
{
    /// <summary>
    /// Presses "Test the voice" with a real GPT-SoVITS and the real speakers, but with settings of its own. SKYREACH_GSV_FOLDER is where it is, SKYREACH_GSV_SAMPLE and SKYREACH_GSV_TEXT are the voice to copy, SKYREACH_GSV_GPT and SKYREACH_GSV_SOVITS are its trained weights if it has any, and SKYREACH_GSV_OUT is a folder for the times and a picture.
    /// </summary>
    [SkippableFact]
    public async Task TheRealGptSovitsIsHeardThroughTheVoiceTest()
    {
        static string Get(string name) => Environment.GetEnvironmentVariable("SKYREACH_GSV_" + name) ?? "";
        Skip.If(Get("FOLDER").Length == 0 || Get("SAMPLE").Length == 0 || Get("TEXT").Length == 0, "Needs SKYREACH_GSV_FOLDER, SKYREACH_GSV_SAMPLE and SKYREACH_GSV_TEXT");
        var speakers = new Skyreach.Platform.Windows.WindowsAudioOutput();
        await Run((host, _, _) => InChinese(async () =>
        {
            AddTheme();
            var settings = new Skyreach.App.ViewModels.SettingsViewModel(host);
            try
            {
                settings.GptSovitsFolder = Get("FOLDER");
                (settings.ReferenceAudio, settings.ReferenceText) = (Get("SAMPLE"), Get("TEXT"));
                if (Get("GPT").Length > 0) (settings.GptWeights, settings.SovitsWeights) = (Get("GPT"), Get("SOVITS"));
                Assert.Equal((Get("GPT"), Get("SOVITS")), (host.Settings.GsvGptPath, host.Settings.GsvSovitsPath));
                if (Get("DEVICE").Length > 0) host.Settings.GsvGpu = Get("DEVICE");
                host.Settings.Language = "zh";
                settings.UseGptSovits = true;
                Assert.True(settings.VoiceStatusOk, settings.VoiceStatus);
                if (Get("OUT").Length > 0)
                {
                    var window = new Avalonia.Controls.Window { Width = 760, Height = 1500, Content = new Avalonia.Controls.ScrollViewer { Content = new Skyreach.App.Views.ReadingOptions { DataContext = settings } } };
                    window.Show();
                    foreach (var expander in window.GetVisualDescendants().OfType<Avalonia.Controls.Expander>()) expander.IsExpanded = true;
                    await Task.Delay(500);
                    using (var frame = window.CaptureRenderedFrame()!) frame.Save(Path.Combine(Get("OUT"), "reading-zh.png"));
                    window.Close();
                }
                foreach (var round in new[] { "cold", "warm" })
                {
                    var clock = Stopwatch.StartNew();
                    settings.TestVoiceCommand.Execute(null);
                    while (!settings.VoicePlayed && clock.Elapsed.TotalSeconds < 90) await Task.Delay(10);
                    if (Get("OUT").Length > 0) File.AppendAllText(Path.Combine(Get("OUT"), "voice-test.txt"), $"{round}: played to the end after {clock.Elapsed.TotalSeconds:F2} s. {settings.VoiceStatus}\n");
                    Assert.True(settings.VoicePlayed, settings.VoiceStatus);
                }
            }
            finally
            {
                settings.Detach();
                host.Voice.SetSynthesizer(null);
            }
        }), services => services with { Audio = speakers });
    }
}

using System.Diagnostics;
using System.Runtime.CompilerServices;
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
        Skip.If(speakers.IsAudible, "Something else is playing");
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
            if (speakers.IsAudible) audible = clock.Elapsed.TotalSeconds;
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

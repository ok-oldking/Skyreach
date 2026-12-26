using System.Diagnostics;
using Skyreach.Core.Voice;
using Xunit.Abstractions;

namespace Skyreach.Tests;

/// <summary>
/// With a real GPT-SoVITS. SKYREACH_GSV_FOLDER is where it is, SKYREACH_GSV_SAMPLE and SKYREACH_GSV_TEXT are the voice to copy, SKYREACH_GSV_GPT and
/// SKYREACH_GSV_SOVITS its trained weights if it has any, SKYREACH_GSV_DEVICE a graphics card or cpu, SKYREACH_GSV_EARS the folder of the speech model
/// that listens to the result, and SKYREACH_GSV_OUT a file for the sound.
/// </summary>
public sealed class GptSovitsLiveTests(ITestOutputHelper output)
{
    private const string Walk = "今天天气很好，我们一起去公园散步。";
    private static string Get(string name) => Environment.GetEnvironmentVariable("SKYREACH_GSV_" + name) ?? "";
    private static GptSovitsSettings Settings => new(Get("FOLDER"), Get("DEVICE"), Get("SAMPLE"), Get("TEXT"), Get("GPT"), Get("SOVITS"));

    private static async Task<float[]> ReadAsync(GptSovitsSpeechServer server, string text)
    {
        var samples = new List<float>();
        await foreach (var chunk in server.SynthesizeAsync(text, default)) samples.AddRange(chunk);
        return [.. samples];
    }

    [SkippableFact]
    public async Task ItReadsEveryWordFromTheFirst()
    {
        Skip.If(Get("FOLDER").Length == 0 || Get("EARS").Length == 0, "Needs SKYREACH_GSV_FOLDER, _SAMPLE, _TEXT and _EARS");
        using var server = new GptSovitsSpeechServer();
        server.Configure(Settings);
        var clock = Stopwatch.StartNew();
        await server.EnsureStartedAsync(default);
        output.WriteLine($"{server.Device}: ready after {clock.ElapsedMilliseconds} ms, {server.SampleRate} Hz");
        using var ears = new LocalSpeechRecognizer { ModelFolder = Get("EARS") };
        var all = new List<float>();
        // The first one more than once, because each reading is a new one.
        foreach (var sentence in new[] { Walk, Walk, Walk, "他还了书，还说银行的行长明天重新出发。", "你好，这是本地合成的中文语音，每个字都应该听得见。" })
        {
            clock.Restart();
            var sound = await ReadAsync(server, sentence);
            var time = clock.ElapsedMilliseconds;
            var every = server.SampleRate / 16000;
            Assert.Equal(0, server.SampleRate % 16000);
            // The recognizer misses words right at the start of a recording.
            var heard = ears.Transcribe(SpeechModels.XAsr, [.. new float[8000], .. sound.Where((_, i) => i % every == 0), .. new float[8000]]);
            output.WriteLine($"{time} ms for {sound.Length / (double)server.SampleRate:F1} s: {sentence}\n  heard: {heard}");
            all.AddRange(sound);
            if (Get("OUT") is { Length: > 0 } file) await File.WriteAllBytesAsync(file, Wav.Encode([.. all], server.SampleRate));
            if (sentence == Walk) Assert.Contains("今天天气很好", heard);
            var words = sentence.Where(c => c is >= '一' and <= '鿿').ToList();
            Assert.True(words.Count(heard.Contains) >= words.Count * 0.8, heard);
        }
    }

    [SkippableFact]
    public async Task OtherWeightsAreLoadedWithoutARestartAndAStoppedSentenceLeavesNothing()
    {
        Skip.If(Get("FOLDER").Length == 0 || Get("GPT").Length == 0, "Needs SKYREACH_GSV_FOLDER, _SAMPLE, _TEXT, _GPT and _SOVITS");
        using var server = new GptSovitsSpeechServer();
        int? process = null;
        async Task Read(string name, GptSovitsSettings settings)
        {
            server.Configure(settings);
            var sound = await ReadAsync(server, Walk);
            Assert.True(sound.Length > 1.5 * server.SampleRate && sound.Max(Math.Abs) > 0.05);
            Assert.Equal(process ??= server.ProcessId, server.ProcessId);
            output.WriteLine($"{name}: {sound.Length / (double)server.SampleRate:F1} s at {server.SampleRate} Hz");
        }
        await Read("its own weights", Settings with { GptWeights = "", SovitsWeights = "" });
        await Read("trained weights", Settings);

        using (var cancel = new CancellationTokenSource(300))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await foreach (var _ in server.SynthesizeAsync(Walk, cancel.Token)) { } });
        await Read("after a stop", Settings);

        var folder = Directory.CreateTempSubdirectory("skyreach-weights-");
        try
        {
            var wrong = Path.Combine(folder.FullName, "wrong.pth");
            File.Copy(Get("GPT"), wrong);
            server.Configure(Settings with { SovitsWeights = wrong });
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => server.EnsureStartedAsync(default));
            Assert.Contains("wrong.pth could not be loaded", error.Message);
            output.WriteLine(error.Message);
        }
        finally { folder.Delete(true); }
        await Read("after an error", Settings);
    }
}

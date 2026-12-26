using System.Diagnostics;
using Skyreach.Core;
using Skyreach.Core.Voice;
using Xunit.Abstractions;

namespace Skyreach.Tests;

/// <summary>
/// With the real GSV-TTS-Lite. SKYREACH_GSV_INSTALL=1 downloads and installs it into SKYREACH_GSV_HOME, a settings folder, or goes on with a download
/// that stopped. SKYREACH_GSV_SAMPLE and SKYREACH_GSV_TEXT read with what is installed there, and SKYREACH_GSV_GPT and SKYREACH_GSV_SOVITS with trained weights.
/// </summary>
public sealed class GsvLiveTests(ITestOutputHelper output)
{
    private static string Get(string name) => Environment.GetEnvironmentVariable("SKYREACH_GSV_" + name) ?? "";

    private sealed class OnReport(Action<SpeechDownloadProgress> action) : IProgress<SpeechDownloadProgress> { public void Report(SpeechDownloadProgress value) => action(value); }

    private static async Task In(string folder, Func<Task> test)
    {
        var before = AppPaths.ConfigDirectory;
        AppPaths.ConfigDirectory = folder;
        try { await test(); }
        finally { AppPaths.ConfigDirectory = before; }
    }

    [SkippableFact]
    public Task ItIsInstalledFromTheSourcesForTheLanguage()
    {
        Skip.If(Get("INSTALL") != "1" || Get("HOME").Length == 0, "Downloads 4.2 GB. Set SKYREACH_GSV_INSTALL=1 and SKYREACH_GSV_HOME");
        return In(Get("HOME"), async () =>
        {
            Skip.If(GsvCatalog.Installed, "It is installed already");
            var language = Get("LANGUAGE") is { Length: > 0 } chosen ? chosen : "zh";
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(int.TryParse(Get("MINUTES"), out var minutes) ? minutes : 60));
            var clock = Stopwatch.StartNew();
            var (step, log) = ("", Path.Combine(GsvCatalog.Staging + "-progress.log"));
            var next = 0d;
            await GsvInstaller.InstallAsync(GsvSources.From(new(), language), new OnReport(p =>
            {
                lock (log)
                {
                    if (p.Step == step && clock.Elapsed.TotalSeconds < next) return;
                    (step, next) = (p.Step, clock.Elapsed.TotalSeconds + 5);
                    File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss} {p.Step} {p.Source} {p.Downloaded >> 20} of {p.Total >> 20} MiB\n");
                }
            }), limit.Token);
            Assert.True(GsvCatalog.Installed);
            foreach (var (part, labels) in GsvCatalog.InstalledFrom()) output.WriteLine($"{part}: {string.Join(", ", labels)}");
            output.WriteLine($"{clock.Elapsed.TotalSeconds:F0} s");
        });
    }

    /// <summary>What nvidia-smi says about the card, in MiB. Windows does not tell it for one process.</summary>
    private static async Task<long> UsedMemory(string card)
    {
        using var process = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=name,memory.used --format=csv,noheader,nounits") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
        var text = await process.StandardOutput.ReadToEndAsync();
        return text.Split('\n').Select(l => l.Split(',')).Where(l => l.Length == 2 && (card.Length == 0 || l[0].Trim() == card)).Max(l => long.Parse(l[1]));
    }

    [SkippableFact]
    public Task OtherWeightsAreLoadedWithoutARestart()
    {
        Skip.If(Get("HOME").Length == 0 || Get("GPT").Length == 0 || Get("SOVITS").Length == 0, "Needs SKYREACH_GSV_HOME, _SAMPLE, _TEXT, _GPT and _SOVITS");
        return In(Get("HOME"), async () =>
        {
            using var server = new GsvSpeechServer();
            var custom = new GsvSettings(true, Get("CARD"), Get("SAMPLE"), Get("TEXT"), Get("GPT"), Get("SOVITS"));
            int? process = null;
            async Task Read(string name, GsvSettings settings)
            {
                server.Configure(settings);
                var clock = Stopwatch.StartNew();
                await server.EnsureStartedAsync(default);
                var ready = clock.ElapsedMilliseconds;
                var samples = new List<float>();
                await foreach (var chunk in server.SynthesizeAsync("今天天气很好，我们一起去公园散步。", default)) samples.AddRange(chunk);
                Assert.True(samples.Count > 1.5 * server.SampleRate && samples.Max(Math.Abs) > 0.05);
                Assert.Equal(process ??= server.ProcessId, server.ProcessId);
                output.WriteLine($"{name}: ready after {ready} ms, {samples.Count / (double)server.SampleRate:F1} s, card {await UsedMemory(Get("CARD"))} MiB");
            }
            await Read("default", custom with { GptWeights = "", SovitsWeights = "" });
            await Read("custom", custom);

            var folder = Directory.CreateTempSubdirectory("skyreach-weights-");
            try
            {
                var wrong = Path.Combine(folder.FullName, "wrong.pth");
                File.Copy(Get("GPT"), wrong);
                server.Configure(custom with { SovitsWeights = wrong });
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => server.EnsureStartedAsync(default));
                Assert.Contains("wrong.pth could not be loaded", error.Message);
                output.WriteLine(error.Message);
            }
            finally { folder.Delete(true); }
            await Read("custom after an error", custom);
            await Read("default again", custom with { GptWeights = "", SovitsWeights = "" });
        });
    }

    [SkippableFact]
    public Task ItReadsChineseWhileTheSoundIsStillBeingMade()
    {
        Skip.If(Get("HOME").Length == 0 || Get("SAMPLE").Length == 0 || Get("TEXT").Length == 0, "Needs SKYREACH_GSV_HOME, SKYREACH_GSV_SAMPLE and SKYREACH_GSV_TEXT");
        return In(Get("HOME"), async () =>
        {
            Skip.IfNot(GsvCatalog.Installed, "It is not installed");
            using var server = new GsvSpeechServer();
            server.Configure(new(true, Get("CARD"), Get("SAMPLE"), Get("TEXT"), Get("GPT"), Get("SOVITS")));
            var before = await UsedMemory(Get("CARD"));
            long peak = 0;
            using var stop = new CancellationTokenSource();
            var watching = Task.Run(async () => { while (!stop.IsCancellationRequested) { peak = Math.Max(peak, await UsedMemory(Get("CARD"))); await Task.Delay(100); } });
            var clock = Stopwatch.StartNew();
            await server.EnsureStartedAsync(default);
            output.WriteLine($"{server.Device}: ready after {clock.ElapsedMilliseconds} ms, {server.SampleRate} Hz");
            var idle = await UsedMemory(Get("CARD"));
            string[] sentences =
            [
                "今天天气很好，我们一起去公园散步。",
                "你好，这是使用本地显卡合成的中文语音，声音会一边生成一边播放。",
                "他还了书，还说银行的行长明天重新出发。",
                "Skyreach 现在可以用 GSV-TTS-Lite 朗读中文和 English。",
            ];
            var all = new List<float>();
            var misheard = new List<string>();
            // A recognizer that is installed there tells whether the sound is really these words.
            var ears = SpeechModels.Get(SpeechModels.XAsr);
            var ear = Path.Combine(Get("HOME"), "models", "stt", ears.Key);
            using var recognizer = Directory.Exists(ear) ? new LocalSpeechRecognizer { ModelFolder = ear } : null;
            foreach (var sentence in sentences)
            {
                var (first, chunks, samples) = (0L, 0, new List<float>());
                clock.Restart();
                await foreach (var chunk in server.SynthesizeAsync(sentence, default))
                {
                    if (chunks++ == 0) first = clock.ElapsedMilliseconds;
                    samples.AddRange(chunk);
                }
                var seconds = samples.Count / (double)server.SampleRate;
                output.WriteLine($"first sound {first} ms, all {clock.ElapsedMilliseconds} ms for {seconds:F1} s of sound in {chunks} parts, loudest {samples.Max(Math.Abs):F2}: {sentence}");
                Assert.True(chunks > 1 && seconds > 1.5 && samples.Max(Math.Abs) > 0.05);
                all.AddRange(samples);
                if (recognizer == null) continue;
                // The recognizer misses words right at the start of a recording.
                var heard = recognizer.Transcribe(ears.Key, [.. new float[8000], .. samples.Where((_, i) => i % 2 == 0), .. new float[8000]]);
                output.WriteLine($"  heard: {heard}");
                var words = sentence.Where(c => c is >= '一' and <= '鿿').ToList();
                if (words.Count(heard.Contains) < words.Count * 0.8) misheard.Add(heard);
            }

            // One that is stopped halfway leaves nothing behind for the next.
            using (var cancel = new CancellationTokenSource())
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await foreach (var _ in server.SynthesizeAsync(sentences[1], cancel.Token)) cancel.Cancel(); });
            clock.Restart();
            var after = new List<float>();
            var next = 0L;
            await foreach (var chunk in server.SynthesizeAsync(sentences[0], default)) { if (next == 0) next = clock.ElapsedMilliseconds; after.AddRange(chunk); }
            output.WriteLine($"after a stop: first sound {next} ms, {after.Count / (double)server.SampleRate:F1} s");
            all.AddRange(after);

            stop.Cancel();
            await watching;
            output.WriteLine($"memory of the card: {before} MiB before, {idle} MiB when ready (+{idle - before}), {peak} MiB at most (+{peak - before})");
            if (Get("OUT") is { Length: > 0 } file) await File.WriteAllBytesAsync(file, Wav.Encode(all.ToArray(), server.SampleRate));
            Assert.Empty(misheard);
        });
    }
}

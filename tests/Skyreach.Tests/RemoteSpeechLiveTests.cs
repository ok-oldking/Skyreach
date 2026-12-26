using System.Diagnostics;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;
using Xunit.Abstractions;

namespace Skyreach.Tests;

/// <summary>
/// Measures a real server. Start audio.cpp with a voice and, for the times, an aligner, and set SKYREACH_TTS_URL, SKYREACH_TTS_MODEL,
/// SKYREACH_TTS_VOICE and SKYREACH_TTS_ALIGN. It only reads the synthetic sentences below.
/// </summary>
public sealed class RemoteSpeechLiveTests(ITestOutputHelper output)
{
    private static readonly string[] Sentences =
    [
        "今天下午三点，我们去公园散步，然后一起吃晚饭。", "这个文件已经改好了，测试也全部通过。", "如果明天下雨，会议就改到周五上午；否则按原计划进行。",
        "我刚刚检查了 GitHub 上的 pull request，发现有 3 个问题需要修改。", "好的！", "春天来了，花园里的花都开了，红的像火，粉的像霞，白的像雪。",
        "请先打开设置，再点击朗读回复，最后选择你喜欢的声音。", "人工智能正在改变我们工作和生活的方式，但是它不会代替所有的人。"
    ];

    private static RemoteSpeechSettings Settings()
    {
        static string Get(string name) => Environment.GetEnvironmentVariable("SKYREACH_TTS_" + name) ?? "";
        Skip.If(Get("URL").Length == 0, "Needs a voice server in SKYREACH_TTS_URL");
        return new(Get("URL"), "", Get("MODEL"), Get("VOICE"), Get("ALIGN"));
    }

    private static async Task<List<(float[] Samples, double At)>> ReadAsync(ISpeechSynthesizer voice, string text)
    {
        var chunks = new List<(float[], double)>();
        var asked = Stopwatch.GetTimestamp();
        await foreach (var chunk in voice.SynthesizeAsync(text, default)) chunks.Add((chunk, Stopwatch.GetElapsedTime(asked).TotalSeconds));
        return chunks;
    }

    [SkippableFact]
    public async Task AudioArrivesBeforeTheServerHasFinished()
    {
        using var voice = new RemoteSpeech();
        voice.Configure(Settings());
        await ReadAsync(voice, "你好。"); // Finds out the format.
        foreach (var sentence in Sentences.Where(s => s.Length > 15))
        {
            var chunks = await ReadAsync(voice, sentence);
            var audible = chunks.First(c => c.Samples.Any(s => Math.Abs(s) > 0.02)).At;
            var seconds = chunks.Sum(c => c.Samples.Length) / (double)voice.SampleRate;
            output.WriteLine($"first {chunks[0].At * 1000:F0} ms, first audible {audible * 1000:F0} ms, complete {chunks[^1].At * 1000:F0} ms, {chunks.Count} chunks, {seconds:F1} s of audio at {voice.SampleRate} Hz");
            Assert.True(audible < chunks[^1].At * 0.7);
        }
    }

    /// <summary>How far the estimate is from the times that the aligner measures, and how far those are from a known one.</summary>
    [SkippableFact]
    public async Task TheTimesOfChineseCharacters()
    {
        var settings = Settings();
        Skip.If(settings.AlignmentModel.Length == 0, "Needs an aligner in SKYREACH_TTS_ALIGN");
        using var voice = new RemoteSpeech();
        voice.Configure(settings);
        var pace = new SentenceTiming.Voice();
        List<double> live = [], complete = [], even = [];
        foreach (var sentence in Sentences.Concat(Sentences))
        {
            var chunks = await ReadAsync(voice, sentence);
            var rate = voice.SampleRate;
            var streaming = new SentenceTiming(sentence, 0, 0, rate, pace);
            var measured = new SentenceTiming(sentence, 0, 0, rate, new());
            foreach (var (samples, _) in chunks) { streaming.Add(samples); measured.Add(samples); }
            var all = chunks.SelectMany(c => c.Samples).ToArray();
            measured.Complete();
            var took = Stopwatch.StartNew();
            var words = await voice.AlignAsync(sentence, all, default);
            var ms = took.ElapsedMilliseconds;
            Assert.True(measured.Use(words), string.Join(" ", words));
            var estimate = new SentenceTiming(sentence, 0, 0, rate, pace);
            estimate.Add(all);
            estimate.Complete();
            var plain = Enumerable.Range(0, sentence.Length).Select(i => measured.Seconds * i / sentence.Length).ToArray();
            var truth = Onsets(measured);
            void Compare(List<double> errors, double[] times) => errors.AddRange(Enumerable.Range(0, sentence.Length).Where(i => char.IsLetterOrDigit(sentence[i])).Select(i => Math.Abs(times[i] - truth[i])));
            var before = (live.Count, complete.Count, even.Count);
            Compare(live, Onsets(streaming)); Compare(complete, Onsets(estimate)); Compare(even, plain);
            output.WriteLine($"{measured.Seconds:F2} s pace {pace.Pace:F2} align {ms} ms; mean error live {live.Skip(before.Item1).Average() * 1000:F0} complete {complete.Skip(before.Item2).Average() * 1000:F0} linear {even.Skip(before.Item3).Average() * 1000:F0} ms");
        }
        void Report(string name, List<double> errors)
        {
            errors.Sort();
            output.WriteLine($"{name}: mean {errors.Average() * 1000:F0} ms, median {errors[errors.Count / 2] * 1000:F0} ms, 90% below {errors[errors.Count * 9 / 10] * 1000:F0} ms, worst {errors[^1] * 1000:F0} ms, {errors.Count} characters");
        }
        Report("estimate while streaming", live); Report("estimate of a complete sentence", complete); Report("same time for every character", even);

        // The aligner itself, against silence of a known length between two sentences.
        var (one, two) = (await ReadAsync(voice, Sentences[1]), await ReadAsync(voice, Sentences[6]));
        float[] first = [.. one.SelectMany(c => c.Samples)], second = [.. two.SelectMany(c => c.Samples)];
        foreach (var pause in new[] { 0.5, 1.0, 2.0 })
        {
            float[] joined = [.. first, .. new float[(int)(voice.SampleRate * pause)], .. second];
            var starts = (await voice.AlignAsync(Sentences[1] + Sentences[6], joined, default)).Select(w => w.Start).ToList();
            var alone = (await voice.AlignAsync(Sentences[6], second, default)).Select(w => w.Start).ToList();
            var known = (first.Length / (double)voice.SampleRate) + pause;
            var onset = Array.FindIndex(second, s => Math.Abs(s) > 0.02) / (double)voice.SampleRate;
            output.WriteLine($"silence {pause} s: the second sentence begins at {starts[^alone.Count]:F2} s, audible at {known + onset:F2} s; largest difference from aligning it alone {alone.Select((s, i) => Math.Abs(starts[starts.Count - alone.Count + i] - known - s)).Max() * 1000:F0} ms");
        }
    }

    private static double[] Onsets(SentenceTiming timing)
    {
        var onsets = Enumerable.Repeat(double.NaN, 400).ToArray();
        var shown = 0;
        for (var t = 0.0; t <= timing.Seconds + 0.02; t += 0.005)
            for (var now = timing.CharactersAt(t); shown < now; shown++) onsets[shown] = t;
        while (shown < onsets.Length) onsets[shown++] = timing.Seconds;
        return onsets;
    }
}

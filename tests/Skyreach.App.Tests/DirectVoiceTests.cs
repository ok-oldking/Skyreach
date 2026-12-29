using System.Diagnostics;
using Skyreach.Core.Voice;
using Skyreach.Platform.Windows;
using Xunit.Abstractions;

namespace Skyreach.App.Tests;

[Collection("Local audio devices")]
public sealed class DirectVoiceTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(16000)]
    [InlineData(22050)]
    [InlineData(44100)]
    [InlineData(48000)]
    [InlineData(96000)]
    public void CaptureRateIsPreservedAcrossReferenceLossAndPartialStop(int rate)
    {
        int count = 0, calls = 0;
        var tone = Enumerable.Repeat(0.01f, 480).ToArray();
        using var voice = new DirectVoice(rate, false, false, b =>
        {
            Assert.False(b.AsSpan().ContainsAnyExcept(0f));
            count += b.Length;
        }, timeline =>
        {
            if (++calls == 5) throw new IOException("lost reference");
            timeline.Add((calls + 1) * 100000L, tone);
            return true;
        });
        for (int i = 1; i <= 10; i++)
        {
            voice.Add(new float[rate / 100], (i + 1) * 100000L);
            Assert.True(voice.Processing);
            if (i is 1 or 5) Assert.False(voice.CancelsEcho);
            if (i is 4 or 10) Assert.True(voice.CancelsEcho);
        }
        voice.Add(new float[19], 1100000);
        voice.Finish();
        Assert.Equal(rate / 100 * 10 + 19, count);
    }

    [Fact]
    public void SystemEffectsDoNotOpenAnotherReferenceAndFailureKeepsSamples()
    {
        var result = new List<float>();
        bool opened = false;
        using var system = new DirectVoice(48000, true, true, result.AddRange, _ => opened = true);
        system.Add(new float[480], 1000000);
        Assert.True(system.Processing && system.CancelsEcho);
        Assert.False(opened);
        Assert.Equal(480, result.Count);
        result.Clear();
        using var failed = new DirectVoice(4000, false, false, result.AddRange);
        failed.Add([0.25f, -0.5f], 1000000);
        Assert.False(failed.Processing || failed.CancelsEcho);
        Assert.Equal([0.25f, -0.5f], result);
    }

    [Fact]
    public void ProcessingTimeAndFrameDelay()
    {
        var input = Enumerable.Range(0, 480).Select(i => (float)(0.05 * Math.Sin(i * 0.1))).ToArray();
        int n = 0, first = 0, delivered = 0;
        long time = 0;
        using var voice = new DirectVoice(48000, false, false, block =>
        {
            if (first == 0) first = n;
            delivered += block.Length;
        }, timeline => { timeline.Add(time, input); return true; });
        var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var timer = Stopwatch.StartNew();
        for (n = 1; n <= 2000; n++)
        {
            time = (n + 1) * 100000L;
            voice.Add(input, time);
        }
        voice.Finish();
        log.WriteLine($"20 s audio: {(process.TotalProcessorTime - cpu).TotalMilliseconds:F0} ms process CPU, {timer.ElapsedMilliseconds} ms elapsed, first output after {first * 10} ms of input");
        Assert.True(voice.Processing && voice.CancelsEcho);
        Assert.Equal(3, first);
        Assert.Equal(960000, delivered);
    }

    [SkippableFact]
    public async Task LocalRecognitionOfSyntheticSentencesBeforeAndAfterProcessing()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_CHECK_LOCAL_ASR") != "1");
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Skyreach", "models", "stt", SpeechModels.XAsr);
        Skip.If(!Directory.Exists(folder));
        using var recognizer = new LocalSpeechRecognizer { ModelFolder = folder };
        var voices = WindowsVoice.Installed();
        int tested = 0;
        foreach (var (language, text) in new[]
        {
            ("zh-CN", "今天天气很好，我们一起去公园散步。"),
            ("en", "The meeting will start tomorrow morning at nine.")
        })
        {
            var voice = voices.FirstOrDefault(v => v.Language.StartsWith(language, StringComparison.OrdinalIgnoreCase));
            if (voice == null) continue;
            var input = new List<float>();
            await foreach (var part in voice.SynthesizeAsync(text, CancellationToken.None)) input.AddRange(part);
            var samples = WindowsMicrophone.Resample(input.ToArray(), voice.SampleRate, 48000);
            var result = new List<float>();
            using var dsp = new DirectVoice(48000, false, false, result.AddRange, _ => true);
            for (var i = 0; i < samples.Length; i += 480)
                dsp.Add(samples[i..Math.Min(i + 480, samples.Length)], 1_000_000L + i / 480 * 100_000L);
            dsp.Finish();
            Assert.True(dsp.Processing);
            Assert.Equal(samples.Length, result.Count);
            string Decode(float[] data) => recognizer.Transcribe(SpeechModels.XAsr, WindowsMicrophone.Resample(data, 48000, 16000));
            var before = Decode(samples);
            var after = Decode(result.ToArray());
            log.WriteLine($"{language} source={text} before={before} after={after}");
            Assert.NotEmpty(before);
            Assert.InRange(after.Length, before.Length * 0.7, before.Length * 1.4);
            tested++;
        }
        Skip.If(tested == 0, "No supported local Windows voice");
    }

    [SkippableFact]
    public async Task RazerStreamAndDictationWithoutCable()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_CHECK_RAZER") != "1");
        var windows = new WindowsMicrophone();
        string name = Assert.Single(windows.InputDevices(), n => n.Contains(LocalAudioDevices.Razer));
        int count = 0;
        var first = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = Stopwatch.StartNew();
        using (var stream = windows.Listen(name, samples =>
        {
            first.TrySetResult(timer.ElapsedMilliseconds);
            Interlocked.Add(ref count, samples.Length);
        }, _ => first.TrySetException(new IOException("Microphone lost"))))
        {
            long startup = await first.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(stream.MayCancelEcho);
            using var output = new WindowsAudioOutput().Open(24000);
            output.Write(Enumerable.Range(0, 19200).Select(i => (float)(0.018 * Math.Sin(2 * Math.PI * 997 * i / 24000))).ToArray());
            await Task.Delay(480);
            log.WriteLine($"Direct {name}: first samples {startup} ms, 16k samples {count}, AEC with tone {stream.CancelsEcho}");
            Assert.True(stream.CancelsEcho);
            Assert.True(count > 3200);
            output.Abort();
        }
        using var manual = windows.Start(name);
        await Task.Delay(400);
        var data = manual.Stop();
        log.WriteLine($"Direct manual {data.Length} samples");
        Assert.True(data.Length > 3200);
        Assert.False(windows.VirtualMic.Active);
    }
}

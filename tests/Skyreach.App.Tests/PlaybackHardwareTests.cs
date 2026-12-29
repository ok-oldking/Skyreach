using NAudio.Wave;
using Skyreach.Platform.Windows;
using Xunit.Abstractions;

namespace Skyreach.App.Tests;

[Collection("Local audio devices")]
public class PlaybackHardwareTests(ITestOutputHelper log)
{
    [SkippableFact]
    public async Task PausedWasapiOutputIsSilentAndResumes()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_CHECK_PLAYBACK") != "1");
        using var capture = new WasapiLoopbackCapture();
        Assert.Equal(32, capture.WaveFormat.BitsPerSample);
        int phase = -1;
        double[] peaks = new double[3];
        int[] counts = new int[3];
        capture.DataAvailable += (_, e) =>
        {
            int p = Volatile.Read(ref phase);
            if (p < 0) return;
            int n = e.BytesRecorded / capture.WaveFormat.BlockAlign;
            double sine = 0, cosine = 0;
            for (int i = 0; i < n; i++)
            {
                float value = BitConverter.ToSingle(e.Buffer, i * capture.WaveFormat.BlockAlign);
                double angle = 2 * Math.PI * 997 * i / capture.WaveFormat.SampleRate;
                sine += value * Math.Sin(angle);
                cosine += value * Math.Cos(angle);
            }
            if (n < 400) return;
            peaks[p] = Math.Max(peaks[p], 2 * Math.Sqrt(sine * sine + cosine * cosine) / n);
            counts[p] += n;
        };
        capture.StartRecording();
        var output = new WindowsAudioOutput();
        using var stream = output.Open(24000);
        stream.Write(Enumerable.Range(0, 72000).Select(i => (float)(0.018 * Math.Sin(2 * Math.PI * 997 * i / 24000))).ToArray());
        for (int i = 0; i < 3; i++)
        {
            output.Paused = i == 1;
            await Task.Delay(260);
            Volatile.Write(ref phase, i);
            await Task.Delay(420);
            Volatile.Write(ref phase, -1);
        }
        stream.Abort();
        capture.StopRecording();
        log.WriteLine($"997 Hz peak {peaks[0]:F7} / {peaks[1]:F7} / {peaks[2]:F7}, counts {string.Join(",", counts)}");
        Assert.All(counts, n => Assert.True(n > 3000));
        Assert.True(Math.Min(peaks[0], peaks[2]) > 0.0001);
        Assert.True(peaks[1] < Math.Min(peaks[0], peaks[2]) * 0.02);
    }
}

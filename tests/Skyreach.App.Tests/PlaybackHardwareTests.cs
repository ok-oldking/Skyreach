using NAudio.CoreAudioApi;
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
        // Play and listen on one device. Without it, the loopback takes the multimedia default and the playback the console default.
        using var devices = new MMDeviceEnumerator();
        using var speakers = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
        using var capture = new WasapiLoopbackCapture(speakers);
        var format = capture.WaveFormat;
        Assert.Equal(32, format.BitsPerSample);
        int phase = -1;
        double[] peaks = new double[3];
        int[] counts = new int[3];
        capture.DataAvailable += (_, e) =>
        {
            int p = Volatile.Read(ref phase);
            if (p < 0) return;
            int n = e.BytesRecorded / format.BlockAlign;
            if (n < 400) return; // Too short to tell 997 Hz from other sounds.
            double sine = 0, cosine = 0;
            for (int i = 0; i < n; i++)
            {
                float value = BitConverter.ToSingle(e.Buffer, i * format.BlockAlign);
                double angle = 2 * Math.PI * 997 * i / format.SampleRate;
                sine += value * Math.Sin(angle);
                cosine += value * Math.Cos(angle);
            }
            peaks[p] = Math.Max(peaks[p], 2 * Math.Sqrt(sine * sine + cosine * cosine) / n);
            counts[p] += n;
        };
        capture.StartRecording();
        var output = new WindowsAudioOutput { SelectedDevice = speakers.ID };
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
        Assert.True(output.HasRender(speakers.ID, 0), "The playback used another device");
        Assert.All(counts, n => Assert.True(n > 3000));
        Assert.True(Math.Min(peaks[0], peaks[2]) > 0.0001);
        Assert.True(peaks[1] < Math.Min(peaks[0], peaks[2]) * 0.02);
    }
}

using System.Diagnostics;
using NAudio.CoreAudioApi;
using Skyreach.Platform.Windows;
using Xunit.Abstractions;
using static Skyreach.Platform.Windows.LocalAudioDevices;
using static Skyreach.Platform.Windows.LocalVoiceProcessor;

namespace Skyreach.App.Tests;

// The desktop UI test opens the same cable, so never run these real-device checks
// alongside another collection, even when both opt-in flags are set.
[CollectionDefinition("Local audio devices", DisableParallelization = true)]
public sealed class LocalAudioCollection;

[Collection("Local audio devices")]
public class LocalAudioDeviceTests(ITestOutputHelper log)
{
    [Fact]
    public void RejectsAlternateOrMisleadingCableNames()
    {
        Assert.True(Matches(Cable, $"CABLE Input ({Cable})", Cable, "CABLE Input"));
        Assert.False(Matches(Cable, $"CABLE In 16ch ({Cable})", Cable, "CABLE Input"));
        Assert.False(Matches("USB microphone", $"CABLE Input ({Cable})", Cable, "CABLE Input"));
        Assert.False(Matches(Cable, $"CABLE Output ({Cable})", Cable, "CABLE Input"));
        Assert.False(Matches(Cable, "Microphone", "USB microphone", null));
    }

    [SkippableFact]
    public void RealCableTransmitsToneToBothWasapiAndSkyreach()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_CHECK_CABLE") != "1");
        using var owner = new Mutex(false, VirtualMicrophone.WriterName, out var created);
        Assert.True(created, "Stop the active virtual microphone before testing the cable.");
        using var devices = new MMDeviceEnumerator();
        using var speakers = Speakers(devices);
        using var cable = Find(devices, DataFlow.Render, Cable, "CABLE Input");
        using var capture = Find(devices, DataFlow.Capture, Cable, "CABLE Output");
        using var sink = Open(cable);
        using var source = Open(capture);
        var read = new Reader(source, 1);
        var write = new Writer(sink);
        log.WriteLine($"{cable.FriendlyName} -> {capture.FriendlyName}");
        var direct = new ToneMeter(Rate);
        var skyreach = new ToneMeter(16000);
        var samples = new float[Frame];
        for (int i = 0; i < samples.Length; i++) samples[i] = 0.05f * (float)Math.Sin(Math.Tau * 1000 * i / Rate);
        using (var stream = new WindowsMicrophone().Listen(new Skyreach.Core.Platform.MicrophoneDevice(capture.ID, capture.FriendlyName), block => skyreach.Add(block), _ => { }))
        {
            Assert.Equal(capture.ID, stream.Device.Id);
            Assert.False(stream.CancelsEcho);
            source.Start();
            var watch = Stopwatch.StartNew();
            int sent = 0;
            while (watch.ElapsedMilliseconds < 1400)
            {
                if (sent * 10 <= watch.ElapsedMilliseconds) { write.Write(samples); sent++; }
                read.Drain((_, block) => direct.Add(block));
                Thread.Sleep(2);
            }
            source.Stop();
            sink.Stop();
        }
        log.WriteLine($"1 kHz peak: WASAPI {direct.Peak:F4}, Skyreach {skyreach.Peak:F4}");
        Assert.InRange(direct.Peak, 0.005, 0.08);
        Assert.InRange(skyreach.Peak, 0.005, 0.08);
    }

    private sealed class ToneMeter(int rate)
    {
        private int _n;
        private double _x, _y;
        public double Peak { get; private set; }

        public void Add(ReadOnlySpan<float> block)
        {
            foreach (float sample in block)
            {
                double phase = Math.Tau * 1000 * _n / rate;
                _x += Math.Cos(phase) * sample;
                _y += Math.Sin(phase) * sample;
                if (++_n != rate / 10) continue;
                Peak = Math.Max(Peak, 2 * Math.Sqrt(_x * _x + _y * _y) / _n);
                _n = 0;
                _x = _y = 0;
            }
        }
    }
}

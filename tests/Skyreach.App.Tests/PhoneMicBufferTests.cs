using Concentus;
using Concentus.Enums;
using Skyreach.Core.Phone;
using Skyreach.Core.Voice;
using Skyreach.Platform.Windows;
using Xunit.Abstractions;

namespace Skyreach.App.Tests;

public sealed class PhoneMicBufferTests(ITestOutputHelper log)
{
    [SkippableFact]
    public void MandarinAcrossOpusRates()
    {
        // Opt in with a directory of public test WAVs. Do not log the audio or transcriptions.
        var fixtures = Environment.GetEnvironmentVariable("SKYREACH_PHONE_ASR_WAV");
        Skip.IfNot(Directory.Exists(fixtures));
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Skyreach", "models", "stt", SpeechModels.XAsr);
        Skip.IfNot(Directory.Exists(folder));
        using var asr = new LocalSpeechRecognizer { ModelFolder = folder };
        var files = Directory.GetFiles(fixtures!, "*.wav");
        Assert.NotEmpty(files);
        foreach (var file in files.Order())
        {
            var (input, rate, channels) = Wav.Decode(File.ReadAllBytes(file));
            Assert.Equal(1, channels);
            Compare(asr, WindowsMicrophone.Resample(input, rate, 48000));
        }
    }

    private void Compare(LocalSpeechRecognizer asr, float[] samples)
    {
        string Recognize(float[] audio) => FreeMic.Normalize(asr.Transcribe(SpeechModels.XAsr, WindowsMicrophone.Resample(audio, 48000, 16000)));
        var baseline = Recognize(samples);
        Assert.NotEmpty(baseline);
        int reference = 0;
        foreach (var (rate, uplink) in new[] { (40, false), (32, false), (32, true), (24, true) })
        {
            using var encoder = uplink ? OpusCodecFactory.CreateEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_VOIP)
                : PhoneAudioOutput.CreateEncoder();
            if (uplink || rate != 32) encoder.Bitrate = rate * 1000;
            Assert.Equal(rate * 1000, encoder.Bitrate);
            using var buffer = new PhoneMicBuffer();
            var decoded = new List<float>();
            var packet = new byte[1275];
            int bytes = 0;
            var padded = new float[(samples.Length / 960 + 6) * 960];
            samples.CopyTo(padded, 0);
            for (int i = 0; i < padded.Length; i += 960)
            {
                int length = encoder.Encode(padded.AsSpan(i, 960), 960, packet, packet.Length);
                bytes += length;
                var now = 10000000L + i / 960 * 200000L;
                buffer.Insert(1, (uint)i, packet[..length], now);
                buffer.Drain(now, (_, audio) => decoded.AddRange(audio));
            }
            var result = Recognize(decoded.ToArray());
            log.WriteLine($"Opus {rate} kb/s uplink={uplink} bytes={bytes} chars={result.Length} identical={baseline == result}");
            if (rate == 40 || uplink && rate == 32) reference = bytes;
            else Assert.True(bytes < reference);
            Assert.NotEmpty(result);
            Assert.Equal(0, buffer.GapMs);
        }
    }

    internal static byte[] Packet()
    {
        using var encoder = OpusCodecFactory.CreateEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        var voice = Enumerable.Range(0, 960).Select(i => (float)(0.12 * Math.Sin(Math.Tau * 220 * i / 48000))).ToArray();
        var bytes = new byte[1275];
        return bytes[..encoder.Encode(voice, 960, bytes, bytes.Length)];
    }

    [Fact]
    public void ReordersAcrossTimestampWrapAndGapsWithoutReplayingOldSpeech()
    {
        const long start = 10_000_000;
        using var buffer = new PhoneMicBuffer();
        var packet = Packet();
        buffer.Insert(5, uint.MaxValue - 959, packet, start);
        buffer.Insert(5, 960, packet, start + 440000);
        buffer.Insert(5, 0, packet, start + 460000);
        buffer.Insert(5, 0, packet, start + 470000);
        buffer.Insert(8, 1920, packet, start + 610000);
        buffer.Insert(5, 2880, packet, start + 800000);
        var output = new List<(long Time, bool Voice)>();
        void Read(long time, ReadOnlySpan<float> block) => output.Add((time, block.ContainsAnyExcept(0f)));
        buffer.Drain(start + 590000, Read);
        Assert.Empty(output);
        buffer.Drain(start + 1300000, Read);
        Assert.Equal(8, output.Count);
        for (var i = 0; i < 8; i++)
        {
            Assert.Equal(start - 200000 + i * 100000, output[i].Time);
            Assert.True(output[i].Voice); // The last two frames use Opus loss concealment.
            Assert.Equal(start - 200000 + i * 100000L, output[i].Time);
        }
        buffer.Insert(5, 1920, packet, start + 1410000);
        buffer.Drain(start + 1500000, Read);
        Assert.True(output[8].Voice);
        Assert.Equal(20, buffer.GapMs);
        Assert.Contains("plc_ms=20 ", buffer.Diagnostics);
        buffer.Drain(start + 1700000, Read);
        Assert.Equal(11, output.Count); // A late packet has started the gradual increase.
        Assert.Equal(100, buffer.TargetMs);
        buffer.Drain(start + 1710000, Read);
        Assert.Equal(20, buffer.GapMs); // No packet after the last padding.
        buffer.Drain(start + 6_000_000, Read);
        Assert.Equal(12, output.Count);
    }

    [Theory]
    [InlineData(1, 960000u)]
    [InlineData(1, 0u)]
    [InlineData(2, 1920u)]
    public void RecoversTimestampOrSourceChangesAfterTwoCoherentPackets(uint source, uint timestamp)
    {
        using var buffer = new PhoneMicBuffer();
        var packet = Packet();
        var times = new List<long>();
        void Read(long time, ReadOnlySpan<float> _) => times.Add(time);
        const long start = 10_000_000;
        for (uint i = 0; i < 10; i++)
        {
            buffer.Insert(1, 480000 + i * 960, packet, start + i * 200000);
            buffer.Drain(start + i * 200000, Read);
        }
        int before = times.Count;
        for (uint i = 0; i < 8; i++)
        {
            var now = start + (10 + i) * 200000;
            buffer.Insert(source, timestamp + i * 960, packet, now);
            if (i == 0) Assert.Equal(0, buffer.Resets);
            buffer.Drain(now, Read);
        }
        Assert.Equal(1, buffer.Resets);
        Assert.True(times.Count >= before + 8);
        Assert.True(times.Zip(times.Skip(1)).All(t => t.First < t.Second));
    }

    [Fact]
    public void ConcealmentIsBoundedAndQueueCountsUndecodedAndPartlyDecodedPackets()
    {
        using var buffer = new PhoneMicBuffer();
        var packet = Packet();
        const long start = 10_000_000;
        buffer.Insert(1, 0, packet, start);
        buffer.Insert(1, 960, packet, start + 200000);
        buffer.Insert(1, 960, packet, start + 300000);
        var output = new List<bool>();
        void Read(long time, ReadOnlySpan<float> frame) => output.Add(frame.ContainsAnyExcept(0f));
        buffer.Drain(start + 600000, Read);
        Assert.Contains("queued_ms=30 peak_queue_ms=40", buffer.Diagnostics);
        buffer.Drain(start + 1300000, Read);
        buffer.Drain(start + 1900000, Read);
        Assert.Contains("plc_ms=60 ", buffer.Diagnostics);
        Assert.Equal(14, output.Count);
        Assert.All(output.Skip(10), silent => Assert.False(silent));
        Assert.Equal(0, buffer.GapMs); // No later packet yet.
        buffer.Insert(1, 6720, packet, start + 2000000);
        buffer.Drain(start + 2000000, Read);
        Assert.Equal(100, buffer.GapMs);
    }

    [Fact]
    public void StalledWorkerAndSilentTransportRejoinWithoutReplayingStaleAudio()
    {
        using var buffer = new PhoneMicBuffer();
        var packet = Packet();
        var times = new List<long>();
        void Read(long time, ReadOnlySpan<float> _) => times.Add(time);
        const long start = 10_000_000;
        for (uint i = 0; i < 35; i++)
        {
            long now = start + i * 200000;
            buffer.Insert(1, i * 960, packet, now);
            if (i < 5 || i >= 30) buffer.Drain(now, Read);
        }
        Assert.Equal(1, buffer.Resets);
        Assert.InRange(times[^1], start + 5000000, start + 6200000);
        int before = times.Count;
        buffer.Drain(start + 15000000, Read);
        Assert.Equal(before, times.Count);
        for (uint i = 75; i < 82; i++)
        {
            long now = start + i * 200000;
            buffer.Insert(1, i * 960, packet, now);
            buffer.Drain(now, Read);
        }
        Assert.Equal(2, buffer.Resets);
        Assert.True(times[before] >= start + 14800000);
    }

    [Fact]
    public void LateBurstsBuildHeadroomThenReleaseItWithoutMovingEchoTime()
    {
        using var buffer = new PhoneMicBuffer();
        var packet = Packet();
        const long start = 10_000_000;
        var times = new List<long>();
        void Read(long time, ReadOnlySpan<float> _) => times.Add(time);
        // One packet per second delayed by 85 ms, all others punctual. A fixed
        // 80 ms deadline (60 ms from arrival) would miss all eight.
        var arrivals = Enumerable.Range(0, 1500).Select(i => (Index: i,
            At: 20 * i + (i < 400 && i % 50 == 20 ? 85 : 0))).OrderBy(p => p.At).ToArray();
        int next = 0;
        for (int ms = 0; ms < 30000; ms += 5)
        {
            long now = start + ms * 10000L;
            if (next < arrivals.Length && arrivals[next].At == ms)
                buffer.Insert(1, (uint)arrivals[next++].Index * 960, packet, now);
            buffer.Drain(now, Read);
            if (ms == 7500) Assert.InRange(buffer.TargetMs, 120, 160);
        }
        Assert.Equal(40, buffer.GapMs);
        Assert.Equal(80, buffer.TargetMs);
        Assert.Equal(0, buffer.Resets);
        Assert.InRange(times.Count, 2985, 2995);
        for (int i = 0; i < times.Count; i++) Assert.Equal(start - 200000 + i * 100000L, times[i]);
    }

    [Fact]
    public void TracksClockSkewWithoutFollowingPacketJitter()
    {
        using var buffer = new PhoneMicBuffer();
        var packet = Packet();
        const long start = 10_000_000;
        long last = 0;
        int n = 0;
        void Read(long time, ReadOnlySpan<float> block)
        {
            if (n++ != 0) Assert.InRange(time - last, 95_000, 105_000);
            last = time;
        }
        for (uint i = 0; i < 500; i++)
        {
            long now = start + i * 200_040L;
            buffer.Insert(1, i * 960, packet, now + i % 4 * 30_000);
            buffer.Drain(now, Read);
        }
        Assert.InRange(n, 990, 1000);
        Assert.InRange(last - (start - 200000 + (n - 1) * 100000L), 15000, 22000);
    }

    [Fact]
    public void CaptureTimeIgnoresALateFirstPacketAndAChangedNetworkDelay()
    {
        using var buffer = new PhoneMicBuffer();
        var packet = Packet();
        const long start = 10_000_000, late = 250_000;
        var times = new List<long>();
        void Read(long time, ReadOnlySpan<float> _) => times.Add(time);
        for (uint i = 0; i < 500; i++)
        {
            long now = start + i * 200_000L + (i == 0 || i >= 200 ? late : 0);
            buffer.Insert(1, i * 960, packet, now);
            buffer.Drain(now, Read);
        }
        // The other packets were on time, 20 ms after their first sample.
        Assert.InRange(times[0], start - 200_000, start - 199_000);
        for (var i = 1; i < times.Count; i++) Assert.InRange(times[i] - times[i - 1], 100_000, 100_000 + PhoneMicBuffer.MaxDrift);
    }
}

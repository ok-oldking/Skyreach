using Concentus;
using Concentus.Enums;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

public sealed class PhoneMicBufferTests
{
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
            Assert.Equal(i < 6, output[i].Voice);
        }
        buffer.Insert(5, 1920, packet, start + 1410000);
        buffer.Drain(start + 1500000, Read);
        Assert.True(output[8].Voice);
        Assert.Equal(20, buffer.GapMs);
        buffer.Drain(start + 1700000, Read);
        Assert.Equal(20, buffer.GapMs); // No packet after the last padding.
        buffer.Drain(start + 6_000_000, Read);
        Assert.Equal(12, output.Count);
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

using System.Buffers.Binary;
using Concentus;
using Concentus.Enums;
using Concentus.Oggfile;

namespace Skyreach.Core.Voice;

internal static class VoiceMessage
{
    private const int Rate = 16_000;

    /// <summary>Trim quiet edges only. Keep 150 ms on each side for soft consonants.</summary>
    internal static byte[]? Encode(float[] samples)
    {
        const int frame = Rate / 50;
        const int padding = Rate * 150 / 1000;
        int first = -1, last = 0;
        for (var i = 0; i < samples.Length; i += frame)
        {
            var end = Math.Min(i + frame, samples.Length);
            double energy = 0;
            for (var j = i; j < end; j++) energy += samples[j] * samples[j];
            if (energy < 0.001 * 0.001 * (end - i)) continue;
            if (first < 0) first = i;
            last = end;
        }
        if (first < 0) return null;
        var start = Math.Max(0, first - padding);
        var length = Math.Min(samples.Length, last + padding) - start;
        using var encoder = OpusCodecFactory.CreateEncoder(Rate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        encoder.Bitrate = 24_000;
        using var output = new MemoryStream();
        var writer = new OpusOggWriteStream(encoder, output, inputSampleRate: Rate, leaveOpen: true);
        writer.WriteSamples(samples, start, length);
        writer.Finish();
        return output.ToArray();
    }

    /// <summary>
    /// The encoder ends a recording with a page that has no sound. Gemini rejects such a file, so mark the page before it as the last
    /// one instead. Anything else stays as it is.
    /// </summary>
    internal static byte[] WithoutEmptyEnd(byte[] ogg)
    {
        int before = -1, last = -1, size = 0;
        for (var at = 0; at < ogg.Length; at += size)
        {
            if (at + 27 > ogg.Length || !ogg.AsSpan(at).StartsWith("OggS"u8) || at + 27 + ogg[at + 26] > ogg.Length) return ogg;
            size = 27 + ogg[at + 26];
            foreach (var part in ogg.AsSpan(at + 27, ogg[at + 26])) size += part;
            (before, last) = (last, at);
        }
        // The first two pages are only headers.
        if (before <= 0 || last + size != ogg.Length || size > 27 + ogg[last + 26] || (ogg[last + 5] & 4) == 0) return ogg;
        var fixedUp = ogg[..last];
        fixedUp[before + 5] |= 4;
        fixedUp.AsSpan(before + 22, 4).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(fixedUp.AsSpan(before + 22), Checksum(fixedUp.AsSpan(before)));
        return fixedUp;
    }

    private static uint Checksum(ReadOnlySpan<byte> page)
    {
        uint sum = 0;
        foreach (var value in page)
        {
            sum ^= (uint)value << 24;
            for (var bit = 0; bit < 8; bit++) sum = (sum & 0x80000000) != 0 ? sum << 1 ^ 0x04c11db7 : sum << 1;
        }
        return sum;
    }
}

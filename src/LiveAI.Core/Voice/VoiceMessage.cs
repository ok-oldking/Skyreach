using Concentus;
using Concentus.Enums;
using Concentus.Oggfile;

namespace LiveAI.Core.Voice;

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
}

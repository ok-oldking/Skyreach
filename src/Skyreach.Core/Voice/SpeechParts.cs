using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Voice;

/// <summary>
/// Recognizes long speech in parts. The X-ASR model fails on more than about 40 seconds of audio at once.
/// The parts never overlap and together hold every sample, so no word is dropped or heard twice.
/// </summary>
internal static class SpeechParts
{
    private const int Rate = 16_000;
    /// <summary>The longest part, well below the limit of the model.</summary>
    internal const int Longest = 30 * Rate;
    // The recognizer gets too little context from a very short rest.
    private const int Shortest = 3 * Rate;
    // Below this, another try with smaller parts cannot help.
    private const int WorthSplitting = 10 * Rate;
    // Long enough to be a pause between words instead of the closure of a consonant.
    private const int Window = Rate * 300 / 1000;
    private const int Step = Rate * 50 / 1000;

    public static string Transcribe(float[] samples, Func<float[], string> decode)
    {
        var text = "";
        foreach (var part in Split(samples)) text = Join(text, Decode(part, decode));
        return text;
    }

    internal static IEnumerable<float[]> Split(float[] samples)
    {
        var start = 0;
        while (samples.Length - start > Longest)
        {
            var cut = QuietestPlace(samples, start + Longest / 2, Math.Min(start + Longest, samples.Length - Shortest));
            yield return samples[start..cut];
            start = cut;
        }
        yield return start == 0 ? samples : samples[start..];
    }

    private static string Decode(float[] part, Func<float[], string> decode)
    {
        try { return decode(part).Trim(); }
        catch (Exception error) when (part.Length > WorthSplitting && error is not (FileNotFoundException or ObjectDisposedException))
        {
            Log.Warning($"Speech recognition failed on {part.Length / (double)Rate:F1} s ({error.GetType().Name}). Trying smaller parts.");
            var cut = QuietestPlace(part, part.Length / 3, part.Length * 2 / 3);
            return Join(Decode(part[..cut], decode), Decode(part[cut..], decode));
        }
    }

    /// <summary>The middle of the quietest moment, the last one if several are equal. Speech without a pause is cut where it is softest.</summary>
    private static int QuietestPlace(float[] samples, int from, int to)
    {
        var best = double.MaxValue;
        var place = to;
        for (var at = from; at + Window <= to; at += Step)
        {
            var energy = 0.0;
            for (var i = at; i < at + Window; i++) energy += samples[i] * samples[i];
            if (energy > best) continue;
            best = energy;
            place = at + Window / 2;
        }
        return place;
    }

    // Chinese and Japanese have no spaces between words.
    private static string Join(string before, string after) =>
        before.Length == 0 || after.Length == 0 || before[^1] >= 0x2E80 || after[0] >= 0x2E80 ? before + after : before + " " + after;
}

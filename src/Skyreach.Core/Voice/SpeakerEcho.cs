namespace Skyreach.Core.Voice;

/// <summary>
/// Keeps the last seconds that the speakers played, on the clock of the microphone, to tell their sound in the
/// microphone from a person. Windows can report echo cancellation that removes nothing.
/// </summary>
public sealed class SpeakerEcho
{
    private const int Rate = 16_000;
    private const int Hop = 256;
    /// <summary>The longest part that is compared.</summary>
    internal const int Longest = 10 * Rate;
    // The two streams have buffers of their own, and wireless speakers play late.
    private const int Early = Rate / 10, Late = Rate / 2;
    private const int Jitter = Rate * 3 / 20;
    /// <summary>Quieter sound does not reach a microphone from the speakers.</summary>
    private const float Audible = 0.002f;
    /// <summary>Speaker sound in the microphone is well above this, and a person over other sound well below.</summary>
    internal const double Same = 0.7;
    /// <summary>In dB below the loudest moment.</summary>
    private const double Range = 30;
    // Less than this can look alike by chance.
    private const int FewestFrames = Rate * 3 / 10 / Hop;

    private static readonly double[] Bands = [250, 400, 630, 1000, 1600, 2500, 4000, 6000];

    // The capture may be a while ahead of the detector.
    private readonly float[] _played = new float[Longest + 40 * Rate];
    private readonly Lock _gate = new();
    private long _heard;
    private long _end;
    private long _audible = -1;

    /// <summary>The microphone delivered this many samples.</summary>
    public void Heard(int samples) { lock (_gate) _heard += samples; }

    /// <summary>The speakers played this. Nothing arrives while they are silent, so the microphone gives the time.</summary>
    public void Played(ReadOnlySpan<float> samples)
    {
        lock (_gate)
        {
            var start = _end;
            if (Math.Abs(start + samples.Length - _heard) > Jitter) start = Math.Max(0, _heard - samples.Length);
            for (var i = Math.Max(_end, start - _played.Length); i < start; i++) _played[i % _played.Length] = 0;
            for (var i = 0; i < samples.Length; i++) _played[(start + i) % _played.Length] = samples[i];
            _end = start + samples.Length;
            if (samples.ContainsAnyExceptInRange(-Audible, Audible)) _audible = _end;
        }
    }

    /// <summary>Whether the speakers played something that can be heard after this sample of the microphone.</summary>
    public bool PlayedSince(long sample) { lock (_gate) return _audible > sample; }

    private float[] PlayedAt(long from, int count)
    {
        var result = new float[count];
        lock (_gate)
            for (var i = 0; i < count; i++)
                if (from + i is var at && at >= 0 && at < _end && at >= _end - _played.Length) result[i] = _played[at % _played.Length];
        return result;
    }

    /// <summary>Whether the sound of the microphone up to this sample is what the speakers played.</summary>
    public bool Explains(ReadOnlySpan<float> microphone, long end) => Match(microphone, end) != null;

    // Similarity only uses audible frames. A good match says nothing about a person
    // speaking before or after those frames. Return their extent on the microphone clock.
    internal (int Start, int End)? Match(ReadOnlySpan<float> microphone, long end)
    {
        var skip = Math.Max(0, microphone.Length - Longest);
        microphone = microphone[skip..];
        var played = PlayedAt(end - microphone.Length - Late, microphone.Length + Late + Early);
        var (score, start, until) = Similarity(microphone, played);
        return score >= Same ? (skip + start, skip + until) : null;
    }

    /// <summary>
    /// How alike the loudness of both rises and falls over time in each band, at the delay that fits best: 1 is the same
    /// sound, near 0 is another one. The played part starts <see cref="Late"/> earlier and ends <see cref="Early"/> later.
    /// </summary>
    private static (double Score, int Start, int End) Similarity(ReadOnlySpan<float> microphone, ReadOnlySpan<float> played)
    {
        var frames = microphone.Length / Hop;
        var loud = new bool[played.Length / Hop];
        for (var i = 0; i < loud.Length; i++)
            foreach (var sample in played.Slice(i * Hop, Hop)) loud[i] |= Math.Abs(sample) > Audible;
        if (!loud.Contains(true)) return default;
        var heard = Loudness(microphone);
        var source = Loudness(played);
        (double Score, int Start, int End) best = default;
        for (var shift = 0; shift + frames <= loud.Length; shift++)
        {
            var count = 0;
            for (var i = 0; i < frames; i++) if (loud[shift + i]) count++;
            // A sound during a small part of the speech does not explain the rest.
            if (count < FewestFrames || count < frames / 3) continue;
            var sum = 0.0;
            for (var band = 0; band < Bands.Length; band++)
            {
                double x = 0, y = 0, xx = 0, yy = 0, xy = 0;
                for (var i = 0; i < frames; i++)
                {
                    if (!loud[shift + i]) continue;
                    var (a, b) = (heard[band][i], source[band][shift + i]);
                    x += a; y += b; xx += a * a; yy += b * b; xy += a * b;
                }
                var spread = (xx - x * x / count) * (yy - y * y / count);
                if (spread > 1e-6) sum += (xy - x * y / count) / Math.Sqrt(spread);
            }
            var score = sum / Bands.Length;
            if (score > best.Score)
            {
                var window = loud.AsSpan(shift, frames);
                best = (score, window.IndexOf(true) * Hop, (window.LastIndexOf(true) + 1) * Hop);
            }
        }
        return best;
    }

    /// <summary>The level of each band over time in dB, from simple band-pass filters.</summary>
    private static double[][] Loudness(ReadOnlySpan<float> samples)
    {
        var result = new double[Bands.Length][];
        for (var band = 0; band < Bands.Length; band++)
        {
            var angle = 2 * Math.PI * Bands[band] / Rate;
            var alpha = Math.Sin(angle) / 4;
            double gain = alpha / (1 + alpha), a1 = -2 * Math.Cos(angle) / (1 + alpha), a2 = (1 - alpha) / (1 + alpha);
            double x1 = 0, x2 = 0, y1 = 0, y2 = 0;
            var levels = result[band] = new double[samples.Length / Hop];
            for (var frame = 0; frame < levels.Length; frame++)
            {
                var power = 0.0;
                foreach (var x in samples.Slice(frame * Hop, Hop))
                {
                    var y = gain * (x - x2) - a1 * y1 - a2 * y2;
                    (x2, x1, y2, y1) = (x1, x, y1, y);
                    power += y * y;
                }
                levels[frame] = 10 * Math.Log10(power / Hop + 1e-8);
            }
            // Silence, also from noise suppression, must not outweigh everything else.
            var lowest = levels.DefaultIfEmpty().Max() - Range;
            for (var frame = 0; frame < levels.Length; frame++) levels[frame] = Math.Max(levels[frame], lowest);
        }
        return result;
    }
}

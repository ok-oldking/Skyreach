namespace Skyreach.Platform.Windows;

/// <summary>
/// AEC3 treats a reference near its noise floor as silence. A player at a low volume with the speakers turned up gives
/// exactly that: a loud echo, and a reference that the filter never learns from. Bring a quiet reference into range.
/// </summary>
internal sealed class ReferenceGain
{
    private const float Silent = 1e-4f, Low = 0.1f, Target = 0.5f, Full = 0.9f, Most = 100;
    private const int First = 20, Later = 1000; // frames of 10 ms with sound
    private float _peak, _gain = 1;
    private int _frames;
    private bool _settled;

    /// <summary>
    /// Amplify the frame and return the gain. Each change looks like another echo path to the filter, so it is rare: soon
    /// after the first sound, then only after ten seconds of quieter sound, and at once before the reference would clip.
    /// </summary>
    public float Apply(Span<float> frame)
    {
        float peak = 0;
        foreach (var sample in frame) peak = Math.Max(peak, Math.Abs(sample));
        if (peak >= Silent)
        {
            _peak = Math.Max(_peak, peak);
            if (_gain > 1 && peak * _gain > Full) Aim(peak);
            else if (++_frames >= (_settled ? Later : First))
            {
                if (_peak * _gain < Low) Aim(_peak);
                (_peak, _frames, _settled) = (0, 0, true);
            }
        }
        if (_gain != 1) foreach (ref var sample in frame) sample *= _gain;
        return _gain;
    }

    private void Aim(float peak) => _gain = Math.Clamp(Target / peak, 1, Most);

    /// <summary>The gain for a reference that is known as a whole.</summary>
    public static float For(float peak) => peak is >= Silent and < Low ? Math.Min(Target / peak, Most) : 1;
}

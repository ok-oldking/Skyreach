namespace Skyreach.Platform.Windows;

/// <summary>
/// Tells whether the microphone hears more than the speakers, early in an utterance. The echo filter lets some sound through while
/// it learns a room and when a phone changes its level, and that can look like speech. But the speakers reach the microphone
/// about equally loud all the time. Someone who talks is above that in several bands at once. Only levels are kept.
/// </summary>
internal sealed class NearSpeech
{
    private static readonly double[] Frequencies = [250, 400, 630, 1000, 1600, 2500, 4000, 6000];
    private const double Silent = -75;
    // In dB for each frame of 10 ms. The sound of a room fades more slowly than this only in very large ones.
    private const double Fade = 0.7;
    // The usual level is one that echo rarely exceeds. It follows a changed volume within seconds, but not a sentence.
    private const double Up = 0.1, Down = Up / 10, Learning = 3;
    private const int LearnFrames = 50, KnownFrames = 10;
    private const double Louder = 4;
    private const int LouderBands = 2, FewestBands = 4;
    // Long enough to include the start of the words that the detector has just found.
    private const int Recent = 15, NearFrames = 3;

    private enum Heard { Unknown, Speakers, More }
    private sealed class Band(double frequency, int rate)
    {
        public readonly BandLevel Microphone = new(frequency, rate), Reference = new(frequency, LocalVoiceProcessor.Rate);
        public double Played = double.NegativeInfinity, Usual;
        public int Frames;
    }

    private readonly Lock _gate = new();
    private readonly Band[] _bands;
    private readonly Heard[] _recent = new Heard[Recent];
    private int _next;

    public NearSpeech(int microphoneRate) =>
        _bands = [.. Frequencies.Where(frequency => frequency < microphoneRate * 0.45).Select(frequency => new Band(frequency, microphoneRate))];

    /// <summary>
    /// The last moments were only the sound of the speakers. False when somebody talks, and when it is not known: while nothing
    /// plays, without a reference, and in the first moments of the first sound.
    /// </summary>
    public bool SpeakersOnly
    {
        get
        {
            lock (_gate)
                return _recent.Count(heard => heard == Heard.More) < NearFrames && _recent.Count(heard => heard == Heard.Speakers) > Recent / 2;
        }
    }

    /// <summary>Add 10 ms from before the echo filter, with the reference that the filter gets.</summary>
    public void Add(ReadOnlySpan<float> microphone, ReadOnlySpan<float> reference)
    {
        int known = 0, louder = 0;
        foreach (var band in _bands)
        {
            var heard = band.Microphone.Add(microphone);
            // The echo arrives later and fades slowly.
            band.Played = Math.Max(band.Reference.Add(reference), band.Played - Fade);
            if (band.Played < Silent) continue;
            var level = heard - band.Played;
            if (band.Frames == 0) band.Usual = level;
            else if (band.Frames >= KnownFrames)
            {
                known++;
                if (level >= band.Usual + Louder) louder++;
            }
            var up = band.Frames < LearnFrames ? Learning : Up;
            band.Usual = level > band.Usual ? Math.Min(level, band.Usual + up) : band.Usual - Down;
            band.Frames = Math.Min(band.Frames + 1, LearnFrames);
        }
        lock (_gate)
        {
            _recent[_next] = known < FewestBands ? Heard.Unknown : louder >= LouderBands ? Heard.More : Heard.Speakers;
            _next = (_next + 1) % Recent;
        }
    }

    /// <summary>A band-pass filter and the level behind it, in dB.</summary>
    private sealed class BandLevel
    {
        private readonly double _gain, _a1, _a2;
        private double _x1, _x2, _y1, _y2;

        public BandLevel(double frequency, int rate)
        {
            var angle = 2 * Math.PI * frequency / rate;
            var alpha = Math.Sin(angle) / 4;
            (_gain, _a1, _a2) = (alpha / (1 + alpha), -2 * Math.Cos(angle) / (1 + alpha), (1 - alpha) / (1 + alpha));
        }

        public double Add(ReadOnlySpan<float> samples)
        {
            var power = 0.0;
            foreach (var x in samples)
            {
                var y = _gain * (x - _x2) - _a1 * _y1 - _a2 * _y2;
                (_x2, _x1, _y2, _y1) = (_x1, x, _y1, y);
                power += y * y;
            }
            return 10 * Math.Log10(power / samples.Length + 1e-12);
        }
    }
}

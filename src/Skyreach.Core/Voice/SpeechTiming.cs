namespace Skyreach.Core.Voice;

/// <summary>A word, or a single Chinese character, with the seconds at which it is heard.</summary>
public sealed record SpokenWord(string Text, double Start, double End);

/// <summary>
/// Tells which characters of a sentence were heard at a point of its audio. Voices report no times. With an aligner, the times are
/// measured in the audio. Without one they are an estimate: a pause in the audio is matched with a comma or the like in the
/// text, and between those, every character gets its share of the time in which somebody speaks.
/// </summary>
internal sealed class SentenceTiming
{
    private const double FrameSeconds = 0.02;
    /// <summary>In frames. A shorter gap belongs to a consonant.</summary>
    private const int ShortestPause = 8;
    /// <summary>What counts as silence, as a part of the loudest moment. This and the next one fit measured Chinese speech best.</summary>
    private const double Quiet = 0.07;
    /// <summary>How far a pause may be from where a comma is expected, as a part of the way there.</summary>
    private const double Tolerance = 0.35;
    /// <summary>How many Chinese characters somebody says in a second of speech.</summary>
    private const double UsualPace = 5.5;

    /// <summary>The pace of a voice, from what was heard of it so far. A few words alone tell little, so the usual pace counts like 12 characters.</summary>
    public sealed class Voice
    {
        private double _said = 12, _spoken = 12 / UsualPace;
        public double Pace => _said / _spoken;
        internal void Heard(double said, double spoken) => (_said, _spoken) = (_said + said, _spoken + spoken);
    }

    private readonly string _text;
    /// <summary>What is said before each character, in Chinese characters. The last entry is the whole sentence.</summary>
    private readonly double[] _before;
    private readonly List<double> _levels = [];
    private double _sum;
    private int _summed;
    private long _samples;
    private readonly int _rate;
    /// <summary>The seconds of speech up to each frame.</summary>
    private double[] _spoken = [0];
    private readonly Voice _voice;
    private double _pace;
    private double[]? _starts;
    /// <summary>What was said when a pause began, and the seconds of speech up to there.</summary>
    private List<(double Said, double Spoken)> _anchors = [(0, 0)];
    private readonly double[] _marks;

    /// <param name="start">Where the sentence starts in the audio of the whole reply, in seconds.</param>
    /// <param name="from">Where it starts in the text of the reply.</param>
    public SentenceTiming(string text, int from, double start, int rate, Voice voice)
    {
        (_text, From, Start, _rate, _voice, _pace) = (text, from, start, rate, voice, voice.Pace);
        _before = new double[text.Length + 1];
        for (var i = 0; i < text.Length; i++) _before[i + 1] = _before[i] + Weight(text[i]);
        _marks = Enumerable.Range(0, text.Length).Where(i => IsMark(i) && _before[i] > 0 && _before[i] < _before[^1]).Select(i => _before[i]).Distinct().ToArray();

        // Not the point in 3.5 or in a file name.
        bool IsMark(int i) => "，。；：！？、…".Contains(text[i]) || ",.;:!?".Contains(text[i]) && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1]);
    }

    public int From { get; }
    public double Start { get; }
    public double Seconds => _samples / (double)_rate;
    // Full 20 ms frames below -50 dBFS. Diagnostic only, never trim a quiet ending.
    public int QuietTailMs
    {
        get
        {
            const double threshold = 0.00316228;
            if (_summed > 0 && Math.Sqrt(_sum / _summed) >= threshold) return 0;
            var frames = _levels.Count - 1 - _levels.FindLastIndex(level => level >= threshold);
            return (int)(frames * FrameSeconds * 1000);
        }
    }
    public bool IsComplete { get; private set; }
    /// <summary>The times come from the audio.</summary>
    public bool IsMeasured => _starts != null;

    /// <summary>A Latin letter takes about a third of the time of a Chinese character. A digit is read as a word.</summary>
    internal static double Weight(char c) => c >= 0x2E80 && char.IsLetterOrDigit(c) || char.IsAsciiDigit(c) ? 1 : char.IsLetter(c) || c == ' ' ? 0.32 : 0;

    public void Add(ReadOnlySpan<float> samples)
    {
        var frame = Math.Max(1, (int)(_rate * FrameSeconds));
        foreach (var sample in samples)
        {
            _sum += sample * sample;
            if (++_summed < frame) continue;
            _levels.Add(Math.Sqrt(_sum / _summed));
            (_sum, _summed) = (0, 0);
        }
        _samples += samples.Length;
        MeasureSpeech();
    }

    /// <summary>All of the audio is there, so the estimate no longer has to guess the pace.</summary>
    public void Complete()
    {
        IsComplete = true;
        if (_before[^1] == 0 || _spoken[^1] == 0) return;
        _pace = _before[^1] / _spoken[^1];
        _voice.Heard(_before[^1], _spoken[^1]);
        MeasureSpeech();
        if (_spoken[^1] > _anchors[^1].Spoken) _anchors.Add((_before[^1], _spoken[^1]));
    }

    private void MeasureSpeech()
    {
        var loudest = _levels.Count > 0 ? _levels.Max() : 0;
        var least = Math.Max(0.001, loudest * Quiet);
        var spoken = new double[_levels.Count + 1];
        var pauses = new List<double>();
        for (var i = 0; i < _levels.Count;)
        {
            var end = i;
            var quiet = _levels[i] < least;
            while (end < _levels.Count && _levels[end] < least == quiet) end++;
            // What comes after the last frame is not known yet.
            var pause = quiet && (end - i >= ShortestPause || i == 0 || end == _levels.Count);
            if (pause && i > 0 && end < _levels.Count) pauses.Add(spoken[i]);
            for (; i < end; i++) spoken[i + 1] = spoken[i] + (pause ? 0 : FrameSeconds);
        }
        _spoken = spoken;
        _anchors = [(0, 0)];
        var next = 0;
        foreach (var pause in pauses)
        {
            var (said, at) = _anchors[^1];
            var best = -1;
            var closest = double.MaxValue;
            for (var i = next; i < _marks.Length; i++)
            {
                var way = _marks[i] - said;
                var off = Math.Abs((pause - at) * _pace - way);
                if (off <= Math.Max(1.2, Tolerance * way) && off < closest) (best, closest) = (i, off);
            }
            if (best < 0) continue;
            _anchors.Add((_marks[best], pause));
            next = best + 1;
        }
    }

    /// <summary>What was said after so many seconds of speech, in Chinese characters.</summary>
    private double Said(double spoken)
    {
        var next = _anchors.FindIndex(a => a.Spoken >= spoken && a.Spoken > 0);
        if (next < 1) return _anchors[^1].Said + (spoken - _anchors[^1].Spoken) * _pace;
        var (from, to) = (_anchors[next - 1], _anchors[next]);
        return from.Said + (to.Said - from.Said) * (spoken - from.Spoken) / (to.Spoken - from.Spoken);
    }

    /// <summary>How many characters have begun at this point, counted from the start of the sentence.</summary>
    public int CharactersAt(double seconds)
    {
        if (seconds <= 0 || _text.Length == 0) return 0;
        if (IsComplete && seconds >= Seconds - 0.001) return _text.Length;
        int count;
        if (_starts is { } starts)
        {
            count = 0;
            while (count < starts.Length && starts[count] <= seconds) count++;
        }
        else
        {
            var said = IsComplete && _spoken[^1] == 0 ? _before[^1] * seconds / Seconds
                : Said(_spoken[Math.Min(_spoken.Length - 1, (int)(seconds / FrameSeconds))]);
            count = 0;
            if (said > 0) while (count < _text.Length && _before[count] < said) count++;
        }
        // Its length is unknown while it is still being synthesized. An estimate must not claim its end.
        return IsComplete ? count : Math.Min(count, _text.Length - 1);
    }

    /// <summary>Take the measured times. False when they do not fit the sentence; then the estimate stays.</summary>
    public bool Use(IReadOnlyList<SpokenWord> words)
    {
        if (Match(_text, _before, words, Seconds) is not { } starts) return false;
        _starts = starts;
        return true;
    }

    /// <summary>The second at which each character starts, or null.</summary>
    /// <param name="words">What was aligned. It can differ from the sentence, such as in symbols that are read as words.</param>
    private static double[]? Match(string text, double[] before, IReadOnlyList<SpokenWord> words, double seconds)
    {
        const int FarthestGap = 24;
        var starts = new double[text.Length];
        Array.Fill(starts, -1);
        var (position, matched, last) = (0, 0, 0.0);
        foreach (var word in words)
        {
            if (!(word.Start >= last - 0.05 && word.End >= word.Start && word.End <= seconds + 0.5)) return null;
            last = Math.Max(last, word.Start);
            var letters = word.Text.Where(char.IsLetterOrDigit).ToArray();
            if (letters.Length == 0) continue;
            var at = Find(text, letters, position, Math.Min(text.Length, position + FarthestGap));
            if (at < 0) continue;
            var length = Enumerable.Range(0, letters.Length).Sum(i => Math.Max(0.01, Weight(letters[i])));
            var said = 0.0;
            for (var i = 0; i < letters.Length; at++)
            {
                if (!char.IsLetterOrDigit(text[at])) continue;
                starts[at] = Math.Max(last, word.Start + (word.End - word.Start) * said / length);
                said += Math.Max(0.01, Weight(letters[i++]));
                matched++;
            }
            position = at;
        }
        if (matched == 0 || matched < 0.6 * text.Count(char.IsLetterOrDigit)) return null;
        // What was not aligned lies between its neighbors. Punctuation comes with the character before it.
        for (var i = 0; i < text.Length; i++)
        {
            if (starts[i] >= 0) continue;
            var next = i;
            while (next < text.Length && starts[next] < 0) next++;
            var from = i > 0 ? starts[i - 1] : 0;
            var to = next < text.Length ? starts[next] : words[^1].End;
            var all = before[next] - before[Math.Max(0, i - 1)];
            for (var j = i; j < next; j++) starts[j] = all > 0 && before[next] - before[i] > 0 ? from + Math.Max(0, to - from) * (before[j] - before[Math.Max(0, i - 1)]) / all : from;
            i = next - 1;
        }
        return starts;
    }

    private static int Find(string text, char[] letters, int from, int to)
    {
        for (var start = from; start < to; start++)
        {
            if (!char.IsLetterOrDigit(text[start])) continue;
            var (at, i) = (start, 0);
            for (; at < text.Length && i < letters.Length; at++)
            {
                if (!char.IsLetterOrDigit(text[at])) continue;
                if (char.ToLowerInvariant(text[at]) != char.ToLowerInvariant(letters[i])) break;
                i++;
            }
            if (i == letters.Length) return start;
        }
        return -1;
    }
}

namespace Skyreach.Platform.Windows;

// Last 200 ms at the APM, read only on a Free Mic trigger. The energy ratio
// includes noise suppression and near-end speech. It is not a measured ERLE.
internal sealed class EchoMetrics
{
    private readonly record struct Block(double Input, double Output, double Reference, float Gain, int Covered, bool Fallback,
        bool Signal, int? Delay, int Offset, long? Gap);
    private readonly Lock _gate = new();
    private readonly Block[] _recent = new Block[20];
    private int _next, _count;

    public void Add(ReadOnlySpan<float> input, ReadOnlySpan<float> output, ReadOnlySpan<float> reference, float gain, int coverage,
        bool submitted, bool signal, int? delay, int offset, long? gap)
    {
        double before = 0, after = 0, played = 0;
        foreach (var sample in reference) played += sample * sample;
        for (int i = 0; i < input.Length; i++)
        {
            before += input[i] * input[i];
            after += output[i] * output[i];
        }
        lock (_gate)
        {
            _recent[_next] = new(before / input.Length, after / input.Length, played / reference.Length / gain / gain, gain, coverage, submitted && coverage < LocalVoiceProcessor.Frame,
                signal, delay, offset, gap);
            _next = (_next + 1) % _recent.Length;
            _count = Math.Min(_count + 1, _recent.Length);
        }
    }

    public string Describe()
    {
        lock (_gate)
        {
            if (_count == 0) return "aec=pending";
            var last = _recent[(_next + _recent.Length - 1) % _recent.Length];
            double before = 0, after = 0, played = 0;
            int coverage = 0, fallback = 0, signal = 0;
            long? gap = null;
            foreach (var b in _recent)
            {
                before += b.Input;
                after += b.Output;
                played += b.Reference;
                coverage += b.Covered;
                if (b.Fallback) fallback++;
                if (b.Signal) signal++;
                if (b.Gap != null && (gap == null || b.Gap > gap)) gap = b.Gap;
            }
            var reduction = signal > 0 && before > 0
                ? (10 * Math.Log10(before / Math.Max(1e-12, after))).ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                : "unknown";
            return $"ref_pct={100 * coverage / (_count * LocalVoiceProcessor.Frame)} fallback_ms={fallback * 10} " +
                $"signal_ms={signal * 10} max_ref_gap_ms={gap?.ToString() ?? "unknown"} " +
                $"delay_ms={last.Delay?.ToString() ?? "unknown"} lookback_ms={last.Offset} apm_reduction_db={reduction} " +
                // Levels only. A quiet reference with a loud microphone is what the filter cannot learn by itself.
                $"mic_db={Db(before)} ref_db={Db(played)} ref_gain_db={20 * Math.Log10(last.Gain):F0}";
            string Db(double sum) => (10 * Math.Log10(sum / _count + 1e-12)).ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}

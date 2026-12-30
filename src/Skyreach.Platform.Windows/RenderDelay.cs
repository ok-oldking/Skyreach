namespace Skyreach.Platform.Windows;

// Estimate the bulk propagation delay of a render stream with an adaptive
// FIR. This only changes the reference clock. The capture samples are untouched.
internal sealed class RenderDelay
{
    private const int Block = 40, Length = 20 * Block;
    private readonly float[] _path = new float[Length], _render = new float[Length + Block];
    private float _lastRender, _lastMic;
    private int _candidate, _consistent, _active, _estimate;
    public int? DelayMs { get; private set; }

    public int Update(ReadOnlySpan<float> reference, ReadOnlySpan<float> mic)
    {
        // Establish one bulk offset per endpoint. Let WebRTC follow small
        // changes thereafter, without moving the clock during double-talk.
        if (DelayMs is { } known) return known;
        if (reference.ContainsAnyExcept(0f)) _active = Length / Block + 1;
        if (_active == 0)
        {
            _lastMic = mic[^1];
            return _estimate;
        }
        _active--;
        // First differences at 4 kHz whiten the speech spectrum. The 200 ms
        // impulse response includes the phone transport and codec delays.
        Array.Copy(_render, 0, _render, Block, Length);
        for (int i = 0; i < Block; i++)
        {
            float value = Mean(reference, i);
            _render[Block - 1 - i] = value - _lastRender;
            _lastRender = value;
        }
        // Normalized LMS with a regularizer for quiet render intervals.
        float norm = 0.01f;
        for (int i = Block; i < _render.Length; i++) norm += _render[i] * _render[i];
        for (int i = 0; i < Block; i++)
        {
            var x = _render.AsSpan(Block - 1 - i, Length);
            var old = _render[Block - 1 - i + Length];
            norm += x[0] * x[0] - old * old;
            float value = Mean(mic, i);
            float error = value - _lastMic;
            _lastMic = value;
            for (int j = 0; j < Length; j++) error -= x[j] * _path[j];
            float gain = 0.7f * error / norm;
            for (int j = 0; j < Length; j++) _path[j] += x[j] * gain;
        }
        float energy = 0;
        int peak = 0;
        for (int j = 0; j < Length; j++)
        {
            energy += _path[j] * _path[j];
            if (Math.Abs(_path[j]) > Math.Abs(_path[peak])) peak = j;
        }
        // Require a resolved path above the adaptation noise floor, stable
        // to within 1 ms. No identifiable path leaves the original timing.
        if (_path[peak] * _path[peak] > 0.06f * (energy + 0.01f))
        {
            _consistent = Math.Abs(peak - _candidate) <= 4 ? _consistent + 1 : 1;
            _candidate = peak;
            // A voiced vowel can temporarily put the maximum a pitch
            // period away. Track the peak until the filter has settled.
            if (_consistent >= 3) _estimate = peak / 4;
            if (_consistent >= 10) DelayMs = _estimate;
        }
        else _consistent = 0;
        return _estimate;
    }

    private static float Mean(ReadOnlySpan<float> input, int i)
    {
        int start = i * input.Length / Block, end = (i + 1) * input.Length / Block;
        float sum = 0;
        for (int j = start; j < end; j++) sum += input[j];
        return sum / (end - start);
    }
}

namespace Skyreach.Platform.Windows;

/// <summary>
/// The last seconds of the microphone and the reference as the echo filter got them. While it still learns a room, it lets
/// some echo through. The same seconds can then go through a filter that knows the room. They never leave the memory.
/// </summary>
internal sealed class EchoReplay
{
    private const int Capacity = 1500; // frames of 10 ms
    private const int Margin = 30;
    private readonly Lock _gate = new();
    private readonly (float[] Mic, float[] Reference)[] _frames = new (float[], float[])[Capacity];
    private long _count, _played;

    public void Add(ReadOnlySpan<float> mic, ReadOnlySpan<float> reference)
    {
        lock (_gate)
        {
            _count++;
            if (reference.ContainsAnyExcept(0f)) _played = _count;
            ref var frame = ref _frames[_count % Capacity];
            if (frame.Mic == null) frame = (new float[mic.Length], new float[reference.Length]);
            mic.CopyTo(frame.Mic);
            reference.CopyTo(frame.Reference);
        }
    }

    /// <summary>
    /// Everything kept, or null when the PC was silent in these last seconds or they are not all here. A caller asks for up to
    /// <see cref="Margin"/> more than it has heard, and right after the start that much is missing.
    /// </summary>
    public (float[] Mic, float[] Reference)[]? Last(double seconds)
    {
        lock (_gate)
        {
            var wanted = (long)Math.Ceiling(seconds * 100);
            if (_played == 0 || _played <= _count - wanted || wanted > Math.Min(_count + Margin, Capacity)) return null;
            return [.. Enumerable.Range(0, Capacity).Select(i => _frames[(_count + 1 + i) % Capacity]).Where(frame => frame.Mic != null)
                .Select(frame => ((float[])frame.Mic.Clone(), (float[])frame.Reference.Clone()))];
        }
    }
}

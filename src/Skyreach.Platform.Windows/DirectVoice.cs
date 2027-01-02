using NAudio.CoreAudioApi;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using static Skyreach.Platform.Windows.LocalAudioDevices;

namespace Skyreach.Platform.Windows;

/// <summary>One WebRTC pass per capture. Never run this on a loopback or our own cable.</summary>
internal sealed class DirectVoice : IDisposable
{
    private readonly int _rate, _frame;
    private readonly bool _hybrid;
    private readonly WindowsAudioOutput? _playback;
    private readonly Action<float[]> _deliver;
    private readonly Func<SpeakerTimeline, bool>? _readReference;
    private LocalVoiceProcessor? _processor;
    private AudioClient? _loopback;
    private Reader? _reader;
    private string? _endpoint, _selection;
    private int _speakerRate;
    private long _nextCheck;
    private bool _missing;
    private volatile bool _aligned;
    private float[] _pending;
    private int _count;
    private long _time;
    public bool CancelsEcho => _aligned;
    internal bool ReferenceStarted { get; private set; }
    public string Diagnostics => _processor?.Diagnostics ?? "aec=unavailable";
    public Func<SpeakerCheck>? Recheck(double seconds) => _processor?.Recheck(seconds);
    public bool SpeakersOnly => _processor?.SpeakersOnly == true;
    public long? ReferenceGapMs => _processor?.ReferenceGapMs;
    internal bool Processing => _processor != null;

    internal DirectVoice(int rate, bool systemEcho, bool systemNoise, Action<float[]> deliver,
        Func<SpeakerTimeline, bool>? readReference = null, WindowsAudioOutput? playback = null, bool hybrid = false)
    {
        _rate = rate;
        _hybrid = hybrid;
        _frame = rate / 100;
        _deliver = deliver;
        _readReference = readReference;
        _playback = playback;
        _pending = new float[8 * _frame];
        try
        {
            if (rate < 8000 || rate > 192000)
                throw new NotSupportedException($"Unsupported 10 ms frame rate {rate}");
            // APM requires integral frames. At e.g. 22050 Hz a 220-sample frame
            // lasts 9.977 ms. Keep its actual QPC duration and every input sample.
            _processor = new(_frame * 100);
            Log.Info($"Microphone {rate} Hz WebRTC AEC waiting for reference, NS=high HPF=on, reported native AEC={systemEcho} NS={systemNoise}");
        }
        catch (Exception ex) { Failed(ex); }
    }

    private void Failed(Exception error)
    {
        Log.Warning($"WebRTC microphone processing unavailable. Continuing capture: {error.Message}");
        Dispose();
    }

    // Drain on the capture thread. Keep two frames so that the loopback packet
    // 10 ms ahead of the mic has actually arrived when the APM needs it.
    public void Add(float[] samples, long end)
    {
        if (_processor == null) { _deliver(samples); return; }
        var start = end - (samples.Length + _count) * TimeSpan.TicksPerSecond / _rate;
        if (_time == 0 || Math.Abs(start - _time) > 200_000) _time = start;
        else _time += (start - _time) / 32; // follow hardware clock skew, not callback jitter
        if (_pending.Length < samples.Length + _count) Array.Resize(ref _pending, samples.Length + _count);
        samples.CopyTo(_pending, _count);
        _count += samples.Length;
        var available = Reference(end);
        int complete = _count / _frame;
        int frames = complete - (available ? 2 : 0);
        if (_hybrid && available && frames > 0 && _processor != null && _playback != null)
        {
            // While PC playback is queued, let a late loopback burst catch up before
            // mixing samples from two different clocks. Keep capture bounded if it stalls.
            const int maxPendingFrames = 6; // 60 ms total, including the normal 20 ms
            const long ticksPerFrame = 10 * TimeSpan.TicksPerMillisecond;
            long last = _processor.Speakers.LatestEnd;
            long endTime = _time + frames * ticksPerFrame;
            // An early RTP burst can put endTime beyond the submitted queue while
            // the first delay measurement still overlaps it. Wait for that loopback
            // too, or a resume can lock onto the pre-DAC clock instead.
            long firstReference = _time - LocalVoiceProcessor.PhoneLookbackMs * TimeSpan.TicksPerMillisecond;
            if (last < endTime && _playback.HasRender(_endpoint ?? _selection, firstReference))
            {
                int covered = (int)(Math.Max(0, last - _time) / ticksPerFrame);
                frames = Math.Max(covered, complete - maxPendingFrames);
            }
        }
        Emit(frames, available);
    }

    public void Finish(bool drainReference = true)
    {
        if (_count == 0) return;
        var available = drainReference && _processor != null && Reference(PhoneMicBuffer.Now);
        Emit((_count + _frame - 1) / _frame, available);
    }

    private void Emit(int frames, bool available)
    {
        if (frames <= 0) return;
        var length = Math.Min(frames * _frame, _count);
        var output = new float[length];
        for (int offset = 0; offset < length; offset += _frame)
        {
            int size = Math.Min(_frame, length - offset);
            var input = _pending.AsSpan(offset, size);
            var target = output.AsSpan(offset, size);
            if (_processor != null)
            {
                try
                {
                    if (size != _frame)
                    {
                        var padded = new float[_frame];
                        input.CopyTo(padded);
                        input = padded;
                    }
                    _processor.Process(_time, input, _playback, _endpoint ?? _selection, _hybrid)[..size].CopyTo(target);
                    _aligned = available && _processor.HasReference;
                    if (_aligned && !ReferenceStarted)
                    {
                        Log.Info("Microphone WebRTC AEC received non-silent reference; cancels_echo=True");
                        ReferenceStarted = true;
                    }
                }
                catch (Exception ex) { Failed(ex); }
            }
            if (_processor == null) input[..size].CopyTo(target);
            _time += _frame * TimeSpan.TicksPerSecond / _rate;
        }
        _count -= length;
        Array.Copy(_pending, length, _pending, 0, _count);
        _deliver(output);
    }

    private bool Reference(long now)
    {
        try
        {
            // Explicit selections take effect immediately. Also follow changes to
            // the default device and fallback from a disconnected named endpoint.
            if (_selection != _playback?.SelectedDevice)
            {
                if (_selection != null) CloseReference();
                _selection = _playback?.SelectedDevice;
                _nextCheck = 0;
            }
            if (_processor == null) return false;
            if (_readReference != null) return _readReference(_processor.Speakers);
            if (now >= _nextCheck)
            {
                _nextCheck = now + TimeSpan.TicksPerSecond / 2;
                using var devices = new MMDeviceEnumerator();
                using var device = Speakers(devices, _playback);
                if (device.ID != _endpoint)
                {
                    if (_endpoint != null) CloseReference();
                    if (_processor == null) return false;
                    _loopback = Open(device, loopback: true, nativeRate: true);
                    var format = _loopback.MixFormat;
                    _speakerRate = format.SampleRate;
                    _reader = new Reader(_loopback, format.Channels);
                    _loopback.Start();
                    _endpoint = device.ID;
                    Log.Info($"Microphone AEC reference opened: {device.FriendlyName} {_speakerRate} Hz");
                    _missing = false;
                }
            }
            _reader?.Drain(OnSpeakers);
            return _reader != null;
        }
        catch (Exception error)
        {
            if (!_missing || _loopback != null) CloseReference();
            if (!_missing) Log.Warning($"Microphone AEC unavailable, keeping NS and HPF: {error.Message}");
            _missing = true;
            return false;
        }
    }

    private void OnSpeakers(long time, ReadOnlySpan<float> samples) =>
        _processor!.Speakers.Add(time, samples, _speakerRate);

    private void CloseReference(bool reset = true)
    {
        _aligned = ReferenceStarted = false;
        _reader = null;
        _endpoint = null;
        _loopback?.Dispose();
        _loopback = null;
        // A new endpoint has a different acoustic path. Drop stale reverse audio
        // and filter history, keeping every pending microphone sample.
        if (reset && _processor != null)
        {
            _processor.Dispose();
            _processor = null;
            try { _processor = new(_frame * 100); }
            catch (Exception ex) { Failed(ex); }
        }
    }

    public void Dispose()
    {
        CloseReference(reset: false);
        _processor?.Dispose();
        _processor = null;
    }
}

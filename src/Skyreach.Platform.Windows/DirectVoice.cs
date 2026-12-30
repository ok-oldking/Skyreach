using NAudio.CoreAudioApi;
using Skyreach.Core.Diagnostics;
using static Skyreach.Platform.Windows.LocalAudioDevices;

namespace Skyreach.Platform.Windows;

/// <summary>Missing effects on a physical input. Never run this on a loopback or our own cable.</summary>
internal sealed class DirectVoice : IDisposable
{
    private readonly int _rate, _frame;
    private readonly bool _systemEcho, _systemNoise;
    private readonly WindowsAudioOutput? _playback;
    private readonly Action<float[]> _deliver;
    private readonly Func<SpeakerTimeline, bool>? _testReference;
    private LocalVoiceProcessor? _processor;
    private AudioClient? _loopback;
    private Reader? _reader;
    private string? _endpoint;
    private int _speakerRate;
    private long _nextCheck;
    private bool _missing, _reported;
    private volatile bool _aligned;
    private float[] _pending;
    private int _count;
    private long _time;
    public bool CancelsEcho => _systemEcho || _aligned;
    internal bool Processing => _processor != null;

    internal DirectVoice(int rate, bool systemEcho, bool systemNoise, Action<float[]> deliver,
        Func<SpeakerTimeline, bool>? testReference = null, WindowsAudioOutput? playback = null)
    {
        _rate = rate;
        _frame = rate / 100;
        _deliver = deliver;
        _systemEcho = systemEcho;
        _systemNoise = systemNoise;
        _testReference = testReference;
        _playback = playback;
        _pending = new float[8 * _frame];
        try
        {
            if (rate < 8000 || rate > 192000)
                throw new NotSupportedException($"Unsupported 10 ms frame rate {rate}");
            // APM requires integral frames. At e.g. 22050 Hz a 220-sample frame
            // lasts 9.977 ms. Keep its actual QPC duration and every input sample.
            _processor = new(_frame * 100, !systemEcho, !systemNoise);
            Log.Info($"Microphone {rate} Hz AEC={(systemEcho ? "system" : "waiting for speaker reference")} NS={(systemNoise ? "system" : "WebRTC high")} HPF=WebRTC");
        }
        catch (Exception ex) { Failed(ex); }
    }

    private void Failed(Exception error)
    {
        Log.Warning($"Microphone processing failed AEC={_systemEcho} NS={_systemNoise} HPF=False. Continuing capture: {error.Message}");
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
        var available = !_systemEcho && Reference(end);
        Emit(_count / _frame - (available ? 2 : 0), available);
    }

    public void Finish()
    {
        if (_count == 0) return;
        var available = !_systemEcho && _processor != null && Reference(PhoneMicBuffer.Now);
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
                    _processor.Process(_time, input)[..size].CopyTo(target);
                    _aligned = available && _processor.HasReference;
                    if (_aligned && !_reported)
                    {
                        Log.Info("Microphone WebRTC AEC active with aligned speaker audio; cancels_echo=True");
                        _reported = true;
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
            if (_testReference != null) return _testReference(_processor!.Speakers);
            if (now >= _nextCheck)
            {
                _nextCheck = now + TimeSpan.TicksPerSecond;
                using var devices = new MMDeviceEnumerator();
                using var device = Speakers(devices, _playback);
                if (device.ID != _endpoint)
                {
                    CloseReference();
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
            CloseReference();
            if (!_missing) Log.Warning($"Microphone AEC unavailable, keeping NS and HPF: {error.Message}");
            _missing = true;
            return false;
        }
    }

    private void OnSpeakers(long time, ReadOnlySpan<float> samples)
    {
        var timeline = _processor!.Speakers;
        if (_speakerRate == LocalVoiceProcessor.Rate) timeline.Add(time, samples);
        else
        {
            var converted = WindowsMicrophone.Resample(samples.ToArray(), _speakerRate, LocalVoiceProcessor.Rate);
            timeline.Add(time, converted);
        }
    }

    private void CloseReference()
    {
        _aligned = _reported = false;
        _reader = null;
        _endpoint = null;
        _loopback?.Dispose();
        _loopback = null;
    }

    public void Dispose()
    {
        CloseReference();
        _processor?.Dispose();
        _processor = null;
    }
}

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Dsp;
using NAudio.Wave;

namespace Skyreach.Platform.Windows;

/// <summary>
/// Records over WASAPI shared mode in the device's own format and converts to 16 kHz mono at
/// the end. (Virtual cables driven at 48 kHz can deliver silence to a stream opened at 16 kHz.)
/// Prefer unprocessed device audio so WebRTC receives the signal before optional system effects.
/// </summary>
public sealed class WindowsMicrophone : IMicrophone
{
    public WindowsMicrophone() { }
    internal WindowsMicrophone(WindowsAudioOutput audio) => VirtualMic.Playback = audio;

    public VirtualMicrophone VirtualMic { get; } = new();
    IVirtualMicrophone? IMicrophone.VirtualMic => VirtualMic;

    public IReadOnlyList<string> InputDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
            .Select(device => device.FriendlyName).Where(name => name.Length > 0).Distinct().ToList();
    }

    public IMicrophoneRecording Start(string deviceName)
    {
        return new Recording(Find(deviceName), VirtualMic);
    }

    public IMicrophoneStream Listen(string deviceName, Action<float[]> samples, Action<bool> lost) => new Stream(Find(deviceName), samples, lost, processing: VirtualMic);

    public IMicrophoneStream Listen(MicrophoneDevice device, Action<float[]> samples, Action<bool> lost) =>
        new Stream(Find(device) ?? throw new IOException("The microphone was disconnected"), samples, lost, processing: VirtualMic);

    /// <summary>What an output device plays, in the same format. It delivers nothing while the device is silent.</summary>
    internal static IMicrophoneStream ListenToSpeakers(MMDevice speakers, Action<float[]> samples, Action<bool> lost) => new Stream(speakers, samples, lost, speakers: true);

    public bool IsConnected(MicrophoneDevice device)
    {
        // Also while the audio service restarts.
        try { return Find(device) != null; }
        catch (COMException) { return false; }
    }

    public VoiceClarityInfo VoiceClarity(string deviceName)
    {
        MicrophoneDevice? found = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = deviceName.Length > 0
                ? enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).FirstOrDefault(d => d.FriendlyName == deviceName)
                : enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            if (device == null) return VoiceClarityInfo.Unknown;
            found = new(device.ID, device.FriendlyName);
            return new(VoiceClarityPack.Read(device.ID), found);
        }
        // Also while no microphone is connected or the audio service restarts.
        catch (Exception) { return new(VoiceClarityStatus.Unknown, found); }
    }

    /// <summary>This device or null, never another one.</summary>
    private static MMDevice? Find(MicrophoneDevice device)
    {
        using var enumerator = new MMDeviceEnumerator();
        var active = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();
        return active.FirstOrDefault(d => d.ID == device.Id) ?? active.FirstOrDefault(d => d.FriendlyName == device.Name);
    }

    public MicrophoneDevice? DefaultInput
    {
        get
        {
            try
            {
                using var device = Find("");
                return new(device.ID, device.FriendlyName);
            }
            catch (COMException) { return null; }
        }
    }

    private static MMDevice Find(string deviceName)
    {
        using var enumerator = new MMDeviceEnumerator();
        if (deviceName.Length == 0) return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        return enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
            .FirstOrDefault(d => d.FriendlyName == deviceName) ?? throw new MicrophoneDisconnectedException();
    }

    internal static float[] Resample(float[] source, int from, int to) => Recording.Resample(source, from, to);

    internal static (bool Echo, bool Noise) Effects(AudioClient source, string id)
    {
        (bool Echo, bool Noise) effects = default;
        try { effects = Capture.Effects(source); }
        catch (Exception ex) { Log.Warning($"Microphone effects unknown: {ex.Message}"); }
        try
        {
            if (VoiceClarityPack.Read(id) == VoiceClarityStatus.On) return (true, true);
        }
        catch (Exception ex) { Log.Warning($"Voice Clarity status unavailable: {ex.Message}"); }
        return effects;
    }

    /// <summary>A shared-mode capture that averages the channels of the device into one.</summary>
    private sealed class Capture : IDisposable
    {
        private readonly WasapiCapture _capture;
        private readonly Action<float[]> _samples;
        private readonly int _channels;
        private readonly Func<byte[], int, float> _sample;
        private readonly int _bytesPerSample;
        private readonly ManualResetEventSlim _stopped = new(false);
        private volatile bool _stopping;
        private readonly object _gate = new();
        private readonly DirectVoice? _direct;
        private readonly VirtualMicrophone? _cable;
        public bool CancelsEcho => _direct?.CancelsEcho ?? (_cable?.CancelsEcho(DeviceId) == true);
        public string Route => _direct == null && _cable?.Processes(DeviceId) == true ? "virtual" : "pc";
        public string? EchoDiagnostics => _direct != null ? _direct.Diagnostics : _cable?.EchoDiagnostics(DeviceId);

        public bool SpeakersOnly => _direct?.SpeakersOnly ?? (_cable?.SpeakersOnly(DeviceId) == true);
        public long? ReferenceGapMs => _direct != null ? _direct.ReferenceGapMs : _cable?.ReferenceGapMs(DeviceId);

        public Func<SpeakerCheck>? Recheck(double seconds)
        {
            if (_cable != null) return _cable.Recheck(DeviceId, seconds);
            lock (_gate) return _direct?.Recheck(seconds);
        }

        /// <param name="lost">The device stopped by itself: true when it was disconnected.</param>
        public Capture(MMDevice device, Action<float[]> samples, Action<bool>? lost = null, bool speakers = false, VirtualMicrophone? processing = null)
        {
            _samples = samples;
            DeviceName = device.FriendlyName;
            DeviceId = device.ID;
            _capture = speakers ? new WasapiLoopbackCapture(device) : new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: 50);
            // The producer can be another Skyreach process. Never filter the
            // virtual input twice or claim AEC for an unknown external writer.
            if (!speakers && processing != null && (processing.Processes(DeviceId) ||
                LocalAudioDevices.Matches(device.DeviceFriendlyName, DeviceName, LocalAudioDevices.Cable, "CABLE Output")))
                _cable = processing;
            if (!speakers && _cable == null) PreferRawInput(_capture);
            var format = _capture.WaveFormat;
            _channels = Math.Max(1, format.Channels);
            Rate = format.SampleRate;
            _bytesPerSample = format.BitsPerSample / 8;
            var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
                          || (format is WaveFormatExtensible extensible
                              && extensible.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
            _sample = (isFloat, format.BitsPerSample) switch
            {
                (true, 32) => (buffer, offset) => BitConverter.ToSingle(buffer, offset),
                (false, 16) => (buffer, offset) => BitConverter.ToInt16(buffer, offset) / 32768f,
                (false, 24) => (buffer, offset) => ((buffer[offset] << 8 | buffer[offset + 1] << 16 | buffer[offset + 2] << 24) >> 8) / 8388608f,
                (false, 32) => (buffer, offset) => BitConverter.ToInt32(buffer, offset) / 2147483648f,
                _ => throw new NotSupportedException($"Unsupported microphone format: {format}"),
            };
            _capture.DataAvailable += OnData;
            _capture.RecordingStopped += (_, e) =>
            {
                _stopped.Set();
                if (_stopping || lost == null) return;
                var gone = IsDisconnection(e.Exception, DeviceId);
                Log.Warning($"The {(speakers ? "speaker monitor" : "microphone")} stopped by itself disconnected={gone} error=0x{e.Exception?.HResult ?? 0:X8}");
                lost(gone);
            };
            lock (_gate)
            {
                _capture.StartRecording();
                if (!speakers && _cable == null)
                {
                    var (echo, noise) = WindowsMicrophone.Effects(Client(_capture), DeviceId);
                    _direct = new DirectVoice(Rate, echo, noise, samples, playback: processing?.Playback);
                }
            }
        }

        /// <summary>Windows takes the device from its streams when it is unplugged or its settings change. Other errors are not about that.</summary>
        private static bool IsDisconnection(Exception? error, string id)
        {
            const int deviceInvalidated = unchecked((int)0x88890004);
            if (error?.HResult == deviceInvalidated) return true;
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                return enumerator.GetDevice(id).State != DeviceState.Active;
            }
            catch (COMException) { return false; }
        }

        /// <summary>
        /// Bypass optional APOs for this stream only. Unsupported endpoints keep their default mode.
        /// </summary>
        private static unsafe void PreferRawInput(WasapiCapture capture)
        {
            const int setClientProperties = 16; // IUnknown has 3 methods, IAudioClient 12 and IsOffloadCapable comes first.
            var properties = new AudioClientProperties
            {
                cbSize = (uint)sizeof(AudioClientProperties),
                eCategory = AudioStreamCategory.Other,
                Options = AudioClientStreamOptions.Raw
            };
            nint client = 0, client2 = 0;
            try
            {
                // NAudio's IAudioClient2 leaves out the inherited methods, so its calls reach the wrong ones.
                client = Marshal.GetIUnknownForObject(ClientInterface(Client(capture)));
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(client, in AudioClient2Id, out client2));
                var set = (delegate* unmanaged<nint, AudioClientProperties*, int>)(*(nint**)client2)[setClientProperties];
                Marshal.ThrowExceptionForHR(set(client2, &properties));
            }
            catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException)
            {
                Log.Info($"Using default microphone mode, raw input unavailable: {error.Message}");
            }
            finally
            {
                if (client2 != 0) Marshal.Release(client2);
                if (client != 0) Marshal.Release(client);
            }
        }

        private static readonly Guid AudioClient2Id = new("726778CD-F60A-4EDA-82DE-E47610CD78AA");

        // NAudio does not expose the client of a capture.
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "audioClient")]
        private static extern ref AudioClient Client(WasapiCapture capture);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "audioClientInterface")]
        private static extern ref IAudioClient ClientInterface(AudioClient client);

        public string DeviceName { get; }
        public string DeviceId { get; }
        public int Rate { get; }

        /// <summary>Windows says that it removes the sound of the default speakers from this running capture. Needs Windows 11.</summary>
        internal static unsafe (bool Echo, bool Noise) Effects(AudioClient source)
        {
            const int getService = 14, getAudioEffects = 5;
            nint client = 0, manager = 0, effects = 0;
            try
            {
                client = Marshal.GetIUnknownForObject(ClientInterface(source));
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(client, in AudioClientId, out var audio));
                Guid service = AudioEffectsManagerId;
                var result = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)audio)[getService])(audio, &service, &manager);
                Marshal.Release(audio);
                if (result < 0 || manager == 0) return default;
                uint count = 0;
                if (((delegate* unmanaged<nint, nint*, uint*, int>)(*(nint**)manager)[getAudioEffects])(manager, &effects, &count) < 0) return default;
                bool echo = false, noise = false;
                foreach (var effect in new ReadOnlySpan<AudioEffect>((void*)effects, (int)count))
                {
                    if (effect.State != 1) continue;
                    echo |= effect.Id == EchoCancellationId;
                    noise |= effect.Id == NoiseSuppressionId;
                }
                return (echo, noise);
            }
            catch (Exception error) when (error is COMException or InvalidCastException)
            {
                Log.Warning($"Could not read the microphone effects: {error.Message}");
                return default;
            }
            finally
            {
                if (effects != 0) Marshal.FreeCoTaskMem(effects);
                if (manager != 0) Marshal.Release(manager);
                if (client != 0) Marshal.Release(client);
            }
        }

        private readonly record struct AudioEffect(Guid Id, int CanSetState, int State);
        private static readonly Guid AudioClientId = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        private static readonly Guid AudioEffectsManagerId = new("4460B3AE-4B44-4527-8676-7548A8ACD260");
        private static readonly Guid EchoCancellationId = new("6F64ADBE-8211-11E2-8C70-2C27D7F001FA");
        private static readonly Guid NoiseSuppressionId = new("6F64ADBF-8211-11E2-8C70-2C27D7F001FA");

        private void OnData(object? sender, WaveInEventArgs e)
        {
            var frame = _bytesPerSample * _channels;
            var mono = new float[e.BytesRecorded / frame];
            for (var i = 0; i < mono.Length; i++)
            {
                float sum = 0;
                for (var channel = 0; channel < _channels; channel++) sum += _sample(e.Buffer, i * frame + channel * _bytesPerSample);
                mono[i] = sum / _channels;
            }
            if (mono.Length == 0) return;
            lock (_gate)
            {
                if (_direct != null) _direct.Add(mono, PhoneMicBuffer.Now);
                else _samples(mono);
            }
        }

        /// <summary>Stop and wait for the last samples.</summary>
        public void Stop()
        {
            _stopping = true;
            if (_capture.CaptureState != CaptureState.Stopped)
            {
                _capture.StopRecording();
                _stopped.Wait(TimeSpan.FromSeconds(2));
            }
            lock (_gate) _direct?.Finish();
        }

        public void Dispose()
        {
            _stopping = true;
            _capture.DataAvailable -= OnData;
            _capture.Dispose();
            lock (_gate) _direct?.Dispose();
            _stopped.Dispose();
        }
    }

    private sealed class Stream : IMicrophoneStream
    {
        private const int Rate = 16_000;
        private readonly Capture _capture;
        private readonly WdlResampler _resampler = new();
        private readonly Action<float[]> _samples;

        public Stream(MMDevice device, Action<float[]> samples, Action<bool> lost, bool speakers = false, VirtualMicrophone? processing = null)
        {
            _samples = samples;
            _resampler.SetMode(true, 2, false);
            _resampler.SetFilterParms();
            _resampler.SetFeedMode(true);
            // The capture thread waits here until the rate is known.
            lock (_resampler)
            {
                _capture = new Capture(device, OnSamples, lost, speakers, processing);
                _resampler.SetRates(_capture.Rate, Rate);
            }
        }

        public MicrophoneDevice Device => new(_capture.DeviceId, _capture.DeviceName);
        public bool CancelsEcho => _capture.CancelsEcho;
        public string? Route => _capture.Route;
        public string? EchoDiagnostics => _capture.EchoDiagnostics;
        public bool SpeakersOnly => _capture.SpeakersOnly;
        public long? ReferenceGapMs => _capture.ReferenceGapMs;
        public Func<SpeakerCheck>? Recheck(double seconds) => _capture.Recheck(seconds);

        private void OnSamples(float[] source)
        {
            float[] result;
            lock (_resampler)
            {
                _resampler.ResamplePrepare(source.Length, 1, out var buffer, out var offset);
                source.CopyTo(buffer, offset);
                result = new float[source.Length * Rate / _capture.Rate + 16];
                Array.Resize(ref result, _resampler.ResampleOut(result, 0, source.Length, result.Length, 1));
            }
            if (result.Length > 0) _samples(result);
        }

        public void Dispose()
        {
            _capture.Stop();
            _capture.Dispose();
        }
    }

    private sealed class Recording : IMicrophoneRecording
    {
        private readonly Capture _capture;
        private readonly List<float> _mono = new(16_000 * 30);
        private readonly object _lock = new();
        private float _peak;

        public Recording(MMDevice device, VirtualMicrophone processing) => _capture = new Capture(device, OnSamples, processing: processing);

        public string DeviceName => _capture.DeviceName;
        public float Peak => _peak;
        public double Level => Volatile.Read(ref _level);
        private double _level = double.NaN;

        private void OnSamples(float[] samples)
        {
            Volatile.Write(ref _level, LevelGate.Decibels(samples));
            lock (_lock)
            {
                foreach (var value in samples) _peak = Math.Max(_peak, Math.Abs(value));
                _mono.AddRange(samples);
            }
        }

        public float[] Stop()
        {
            _capture.Stop();
            float[] source;
            lock (_lock) source = _mono.ToArray();
            return Resample(source, _capture.Rate, 16_000);
        }

        /// <summary>Linear interpolation, as the Python app did; plenty for speech recognition.</summary>
        internal static float[] Resample(float[] source, int from, int to)
        {
            if (from == to || source.Length == 0) return source;
            var length = Math.Max(1, (int)Math.Round(source.Length * (double)to / from));
            var result = new float[length];
            var step = (source.Length - 1) / (double)Math.Max(1, length - 1);
            for (var i = 0; i < length; i++)
            {
                var position = i * step;
                var index = (int)position;
                var next = Math.Min(index + 1, source.Length - 1);
                var fraction = (float)(position - index);
                result[i] = source[index] + (source[next] - source[index]) * fraction;
            }
            return result;
        }

        public void Dispose() => _capture.Dispose();
    }
}

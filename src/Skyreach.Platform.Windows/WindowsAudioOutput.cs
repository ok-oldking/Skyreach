using System.Diagnostics;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace Skyreach.Platform.Windows;

/// <summary>Plays mono float audio through the selected WASAPI device as it arrives.</summary>
public sealed class WindowsAudioOutput : IAudioOutput
{
    public IAudioStream Open(int sampleRate) => _remote is { } remote ? remote.Open(sampleRate) : new Stream(sampleRate, this);

    private volatile IAudioOutput? _remote;
    public IAudioOutput? Remote
    {
        get => _remote;
        set
        {
            if (_remote == value) return;
            if (_remote is { } before) before.Paused = false;
            if (value != null) value.Paused = _paused;
            _remote = value;
        }
    }

    private volatile string _device = "";
    public string SelectedDevice { get => _device; set => _device = value; }

    public IReadOnlyDictionary<string, string> Devices()
    {
        var names = new Dictionary<string, string>();
        using var devices = new MMDeviceEnumerator();
        foreach (var endpoint in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            using (endpoint) names[endpoint.ID] = endpoint.FriendlyName;
        return names;
    }

    internal MMDevice Resolve()
    {
        using var devices = new MMDeviceEnumerator();
        var id = _device;
        if (!string.IsNullOrEmpty(id))
        {
            try
            {
                var endpoint = devices.GetDevice(id);
                if (endpoint.State == DeviceState.Active) return endpoint;
                endpoint.Dispose();
            }
            catch (System.Runtime.InteropServices.COMException) { }
        }
        return devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
    }

    private volatile bool _paused;
    public bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;
            if (_remote is { } remote) remote.Paused = value;
        }
    }

    // WASAPI can start returning loopback packets after capture already needed
    // them. Retain the last half second submitted to this endpoint, after pause
    // and gain, so the first render frame is available before the device plays it.
    private readonly Lock _renderGate = new();
    private SpeakerTimeline? _render;
    private string? _renderEndpoint;

    private void Render(string endpoint, long time, ReadOnlySpan<float> samples, int rate)
    {
        lock (_renderGate)
        {
            if (_render == null || _renderEndpoint != endpoint)
            {
                _renderEndpoint = endpoint;
                _render = new SpeakerTimeline();
            }
            _render.Add(time, samples, rate);
        }
    }

    internal bool HasRender(string? endpoint, long time)
    {
        lock (_renderGate) return _renderEndpoint == endpoint && _render?.LatestEnd >= time;
    }

    internal bool ReadRender(string? endpoint, long time, Span<float> samples)
    {
        lock (_renderGate)
        {
            if (_render == null || _renderEndpoint != endpoint) return false;
            return _render.Read(time, samples) > 0;
        }
    }

    public IDisposable? Monitor(Action<float[]> played) => new PlayedMonitor(this, played);

    /// <summary>What this PC plays, or what the remote device plays while it does. The two are never mixed into one stream.</summary>
    private sealed class PlayedMonitor : IDisposable
    {
        private static readonly TimeSpan RemoteLasts = TimeSpan.FromMilliseconds(500);
        private readonly WindowsAudioOutput _owner;
        private readonly Action<float[]> _played;
        private readonly Lock _gate = new();
        private readonly SpeakerMonitor _speakers;
        private readonly Timer _timer;
        private IAudioOutput? _followed;
        private IDisposable? _remote;
        private long _heard;
        private bool _disposed;

        public PlayedMonitor(WindowsAudioOutput owner, Action<float[]> played)
        {
            (_owner, _played) = (owner, played);
            _timer = new Timer(_ => Follow());
            Follow();
            _speakers = new SpeakerMonitor(owner, samples =>
            {
                var heard = Volatile.Read(ref _heard);
                if (heard == 0 || Stopwatch.GetElapsedTime(heard) > RemoteLasts) _played(samples);
            });
        }

        // The output can move while free mic listens.
        private void Follow()
        {
            lock (_gate)
            {
                if (_disposed) return;
                if (_owner._remote is var remote && remote != _followed)
                {
                    _remote?.Dispose();
                    _followed = remote;
                    _remote = remote?.Monitor(samples =>
                    {
                        Volatile.Write(ref _heard, Stopwatch.GetTimestamp());
                        _played(samples);
                    });
                }
                _timer.Change(200, Timeout.Infinite);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _timer.Dispose();
                _remote?.Dispose();
            }
            _speakers.Dispose();
        }
    }

    /// <summary>Follows the selected output. It opens again when that changes or stops.</summary>
    private sealed class SpeakerMonitor : IDisposable
    {
        private readonly Action<float[]> _played;
        private readonly Lock _gate = new();
        private readonly Timer _timer;
        private IMicrophoneStream? _stream;
        private volatile bool _ready;
        private bool _disposed;
        private string _error = "";

        private readonly WindowsAudioOutput _owner;
        public SpeakerMonitor(WindowsAudioOutput owner, Action<float[]> played)
        {
            _owner = owner;
            _played = played;
            _timer = new Timer(_ => Check());
            Check();
        }

        private void Check()
        {
            lock (_gate)
            {
                if (_disposed) return;
                try
                {
                    var device = _owner.Resolve();
                    if (!_ready || _stream?.Device.Id != device.ID)
                    {
                        _ready = false;
                        _stream?.Dispose();
                        _stream = null;
                        // Set first: the stream can stop before this returns.
                        _ready = true;
                        _stream = WindowsMicrophone.ListenToSpeakers(device, _played, _ => _ready = false);
                        _error = "";
                    }
                }
                catch (Exception error)
                {
                    // Without speakers there is nothing to follow. Say the same thing only once.
                    _ready = false;
                    if (_error != error.Message) Log.Warning($"Could not follow the speakers ({error.GetType().Name}: {error.Message})");
                    _error = error.Message;
                }
                _timer.Change(1000, Timeout.Infinite);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _ready = false;
                _timer.Dispose();
                _stream?.Dispose();
            }
        }
    }

    /// <summary>Plays silence while <see cref="Paused"/>, and leaves the source where it is. Short ramps avoid clicks.</summary>
    internal sealed class Pauser(ISampleProvider source, WindowsAudioOutput output, string endpoint,
        Func<long> clock) : ISampleProvider
    {
        private float _volume = 1;
        private float _last;
        private long _next;
        public WaveFormat WaveFormat => source.WaveFormat;

        private long _pending, _underrun, _between, _paused;
        private int _underruns;
        private bool _started;

        // Under the stream lock. Only a subsequent write proves padding was a gap,
        // rather than startup or the device playing out the end of the stream.
        internal void Written(bool startsSentence)
        {
            if (startsSentence) _between += _pending;
            else if (_pending > 0)
            {
                _underruns++;
                _underrun += _pending;
            }
            _pending = 0;
            _started = true;
        }

        internal string Diagnostics =>
            $"underruns={_underruns} underrun_ms={Ms(_underrun)} between_sentences_ms={Ms(_between)} paused_ms={Ms(_paused)}";
        private long Ms(long samples) => samples * 1000 / WaveFormat.SampleRate;

        public int Read(float[] buffer, int offset, int count)
        {
            var now = clock();
            var read = Fill(buffer, offset, count);
            // Timestamp contiguous device reads in sample time. A callback can
            // pull multiple blocks at once. Re-anchor after an underrun.
            if (_next == 0 || Math.Abs(now - _next) > 40 * TimeSpan.TicksPerMillisecond) _next = now;
            output.Render(endpoint, _next, buffer.AsSpan(offset, read), WaveFormat.SampleRate);
            _next += read * TimeSpan.TicksPerSecond / WaveFormat.SampleRate;
            return read;
        }

        private int Fill(float[] buffer, int offset, int count)
        {
            if (output.Paused)
            {
                _paused += count;
                for (var i = offset; i < offset + count; i++)
                {
                    _last = Math.Abs(_last) < 1e-5f ? 0 : _last * 0.98f;
                    buffer[i] = _last;
                }
                _volume = 0;
                return count;
            }
            var read = source.Read(buffer, offset, count);
            if (read < count)
            {
                if (_started) _pending += count - read;
                buffer.AsSpan(offset + read, count - read).Clear();
            }
            var step = 100f / WaveFormat.SampleRate;
            for (var i = offset; i < offset + count; i++)
            {
                _volume = Math.Min(1, _volume + step);
                buffer[i] *= _volume;
            }
            if (count > 0) _last = buffer[offset + count - 1];
            return count;
        }
    }

    public async Task PlayPreviewAsync(Uri source, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        using var media = MediaSource.CreateFromUri(source);
        using var player = new MediaPlayer();
        player.CommandManager.IsEnabled = false;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.MediaEnded += (_, _) => done.TrySetResult();
        player.MediaFailed += (_, _) => done.TrySetException(new IOException("Voice preview unavailable."));
        player.Source = media;
        player.Play();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30), cancel);
    }

    private sealed class Stream : IAudioStream, ISampleProvider
    {
        private readonly BufferedWaveProvider _buffer;
        private readonly WasapiOut _output;
        private readonly MMDevice _endpoint;
        private readonly Pauser _source;
        private readonly Lock _gate = new();
        /// <summary>What the sound device took and has not played yet: until which second of its own, and how much of the audio that was.</summary>
        private readonly Queue<(double End, double Audio)> _taken = new();
        private (double End, double Audio) _before;
        private long _delivered;
        private long _writtenBytes;
        private double _heard;
        private bool _disposed;

        public Stream(int sampleRate, WindowsAudioOutput owner)
        {
            SampleRate = sampleRate;
            _buffer = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1))
            {
                BufferDuration = TimeSpan.FromMinutes(10),
                DiscardOnBufferOverflow = false,
                ReadFully = false, // Pauser counts and zero-fills short reads before rendering.
            };
            _endpoint = owner.Resolve();
            _output = new WasapiOut(_endpoint, AudioClientShareMode.Shared, useEventSync: true, latency: 30);
            _source = new Pauser(_buffer.ToSampleProvider(), owner, _endpoint.ID, () => PhoneMicBuffer.Now);
            _output.Init(this);
            _output.Play();
        }

        public int SampleRate { get; }

        public double BufferedSeconds => _buffer.BufferedDuration.TotalSeconds;

        private double Taken => _writtenBytes / 4.0 / SampleRate - BufferedSeconds;

        WaveFormat ISampleProvider.WaveFormat => _source.WaveFormat;
        int ISampleProvider.Read(float[] buffer, int offset, int count)
        {
            lock (_gate)
            {
                var read = _source.Read(buffer, offset, count);
                _delivered += read;
                // It also takes silence, during a pause and while the next audio is still to come.
                _taken.Enqueue((_delivered / (double)SampleRate, Taken));
                return read;
            }
        }

        /// <summary>What left the buffer is heard a moment later, after the sound device played what it had before.</summary>
        public double PlayedSeconds
        {
            get
            {
                if (_disposed) return _heard;
                double? position = null;
                try { position = _output.GetPosition() / (double)_output.OutputWaveFormat.AverageBytesPerSecond; }
                catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException or NullReferenceException) { }
                lock (_gate)
                {
                    // A device that cannot tell must not hold the text back.
                    if (position is not { } now || _delivered / (double)SampleRate - now > 1) return _heard = Math.Max(_heard, Taken);
                    while (_taken.TryPeek(out var part) && part.End <= now) _before = _taken.Dequeue();
                    var heard = _taken.TryPeek(out var next) ? _before.Audio + (next.Audio - _before.Audio) * (now - _before.End) / (next.End - _before.End) : _before.Audio;
                    return _heard = Math.Max(_heard, heard);
                }
            }
        }

        public void Write(ReadOnlySpan<float> samples) => Write(samples, startsSentence: false);

        public void Write(ReadOnlySpan<float> samples, bool startsSentence)
        {
            if (_disposed || samples.IsEmpty) return;
            var bytes = new byte[samples.Length * 4];
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples).CopyTo(bytes);
            lock (_gate)
            {
                _buffer.AddSamples(bytes, 0, bytes.Length);
                _source.Written(startsSentence);
                _writtenBytes += bytes.Length;
            }
        }

        public async Task DrainAsync(CancellationToken cancellationToken)
        {
            while (!_disposed && _buffer.BufferedBytes > 0) await Task.Delay(50, cancellationToken);
            // Let the device play out its own latency buffer.
            await Task.Delay(150, cancellationToken);
        }

        public void Abort()
        {
            _buffer.ClearBuffer();
            try { _output.Stop(); } catch (InvalidOperationException) { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _output.Stop(); } catch (InvalidOperationException) { }
            _output.Dispose();
            _endpoint.Dispose();
            Log.Info($"Windows playback {_source.Diagnostics}");
        }
    }
}

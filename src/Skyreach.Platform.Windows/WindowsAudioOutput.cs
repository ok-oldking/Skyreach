using Skyreach.Core.Platform;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace Skyreach.Platform.Windows;

/// <summary>Plays mono float audio through the default WASAPI device as it arrives.</summary>
public sealed class WindowsAudioOutput : IAudioOutput
{
    public IAudioStream Open(int sampleRate) => new Stream(sampleRate, this);

    private volatile bool _paused;
    public bool Paused { get => _paused; set => _paused = value; }

    /// <summary>Quieter sound does not reach a microphone from the speakers.</summary>
    private const float Audible = 0.002f;
    private AudioMeterInformation? _meter;
    private long _meterChecked;

    // Called often from one thread. The default device can change at any time, so look it up again every second.
    public bool IsAudible
    {
        get
        {
            try
            {
                if (_meter == null || Environment.TickCount64 - _meterChecked > 1000)
                {
                    using var devices = new MMDeviceEnumerator();
                    _meter = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console).AudioMeterInformation;
                    _meterChecked = Environment.TickCount64;
                }
                return _meter.MasterPeakValue > Audible;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                _meter = null; // No speakers.
                return false;
            }
        }
    }

    /// <summary>Plays silence while <see cref="Paused"/>, and leaves the source where it is. Short ramps avoid clicks.</summary>
    internal sealed class Pauser(ISampleProvider source, IAudioOutput output) : ISampleProvider
    {
        private float _volume = 1;
        private float _last;
        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            if (output.Paused)
            {
                for (var i = offset; i < offset + count; i++)
                {
                    _last = Math.Abs(_last) < 1e-5f ? 0 : _last * 0.98f;
                    buffer[i] = _last;
                }
                _volume = 0;
                return count;
            }
            var read = source.Read(buffer, offset, count);
            var step = 100f / WaveFormat.SampleRate;
            for (var i = offset; i < offset + read; i++)
            {
                _volume = Math.Min(1, _volume + step);
                buffer[i] *= _volume;
            }
            if (read > 0) _last = buffer[offset + read - 1];
            return read;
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

    private sealed class Stream : IAudioStream
    {
        private readonly BufferedWaveProvider _buffer;
        private readonly WasapiOut _output;
        private long _writtenBytes;
        private bool _disposed;

        public Stream(int sampleRate, WindowsAudioOutput owner)
        {
            SampleRate = sampleRate;
            _buffer = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1))
            {
                BufferDuration = TimeSpan.FromMinutes(10),
                DiscardOnBufferOverflow = false,
                ReadFully = true,
            };
            _output = new WasapiOut(AudioClientShareMode.Shared, useEventSync: true, latency: 100);
            _output.Init(new Pauser(_buffer.ToSampleProvider(), owner));
            _output.Play();
        }

        public int SampleRate { get; }

        public double BufferedSeconds => _buffer.BufferedDuration.TotalSeconds;

        public double PlayedSeconds => Math.Max(0, _writtenBytes / 4.0 / SampleRate - BufferedSeconds);

        public void Write(ReadOnlySpan<float> samples)
        {
            if (_disposed || samples.IsEmpty) return;
            var bytes = new byte[samples.Length * 4];
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples).CopyTo(bytes);
            _buffer.AddSamples(bytes, 0, bytes.Length);
            _writtenBytes += bytes.Length;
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
        }
    }
}

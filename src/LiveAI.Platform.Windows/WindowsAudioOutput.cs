using LiveAI.Core.Platform;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace LiveAI.Platform.Windows;

/// <summary>Plays mono float audio through the default WASAPI device as it arrives.</summary>
public sealed class WindowsAudioOutput : IAudioOutput
{
    public IAudioStream Open(int sampleRate) => new Stream(sampleRate);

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

        public Stream(int sampleRate)
        {
            SampleRate = sampleRate;
            _buffer = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1))
            {
                BufferDuration = TimeSpan.FromMinutes(10),
                DiscardOnBufferOverflow = false,
                ReadFully = true,
            };
            _output = new WasapiOut(AudioClientShareMode.Shared, useEventSync: true, latency: 100);
            _output.Init(_buffer);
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

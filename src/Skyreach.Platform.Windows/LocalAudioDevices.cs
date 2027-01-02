using NAudio.CoreAudioApi;
using NAudio.Wave;
using static Skyreach.Platform.Windows.LocalVoiceProcessor;

namespace Skyreach.Platform.Windows;

/// <summary>All clients live on the same thread. Open specific endpoints, never change Windows defaults.</summary>
internal static class LocalAudioDevices
{
    internal const string Cable = "VB-Audio Virtual Cable";
    /// <summary>
    /// Windows drops what the speakers played when nobody reads it for this long. The phone's microphone is still processed
    /// after a stall of up to 450 ms, and without that sound its echo looks like a person.
    /// </summary>
    internal const int LoopbackMs = 1000;

    internal static bool Matches(string device, string name, string hardware, string? port) =>
        device.Equals(hardware, StringComparison.OrdinalIgnoreCase) &&
        (port == null || name.Equals($"{port} ({hardware})", StringComparison.OrdinalIgnoreCase));

    public static MMDevice Find(MMDeviceEnumerator devices, DataFlow flow, string hardware, string? port = null)
    {
        MMDevice? selected = null;
        foreach (var device in devices.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            if (!Matches(device.DeviceFriendlyName, device.FriendlyName, hardware, port))
            {
                device.Dispose();
                continue;
            }
            if (selected != null)
            {
                selected.Dispose();
                device.Dispose();
                throw new IOException($"Multiple devices: {port} ({hardware})");
            }
            selected = device;
        }
        return selected ?? throw new IOException($"Missing: {port ?? hardware}");
    }

    public static MMDevice Speakers(MMDeviceEnumerator devices, WindowsAudioOutput? playback = null)
    {
        var speakers = playback?.Resolve() ?? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
        if (!speakers.DeviceFriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase)) return speakers;
        speakers.Dispose();
        throw new IOException("Choose physical speakers as the Windows playback device.");
    }

    public static AudioClient Open(MMDevice device, bool loopback = false, bool nativeRate = false)
    {
        var client = device.AudioClient;
        try
        {
            var format = loopback ? client.MixFormat : WaveFormat.CreateIeeeFloatWaveFormat(Rate, device.DataFlow == DataFlow.Render ? 2 : 1);
            if ((!nativeRate && format.SampleRate != Rate) || format.BitsPerSample != 32 ||
                !(format.Encoding == WaveFormatEncoding.IeeeFloat || format is WaveFormatExtensible ext &&
                    ext.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT))
                throw new IOException("Set the speaker mix format to 48000 Hz.");
            var flags = loopback ? AudioClientStreamFlags.Loopback :
                AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;
            client.Initialize(AudioClientShareMode.Shared, flags, TimeSpan.TicksPerMillisecond * (loopback ? LoopbackMs : 100), 0, format, Guid.Empty);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    internal delegate void Packet(long time, ReadOnlySpan<float> samples);

    internal sealed class Reader(AudioClient client, int channels)
    {
        private readonly AudioCaptureClient _reader = client.AudioCaptureClient;
        private readonly float[] _mono = new float[client.BufferSize];

        public unsafe void Drain(Packet receive)
        {
            while (_reader.GetNextPacketSize() > 0)
            {
                var pointer = _reader.GetBuffer(out var count, out var flags, out _, out var time);
                try
                {
                    if (count == 0) return;
                    if ((flags & AudioClientBufferFlags.TimestampError) != 0 || time <= 0) continue;
                    var mono = _mono.AsSpan(0, count);
                    mono.Clear();
                    if ((flags & AudioClientBufferFlags.Silent) == 0)
                    {
                        var input = new ReadOnlySpan<float>((void*)pointer, count * channels);
                        for (var i = 0; i < count; i++)
                        {
                            for (var c = 0; c < channels; c++) mono[i] += input[i * channels + c];
                            mono[i] /= channels;
                        }
                    }
                }
                finally { _reader.ReleaseBuffer(count); }
                receive(time, _mono.AsSpan(0, count));
            }
        }
    }

    // Render to the dedicated cable only. A small rate adjustment keeps independent USB
    // and virtual clocks from accumulating latency. Drop stale data after a scheduling stall.
    internal sealed class Writer(AudioClient client)
    {
        private readonly AudioRenderClient _writer = client.AudioRenderClient;
        private bool _started;

        public int PaddingMs => client.CurrentPadding / 48;
        public int Dropped { get; private set; }

        public unsafe void Write(ReadOnlySpan<float> voice, int stretchSamples = 0)
        {
            var padding = client.CurrentPadding;
            var count = voice.Length + stretchSamples + (padding < Frame ? 1 : padding > Frame * 3 ? -1 : 0);
            if (padding > Frame * 6 || client.BufferSize - padding < count) { Dropped++; return; }
            var destination = new Span<float>((void*)_writer.GetBuffer(count), count * 2);
            for (var i = 0; i < count; i++)
            {
                float p = i * (voice.Length - 1f) / (count - 1);
                int j = (int)p;
                float sample = float.Lerp(voice[j], voice[Math.Min(j + 1, voice.Length - 1)], p - j);
                destination[2 * i] = destination[2 * i + 1] = Math.Clamp(sample, -1, 1);
            }
            _writer.ReleaseBuffer(count, AudioClientBufferFlags.None);
            if (!_started && padding + count >= 3 * Frame)
            {
                client.Start();
                _started = true;
            }
        }
    }
}

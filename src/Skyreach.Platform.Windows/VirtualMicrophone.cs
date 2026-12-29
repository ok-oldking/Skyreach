using System.Diagnostics;
using NAudio.CoreAudioApi;
using Skyreach.Core.Platform;
using static Skyreach.Platform.Windows.LocalAudioDevices;
using static Skyreach.Platform.Windows.LocalVoiceProcessor;

namespace Skyreach.Platform.Windows;

/// <summary>One opt-in local cable writer. Start/stop and measurement requests belong to the UI thread.</summary>
public sealed class VirtualMicrophone : IVirtualMicrophone
{
    internal const string WriterName = @"Local\Skyreach.VirtualMicrophone";
    private CancellationTokenSource? _stop;
    private Task? _worker;
    private volatile string? _outputId;
    private volatile string? _error;
    private volatile CableLevels? _levels;
    private volatile bool _measure;

    private TaskCompletionSource<bool> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<bool> Started => _started.Task;
    public bool Active => _worker is { IsCompleted: false };
    public bool Ready => _outputId != null;
    public string? Error => _error;
    public bool Measuring => _measure;
    public CableLevels? Result => _levels;
    private volatile bool _echo;
    internal bool Processes(string id) => _outputId == id;
    internal bool CancelsEcho(string id) => Processes(id) && _echo;

    public void Start() => Start(null);

    public Action<uint, uint, byte[]> StartPhone()
    {
        var phone = new PhoneMicBuffer();
        Start(phone);
        return phone.Receive;
    }

    public CableState ProbeCable() => CableSetup.Probe();
    public Task<CableState> InstallCableAsync(CancellationToken cancel) => CableSetup.InstallAsync(cancel);

    internal void Start(PhoneMicBuffer? phone)
    {
        if (Active) return;
        Stop();
        _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _stop = new();
        _error = null;
        _levels = null;
        var token = _stop.Token;
        _worker = Task.Factory.StartNew(() =>
        {
            try { Run(token, phone); }
            catch (Exception ex) { _error = ex.Message; }
            finally
            {
                phone?.Dispose();
                _started.TrySetResult(false);
                _outputId = null;
                _measure = false;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public void Stop()
    {
        _stop?.Cancel();
        _worker?.GetAwaiter().GetResult();
        _stop?.Dispose();
        _stop = null;
        _worker = null;
        _measure = false;
        _levels = null;
    }

    public void Measure()
    {
        if (!Ready || _measure) return;
        _levels = null;
        _measure = true;
    }

    // Only the three energy sums and counts survive each callback. Never save samples.
    private sealed class Meter
    {
        private double _sum;
        private long _count;
        public void Add(ReadOnlySpan<float> samples)
        {
            foreach (var sample in samples) _sum += sample * sample;
            _count += samples.Length;
        }
        public long Count => _count;
        public double Db(long minimumSamples = 1) => 10 * Math.Log10(Math.Max(1e-12, _sum / Math.Max(minimumSamples, _count)));
    }

    private sealed class Comparison
    {
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public readonly Meter Mic = new(), Speakers = new(), Cable = new();
    }

    private void Run(CancellationToken token, PhoneMicBuffer? phone)
    {
        using var owner = new Mutex(false, WriterName, out var created);
        if (!created) throw new IOException("Skyreach is already using VB-CABLE.");
        using var devices = new MMDeviceEnumerator();
        using var mic = phone == null ? Find(devices, DataFlow.Capture, Razer) : null;
        using var speakers = Speakers(devices);
        using var input = Find(devices, DataFlow.Render, Cable, "CABLE Input");
        using var output = Find(devices, DataFlow.Capture, Cable, "CABLE Output");
        using var sink = Open(input);
        using var loopback = Open(speakers, loopback: true);
        using var capture = mic == null ? null : Open(mic);
        using var check = Open(output);
        var (echo, noise) = capture == null ? (false, false) : WindowsMicrophone.Effects(capture, mic!.ID);
        using var processor = new LocalVoiceProcessor(echo: !echo, noise: !noise);
        var writer = new Writer(sink);
        var reference = new Reader(loopback, loopback.MixFormat.Channels);
        var source = capture == null ? null : new Reader(capture, 1);
        var monitor = new Reader(check, 1);
        var frames = new MicrophoneFrames();
        long written = 0;
        Comparison? comparison = null;
        var lastMic = Stopwatch.GetTimestamp();

        void OnSpeakers(long time, ReadOnlySpan<float> samples)
        {
            processor.Speakers.Add(time, samples);
            comparison?.Speakers.Add(samples);
        }

        void OnFrame(long time, ReadOnlySpan<float> samples)
        {
            writer.Write(processor.Process(time, samples));
            _echo = echo || processor.HasReference;
            written++;
            lastMic = Stopwatch.GetTimestamp();
            comparison?.Mic.Add(samples);
        }

        Packet send = OnFrame;
        Packet onMic = (time, samples) => frames.Add(time, samples, send);
        Packet onSpeakers = OnSpeakers;
        Packet onCable = (_, samples) => comparison?.Cable.Add(samples);
        var routeChecked = lastMic;
        loopback.Start();
        capture?.Start();
        phone?.Open();
        var outputId = output.ID;
        var speakerId = speakers.ID;
        while (!token.IsCancellationRequested)
        {
            reference.Drain(onSpeakers);
            if (phone != null) phone.Drain(PhoneMicBuffer.Now, send);
            else source!.Drain(onMic);
            if (!Ready && written >= 3)
            {
                _outputId = outputId;
                _started.TrySetResult(true);
            }
            if (_measure)
            {
                if (comparison == null)
                {
                    check.Start();
                    comparison = new();
                }
                monitor.Drain(onCable);
                if (comparison.Clock.ElapsedMilliseconds >= 5000)
                {
                    check.Stop();
                    check.Reset();
                    if (comparison.Cable.Count == 0) throw new IOException("No samples from CABLE Output.");
                    // WASAPI omits silent loopback packets. Include those gaps in the five-second RMS.
                    _levels = new(comparison.Mic.Db(), comparison.Speakers.Db(Rate * 5), comparison.Cable.Db(),
                        comparison.Mic.Count, comparison.Cable.Count);
                    comparison = null;
                    _measure = false;
                }
            }
            if (Stopwatch.GetElapsedTime(routeChecked).TotalMilliseconds >= 500)
            {
                using var current = Speakers(devices);
                if (current.ID != speakerId || output.State != DeviceState.Active)
                    throw new IOException("Audio device changed. Restart the virtual microphone.");
                if (Stopwatch.GetElapsedTime(lastMic).TotalSeconds > (phone != null && !Ready ? 20 : 2))
                    throw new IOException(phone == null ? "No audio packets from the Razer microphone." : "No audio packets from the iPhone.");
                routeChecked = Stopwatch.GetTimestamp();
            }
            token.WaitHandle.WaitOne(3);
        }
        // Disposing the shared clients releases all four streams, including a partial comparison.
    }
}

/// <summary>Reblock variable-size packets to 10 ms and hold three frames so loopback can arrive first.</summary>
internal sealed class MicrophoneFrames
{
    private readonly float[][] _buffers = [new float[Frame], new float[Frame], new float[Frame], new float[Frame]];
    private readonly long[] _times = new long[4];
    private int _slot, _used, _queued;
    private long _expected;
    public long Sent { get; private set; }

    public void Add(long time, ReadOnlySpan<float> packet, Packet send)
    {
        if (Math.Abs(time - _expected) > 2 * TimeSpan.TicksPerMillisecond)
            _used = _queued = 0;
        var offset = 0;
        while (offset < packet.Length)
        {
            if (_used == 0) _times[_slot] = time + offset * TimeSpan.TicksPerSecond / Rate;
            var count = Math.Min(Frame - _used, packet.Length - offset);
            packet.Slice(offset, count).CopyTo(_buffers[_slot].AsSpan(_used));
            offset += count;
            _used += count;
            if (_used < Frame) continue;
            _used = 0;
            _slot = (_slot + 1) % _buffers.Length;
            if (_queued < 3) { _queued++; continue; }
            send(_times[_slot], _buffers[_slot]);
            Sent++;
        }
        _expected = time + packet.Length * TimeSpan.TicksPerSecond / Rate;
    }
}

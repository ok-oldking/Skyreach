using System.Diagnostics;
using NAudio.CoreAudioApi;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using static Skyreach.Platform.Windows.LocalAudioDevices;
using static Skyreach.Platform.Windows.LocalVoiceProcessor;

namespace Skyreach.Platform.Windows;

/// <summary>One opt-in local cable writer. Start/stop and measurement requests belong to the UI thread.</summary>
public sealed class VirtualMicrophone : IVirtualMicrophone
{
    internal const string WriterName = @"Local\Skyreach.VirtualMicrophone";
    internal WindowsAudioOutput? Playback { get; set; }
    private CancellationTokenSource? _stop;
    private Task? _worker;
    /// <summary>The last worker, which can still be closing its devices after <see cref="Stop"/>.</summary>
    private Task _last = Task.CompletedTask;
    /// <summary>A worker that was stopped must not become ready again.</summary>
    private readonly Lock _gate = new();
    /// <summary>In place of the real devices, for tests.</summary>
    internal Action<CancellationToken, Action>? Simulated { get; init; }
    private volatile string? _outputId;
    private volatile string? _error;
    private volatile CableLevels? _levels;
    private volatile bool _measure;

    private TaskCompletionSource<bool> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<bool> Started => _started.Task;
    public bool Active => _worker is { IsCompleted: false };
    public bool Ready => _outputId != null;
    private long _lastFrame;
    // The cable can keep supplying zeros until the worker's two-second timeout.
    public bool AudioStalled
    {
        get
        {
            var last = Volatile.Read(ref _lastFrame);
            return last != 0 && Stopwatch.GetElapsedTime(last).TotalMilliseconds > 500;
        }
    }
    public string? Error => _error;
    public bool Measuring => _measure;
    public CableLevels? Result => _levels;
    private volatile bool _echo;
    private volatile LocalVoiceProcessor? _processor;
    /// <summary>Takes out what the phone itself plays, before <see cref="_processor"/>.</summary>
    private volatile PhoneEcho? _phoneEcho;
    internal bool Processes(string id) => _outputId == id;
    internal bool CancelsEcho(string id) => Processes(id) && _echo;
    internal string? EchoDiagnostics(string id) => !Processes(id) ? null :
        _phoneEcho is { Active: true } phone ? $"reference=phone {phone.Diagnostics}" : _processor?.Diagnostics;

    internal bool SpeakersOnly(string id) => Processes(id) && (_processor?.SpeakersOnly == true || _phoneEcho?.SpeakersOnly == true);

    /// <summary>Of the speakers of this PC. What the phone plays itself does not come through Windows.</summary>
    internal long? ReferenceGapMs(string id) => Processes(id) ? _processor?.ReferenceGapMs : null;

    internal Func<SpeakerCheck>? Recheck(string id, double seconds) => Processes(id) ? _phoneEcho?.Recheck(seconds) ?? _processor?.Recheck(seconds) : null;

    public PhoneMicPacket StartPhone()
    {
        var phone = new PhoneMicBuffer();
        Start(phone);
        return phone.Receive;
    }

    public CableState ProbeCable() => CableSetup.Probe();
    public Task<CableState> InstallCableAsync(CancellationToken cancel) => CableSetup.InstallAsync(cancel);

    private void Start(PhoneMicBuffer phone)
    {
        if (Active) throw new InvalidOperationException("The virtual microphone is already running.");
        Stop();
        _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _stop = new();
        _error = null;
        _levels = null;
        var token = _stop.Token;
        var (started, last) = (_started, _last);
        _last = _worker = Task.Factory.StartNew(() =>
        {
            // Never two writers, and nothing below is shared with the one before. It does not fail.
            last.Wait();
            try
            {
                if (token.IsCancellationRequested) return;
                if (Simulated != null) Simulated(token, () => BecomeReady("simulated", token));
                else Run(token, phone);
            }
            catch (Exception ex) { if (!token.IsCancellationRequested) _error = ex.Message; }
            finally
            {
                phone.Dispose();
                if (_processor is { } processor)
                    Log.Info($"Virtual mic ended {phone.Diagnostics} loopback_gap_ms={processor.Speakers.GapMs}");
                started.TrySetResult(false);
                _outputId = null;
                _processor = null;
                _phoneEcho = null;
                _measure = false;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>
    /// Returns at once. A device that is busy with a call can take seconds to close, and the user must be able to choose another one meanwhile.
    /// </summary>
    public void Stop()
    {
        lock (_gate)
        {
            _stop?.Cancel();
            _outputId = null;
        }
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

    private void BecomeReady(string outputId, CancellationToken token)
    {
        lock (_gate)
        {
            if (token.IsCancellationRequested) return;
            _outputId = outputId;
            _started.TrySetResult(true);
        }
    }

    private void Run(CancellationToken token, PhoneMicBuffer phone)
    {
        using var owner = new Mutex(false, WriterName, out var created);
        if (!created) throw new IOException("Skyreach is already using VB-CABLE.");
        using var devices = new MMDeviceEnumerator();
        using var speakers = Speakers(devices, Playback);
        using var input = Find(devices, DataFlow.Render, Cable, "CABLE Input");
        using var output = Find(devices, DataFlow.Capture, Cable, "CABLE Output");
        using var sink = Open(input);
        using var loopback = Open(speakers, loopback: true);
        using var check = Open(output);
        using var processor = new LocalVoiceProcessor(echo: true, noise: true);
        _processor = processor;
        using var phoneEcho = new PhoneEcho(() => Playback?.Remote);
        _phoneEcho = phoneEcho;
        var writer = new Writer(sink);
        var reference = new Reader(loopback, loopback.MixFormat.Channels);
        var speakerId = speakers.ID;
        var monitor = new Reader(check, 1);
        long written = 0;
        Comparison? comparison = null;
        Volatile.Write(ref _lastFrame, Stopwatch.GetTimestamp());

        void OnSpeakers(long time, ReadOnlySpan<float> samples)
        {
            processor.Speakers.Add(time, samples);
            comparison?.Speakers.Add(samples);
        }

        void OnFrame(long time, ReadOnlySpan<float> samples)
        {
            writer.Write(processor.Process(time, phoneEcho.Process(time, samples), Playback, speakerId, hybrid: true), phone.StretchSamples);
            _echo = processor.HasReference || phoneEcho.Active;
            written++;
            Volatile.Write(ref _lastFrame, Stopwatch.GetTimestamp());
            comparison?.Mic.Add(samples);
        }

        Packet send = OnFrame;
        Packet onSpeakers = OnSpeakers;
        Packet onCable = (_, samples) => comparison?.Cable.Add(samples);
        var routeChecked = _lastFrame;
        var reported = _lastFrame;
        loopback.Start();
        phone.Open();
        var outputId = output.ID;
        while (!token.IsCancellationRequested)
        {
            reference.Drain(onSpeakers);
            phone.Drain(PhoneMicBuffer.Now, send);
            if (!Ready && written >= 3)
                BecomeReady(outputId, token);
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
                if (Stopwatch.GetElapsedTime(reported).TotalSeconds >= 10)
                {
                    Log.Info($"Virtual mic {phone.Diagnostics} cable_padding_ms={writer.PaddingMs} cable_dropped_frames={writer.Dropped}");
                    reported = Stopwatch.GetTimestamp();
                }
                using var current = Speakers(devices, Playback);
                if (current.ID != speakerId || output.State != DeviceState.Active)
                    throw new IOException("Audio device changed. Restart the virtual microphone.");
                if (Stopwatch.GetElapsedTime(_lastFrame).TotalSeconds > (!Ready ? 20 : 2))
                    throw new IOException("No audio packets from the iPhone.");
                routeChecked = Stopwatch.GetTimestamp();
            }
            token.WaitHandle.WaitOne(3);
        }
        // Disposing the shared clients releases all streams, including a partial comparison.
    }
}

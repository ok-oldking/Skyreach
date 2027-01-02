using System.Diagnostics;
using Concentus;
using Concentus.Enums;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.Core.Phone;

/// <summary>The microphone of a phone. It only hears something while the phone sends sound, which the user of the phone decides.</summary>
internal sealed class PhoneMicrophone(Func<Action<float[]>, IPhoneVoice>? createVoice = null) : IMicrophone
{
    private const int Rate = 16_000;
    /// <summary>Sound can arrive just before the message that starts the recording.</summary>
    private const int Before = Rate * 3 / 10;
    /// <summary>Nobody talks this long, so the phone has probably forgotten to stop.</summary>
    internal const int Longest = Rate * 60 * 10;
    private readonly Lock _gate = new();
    private readonly Queue<float[]> _early = [];
    private int _earlySamples;
    private Recording? _recording;
    private Listener? _listener;
    private IPhoneVoice? _voice;

    /// <summary>A recording ended and will be used: its samples, and whether there was any sound. On the thread that ends it.</summary>
    internal event Action<int, bool>? Recorded;

    // Only frames from this connection ever enter the detector.
    public IMicrophoneStream Listen(string deviceName, Action<float[]> samples, Action<bool> lost)
    {
        lock (_gate)
        {
            _listener = new Listener(this, samples);
            foreach (var block in _early) samples(block);
            _early.Clear();
            _earlySamples = 0;
            return _listener;
        }
    }

    private sealed class Listener(PhoneMicrophone owner, Action<float[]> samples) : IMicrophoneStream
    {
        public MicrophoneDevice Device { get; } = new("phone", "Phone");
        public bool CancelsEcho
        {
            get { lock (owner._gate) return owner._listener == this && owner._voice?.CancelsEcho == true; }
        }
        public string? Route
        {
            get { lock (owner._gate) return owner._listener == this ? owner._voice?.Route : null; }
        }
        public string? EchoDiagnostics
        {
            get { lock (owner._gate) return owner._listener == this ? owner._voice?.EchoDiagnostics : null; }
        }
        public bool SpeakersOnly { get { lock (owner._gate) return owner._listener == this && owner._voice?.SpeakersOnly == true; } }
        public long? ReferenceGapMs { get { lock (owner._gate) return owner._listener == this ? owner._voice?.ReferenceGapMs : null; } }

        public Func<SpeakerCheck>? Recheck(double seconds)
        {
            lock (owner._gate) return owner._listener == this ? owner._voice?.Recheck(seconds) : null;
        }
        public void Feed(float[] block) => samples(block);
        public void Dispose()
        {
            lock (owner._gate) if (owner._listener == this) owner._listener = null;
        }
    }

    public void Feed(DecodedAudio block)
    {
        if (block.Samples.Length == 0) return;
        lock (_gate)
        {
            if (createVoice == null) Deliver(block.Samples);
            else (_voice ??= createVoice(Deliver)).Add(block);
        }
    }

    // Called synchronously under _gate. Pre-roll, dictation and VAD all see the same processed signal.
    private void Deliver(float[] samples)
    {
        if (_recording is { } recording) { recording.Add(samples); return; }
        if (_listener != null) { _listener.Feed(samples); return; }
        _early.Enqueue(samples);
        _earlySamples += samples.Length;
        while (_earlySamples - _early.Peek().Length >= Before) _earlySamples -= _early.Dequeue().Length;
    }

    /// <summary>What came before belongs to something else.</summary>
    public void Forget()
    {
        lock (_gate)
        {
            _voice?.Dispose();
            _voice = null;
            _listener = null;
            _recording = null;
            _early.Clear();
            _earlySamples = 0;
        }
    }

    public IReadOnlyList<string> InputDevices() => ["Phone"];

    public IMicrophoneRecording Start(string deviceName)
    {
        lock (_gate)
        {
            _recording = new Recording(this);
            foreach (var samples in _early) _recording.Add(samples);
            _early.Clear();
            _earlySamples = 0;
            return _recording;
        }
    }

    private sealed class Recording(PhoneMicrophone owner) : IMicrophoneRecording
    {
        private readonly List<float[]> _parts = [];
        private int _count;

        public string DeviceName => "Phone";
        public float Peak { get; private set; }
        public double Level { get; private set; } = double.NaN;

        public void Add(float[] samples)
        {
            if (samples.Length == 0 || _count + samples.Length > Longest) return;
            _parts.Add(samples);
            _count += samples.Length;
            double energy = 0;
            foreach (var sample in samples)
            {
                Peak = Math.Max(Peak, Math.Abs(sample));
                energy += sample * sample;
            }
            Level = 10 * Math.Log10(energy / samples.Length + 1e-10);
        }

        public float[] Stop()
        {
            lock (owner._gate)
            {
                if (owner._recording == this)
                {
                    owner._voice?.Finish();
                    owner._recording = null;
                    owner.Recorded?.Invoke(_count, Peak > 0);
                }
                var all = new float[_count];
                var at = 0;
                foreach (var part in _parts) { part.CopyTo(all, at); at += part.Length; }
                return all;
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
                if (owner._recording == this) owner._recording = null;
        }
    }
}

internal interface IPhoneVoice : IDisposable
{
    bool CancelsEcho { get; }
    string? Route => null;
    string? EchoDiagnostics => null;
    bool SpeakersOnly => false;
    long? ReferenceGapMs => null;
    Func<SpeakerCheck>? Recheck(double seconds) => null;
    void Add(DecodedAudio block);
    void Finish();
}

/// <summary>Plays on a phone instead of on this PC: Opus packets of 20 ms, sent as fast as they are heard.</summary>
internal sealed class PhoneAudioOutput : IAudioOutput, IDisposable
{
    private const int Rate = 48_000, Frame = Rate / 50;
    /// <summary>Sent ahead, so that a timer of Windows that comes late is not heard.</summary>
    private static readonly TimeSpan Lead = TimeSpan.FromMilliseconds(60);
    private readonly Lock _gate = new();
    private readonly List<Stream> _streams = [];
    private readonly SemaphoreSlim _work = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private volatile IPhonePeer? _peer;

    public PhoneAudioOutput() => _ = Task.Run(PlayAsync);

    /// <summary>Where the sound goes. What is played while no phone is there is lost.</summary>
    private int _epoch;
    public IPhonePeer? Peer
    {
        get => _peer;
        set
        {
            lock (_gate)
            {
                if (_peer == value) return;
                _epoch++;
                foreach (var stream in _streams) stream.Abort();
                _peer = value;
            }
        }
    }

    // Keep the same capture session and reader when moving TTS to the PC.
    private volatile IAudioOutput? _local;
    internal IAudioOutput? Local
    {
        get => _local;
        set
        {
            if (_local == value) return;
            if (_local != null) _local.Paused = false;
            _local = value;
            if (value != null) value.Paused = _paused;
        }
    }
    private volatile bool _paused;
    public bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;
            if (_local is { } local) local.Paused = value;
            if (!value) Wake();
        }
    }
    private volatile Reference? _reference;
    // Separate from FreeMic's echo monitor. The 48 kHz frame is reused after this call.
    internal event Action<long, float[]>? Rendered;

    public IDisposable? Monitor(Action<float[]> played) => _local is { } local ? local.Monitor(played) : _reference = new Reference(this, played);

    // The actual mixed signal sent to this phone, never the speakers of this PC.
    private sealed class Reference(PhoneAudioOutput owner, Action<float[]> played) : IDisposable
    {
        public void Feed(float[] frame)
        {
            var reference = new float[Frame / 3];
            for (var i = 0; i < reference.Length; i++)
                reference[i] = (frame[3 * i] + frame[3 * i + 1] + frame[3 * i + 2]) / 3;
            played(reference);
        }
        public void Dispose() => Interlocked.CompareExchange(ref owner._reference, null, this);
    }

    public IAudioStream Open(int sampleRate)
    {
        if (_local is { } local) return local.Open(sampleRate);
        var stream = new Stream(this, sampleRate);
        lock (_gate) _streams.Add(stream);
        return stream;
    }

    private void Wake()
    {
        try { if (_work.CurrentCount == 0) _work.Release(); }
        catch (Exception error) when (error is SemaphoreFullException or ObjectDisposedException) { }
    }

    internal static IOpusEncoder CreateEncoder()
    {
        var encoder = OpusCodecFactory.CreateEncoder(Rate, 1, OpusApplication.OPUS_APPLICATION_AUDIO);
        (encoder.Bitrate, encoder.UseInbandFEC, encoder.PacketLossPercent) = (32_000, true, 5);
        return encoder;
    }

    private async Task PlayAsync()
    {
        try
        {
            using var encoder = CreateEncoder();
            var (frame, packet) = (new float[Frame], new byte[1275]);
            var origin = Stopwatch.GetElapsedTime(0).Ticks;
            var clock = Stopwatch.StartNew();
            long nextSample = 0;
            while (true)
            {
                if (!Take(frame, out var epoch)) { await _work.WaitAsync(TimeSpan.FromMilliseconds(500), _stop.Token); continue; }
                // Between two sentences time goes on, also for the phone.
                var (start, sent) = (clock.Elapsed, 0);
                // The previous burst may still be playing out (Lead). Never send overlapping RTP timestamps.
                nextSample = Math.Max(nextSample, (long)(start.TotalSeconds * Rate));
                do
                {
                    var length = encoder.Encode(frame, Frame, packet, packet.Length);
                    lock (_gate)
                    {
                        if (_epoch != epoch) break;
                        if (_peer is { } peer)
                        {
                            // Streams are mixed concurrently. The longest remaining stream determines the queue.
                            double queued = 0;
                            foreach (var stream in _streams) queued = Math.Max(queued, stream.BufferedSeconds);
                            peer.SendAudio(packet.AsSpan(0, length), unchecked((uint)nextSample), sent == 0, (int)(queued * 1000));
                            Rendered?.Invoke(origin + nextSample * TimeSpan.TicksPerSecond / Rate, frame);
                        }
                    }
                    _reference?.Feed(frame);
                    nextSample += Frame;
                    sent++;
                    var wait = start + TimeSpan.FromMilliseconds(20 * sent) - Lead - clock.Elapsed;
                    if (wait > TimeSpan.FromMilliseconds(1)) await Task.Delay(wait, _stop.Token);
                }
                while (Take(frame, out epoch));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Log.Error("Phone access: playing on the phone failed", error); }
    }

    private bool Take(float[] frame, out int epoch)
    {
        epoch = Volatile.Read(ref _epoch);
        if (Paused) return false;
        Array.Clear(frame);
        var any = false;
        lock (_gate) foreach (var stream in _streams) any |= stream.MixInto(frame);
        return any;
    }

    public void Dispose() => _stop.Cancel();

    private sealed class Stream(PhoneAudioOutput owner, int sampleRate) : IAudioStream
    {
        private readonly IResampler? _resampler = sampleRate == Rate ? null : ResamplerFactory.CreateResampler(1, sampleRate, Rate, 5);
        private readonly Queue<float[]> _waiting = [];
        private int _at;
        private long _written, _played;
        private bool _aborted;

        public int SampleRate => sampleRate;
        public double BufferedSeconds { get { lock (owner._gate) return (double)(_written - _played) / Rate; } }
        public double PlayedSeconds { get { lock (owner._gate) return (double)_played / Rate; } }

        public void Write(ReadOnlySpan<float> samples)
        {
            if (samples.Length == 0) return;
            float[] converted;
            if (_resampler == null) converted = samples.ToArray();
            else
            {
                var input = samples.ToArray();
                var output = new float[(int)((long)samples.Length * Rate / sampleRate) + 256];
                var (read, written) = (0, 0);
                while (read < samples.Length)
                {
                    var (more, room) = (samples.Length - read, output.Length - written);
                    _resampler.ProcessInterleaved(input.AsSpan(read), ref more, output.AsSpan(written), ref room);
                    if (more == 0 && room == 0) break;
                    (read, written) = (read + more, written + room);
                }
                converted = output[..written];
            }
            lock (owner._gate)
            {
                if (_aborted || converted.Length == 0) return;
                _waiting.Enqueue(converted);
                _written += converted.Length;
            }
            owner.Wake();
        }

        /// <summary>The caller holds the lock.</summary>
        public bool MixInto(float[] frame)
        {
            var filled = 0;
            while (filled < frame.Length && _waiting.TryPeek(out var part))
            {
                var count = Math.Min(frame.Length - filled, part.Length - _at);
                for (var i = 0; i < count; i++) frame[filled + i] = Math.Clamp(frame[filled + i] + part[_at + i], -1, 1);
                (filled, _at) = (filled + count, _at + count);
                if (_at == part.Length) { _waiting.Dequeue(); _at = 0; }
            }
            _played += filled;
            return filled > 0;
        }

        public async Task DrainAsync(CancellationToken cancellationToken)
        {
            while (BufferedSeconds > 0) await Task.Delay(20, cancellationToken);
            // The phone plays it a little later.
            await Task.Delay(Lead + TimeSpan.FromMilliseconds(150), cancellationToken);
        }

        public void Abort()
        {
            lock (owner._gate)
            {
                _aborted = true;
                _waiting.Clear();
                (_at, _written) = (0, _played);
            }
        }

        public void Dispose()
        {
            lock (owner._gate) owner._streams.Remove(this);
        }
    }
}

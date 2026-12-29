using System.Diagnostics;
using System.Threading.Channels;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using SherpaOnnx;

namespace Skyreach.Core.Voice;

/// <summary>Tells for each frame of 16 kHz audio whether someone is speaking.</summary>
public interface ISpeechDetector : IDisposable
{
    bool IsSpeech(float[] frame);
    void Reset();
}

/// <summary>Silero voice activity detection with sherpa-onnx.</summary>
public sealed class SileroDetector : ISpeechDetector
{
    private readonly VoiceActivityDetector _detector;

    public SileroDetector()
    {
        var config = new VadModelConfig { SampleRate = 16_000, NumThreads = 1, Provider = "cpu", Debug = 0 };
        config.SileroVad.Model = Path.Combine(SpeechModels.Directory(SpeechModels.Silero), SpeechModels.Silero.Files[0].Name);
        config.SileroVad.Threshold = 0.5f;
        // Turns are timed by SpeechTurns. Here only single odd frames are smoothed.
        config.SileroVad.MinSpeechDuration = 0.06f;
        config.SileroVad.MinSilenceDuration = 0.1f;
        config.SileroVad.MaxSpeechDuration = 120;
        config.SileroVad.WindowSize = SpeechTurns.FrameSize;
        _detector = new VoiceActivityDetector(config, 130);
    }

    public bool IsSpeech(float[] frame)
    {
        _detector.AcceptWaveform(frame);
        // SpeechTurns keeps the audio itself.
        while (!_detector.IsEmpty()) _detector.Pop();
        return _detector.IsSpeechDetected();
    }

    public void Reset() => _detector.Reset();
    public void Dispose() => _detector.Dispose();
}

public enum SpeechStage { None, Possible, Confirmed, Ended, TooShort, TooLong }

/// <summary>Finds where an utterance starts and ends, and keeps its audio.</summary>
public sealed class SpeechTurns
{
    public const int FrameSize = 512;
    private const double FrameSeconds = FrameSize / 16_000.0;
    // Audio before the detector reacts, so the first word is complete.
    private static readonly int LeadFrames = Frames(0.5);
    private static readonly int PossibleFrames = Frames(0.15);
    private static readonly int ConfirmedFrames = Frames(0.4);
    private static readonly int ShortestFrames = Frames(0.25);
    // Long enough to think in the middle of a question. Someone who has talked for a while thinks longer.
    private const double ShortPause = 2, LongPause = 3;
    private const double PauseGrowsFrom = 5, PauseGrowsUntil = 25;
    // A cough must not keep Skyreach's voice low for that long.
    private static readonly int NoiseEndFrames = Frames(0.8);
    internal static readonly int LongestFrames = Frames(180);

    /// <summary>How much silence ends an utterance with this much speech. The silence itself does not count as speech.</summary>
    internal static double PauseAfter(double speechSeconds) =>
        ShortPause + (LongPause - ShortPause) * Math.Clamp((speechSeconds - PauseGrowsFrom) / (PauseGrowsUntil - PauseGrowsFrom), 0, 1);

    private static int Frames(double seconds) => (int)Math.Round(seconds / FrameSeconds);

    private readonly List<float[]> _frames = [];
    private int _speech;
    private int _silence;
    private bool _possible;
    private bool _confirmed;
    private int _lead;

    /// <summary>An utterance has started and not ended yet.</summary>
    public bool Active => _possible;

    public void Reset()
    {
        _frames.Clear();
        _speech = _silence = 0;
        _possible = _confirmed = false;
    }

    /// <summary>Add a frame. The audio of an utterance comes with the stage that ends it.</summary>
    public (SpeechStage Stage, float[]? Audio) Add(float[] frame, bool speech)
    {
        _frames.Add(frame);
        if (speech) { _speech++; _silence = 0; }
        else _silence++;

        if (!_possible)
        {
            // A click ends before it counts as speech.
            if (!speech) _speech = 0;
            if (_speech >= PossibleFrames)
            {
                _possible = true;
                _lead = _frames.Count - _speech;
                return (SpeechStage.Possible, null);
            }
            if (_frames.Count > LeadFrames + _speech) _frames.RemoveAt(0);
            return default;
        }
        if (_speech < ShortestFrames && _silence >= NoiseEndFrames) return (SpeechStage.TooShort, Take());
        if (_silence >= Frames(PauseAfter(_speech * FrameSeconds))) return (SpeechStage.Ended, Take());
        // A user who is already quiet had finished, so nothing is missing.
        if (_frames.Count >= LongestFrames) return (_silence >= Frames(ShortPause) ? SpeechStage.Ended : SpeechStage.TooLong, Take());
        if (!_confirmed && _speech >= ConfirmedFrames)
        {
            _confirmed = true;
            return (SpeechStage.Confirmed, null);
        }
        return default;
    }

    /// <summary>The last utterance that ended, from its first to its last speech, and the samples of silence after it.</summary>
    public (float[] Audio, int Silence) Last { get; private set; } = ([], 0);

    /// <summary>The utterance so far, from its first to its last speech, at most the last ten seconds.</summary>
    public (float[] Audio, int Silence) Spoken()
    {
        var until = _frames.Count - _silence;
        var from = Math.Min(until, Math.Max(_lead, until - SpeakerEcho.Longest / FrameSize));
        return (_frames[from..until].SelectMany(frame => frame).ToArray(), _silence * FrameSize);
    }

    private float[] Take()
    {
        Last = Spoken();
        var audio = new float[_frames.Count * FrameSize];
        for (var i = 0; i < _frames.Count; i++) _frames[i].CopyTo(audio, i * FrameSize);
        Reset();
        return audio;
    }
}

/// <summary>Drops sound below the voice level that the user chose, such as other people farther away.</summary>
public sealed class LevelGate
{
    /// <summary>The lowest choice, in dB below the loudest possible sound. It lets everything through.</summary>
    public const int Off = -60;
    public const int Highest = -10;
    /// <summary>Below normal speech at a desk, and above the faint background of a quiet room.</summary>
    public const int Default = -50;
    // Words get quieter toward the end of a sentence.
    private const double Trailing = 6;
    // Speech has short gaps between syllables. Few enough frames that a click still ends before it counts as speech.
    private readonly double[] _recent = [double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity];
    private int _next;

    /// <summary>The loudest of the last few frames, in dB.</summary>
    public double Level => _recent.Max();

    public void Add(float[] frame)
    {
        _recent[_next] = Decibels(frame);
        _next = (_next + 1) % _recent.Length;
    }

    public static double Decibels(ReadOnlySpan<float> samples)
    {
        var sum = 0.0;
        foreach (var sample in samples) sum += sample * sample;
        return 10 * Math.Log10(sum / samples.Length);
    }

    public bool Passes(int minimum, bool speaking) => minimum <= Off || Level >= (speaking ? minimum - Trailing : minimum);
}

/// <summary>Something the user said, ready to send as audio or as text.</summary>
/// <param name="CutOff">The speech reached the limit of three minutes, so its end is missing.</param>
/// <param name="Unchecked">The local check failed and this could be Skyreach's own voice, so only the user may send it.</param>
public sealed record Utterance(int Id, string Text, byte[]? OggOpus, bool CutOff = false, bool Unchecked = false, string? Transcript = null);

/// <param name="Model">The local model that writes the text to send, or null to send audio.</param>
/// <param name="CheckModel">An installed local model that checks audio before it is sent, if there is one.</param>
public sealed record FreeMicOptions(string Device, string? Model, string? CheckModel, bool Headphones);

internal sealed class MicrophoneDisconnectedException() : IOException(Text)
{
    public const string Text = "The microphone was disconnected";
}

/// <summary>
/// Keeps the microphone open and turns speech into utterances. Every event carries the ID of its utterance and
/// arrives on a worker thread, in order. An utterance ends with <see cref="Accepted"/> or <see cref="Rejected"/>.
/// When the device is disconnected, the same run waits for it and continues. Any other problem ends with <see cref="Failed"/>.
/// </summary>
public sealed class FreeMic : IDisposable
{
    /// <summary>Speaker sound reaches the microphone a little late and fades out slowly.</summary>
    private static readonly TimeSpan EchoTail = TimeSpan.FromMilliseconds(500);

    /// <summary>This much speech that only came from the speakers shows that their sound is not removed.</summary>
    private const int EchoProof = 16_000 * 3 / 2;
    private const int EchoCheckEvery = 16_000 / 2;

    private readonly IMicrophone _microphone;
    private readonly IAudioOutput _output;
    private readonly Func<string, float[], string> _transcribe;
    private readonly Func<ISpeechDetector> _createDetector;
    private readonly Lock _gate = new();
    /// <summary>Held while a stream is open, so there is never a second one.</summary>
    private readonly SemaphoreSlim _open = new(1);
    private CancellationTokenSource? _run;
    private int _lastId;
    // The device that listened last and the selection that led to it. Kept over a stop, until Forget.
    private (string Selection, MicrophoneDevice Device)? _known;
    // It was disconnected, and nothing else may take its place.
    private bool _missing;

    internal TimeSpan CheckEvery = TimeSpan.FromSeconds(1);
    internal TimeSpan SoundWithin = TimeSpan.FromSeconds(5);
    private const int MostFailures = 10;

    public FreeMic(IMicrophone microphone, IAudioOutput output, Func<string, float[], string> transcribe,
        Func<ISpeechDetector>? createDetector = null)
    {
        _microphone = microphone;
        _output = output;
        _transcribe = transcribe;
        _createDetector = createDetector ?? (() => new SileroDetector());
    }

    public event Action<string>? Listening;               // device
    /// <summary>The device is gone. <see cref="Listening"/> follows once it is back and delivers sound.</summary>
    public event Action<string>? Disconnected;            // device
    /// <summary>The speakers are playing and their sound cannot be removed, so listening waits.</summary>
    public event Action<bool>? Paused;
    public event Action<int>? Possible;
    public event Action<int>? Confirmed;
    public event Action<int>? Ended;
    public event Action<Utterance>? Accepted;
    public event Action<int, string>? Rejected;           // reason to show, or empty
    public event Action<string>? Failed;

    /// <summary>What Skyreach has been saying aloud, to recognize its own words.</summary>
    public Func<string>? OwnSpeech { get; set; }

    /// <summary>The quietest sound that counts as speech, in dB. Read for every frame, so a change applies at once.</summary>
    public Func<int>? MinLevel { get; set; }

    /// <summary>How loud the microphone is right now, in dB, or NaN while it is not listening.</summary>
    public double Level { get => Volatile.Read(ref _level); private set => Volatile.Write(ref _level, value); }
    private double _level = double.NaN;

    /// <summary>Free mic has the microphone, or waits for it. <see cref="Level"/> is not known all this time.</summary>
    public bool IsRunning { get { lock (_gate) return _run != null; } }
    public MicrophoneDevice? LastInput { get { lock (_gate) return _known?.Device; } }

    public void Start(FreeMicOptions options)
    {
        CancellationTokenSource run;
        lock (_gate)
        {
            _run?.Cancel();
            _run = run = new CancellationTokenSource();
            // Another choice in the settings is not about the missing device.
            if (_known?.Selection != options.Device) (_known, _missing) = (null, false);
        }
        _ = Task.Run(() => RunAsync(options, run));
    }

    /// <summary>
    /// Release the microphone and drop unfinished utterances without further events. A missing device is still
    /// waited for after the next start. <see cref="Forget"/> ends that.
    /// </summary>
    public void Stop()
    {
        lock (_gate)
        {
            _run?.Cancel();
            _run = null;
            Level = double.NaN;
        }
    }

    /// <summary>The user is done with free mic, so the next start opens the device of the settings.</summary>
    public void Forget() { lock (_gate) (_known, _missing) = (null, false); }

    public void Dispose() => Stop();

    private async Task RunAsync(FreeMicOptions options, CancellationTokenSource run)
    {
        var cancel = run.Token;
        // An event must not follow Stop.
        void Raise(Action action) { lock (_gate) if (!cancel.IsCancellationRequested) action(); }
        var finished = Channel.CreateUnbounded<(int Id, float[] Audio, bool CutOff)>();
        Task? finishing = null;
        try
        {
            using var detector = _createDetector();
            finishing = Task.Run(() => FinishAsync(finished.Reader, options, Raise, cancel), CancellationToken.None);
            // The device to wait for, or null to open the one of the options.
            MicrophoneDevice? device;
            MicrophoneDevice? known;
            lock (_gate) (device, known) = (_missing ? _known?.Device : null, _known?.Device);
            // It can also go while free mic is closed, for example during hold-to-talk. The default device would then be another one.
            if (device == null && known != null && !_microphone.IsConnected(known)) device = known;
            var failures = 0;
            if (device != null) Lose(device);
            while (true)
            {
                while (device != null && !_microphone.IsConnected(device))
                {
                    failures = 0;
                    await Task.Delay(CheckEvery, cancel);
                }
                MicrophoneDevice? opened = null;
                try
                {
                    await OpenAsync(device, now => opened = now);
                    return;
                }
                catch (MicrophoneDisconnectedException) when (opened != null || options.Device.Length > 0)
                {
                    failures = 0;
                    // The named input may already be absent at startup.
                    device = opened ?? new MicrophoneDevice("", options.Device);
                    Lose(device);
                }
                // A device that has just returned may need a moment.
                catch (Exception error) when (device != null && opened == null && !cancel.IsCancellationRequested && ++failures < MostFailures)
                {
                    Log.Warning($"Free mic could not reopen the microphone yet ({error.GetType().Name}: {error.Message})");
                }
                detector.Reset();
                await Task.Delay(CheckEvery, cancel);
            }

            // Returns only after a stop.
            async Task OpenAsync(MicrophoneDevice? again, Action<MicrophoneDevice> listening)
            {
                // The stream of an earlier run closes first.
                await _open.WaitAsync(cancel);
                try
                {
                    // Half a minute at the usual 50 ms per block. A stalled detector must not use more and more memory.
                    var blocks = Channel.CreateBounded<float[]>(new BoundedChannelOptions(600) { SingleReader = true });
                    var echo = new SpeakerEcho();
                    void Samples(float[] block)
                    {
                        echo.Heard(block.Length);
                        if (!blocks.Writer.TryWrite(block)) blocks.Writer.TryComplete(new IOException("The microphone audio could not be processed in time"));
                    }
                    void Lost(bool gone) => blocks.Writer.TryComplete(gone ? new MicrophoneDisconnectedException() : new IOException(MicrophoneDisconnectedException.Text));
                    using var stream = again == null ? _microphone.Listen(options.Device, Samples, Lost) : _microphone.Listen(again, Samples, Lost);
                    if (cancel.IsCancellationRequested) return;
                    // After a return only sound proves that it listens.
                    if (again != null) await blocks.Reader.WaitToReadAsync(cancel).AsTask().WaitAsync(SoundWithin, cancel);
                    var now = stream.Device;
                    listening(now);
                    lock (_gate)
                        if (!cancel.IsCancellationRequested) (_known, _missing) = ((options.Device, now), false);
                    var gated = !stream.CancelsEcho && !options.Headphones;
                    using var monitor = !stream.MayCancelEcho || options.Headphones ? null : _output.Monitor(played => echo.Played(played));
                    Log.Info($"Free mic listening device={now.Name} cancels_echo={stream.CancelsEcho} waits_for_speakers={gated} checks_echo={monitor != null} returned={again != null} voice_clarity={_microphone.VoiceClarity(now.Name).Status}");
                    Raise(() => Listening?.Invoke(now.Name));
                    await ListenAsync(blocks.Reader, finished.Writer, detector, options.Headphones ? null : echo, monitor, stream, Raise, cancel);
                }
                finally { _open.Release(); }
            }

            void Lose(MicrophoneDevice gone)
            {
                Log.Info($"Free mic waits for its microphone device={gone.Name}");
                Raise(() =>
                {
                    (_known, _missing) = ((options.Device, gone), true);
                    Level = double.NaN;
                    Disconnected?.Invoke(gone.Name);
                });
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log.Error("Free mic stopped", error);
            Raise(() => Level = double.NaN);
            Raise(() => Failed?.Invoke(error is IOException ? error.Message : $"Could not start the microphone: {error.Message}"));
        }
        finally
        {
            finished.Writer.TryComplete();
            if (finishing != null) await finishing;
        }
    }

    private async Task ListenAsync(ChannelReader<float[]> blocks, ChannelWriter<(int, float[], bool)> finished, ISpeechDetector detector,
        SpeakerEcho? echo, IOutputMonitor? monitor, IMicrophoneStream stream, Action<Action> raise, CancellationToken cancel)
    {
        var turns = new SpeechTurns();
        var gate = new LevelGate();
        var id = 0;
        var paused = false;
        var lastSound = 0L;
        var frame = new float[SpeechTurns.FrameSize];
        var filled = 0;
        var position = 0L;
        var nextCheck = 0L;
        // Windows can say that it removes the sound of the speakers without doing it.
        var leaks = false;
        var echoes = 0;
        bool IsEcho((float[] Audio, int Silence) speech, long end) => echo != null && monitor != null && echo.Explains(speech.Audio, end - speech.Silence);
        void Leaks()
        {
            leaks = true;
            Log.Warning("Free mic hears the speakers although Windows reports echo cancellation, so it waits while they play");
        }
        try
        {
            await foreach (var block in blocks.ReadAllAsync(cancel))
            {
                var start = position;
                position += block.Length;
                // Without headphones the sound of the speakers has to be removed, and this must be checked.
                var blind = echo != null && (!stream.CancelsEcho || leaks || monitor is not { Ready: true });
                if (blind || paused)
                {
                    if (_output.IsAudible) lastSound = Stopwatch.GetTimestamp();
                    var wait = blind && lastSound != 0 && Stopwatch.GetElapsedTime(lastSound) < EchoTail;
                    if (wait != paused)
                    {
                        paused = wait;
                        if (wait && turns.Active) raise(() => Rejected?.Invoke(id, "speaker audio"));
                        turns.Reset();
                        detector.Reset();
                        filled = 0;
                        raise(() => { Level = double.NaN; Paused?.Invoke(wait); });
                    }
                    if (paused) continue;
                }
                for (var offset = 0; offset < block.Length;)
                {
                    var count = Math.Min(block.Length - offset, frame.Length - filled);
                    Array.Copy(block, offset, frame, filled, count);
                    offset += count;
                    filled += count;
                    if (filled < frame.Length) break;
                    gate.Add(frame);
                    raise(() => Level = gate.Level);
                    // The detector follows the sound over time, so it has to hear quiet frames too.
                    var speech = detector.IsSpeech(frame) && gate.Passes(MinLevel?.Invoke() ?? LevelGate.Off, turns.Active);
                    var (stage, audio) = turns.Add(frame, speech);
                    frame = new float[SpeechTurns.FrameSize];
                    filled = 0;
                    var now = start + offset;
                    if (stage is SpeechStage.Ended or SpeechStage.TooLong && IsEcho(turns.Last, now))
                    {
                        Log.Info($"Free mic utterance {id} seconds={audio!.Length / 16_000.0:F1} ignored: speaker audio");
                        raise(() => Rejected?.Invoke(id, "speaker audio"));
                        // Once can be the moment that echo cancellation needs to adapt.
                        if (++echoes < 2) continue;
                        Leaks();
                        break;
                    }
                    if (stage == SpeechStage.Possible) nextCheck = now + EchoProof;
                    else if (turns.Active && now >= nextCheck)
                    {
                        nextCheck = now + EchoCheckEvery;
                        if (turns.Spoken() is var spoken && spoken.Audio.Length >= EchoProof && IsEcho(spoken, now))
                        {
                            Leaks();
                            raise(() => Rejected?.Invoke(id, "speaker audio"));
                            turns.Reset();
                            break;
                        }
                    }
                    switch (stage)
                    {
                        case SpeechStage.Possible:
                            id = Interlocked.Increment(ref _lastId);
                            raise(() => Possible?.Invoke(id));
                            break;
                        case SpeechStage.Confirmed: raise(() => Confirmed?.Invoke(id)); break;
                        case SpeechStage.TooShort: raise(() => Rejected?.Invoke(id, "")); break;
                        case SpeechStage.TooLong:
                        case SpeechStage.Ended:
                            raise(() => Ended?.Invoke(id));
                            finished.TryWrite((id, audio!, stage == SpeechStage.TooLong));
                            break;
                    }
                }
            }
        }
        catch (MicrophoneDisconnectedException)
        {
            // The rest of the sentence is missing.
            if (turns.Active) raise(() => Rejected?.Invoke(id, ""));
            if (paused) raise(() => Paused?.Invoke(false));
            throw;
        }
    }

    private async Task FinishAsync(ChannelReader<(int Id, float[] Audio, bool CutOff)> finished, FreeMicOptions options, Action<Action> raise, CancellationToken cancel)
    {
        await foreach (var (id, audio, cutOff) in finished.ReadAllAsync(CancellationToken.None))
        {
            if (cancel.IsCancellationRequested) return;
            try
            {
                var started = Stopwatch.GetTimestamp();
                string? text = null;
                var failed = false;
                try { if ((options.Model ?? options.CheckModel) is { } model) text = _transcribe(model, audio).Trim(); }
                // The audio itself is the message. Without a check it still must not be lost.
                catch (Exception error) when (options.Model == null)
                {
                    failed = true;
                    Log.Warning($"Free mic could not check utterance {id} seconds={audio.Length / 16_000.0:F1} ({error.GetType().Name})");
                }
                var own = failed && !string.IsNullOrWhiteSpace(OwnSpeech?.Invoke());
                var reason = text == null ? null : Reject(text, OwnSpeech?.Invoke() ?? "", required: options.Model != null);
                var opus = reason == null && options.Model == null ? VoiceMessage.Encode(audio) : null;
                if (reason == null && options.Model == null && opus == null) reason = "";
                Log.Info($"Free mic utterance {id} seconds={audio.Length / 16_000.0:F1} characters={text?.Length} " +
                         $"{(reason == null ? own ? "kept as a draft" : "accepted" : "ignored: " + reason)} latency_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
                if (reason != null) raise(() => Rejected?.Invoke(id, reason));
                else raise(() => Accepted?.Invoke(new Utterance(id, options.Model != null ? text! : "", opus, cutOff, own, options.Model == null ? text : null)));
            }
            catch (Exception error)
            {
                Log.Error($"Free mic could not process utterance {id} seconds={audio.Length / 16_000.0:F1}", error);
                raise(() => Rejected?.Invoke(id, "speech recognition failed"));
            }
        }
    }

    private static readonly HashSet<string> Fillers = new(StringComparer.Ordinal)
    {
        "um", "uh", "uhm", "umm", "hm", "hmm", "mm", "mmm", "mhm", "ah", "er", "erm", "eh", "huh",
        "嗯", "嗯嗯", "啊", "呃", "额", "哦", "噢", "唔", "哎", "唉", "诶", "呀",
    };

    /// <summary>Why not to send this text, or null to send it. Empty text only counts when the text itself is sent.</summary>
    internal static string? Reject(string text, string ownSpeech, bool required)
    {
        var words = Normalize(text);
        // The local models know Chinese and English. Speech in another language can come out empty.
        if (words.Length == 0) return required ? "" : null;
        if (Fillers.Contains(words)) return "";
        if (required && words.Length < 2) return "";
        return IsOwnSpeech(words, Normalize(ownSpeech)) ? "Skyreach's own voice" : null;
    }

    private static string Normalize(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    /// <summary>Most of the words were just spoken by Skyreach, in the same order. Short answers often repeat its words.</summary>
    private static bool IsOwnSpeech(string words, string own)
    {
        var shortest = words.Any(c => c >= 0x2E80) ? 6 : 16;
        if (words.Length < shortest || own.Length < shortest) return false;
        var pairs = Enumerable.Range(0, own.Length - 2).Select(i => own.Substring(i, 3)).ToHashSet();
        var total = words.Length - 2;
        return Enumerable.Range(0, total).Count(i => pairs.Contains(words.Substring(i, 3))) >= total * 0.8;
    }
}

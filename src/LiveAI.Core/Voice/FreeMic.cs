using System.Diagnostics;
using System.Threading.Channels;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Platform;
using SherpaOnnx;

namespace LiveAI.Core.Voice;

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
    private const double ShortPause = 1.5, LongPause = 3;
    private const double PauseGrowsFrom = 5, PauseGrowsUntil = 25;
    // A cough must not keep LiveAI's voice low for that long.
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

    private float[] Take()
    {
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
        var sum = 0.0;
        foreach (var sample in frame) sum += sample * sample;
        _recent[_next] = 10 * Math.Log10(sum / frame.Length);
        _next = (_next + 1) % _recent.Length;
    }

    public bool Passes(int minimum, bool speaking) => minimum <= Off || Level >= (speaking ? minimum - Trailing : minimum);
}

/// <summary>Something the user said, ready to send as audio or as text.</summary>
/// <param name="CutOff">The speech reached the limit of three minutes, so its end is missing.</param>
/// <param name="Unchecked">The local check failed and this could be LiveAI's own voice, so only the user may send it.</param>
public sealed record Utterance(int Id, string Text, byte[]? OggOpus, bool CutOff = false, bool Unchecked = false);

/// <param name="Model">The local model that writes the text to send, or null to send audio.</param>
/// <param name="CheckModel">An installed local model that checks audio before it is sent, if there is one.</param>
public sealed record FreeMicOptions(string Device, string? Model, string? CheckModel, bool Headphones);

/// <summary>
/// Keeps the microphone open and turns speech into utterances. Every event carries the ID of its utterance and
/// arrives on a worker thread, in order. An utterance ends with <see cref="Accepted"/> or <see cref="Rejected"/>.
/// </summary>
public sealed class FreeMic : IDisposable
{
    /// <summary>Speaker sound reaches the microphone a little late and fades out slowly.</summary>
    private static readonly TimeSpan EchoTail = TimeSpan.FromMilliseconds(500);

    private readonly IMicrophone _microphone;
    private readonly IAudioOutput _output;
    private readonly Func<string, float[], string> _transcribe;
    private readonly Func<ISpeechDetector> _createDetector;
    private readonly Lock _gate = new();
    private CancellationTokenSource? _run;
    private int _lastId;

    public FreeMic(IMicrophone microphone, IAudioOutput output, Func<string, float[], string> transcribe,
        Func<ISpeechDetector>? createDetector = null)
    {
        _microphone = microphone;
        _output = output;
        _transcribe = transcribe;
        _createDetector = createDetector ?? (() => new SileroDetector());
    }

    public event Action<string>? Listening;               // device
    /// <summary>The speakers are playing and their sound cannot be removed, so listening waits.</summary>
    public event Action<bool>? Paused;
    public event Action<int>? Possible;
    public event Action<int>? Confirmed;
    public event Action<int>? Ended;
    public event Action<Utterance>? Accepted;
    public event Action<int, string>? Rejected;           // reason to show, or empty
    public event Action<string>? Failed;

    /// <summary>What LiveAI has been saying aloud, to recognize its own words.</summary>
    public Func<string>? OwnSpeech { get; set; }

    /// <summary>The quietest sound that counts as speech, in dB. Read for every frame, so a change applies at once.</summary>
    public Func<int>? MinLevel { get; set; }

    /// <summary>How loud the microphone is right now, in dB, or NaN while it is not listening.</summary>
    public double Level { get => Volatile.Read(ref _level); private set => Volatile.Write(ref _level, value); }
    private double _level = double.NaN;

    public void Start(FreeMicOptions options)
    {
        CancellationTokenSource run;
        lock (_gate)
        {
            _run?.Cancel();
            _run = run = new CancellationTokenSource();
        }
        _ = Task.Run(() => RunAsync(options, run));
    }

    /// <summary>Release the microphone and drop unfinished utterances without further events.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _run?.Cancel();
            _run = null;
            Level = double.NaN;
        }
    }

    public void Dispose() => Stop();

    private async Task RunAsync(FreeMicOptions options, CancellationTokenSource run)
    {
        var cancel = run.Token;
        // An event must not follow Stop.
        void Raise(Action action) { lock (_gate) if (!cancel.IsCancellationRequested) action(); }
        // Half a minute at the usual 50 ms per block. A stalled detector must not use more and more memory.
        var blocks = Channel.CreateBounded<float[]>(new BoundedChannelOptions(600) { SingleReader = true });
        var finished = Channel.CreateUnbounded<(int Id, float[] Audio, bool CutOff)>();
        Task? finishing = null;
        try
        {
            using var detector = _createDetector();
            using var stream = _microphone.Listen(options.Device,
                block => { if (!blocks.Writer.TryWrite(block)) blocks.Writer.TryComplete(new IOException("The microphone audio could not be processed in time")); },
                () => blocks.Writer.TryComplete(new IOException("The microphone was disconnected")));
            if (cancel.IsCancellationRequested) return;
            var gated = !stream.CancelsEcho && !options.Headphones;
            Log.Info($"Free mic listening device={stream.DeviceName} cancels_echo={stream.CancelsEcho} waits_for_speakers={gated}");
            Raise(() => Listening?.Invoke(stream.DeviceName));
            finishing = Task.Run(() => FinishAsync(finished.Reader, options, Raise, cancel), CancellationToken.None);
            await ListenAsync(blocks.Reader, finished.Writer, detector, gated, Raise, cancel);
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
        bool gated, Action<Action> raise, CancellationToken cancel)
    {
        var turns = new SpeechTurns();
        var gate = new LevelGate();
        var id = 0;
        var paused = false;
        var lastSound = 0L;
        var frame = new float[SpeechTurns.FrameSize];
        var filled = 0;
        await foreach (var block in blocks.ReadAllAsync(cancel))
        {
            if (gated)
            {
                if (_output.IsAudible) lastSound = Stopwatch.GetTimestamp();
                var wait = lastSound != 0 && Stopwatch.GetElapsedTime(lastSound) < EchoTail;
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
                else raise(() => Accepted?.Invoke(new Utterance(id, options.Model != null ? text! : "", opus, cutOff, own)));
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
        return IsOwnSpeech(words, Normalize(ownSpeech)) ? "LiveAI's own voice" : null;
    }

    private static string Normalize(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    /// <summary>Most of the words were just spoken by LiveAI, in the same order. Short answers often repeat its words.</summary>
    private static bool IsOwnSpeech(string words, string own)
    {
        var shortest = words.Any(c => c >= 0x2E80) ? 6 : 16;
        if (words.Length < shortest || own.Length < shortest) return false;
        var pairs = Enumerable.Range(0, own.Length - 2).Select(i => own.Substring(i, 3)).ToHashSet();
        var total = words.Length - 2;
        return Enumerable.Range(0, total).Count(i => pairs.Contains(words.Substring(i, 3))) >= total * 0.8;
    }
}

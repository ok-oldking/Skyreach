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

    private readonly List<(float[] Audio, bool Speech)> _frames = [];
    private int _speech;
    private int _silence;
    private bool _possible;
    private bool _confirmed;
    private int _lead;
    private int _compareFrom;

    /// <summary>An utterance has started and not ended yet.</summary>
    public bool Active => _possible;
    internal int Samples => _frames.Count * FrameSize;
    internal bool EnoughSpeech => _speech >= ShortestFrames;
    internal bool EnoughSpeechSince(int sample) => _frames.Skip(sample / FrameSize).Count(frame => frame.Speech) >= ShortestFrames;

    public void Reset()
    {
        _frames.Clear();
        _speech = _silence = 0;
        _possible = _confirmed = false;
    }

    /// <summary>Add a frame. The audio of an utterance comes with the stage that ends it.</summary>
    public (SpeechStage Stage, float[]? Audio) Add(float[] frame, bool speech)
    {
        var stage = Advance(frame, speech);
        if (stage is not (SpeechStage.Ended or SpeechStage.TooLong or SpeechStage.TooShort)) return (stage, null);
        Last = Spoken();
        return (stage, Take());
    }

    // FreeMic checks the final frames against playback before taking the audio.
    internal SpeechStage Advance(float[] frame, bool speech)
    {
        _frames.Add((frame, speech));
        if (speech) { _speech++; _silence = 0; }
        else _silence++;

        if (!_possible)
        {
            // A click ends before it counts as speech.
            if (!speech) _speech = 0;
            if (_speech >= PossibleFrames)
            {
                _possible = true;
                _compareFrom = _lead = _frames.Count - _speech;
                return SpeechStage.Possible;
            }
            if (_frames.Count > LeadFrames + _speech) _frames.RemoveAt(0);
            return default;
        }
        if (!EnoughSpeech && _silence >= NoiseEndFrames) return SpeechStage.TooShort;
        if (_silence >= Frames(PauseAfter(_speech * FrameSeconds))) return SpeechStage.Ended;
        // A user who is already quiet had finished, so nothing is missing.
        if (_frames.Count >= LongestFrames) return _silence >= Frames(ShortPause) ? SpeechStage.Ended : SpeechStage.TooLong;
        if (!_confirmed && _speech >= ConfirmedFrames)
        {
            _confirmed = true;
            return SpeechStage.Confirmed;
        }
        return default;
    }

    /// <summary>The last utterance that ended, from its first to its last speech, and the samples of silence after it.</summary>
    public (float[] Audio, int Silence) Last { get; private set; } = ([], 0);

    /// <summary>The utterance so far, from its first to its last speech, at most the last ten seconds.</summary>
    public (float[] Audio, int Silence) Spoken()
    {
        var until = _frames.Count - _silence;
        var from = Math.Min(until, Math.Max(_compareFrom, until - SpeakerEcho.Longest / FrameSize));
        return (_frames[from..until].SelectMany(frame => frame.Audio).ToArray(), _silence * FrameSize);
    }

    // Keep sample positions aligned with playback. Exclude one extra frame at either
    // edge for the match's 16 ms resolution, and don't count muted frames as speech.
    internal bool MuteEcho(int from, int until)
    {
        var first = Math.Max(0, from / FrameSize - 1);
        if (first <= _lead) first = 0;
        var after = Math.Min(_frames.Count, (until + FrameSize - 1) / FrameSize + 1);
        for (var i = first; i < after; i++)
        {
            Array.Clear(_frames[i].Audio);
            _frames[i] = (_frames[i].Audio, false);
        }
        _speech = _frames.Skip(_lead).Count(frame => frame.Speech);
        var continued = _frames.Skip(after).Any(frame => frame.Speech);
        _compareFrom = after;
        return continued;
    }

    /// <summary>Drop the beginning, so that at most this much is left.</summary>
    internal void KeepLast(int samples)
    {
        var drop = _frames.Count - samples / FrameSize;
        if (drop <= 0) return;
        _frames.RemoveRange(0, drop);
        (_lead, _compareFrom) = (Math.Max(0, _lead - drop), Math.Max(0, _compareFrom - drop));
        _speech = _frames.Skip(_lead).Count(frame => frame.Speech);
        _silence = Math.Min(_silence, _frames.Count);
    }

    internal float[] Take()
    {
        var audio = new float[_frames.Count * FrameSize];
        for (var i = 0; i < _frames.Count; i++) _frames[i].Audio.CopyTo(audio, i * FrameSize);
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
/// <param name="Unchecked">This could be Skyreach's own voice or another sound of the speakers, and no check could tell, so only the user may send it.</param>
public sealed record Utterance(int Id, string Text, byte[]? OggOpus, bool CutOff = false, bool Unchecked = false, string? Transcript = null);

/// <param name="Model">The local model that writes the text to send, or null to send audio.</param>
/// <param name="CheckModel">An installed local model that checks audio before it is sent, if there is one.</param>
/// <param name="Drafts">Short words that are probably from the speakers can wait for the user. Without a place for a draft they are sent.</param>
public sealed record FreeMicOptions(string Device, string? Model, string? CheckModel, bool Headphones, bool Drafts = true)
{
    internal IVirtualMicrophone? Cable { get; init; }
}

/// <param name="Recheck">See <see cref="IMicrophoneStream.Recheck"/>.</param>
/// <param name="From">In the audio of the turn, like <paramref name="Until"/>.</param>
/// <param name="Speech">There are words in it. Without them, it does not matter that it cannot be checked.</param>
internal sealed record TurnPart(Func<SpeakerCheck>? Recheck, int From, int Until, bool Speech);

/// <summary>
/// The second pass reaches back 15 seconds. A longer turn is kept for it in parts while it goes on. They overlap by at least a
/// second, so that words on the edge are complete in one of them.
/// </summary>
internal sealed class TurnParts(Func<double, Func<SpeakerCheck>?> recheck)
{
    internal const int Step = 16_000 * 27 / 2;
    private const int Overlap = 16_000;
    /// <summary>The virtual microphone delivers its audio a little later than it was processed.</summary>
    private const double Late = 0.3;
    private readonly List<TurnPart> _parts = [];
    private int _covered;

    public void Clear()
    {
        _parts.Clear();
        _covered = 0;
    }

    /// <summary>Call for each frame of a turn, and not while its beginning can still be dropped.</summary>
    public void Follow(SpeechTurns turns) { if (turns.Samples - _covered >= Step) Add(turns); }

    private void Add(SpeechTurns turns)
    {
        // Also the last part is as long as possible. A few words alone do not tell who spoke them.
        var from = Math.Max(0, turns.Samples - Step - Overlap);
        _parts.Add(new(recheck((turns.Samples - from) / 16_000.0 + Late), from, turns.Samples, turns.EnoughSpeechSince(_covered)));
        _covered = turns.Samples;
    }

    /// <summary>All parts of a turn that has ended and still has its audio.</summary>
    public TurnPart[] Take(SpeechTurns turns)
    {
        if (turns.Samples > _covered) Add(turns);
        TurnPart[] parts = [.. _parts];
        Clear();
        return parts;
    }
}

internal sealed class MicrophoneDisconnectedException() : IOException(Text)
{
    public const string Text = "The microphone was disconnected";
}

/// <summary>
/// Keeps the microphone open and turns speech into utterances. Every event carries the ID of its utterance and
/// arrives on a worker thread, in order. An utterance ends with <see cref="Accepted"/> or <see cref="Rejected"/>.
/// While the microphone only hears the speakers, what looks like speech stays without events. Its audio is kept, so nothing is
/// missing once somebody talks, and it is checked at its end like any other utterance.
/// When the device is disconnected, the same run waits for it and continues. Any other problem ends with <see cref="Failed"/>.
/// </summary>
public sealed class FreeMic : IDisposable
{
    /// <summary>This much speech that only came from the speakers shows that their sound is not removed.</summary>
    private const int EchoProof = 16_000 * 3 / 2;
    private const int EchoCheckEvery = 16_000 / 2;
    /// <summary>What sounds like the speakers can go on for a whole reply. The check at the end reaches back 15 seconds.</summary>
    private const int MostHeld = 16_000 * 10;
    /// <summary>Someone quieter than the speakers is noticed after up to a second. The sound before that is not theirs.</summary>
    private const int HeldLead = 16_000 * 3 / 2;

    private readonly IMicrophone _microphone;
    private readonly IAudioOutput _output;
    private readonly Func<string, float[], string> _transcribe;
    private readonly Func<ISpeechDetector> _createDetector;
    private readonly Lock _gate = new();
    /// <summary>Held while a stream is open, so there is never a second one.</summary>
    private readonly SemaphoreSlim _open = new(1);
    private sealed class Capture
    {
        public readonly CancellationTokenSource Stop = new();
        public Task Completion = Task.CompletedTask;
        public volatile bool KeepDraft;
        public float[]? Draft;
    }
    private Capture? _run;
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

    /// <summary>What a phone that is the microphone says about itself, for the log. Read on a worker thread.</summary>
    internal Func<string?>? PhoneState { get; set; }

    /// <summary>How loud the microphone is right now, in dB, or NaN while it is not listening.</summary>
    public double Level { get => Volatile.Read(ref _level); private set => Volatile.Write(ref _level, value); }
    private double _level = double.NaN;

    /// <summary>Free mic has the microphone, or waits for it. <see cref="Level"/> is not known all this time.</summary>
    public bool IsRunning { get { lock (_gate) return _run != null; } }
    public MicrophoneDevice? LastInput { get { lock (_gate) return _known?.Device; } }

    public void Start(FreeMicOptions options)
    {
        lock (_gate)
        {
            _run?.Stop.Cancel();
            var run = _run = new Capture();
            // Another choice in the settings is not about the missing device.
            if (_known?.Selection != options.Device) (_known, _missing) = (null, false);
            run.Completion = Task.Run(() => RunAsync(options, run));
        }
    }

    /// <summary>
    /// Release the microphone and drop unfinished utterances without further events. A missing device is still
    /// waited for after the next start. <see cref="Forget"/> ends that.
    /// </summary>
    public void Stop()
    {
        lock (_gate)
        {
            _run?.Stop.Cancel();
            _run = null;
            Level = double.NaN;
        }
    }

    /// <summary>Stop a stalled input. Only the caller receives the unfinished speech, never Accepted.</summary>
    internal async Task<byte[]?> StopForDraftAsync()
    {
        Capture run;
        lock (_gate)
        {
            if (_run == null) return null;
            run = _run;
            run.KeepDraft = true;
            Stop();
        }
        await run.Completion.ConfigureAwait(false);
        return run.Draft is { } audio ? await Task.Run(() => VoiceMessage.Encode(audio)) : null;
    }

    /// <summary>The user is done with free mic, so the next start opens the device of the settings.</summary>
    public void Forget() { lock (_gate) (_known, _missing) = (null, false); }

    public void Dispose() => Stop();

    private async Task RunAsync(FreeMicOptions options, Capture run)
    {
        var cancel = run.Stop.Token;
        // An event must not follow Stop.
        void Raise(Action action) { lock (_gate) if (!cancel.IsCancellationRequested) action(); }
        var finished = Channel.CreateUnbounded<Finished>();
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
                    var echo = options.Headphones ? null : new SpeakerEcho();
                    void Samples(float[] block)
                    {
                        // Silence made by the cable during a stall must not finish and send a sentence.
                        if (options.Cable?.AudioStalled == true) return;
                        echo?.Heard(block.Length);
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
                    // Compare actual playback even when AEC has no aligned reference yet.
                    using var monitor = echo == null ? null : _output.Monitor(played => echo.Played(played));
                    Log.Info($"Free mic listening device={now.Name} cancels_echo={stream.CancelsEcho} checks_echo={monitor != null} returned={again != null} voice_clarity={_microphone.VoiceClarity(now.Name).Status}");
                    Raise(() => Listening?.Invoke(now.Name));
                    await ListenAsync(blocks.Reader, finished.Writer, detector, monitor == null ? null : echo, stream, Raise, run);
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

    /// <param name="Held">No event told about this utterance yet, because it sounded like the speakers.</param>
    /// <param name="Where">For the log: whether something played during it, and the way of the sound.</param>
    private sealed record Finished(int Id, float[] Audio, bool CutOff, bool Held, TurnPart[] Parts, string Where);

    private async Task ListenAsync(ChannelReader<float[]> blocks, ChannelWriter<Finished> finished, ISpeechDetector detector,
        SpeakerEcho? echo, IMicrophoneStream stream, Action<Action> raise, Capture run)
    {
        var cancel = run.Stop.Token;
        var turns = new SpeechTurns();
        var parts = new TurnParts(stream.Recheck);
        var gapBefore = stream.ReferenceGapMs;
        var gate = new LevelGate();
        var id = 0;
        var held = false;
        var confirmed = false;
        var heldAt = 0L;
        var frame = new float[SpeechTurns.FrameSize];
        var filled = 0;
        var position = 0L;
        var nextCheck = 0L;
        bool CheckEcho(long end, bool duringSpeech, out bool continued)
        {
            continued = false;
            if (echo == null) return false;
            var (audio, silence) = turns.Spoken();
            if (duringSpeech && audio.Length < EchoProof) return false;
            if (echo.Match(audio, end - silence) is not { } match) return false;
            var offset = turns.Samples - silence - audio.Length;
            continued = turns.MuteEcho(offset + match.Start, offset + match.End);
            return true;
        }
        // Playback is unknown with headphones, and when the output cannot be heard. A closed stream has no route any more.
        var route = "unknown";
        string Where()
        {
            route = stream.Route ?? route;
            var playback = echo == null ? "unknown" : echo.PlayedSince(position - turns.Samples) ? "on" : "off";
            // Since the turn was noticed. A filter that started anew counts from zero.
            var gap = stream.ReferenceGapMs is { } missing ? $" ref_gap_ms={Math.Max(0, missing - (gapBefore ?? 0))}" : "";
            return $"playback={playback} route={route}{gap}{(PhoneState?.Invoke() is { } phone ? " " + phone : "")}";
        }
        void RejectTurn(string reason, string shown = "speaker audio")
        {
            LogDrop(id, turns.Samples, reason, Where());
            turns.Reset();
            parts.Clear();
            if (!held) raise(() => Rejected?.Invoke(id, shown));
        }
        void FinishTurn(bool cutOff = false)
        {
            var where = Where();
            Log.Debug($"Free mic turn end id={id} held={held} confirmed={confirmed} cut_off={cutOff} {stream.EchoDiagnostics ?? "aec=unknown"}");
            var checks = echo == null ? [] : parts.Take(turns);
            var audio = turns.Take();
            if (!held) raise(() => Ended?.Invoke(id));
            finished.TryWrite(new(id, audio, cutOff, held, checks, where));
        }
        try
        {
            await foreach (var block in blocks.ReadAllAsync(cancel))
            {
                var start = position;
                position += block.Length;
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
                    var stage = turns.Advance(frame, speech);
                    frame = new float[SpeechTurns.FrameSize];
                    filled = 0;
                    var now = start + offset;
                    if (stage == SpeechStage.Possible) (held, confirmed, gapBefore) = (false, false, stream.ReferenceGapMs);
                    else if (stage == SpeechStage.Confirmed) confirmed = true;
                    // Somebody talks over it, or the speakers are silent and the words go on.
                    if (held && speech && turns.Active && !stream.SpeakersOnly)
                    {
                        held = false;
                        turns.KeepLast(HeldLead);
                        Log.Info($"Free mic possible id={id} held_ms={(now - heldAt) / 16} playback_paused={_output.Paused} {Where()} {stream.EchoDiagnostics ?? "aec=unknown"}");
                        raise(() => Possible?.Invoke(id));
                        if (confirmed && stage != SpeechStage.Confirmed) raise(() => Confirmed?.Invoke(id));
                    }
                    if (held) turns.KeepLast(MostHeld);
                    // The stage that ends a turn takes the rest.
                    else if (echo != null && stage is SpeechStage.None or SpeechStage.Confirmed && turns.Active) parts.Follow(turns);
                    if (stage is (SpeechStage.Ended or SpeechStage.TooLong) &&
                        CheckEcho(now, false, out _) && !turns.EnoughSpeech)
                    {
                        RejectTurn("speaker audio (end of speech)");
                        continue;
                    }
                    if (stage == SpeechStage.Possible) nextCheck = now + EchoProof;
                    else if (stage is (SpeechStage.None or SpeechStage.Confirmed) && turns.Active && now >= nextCheck)
                    {
                        nextCheck = now + EchoCheckEvery;
                        if (CheckEcho(now, true, out var continued) && !continued)
                        {
                            if (turns.EnoughSpeech) FinishTurn();
                            else RejectTurn("speaker audio (during speech)");
                            continue;
                        }
                    }
                    switch (stage)
                    {
                        case SpeechStage.Possible:
                            id = Interlocked.Increment(ref _lastId);
                            // Before anything shows a recording or pauses a reply.
                            if (held = echo != null && stream.SpeakersOnly)
                            {
                                heldAt = now;
                                Log.Info($"Free mic held id={id} sounds like the speakers {Where()} {stream.EchoDiagnostics ?? "aec=unknown"}");
                                break;
                            }
                            Log.Info($"Free mic possible id={id} playback_paused={_output.Paused} {Where()} {stream.EchoDiagnostics ?? "aec=unknown"}");
                            raise(() => Possible?.Invoke(id));
                            break;
                        case SpeechStage.Confirmed: if (!held) raise(() => Confirmed?.Invoke(id)); break;
                        case SpeechStage.TooShort: RejectTurn("too little speech", ""); break;
                        case SpeechStage.TooLong:
                        case SpeechStage.Ended:
                            FinishTurn(stage == SpeechStage.TooLong);
                            break;
                    }
                }
            }
        }
        catch (MicrophoneDisconnectedException)
        {
            // The rest of the sentence is missing.
            if (turns.Active) RejectTurn("microphone disconnected", "");
            throw;
        }
        finally
        {
            if (turns.Active && run.KeepDraft && !held && turns.EnoughSpeech)
            {
                run.Draft = turns.Take();
                Log.Info($"Free mic utterance {id} seconds={run.Draft.Length / 16_000.0:F1} interrupted, draft only");
            }
            else if (turns.Active) LogDrop(id, turns.Samples, cancel.IsCancellationRequested ? "stopped" : "capture failed", Where());
        }
    }

    private static void LogDrop(int id, int samples, string reason, string where) =>
        Log.Info($"Free mic utterance {id} seconds={samples / 16_000.0:F1} {where} ignored: {reason}");

    private async Task FinishAsync(ChannelReader<Finished> finished, FreeMicOptions options, Action<Action> raise, CancellationToken cancel)
    {
        await foreach (var (id, audio, cutOff, held, parts, where) in finished.ReadAllAsync(CancellationToken.None))
        {
            if (cancel.IsCancellationRequested)
            {
                LogDrop(id, audio.Length, "stopped before recognition", where);
                continue;
            }
            try
            {
                // Words in a part that cannot be checked could be the user's, whatever is in the others.
                var compare = parts.Length > 0 && !parts.Any(part => part.Recheck == null && part.Speech);
                var person = new PersonCheck(this, id, compare ? parts : [], audio);
                if (compare && !person.FindSpeech())
                {
                    LogDrop(id, audio.Length, "speaker audio (second pass)", where);
                    if (!held) raise(() => Rejected?.Invoke(id, "speaker audio"));
                    continue;
                }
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
                // The PC played something during these words.
                string? echo = null;
                if (reason == null && text != null && compare)
                {
                    if (Normalize(text).Length == 0) echo = "speaker audio (no words)";
                    else
                    {
                        var words = person.CompareWords((options.Model ?? options.CheckModel)!, text);
                        if (words == HeardWords.Speakers) echo = "speaker audio (same words)";
                        // It was never louder than the speakers either. Quiet words of the user look the same, so they decide.
                        own |= words == HeardWords.Unsure && held && options.Drafts;
                    }
                }
                if (echo != null)
                {
                    LogDrop(id, audio.Length, echo, where);
                    if (!held) raise(() => Rejected?.Invoke(id, "speaker audio"));
                    continue;
                }
                var opus = reason == null && options.Model == null ? VoiceMessage.Encode(audio) : null;
                if (reason != null || options.Model == null && opus == null)
                {
                    LogDrop(id, audio.Length, reason switch
                    {
                        null => "audio encoding failed",
                        "" => "empty, short or filler transcript",
                        _ => reason
                    }, where);
                    if (!held) raise(() => Rejected?.Invoke(id, reason ?? ""));
                    continue;
                }
                var delivered = false;
                raise(() =>
                {
                    delivered = true;
                    if (held)
                    {
                        Possible?.Invoke(id);
                        Ended?.Invoke(id);
                    }
                    Log.Info($"Free mic utterance {id} seconds={audio.Length / 16_000.0:F1} characters={text?.Length} " +
                             $"{(own ? "kept as a draft" : "accepted")} latency_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} {where}");
                    Accepted?.Invoke(new Utterance(id, options.Model != null ? text! : "", opus, cutOff, own, options.Model == null ? text : null));
                });
                if (!delivered) LogDrop(id, audio.Length, "stopped during recognition", where);
            }
            catch (Exception error)
            {
                Log.Error($"Free mic utterance {id} seconds={audio.Length / 16_000.0:F1} ignored: speech recognition failed ({error.GetType().Name})");
                if (!held) raise(() => Rejected?.Invoke(id, "speech recognition failed"));
            }
        }
    }

    /// <summary>What the words of a turn say about who spoke them.</summary>
    internal enum HeardWords { Speakers, Other, Unsure }

    /// <summary>
    /// Looks for a person in the parts of one turn that the PC played something in. Only when each part is nothing but the
    /// speakers, the turn is too. The parts are checked one after the other until one has a person, which is usually the first.
    /// </summary>
    internal sealed class PersonCheck(FreeMic mic, int id, TurnPart[] parts, float[] audio)
    {
        private int _part = -1;
        private SpeakerCheck? _check;
        private string Name => parts.Length == 1 ? $"id={id}" : $"id={id} part={_part + 1}/{parts.Length}";

        /// <summary>Go to the next part with speech after the second pass. False when there is none.</summary>
        public bool FindSpeech()
        {
            while (++_part < parts.Length)
                if (parts[_part].Recheck is { } recheck && mic.StillSpeech(Name, recheck, out _check)) return true;
            return false;
        }

        /// <summary>Start at the part that <see cref="FindSpeech"/> found.</summary>
        public HeardWords CompareWords(string model, string text)
        {
            do
            {
                // The second pass failed.
                if (_check == null) return HeardWords.Other;
                var heard = mic.CompareWords(Name, model, parts.Length == 1 ? text : null, audio.AsMemory(parts[_part].From..parts[_part].Until), _check);
                if (heard != HeardWords.Speakers) return heard;
            }
            while (FindSpeech());
            return HeardWords.Speakers;
        }
    }

    /// <summary>
    /// The echo filter needs some seconds to learn a room and lets speech from the speakers through until then. A person is
    /// still there when the same audio passes a filter that has learned it. The same measure of speech as for a turn applies.
    /// </summary>
    private bool StillSpeech(string name, Func<SpeakerCheck> recheck, out SpeakerCheck? check)
    {
        check = null;
        try
        {
            var started = Stopwatch.GetTimestamp();
            check = recheck();
            var audio = check.Voice;
            using var detector = _createDetector();
            var speech = HasSpeech(audio, detector, MinLevel?.Invoke() ?? LevelGate.Off);
            Log.Info($"Free mic second pass {name} speech={speech} latency_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
            return speech;
        }
        // Better an echo too many than something the user said too few.
        catch (Exception error)
        {
            Log.Warning($"Free mic could not check utterance {name} for echo ({error.GetType().Name}: {error.Message})");
            return true;
        }
    }

    /// <summary>
    /// Some echo stays after the second pass, for example when the phone changes its level all the time. It can be told by its
    /// words: they are the ones that the PC played. What a person says over it is in the cleaned audio and has other words.
    /// </summary>
    /// <param name="text">The words of a turn that is checked as a whole, or null for a part of a long one.</param>
    private HeardWords CompareWords(string name, string model, string? text, ReadOnlyMemory<float> audio, SpeakerCheck check)
    {
        try
        {
            var started = Stopwatch.GetTimestamp();
            var words = Normalize(_transcribe(model, check.Voice));
            if (words.Length == 0) words = Normalize(text ?? _transcribe(model, audio.ToArray()));
            var played = Normalize(_transcribe(model, check.Played));
            var heard =
                // As for a whole turn: sound without words while the PC plays something is not the user.
                words.Length == 0 ? HeardWords.Speakers :
                // In many words of the speakers, a few of the user are less than what the comparison allows for mistakes.
                IsOwnSpeech(words, played) && (text != null || !HasOtherWords(words, played)) ? HeardWords.Speakers :
                // One word that was recognized wrong decides about a short sentence.
                played.Length > 0 && words.Length < 3 * Shortest(words) ? HeardWords.Unsure : HeardWords.Other;
            Log.Info($"Free mic speaker words {name} heard={words.Length} played={played.Length} same={heard == HeardWords.Speakers} latency_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
            return heard;
        }
        catch (Exception error)
        {
            Log.Warning($"Free mic could not compare utterance {name} with the speakers ({error.GetType().Name})");
            return HeardWords.Unsure;
        }
    }

    internal static bool HasSpeech(float[] audio, ISpeechDetector detector, int minLevel)
    {
        var turns = new SpeechTurns();
        var gate = new LevelGate();
        for (var i = 0; i + SpeechTurns.FrameSize <= audio.Length; i += SpeechTurns.FrameSize)
        {
            var frame = audio[i..(i + SpeechTurns.FrameSize)];
            gate.Add(frame);
            if (turns.Advance(frame, detector.IsSpeech(frame) && gate.Passes(minLevel, turns.Active)) == SpeechStage.TooShort) turns.Reset();
            else if (turns.Active && turns.EnoughSpeech) return true;
        }
        return false;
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

    internal static string Normalize(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    /// <summary>Most of the words were just spoken by Skyreach or another app, in the same order. Short answers often repeat its words.</summary>
    internal static bool IsOwnSpeech(string words, string own)
    {
        var shortest = Shortest(words);
        if (words.Length < shortest || own.Length < shortest) return false;
        var total = words.Length - 2;
        return Known(words, own).Count(known => known) >= total * 0.8;
    }

    /// <summary>In a row, and more than one word that was recognized wrong.</summary>
    internal static bool HasOtherWords(string words, string own)
    {
        int run = 0, longest = 0;
        foreach (var known in Known(words, own)) longest = Math.Max(longest, run = known ? 0 : run + 1);
        return longest >= Shortest(words);
    }

    private static int Shortest(string words) => words.Any(c => c >= 0x2E80) ? 6 : 16;

    /// <summary>For each three characters in a row, whether they are also in the other text.</summary>
    private static IEnumerable<bool> Known(string words, string own)
    {
        var pairs = Enumerable.Range(0, Math.Max(0, own.Length - 2)).Select(i => own.Substring(i, 3)).ToHashSet();
        return Enumerable.Range(0, Math.Max(0, words.Length - 2)).Select(i => pairs.Contains(words.Substring(i, 3)));
    }
}

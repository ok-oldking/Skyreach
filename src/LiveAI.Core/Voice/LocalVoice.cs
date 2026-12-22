using System.Threading.Channels;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Platform;

namespace LiveAI.Core.Voice;

public interface ISpeechSynthesizer
{
    int SampleRate { get; }
    string Device { get; }
    (bool Ok, string Message) Status();
    Task EnsureStartedAsync(CancellationToken ct);
    IAsyncEnumerable<float[]> SynthesizeAsync(string text, CancellationToken ct);
}

public interface ISystemVoice : ISpeechSynthesizer
{
    string Id { get; }
    string Language { get; }
}

public sealed record CodexReadTarget(string ThreadId, string Title, string Reply, string? Project = null);

public interface ICodexReadAloud
{
    /// <summary>Wait for Desktop playback. Return an error for the overlay, or null on success.</summary>
    string? Read(CodexReadTarget target, Action started, CancellationToken cancel);

    /// <summary>
    /// Read lines as they arrive, until the channel completes. <paramref name="reply"/> finishes with the turn,
    /// for a reader that needs the whole reply. <paramref name="progress"/> gets the text being read and how much
    /// of it was heard. That is NaN from Desktop, which does not report its position.
    /// </summary>
    string? ReadLines(ChannelReader<string> lines, Task<CodexReadTarget> reply, Action started,
        Action<string, double> progress, CancellationToken cancel)
    {
        var target = reply.WaitAsync(cancel).GetAwaiter().GetResult();
        return Read(target, () => { started(); progress(target.Reply, double.NaN); }, cancel);
    }

    /// <summary>A reply is coming. Connect in the background so it can be read sooner.</summary>
    void Prepare() { }

    /// <summary>The user speaks. Stop a voice that <see cref="IAudioOutput.Paused"/> cannot hold back.</summary>
    void Interrupt() { }
}

/// <summary>
/// Reads a reply aloud while it is still being written: finished sentences are queued as they
/// appear and audio chunks go straight to the same buffered playback stream.
/// </summary>
public sealed class LocalVoice : IDisposable
{
    private ISpeechSynthesizer? _server;
    private ICodexReadAloud? _desktop;
    private readonly IAudioOutput _output;
    private readonly object _gate = new();

    // The newest one. Those that have to end before it are behind Session.Waiting.
    private Session? _session;
    private int _reply;
    private CancellationTokenSource? _preload;

    public event Action<string>? Started;                 // status message
    public event Action<string, double>? Progress;         // full text, fraction
    public event Action<bool, string>? Completed;         // success, message

    public LocalVoice(ISpeechSynthesizer? server, IAudioOutput output)
    {
        _server = server;
        _output = output;
    }

    public bool IsPlaying { get { lock (_gate) return _session is { Finished: false }; } }

    private HeardSpeech? _heard;
    /// <summary>What was last heard of a reply in the open chat. Stays after the voice stops. Null when that is not known.</summary>
    public HeardSpeech? Heard { get { lock (_gate) return _heard; } }

    /// <summary>Another chat is open. A voice that still reads the old one does not count for it.</summary>
    public void ForgetHeard()
    {
        lock (_gate)
        {
            _heard = null;
            for (var session = _session; session != null; session = session.Waiting) session.IsReply = false;
        }
    }

    /// <param name="characters">How much of the text was heard, or null if the voice does not report it.</param>
    private void Hear(Session session, string text, int? characters)
    {
        lock (_gate)
        {
            if (!session.IsReply || session.Stopped) return;
            // Older words are no longer the last ones that the user heard.
            if (characters is not { } count) _heard = null;
            else if (count > 0 && (_heard is not { } last || last.Source != session || count > last.Characters))
                _heard = new(session, text, Math.Min(count, text.Length), DateTime.UtcNow);
        }
    }

    public void SetSynthesizer(ISpeechSynthesizer? server, ICodexReadAloud? desktop = null)
    {
        bool stopped;
        lock (_gate)
        {
            if (_server == server && _desktop == desktop) return;
            _desktop = desktop;
            stopped = _session is { Finished: false };
            _session?.Stop();
            _session = null;
            _preload?.Cancel();
            _preload?.Dispose();
            _preload = null;
            _server = server;
        }
        if (stopped) Completed?.Invoke(false, "Stopped");
    }

    /// <summary>Warm the model in the background so the first reply speaks sooner.</summary>
    public void Preload()
    {
        lock (_gate)
        {
            if (_server is not { } server) return;
            var ct = (_preload ??= new()).Token;
            _ = Task.Run(() => PreloadAsync(server, ct), ct);
        }
    }

    private static async Task PreloadAsync(ISpeechSynthesizer server, CancellationToken ct)
    {
        try
        {
            if (server.Status().Ok) await server.EnsureStartedAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or HttpRequestException)
        {
            Log.Warning($"Voice preload skipped: {error.Message}");
        }
    }

    /// <summary>Forget the previous reply; the next update starts a new one.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _session?.Stop();
            _session = null;
        }
    }

    /// <summary>Stop speaking at once.</summary>
    public void Stop() => Reset();

    /// <summary>What comes now belongs to another reply. It is read after what is left of the ones before.</summary>
    public void NextReply()
    {
        lock (_gate)
        {
            _session?.EndEarly();
            _reply++;
        }
    }

    /// <summary>The newest reply. See <see cref="NextReply"/>.</summary>
    public int Reply { get { lock (_gate) return _reply; } }

    /// <summary>The reply being read now or last. An earlier one can still be read while the newest is written.</summary>
    public int ReplyBeingRead
    {
        get
        {
            lock (_gate)
            {
                var session = _session;
                while (session?.Waiting is { } before) session = before;
                return session?.Reply ?? _reply;
            }
        }
    }

    /// <summary>Do not read the newest reply. What is left of the ones before stays.</summary>
    public void DropReply()
    {
        lock (_gate)
            while (_session is { } session && session.Reply == _reply) _session = session.Drop(session.Waiting);
    }

    /// <summary>The user speaks. Codex Desktop cannot pause, so it has to stop.</summary>
    public void InterruptDesktop()
    {
        lock (_gate) _desktop?.Interrupt();
    }

    private bool HasEarlierReply => _session is { } session && session.Reply != _reply;

    /// <summary>What a new session waits for. Within one reply, it replaces the session before it.</summary>
    private Session? EarlierReply()
    {
        if (HasEarlierReply) return LastSpoken();
        _session?.Stop();
        return null;
    }

    public void PrepareCodexReply()
    {
        lock (_gate) _desktop?.Prepare();
    }

    /// <summary>Read only through Codex, even if a local voice is installed. True if lines of it were already being read.</summary>
    public bool ReadCodexReply(CodexReadTarget target)
    {
        lock (_gate)
        {
            if (!HasEarlierReply && _session is { TakesLines: true } lines)
            {
                lines.EndLines(target);
                return true;
            }
            _session = new Session(this, null, target.Reply, _desktop, target, after: EarlierReply());
            return false;
        }
    }

    /// <summary>
    /// Read a line while the reply is being written. <see cref="ReadCodexReply"/> ends the reply, and reads
    /// the final message only when no line was part of the answer. False if reading this reply already failed.
    /// </summary>
    public bool ReadCodexLine(string line, bool answer)
    {
        lock (_gate)
        {
            if (HasEarlierReply || _session is not { TakesLines: true })
                _session = new Session(this, null, "", _desktop, readsLines: true, after: EarlierReply());
            _session.AddLine(line, answer);
            return !_session.Finished;
        }
    }

    /// <summary>
    /// Speak a proactive hint with the Codex voice. It belongs to no chat, so Codex Desktop cannot read it and a
    /// failure must not disturb its window. False without a Codex voice.
    /// </summary>
    public bool ReadCodexHint(string text)
    {
        lock (_gate)
        {
            if (_desktop == null) return false;
            _session?.Stop();
            _session = new Session(this, null, "", _desktop, readsLines: true) { IsReply = false };
            _session.AddLine(text, answer: true);
            _session.EndEarly();
            return true;
        }
    }

    /// <summary>Speak a short status line, such as an error, before or instead of a reply.</summary>
    public void Announce(string message)
    {
        lock (_gate)
        {
            if (_server is null) return;
            if (_session is { Finished: false, IsEarly: false, Closed: false } session)
            {
                // This line is not part of the text, so positions after it are wrong.
                session.IsReply = false;
                session.Enqueue(message);
            }
            else
            {
                _session = new Session(this, _server, message, after: LastSpoken()) { IsReply = false };
                _session.Enqueue(message);
                _session.Close();
            }
        }
    }

    /// <summary>
    /// Speak a message such as "I'll look that up" while the answer is still to come. Each one ends by itself. The
    /// next one waits for it, and replaces one that still waits.
    /// </summary>
    public void ReadEarlyMessage(string text)
    {
        lock (_gate)
        {
            if (_server is null || !HasEarlierReply && _session is { Finished: false, IsEarly: false }) return;
            _session = new Session(this, _server, text, after: LastSpoken(), early: true);
            foreach (var sentence in SpeechText.CompletedSentences(text, final: true).Sentences) _session.Enqueue(sentence);
            _session.Close();
        }
    }

    /// <summary>True while only a message from before the answer is read.</summary>
    public bool IsReadingEarlyMessage { get { lock (_gate) return _session is { Finished: false, IsEarly: true }; } }

    /// <summary>The session to wait for. An early message that has not started is dropped, as something newer takes its place.</summary>
    private Session? LastSpoken()
    {
        if (_session is not { Finished: false } last) return null;
        return last is { IsEarly: true, Waiting: { } before } ? last.Drop(before) : last;
    }

    /// <summary>The reply so far. Shorter temporary snapshots are ignored; final closes the queue.</summary>
    public void Update(string text, bool final)
    {
        // A trailing blank line commits a complete phrase, even without punctuation.
        text = text.TrimStart();
        lock (_gate)
        {
            if (_server is null) return;
            if (!HasEarlierReply && _session is { IsEarly: true } && text.Length == 0) return;
            if (HasEarlierReply || _session is { IsEarly: true })
                _session = new Session(this, _server, text, after: LastSpoken());
            _session ??= new Session(this, _server, text);
            _session.Update(text, final);
        }
    }

    public void Dispose() => SetSynthesizer(null);

    private sealed class Session
    {
        private readonly LocalVoice _owner;
        private readonly ISpeechSynthesizer? _server;
        private readonly Channel<string> _sentences = Channel.CreateUnbounded<string>();
        private readonly CancellationTokenSource _cancel = new();
        private readonly Dictionary<string, int> _seen = new();
        private string _longest = "";
        private string _tentativeKey = "";
        private string _fullText;
        private int _spokenCharacters;
        private bool _closed;

        public bool Finished { get; private set; }
        public bool Closed => _closed;
        /// <summary>The reply that this belongs to.</summary>
        public int Reply { get; }
        public bool IsEarly { get; }
        /// <summary>It reads the assistant's words in the open chat, not a hint or a status line. Guarded by the owner's gate.</summary>
        public bool IsReply { get; set; } = true;
        public bool Stopped => _cancel.IsCancellationRequested;
        /// <summary>The session that has to end before this one speaks. Guarded by the owner's gate.</summary>
        public Session? Waiting { get; private set; }
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Session? Drop(Session? before)
        {
            Waiting = null; // The one before it keeps speaking.
            Stop();
            return before;
        }

        public Session(LocalVoice owner, ISpeechSynthesizer? server, string text,
            ICodexReadAloud? desktop = null, CodexReadTarget? target = null, bool readsLines = false,
            Session? after = null, bool early = false)
        {
            Waiting = after;
            IsEarly = early;
            Reply = owner._reply;
            _owner = owner;
            _server = server;
            _fullText = text;
            _readsLines = readsLines;
            _ = target != null || readsLines ? Task.Run(() => ReadDesktop(desktop, target)) : Task.Run(RunAsync);
        }

        /// <summary>
        /// The Codex voice is reading a reply that is still being written. If only an early message was lost to an
        /// error, the answer gets a new session. A failed answer is not started again.
        /// </summary>
        public bool TakesLines => _readsLines && !_closed && (_hasAnswer || !Finished);
        private readonly bool _readsLines;
        private bool _hasAnswer;
        private readonly TaskCompletionSource<CodexReadTarget> _codexReply = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void AddLine(string line, bool answer)
        {
            _hasAnswer |= answer;
            Enqueue(line);
        }

        public void EndLines(CodexReadTarget target)
        {
            if (!_hasAnswer)
                foreach (var passage in CodexReadAloud.Passages(target.Reply)) Enqueue(passage);
            _codexReply.TrySetResult(target);
            Close();
        }

        /// <summary>Nothing more comes, and there is no finished Codex reply. What was queued is still read.</summary>
        public void EndEarly()
        {
            if (_closed) return;
            if (!_readsLines) { Update(_longest, final: true); return; }
            _codexReply.TrySetException(new InvalidOperationException("There is no Codex reply to fall back to."));
            _ = _codexReply.Task.Exception; // Only read when the voice session fails.
            Close();
        }

        /// <summary>Wait until the session before this one has ended.</summary>
        private async Task WaitForTurnAsync(CancellationToken ct)
        {
            Session? before;
            lock (_owner._gate) before = Waiting;
            if (before == null) return;
            await before._ended.Task.WaitAsync(ct);
            lock (_owner._gate) Waiting = null;
            ct.ThrowIfCancellationRequested();
        }

        public void Enqueue(string sentence) => _sentences.Writer.TryWrite(sentence);

        public void Close()
        {
            _closed = true;
            _sentences.Writer.TryComplete();
        }

        public void Stop()
        {
            Waiting?.Stop();
            // Signal synchronously, but keep device shutdown off the UI thread.
            _ = _cancel.CancelAsync();
            Close();
        }

        public void Update(string text, bool final)
        {
            if (_closed) return;
            if (text.Length == 0) { if (final) Close(); return; }
            if (!final && text.Length < _longest.Length) return;
            // A token inside an unfinished sentence cannot queue any new speech. Recheck the
            // previous character too, since a trailing decimal point may now end a sentence.
            var unchangedSentences = !final && text.StartsWith(_longest, StringComparison.Ordinal)
                && text.AsSpan(Math.Max(0, _longest.Length - 1)).IndexOfAny(".!?。！？\n") < 0;
            _longest = text;
            _fullText = text.TrimEnd();
            if (unchangedSentences) return;
            var (sentences, consumed) = SpeechText.CompletedSentences(text, final);
            // Count occurrences across revisions instead of re-queuing whenever an earlier
            // sentence changes; a repeated sentence still gets its own occurrence.
            var occurrences = new Dictionary<string, int>();
            foreach (var sentence in sentences)
            {
                var key = SpeechText.Key(sentence);
                occurrences[key] = occurrences.GetValueOrDefault(key) + 1;
                if (occurrences[key] <= _seen.GetValueOrDefault(key)) continue;
                // A snapshot can end inside closing punctuation ("Ready?" before the quote);
                // that sentence was queued already, so its completed form is not read again.
                if (_tentativeKey.Length > 0 && _seen.GetValueOrDefault(_tentativeKey) > 0
                    && key.Length > _tentativeKey.Length && key.StartsWith(_tentativeKey, StringComparison.Ordinal)
                    && key[_tentativeKey.Length..].All(c => SpeechText.SentenceClosingCharacters.Contains(c)))
                {
                    _seen[_tentativeKey]--;
                    _seen[key] = _seen.GetValueOrDefault(key) + 1;
                    _tentativeKey = "";
                    continue;
                }
                _seen[key] = _seen.GetValueOrDefault(key) + 1;
                Enqueue(sentence);
            }
            _tentativeKey = sentences.Count > 0 && !final && consumed == text.Length ? SpeechText.Key(sentences[^1]) : "";
            if (final) Close();
        }

        private void ReadDesktop(ICodexReadAloud? desktop, CodexReadTarget? target)
        {
            var ct = _cancel.Token;
            void Started()
            {
                if (ct.IsCancellationRequested) return;
                _owner.Started?.Invoke("Codex Read Aloud");
            }
            void Progress(string text, double fraction)
            {
                if (ct.IsCancellationRequested) return;
                _owner.Hear(this, text, double.IsNaN(fraction) ? null : (int)Math.Round(fraction * text.Length));
                _owner.Progress?.Invoke(text, Math.Min(fraction, 0.99));
            }

            string? error;
            try
            {
                ct.ThrowIfCancellationRequested();
                WaitForTurnAsync(ct).GetAwaiter().GetResult();
                if (target == null)
                    error = desktop == null ? "Open this chat in Codex Desktop to use Read Aloud."
                        : desktop.ReadLines(_sentences.Reader, _codexReply.Task, Started, Progress, ct);
                else if (string.IsNullOrWhiteSpace(target.Reply))
                    error = "Codex Read Aloud needs a text reply.";
                else if (desktop == null || string.IsNullOrWhiteSpace(target.ThreadId))
                    error = "Open this chat in Codex Desktop to use Read Aloud.";
                else
                {
                    EndLines(target);
                    error = desktop.ReadLines(_sentences.Reader, _codexReply.Task, Started, Progress, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // Accessibility calls can fail with almost any type. The overlay must still leave the reading state.
                Log.Warning($"Codex Read Aloud failed ({ex.GetType().Name}).");
                error = "Codex Read Aloud could not play this reply.";
            }
            if (ct.IsCancellationRequested) return;
            if (error != null) Log.Warning(error);
            Finish(error == null, error ?? "Codex Read Aloud");
        }

        private async Task RunAsync()
        {
            var ct = _cancel.Token;
            var reader = _sentences.Reader;
            IAudioStream? stream = null;
            CancellationTokenRegistration abort = default;
            var audioGate = new Lock();
            bool aborted = false;
            void AbortPlayback()
            {
                lock (audioGate)
                {
                    if (aborted) return;
                    aborted = true;
                    stream?.Abort();
                }
            }

            // Seconds of audio written and characters they cover, to report progress by playback.
            var marks = new List<(double Seconds, int Characters)> { (0, 0) };
            double writtenSeconds = 0;
            var sentenceEnd = 0;
            var charactersPerSecond = 0.0;
            using var progressStop = new CancellationTokenSource();
            Task? progressLoop = null;
            (bool Success, string Message) result = (false, "Playback stopped");

            try
            {
                if (_server == null) throw new InvalidOperationException("No local reader selected.");
                await WaitForTurnAsync(ct);
                await foreach (var sentence in reader.ReadAllAsync(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    lock (marks)
                    {
                        // Whitespace between sentences is not part of them.
                        var from = _fullText.IndexOf(sentence, Math.Min(sentenceEnd, _fullText.Length), StringComparison.Ordinal);
                        sentenceEnd = (from < 0 ? sentenceEnd : from) + sentence.Length;
                        // Local voices do not report words, so estimate them within each sentence.
                        charactersPerSecond = marks[^1].Seconds > 0 ? marks[^1].Characters / marks[^1].Seconds
                            : sentence.Any(c => c >= 0x2E80) ? 4.5 : 14;
                    }
                    await foreach (var chunk in _server.SynthesizeAsync(sentence, ct))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (chunk.Length == 0) continue;
                        if (stream is null)
                        {
                            stream = _owner._output.Open(_server.SampleRate);
                            // A local engine may be inside a blocking synthesis call for
                            // the next phrase when the user interrupts buffered speech.
                            var playing = stream;
                            abort = ct.Register(AbortPlayback);
                            ct.ThrowIfCancellationRequested();
                            _owner.Started?.Invoke($"Playing with {_server.Device}…");
                            progressLoop = Task.Run(async () =>
                            {
                                var characters = 0;
                                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
                                while (await timer.WaitForNextTickAsync(progressStop.Token))
                                {
                                    if (ct.IsCancellationRequested) break;
                                    lock (marks) characters = Math.Max(characters, Heard(playing.PlayedSeconds));
                                    _owner.Hear(this, _fullText, characters);
                                    _owner.Progress?.Invoke(_fullText, Math.Min(characters / (double)Math.Max(1, _fullText.Length), 0.99));
                                }
                            }, CancellationToken.None);
                        }
                        lock (audioGate)
                        {
                            ct.ThrowIfCancellationRequested();
                            stream.Write(chunk);
                        }
                        writtenSeconds += chunk.Length / (double)stream.SampleRate;
                    }
                    _spokenCharacters += sentence.Length;
                    lock (marks) marks.Add((writtenSeconds, sentenceEnd));
                }
                ct.ThrowIfCancellationRequested();
                if (stream is not null) await stream.DrainAsync(ct);
                result = (true, "Local voice finished");
            }
            catch (OperationCanceledException)
            {
                AbortPlayback();
                result = (false, "Playback stopped");
            }
            catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException
                                              or HttpRequestException or GpuFailureException or InvalidDataException)
            {
                Log.Error("Local voice failed", error);
                AbortPlayback();
                result = (false, $"Local voice failed: {error.Message}");
            }
            finally
            {
                // Stop the progress loop before reporting the end, so no late progress update
                // arrives after Completed and marks the reply as still being read.
                abort.Dispose();
                progressStop.Cancel();
                if (progressLoop is not null)
                {
                    try { await progressLoop; }
                    catch (OperationCanceledException) when (progressStop.IsCancellationRequested) { }
                }
                stream?.Dispose();
            }
            if (result.Success)
            {
                if (stream != null) _owner.Hear(this, _fullText, _fullText.Length);
                _owner.Progress?.Invoke(_fullText, 1);
            }
            Log.Info($"{result.Message} characters={_spokenCharacters}");
            Finish(result.Success, result.Message);

            int Heard(double played)
            {
                var next = marks.FindIndex(m => m.Seconds > played);
                if (next < 0) // This sentence is still being synthesized, so its length is unknown.
                    // An estimate must not claim its end.
                    return Math.Min(Math.Max(marks[^1].Characters, sentenceEnd - 1), marks[^1].Characters + (int)((played - marks[^1].Seconds) * charactersPerSecond));
                var (start, end) = (marks[Math.Max(0, next - 1)], marks[next]);
                return start.Characters + (int)((end.Characters - start.Characters) * (played - start.Seconds) / (end.Seconds - start.Seconds));
            }
        }

        private void Finish(bool success, string message)
        {
            if (Finished) return;
            Finished = true;
            // Reset has already detached this session. Its cancellation may finish
            // after the next reply starts playing.
            if (!_cancel.IsCancellationRequested) _owner.Completed?.Invoke(success, message);
            _ended.TrySetResult();
        }
    }
}

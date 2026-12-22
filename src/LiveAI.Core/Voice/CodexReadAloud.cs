using System.Threading.Channels;
using LiveAI.Core.Chat;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Platform;

namespace LiveAI.Core.Voice;

/// <summary>
/// Reads Codex replies through a direct voice session, and through Codex Desktop's own button
/// when that session cannot start.
/// </summary>
public sealed class CodexReadAloud : ICodexReadAloud, IDisposable
{
    // Opened when a message is sent, so a short reply is spoken without the connection delay.
    // An open session may count toward the account's voice use, so an unused one is closed.
    internal static TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);
    internal static TimeSpan RetryAfter = TimeSpan.FromMinutes(5);
    // The voice arrives in real time. A short lead hides uneven delivery.
    private const double LeadSeconds = 0.2;
    // The transcript of a word arrives this long before its audio. Measured with Codex 0.179.
    private const double WordsAhead = 0.4;
    internal static int LongestPassage = 1200;

    private readonly Func<CancellationToken, Task<CodexSpeech>> _start;
    private readonly IAudioOutput _output;
    private readonly ICodexReadAloud? _fallback;
    private readonly Lock _gate = new();
    private Prepared? _prepared;
    private long _retryAt = long.MinValue;
    private bool _disposed;
    private CancellationTokenSource? _desktop;

    public CodexReadAloud(Func<string?> findCodex, IAudioOutput output, ICodexReadAloud? fallback)
        : this(async token => await CodexAppServer.StartAsync(token, findCodex()), () => new RtcAudioCall(), output, fallback) { }

    internal CodexReadAloud(Func<CancellationToken, Task<ICodexAppServer>> connect, Func<IAudioCall> createCall,
        IAudioOutput output, ICodexReadAloud? fallback)
    {
        _start = token => CodexSpeech.StartAsync(connect, createCall, token);
        _output = output;
        _fallback = fallback;
    }

    private sealed class Prepared(Func<CancellationToken, Task<CodexSpeech>> start)
    {
        private readonly CancellationTokenSource _cancel = new();
        public Task<CodexSpeech> Speech { get; private set; } = null!;
        public Prepared Start()
        {
            Speech = Task.Run(() => start(_cancel.Token));
            return this;
        }
        public bool Usable => !Speech.IsCompleted || Speech is { IsCompletedSuccessfully: true, Result.IsOpen: true };
        public void Close()
        {
            _cancel.Cancel();
            _ = Speech.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) t.Result.Dispose();
                else _ = t.Exception; // Already reported by the reader, or nobody needed it.
            }, TaskScheduler.Default);
        }
    }

    public void Prepare()
    {
        Prepared prepared;
        lock (_gate)
        {
            if (_disposed || Environment.TickCount64 < _retryAt || _prepared is { Usable: true }) return;
            _prepared?.Close();
            prepared = _prepared = new Prepared(_start).Start();
        }
        // Known before the reply arrives, so it goes to Desktop without waiting for a second attempt.
        _ = prepared.Speech.ContinueWith(_ => PauseRetries(), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        _ = Task.Delay(IdleTimeout).ContinueWith(_ =>
        {
            lock (_gate)
            {
                if (_prepared != prepared) return; // Already reading, or replaced.
                _prepared = null;
            }
            prepared.Close();
        }, TaskScheduler.Default);
    }

    private void PauseRetries()
    {
        lock (_gate) _retryAt = Environment.TickCount64 + (long)RetryAfter.TotalMilliseconds;
    }

    private Prepared? Take()
    {
        lock (_gate)
        {
            if (_disposed || Environment.TickCount64 < _retryAt) return null;
            var prepared = _prepared;
            _prepared = null;
            if (prepared is { Usable: true }) return prepared;
            prepared?.Close();
            return new Prepared(_start).Start();
        }
    }

    public string? Read(CodexReadTarget target, Action started, CancellationToken cancel)
    {
        var passages = Channel.CreateUnbounded<string>();
        foreach (var passage in Passages(target.Reply)) passages.Writer.TryWrite(passage);
        passages.Writer.Complete();
        return ReadLines(passages.Reader, Task.FromResult(target), started, (_, _) => { }, cancel);
    }

    public string? ReadLines(ChannelReader<string> lines, Task<CodexReadTarget> reply, Action started,
        Action<string, double> progress, CancellationToken cancel)
    {
        if (Take() is { } session)
        {
            var playing = false;
            try
            {
                SpeakAsync(session, lines, () => { playing = true; started(); }, progress, cancel).GetAwaiter().GetResult();
                return null;
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                Log.Warning($"Codex voice session unavailable ({error.GetType().Name}: {error.Message})");
                // Starting over in Desktop would repeat what was already heard.
                if (playing) return "Codex Read Aloud stopped before the end of this reply.";
                // Without a session, go straight to Desktop for a while instead of waiting each time.
                if (!session.Speech.IsCompletedSuccessfully) PauseRetries();
            }
            finally { session.Close(); }
        }
        cancel.ThrowIfCancellationRequested();
        // Desktop can only read a finished reply.
        reply.WaitAsync(cancel).GetAwaiter().GetResult();
        return _fallback == null ? "Codex Read Aloud could not play this reply." : ReadInDesktop(_fallback, lines, reply, started, progress, cancel);
    }

    /// <summary>
    /// Desktop plays the sound itself and can only stop. So it starts when the user does not speak, and what is left
    /// after an interruption is not read, because starting over would repeat what was heard.
    /// </summary>
    private string? ReadInDesktop(ICodexReadAloud desktop, ChannelReader<string> lines, Task<CodexReadTarget> reply, Action started,
        Action<string, double> progress, CancellationToken cancel)
    {
        while (true)
        {
            while (_output.Paused && !cancel.IsCancellationRequested) cancel.WaitHandle.WaitOne(50);
            cancel.ThrowIfCancellationRequested();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            lock (_gate) _desktop = stop;
            var heard = false;
            string? error = null;
            try
            {
                // Checked again, as an interruption before the line above went unnoticed.
                if (_output.Paused) continue;
                error = desktop.ReadLines(lines, reply, () =>
                {
                    if (_output.Paused) { stop.Cancel(); return; }
                    heard = true;
                    started();
                }, (text, fraction) => { if (heard) progress(text, fraction); }, stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !cancel.IsCancellationRequested) { }
            finally { lock (_gate) _desktop = null; }
            if (!stop.IsCancellationRequested || cancel.IsCancellationRequested) return error;
            if (heard) return "Stopped";
        }
    }

    public void Interrupt()
    {
        lock (_gate) _desktop?.Cancel();
    }

    private async Task SpeakAsync(Prepared session, ChannelReader<string> lines, Action started,
        Action<string, double> progress, CancellationToken cancel)
    {
        var speech = await session.Speech.WaitAsync(cancel);
        Prepared? reopened = null;
        IAudioStream? stream = null;
        var gate = new Lock();
        var lead = new List<float>();
        // How far the text has been spoken after each moment of audio, so the subtitles follow what is heard.
        var text = "";
        long received = 0;
        var marks = new Queue<(double Seconds, int Characters)>();
        using var finished = new CancellationTokenSource();
        var following = Task.Run(FollowAsync);
        void Flush()
        {
            if (lead.Count == 0) return;
            stream!.Write(lead.ToArray());
            lead.Clear();
        }
        try
        {
            // Stop must silence the device at once, even while the service is still speaking.
            using var abort = cancel.Register(() => { lock (gate) stream?.Abort(); });
            while (await NextAsync() is { } passage)
            {
                if (!speech.IsOpen)
                {
                    reopened?.Close();
                    reopened = new Prepared(_start).Start();
                    speech = await reopened.Speech.WaitAsync(cancel);
                }
                int start;
                lock (gate)
                {
                    if (text.Length > 0) text += " ";
                    start = text.Length;
                    text += passage;
                }
                var position = new SpokenPosition(passage);
                await speech.SpeakAsync(passage, samples =>
                {
                    lock (gate)
                    {
                        if (cancel.IsCancellationRequested) return;
                        if (stream == null)
                        {
                            stream = _output.Open(RtcAudioCall.SampleRate);
                            started();
                        }
                        received += samples.Length;
                        lead.AddRange(samples);
                        // Rebuild the lead whenever playback has caught up, such as between passages.
                        if (stream.BufferedSeconds > 0 || lead.Count >= LeadSeconds * RtcAudioCall.SampleRate) Flush();
                    }
                }, words =>
                {
                    lock (gate)
                    {
                        position.Advance(words);
                        marks.Enqueue((received / (double)RtcAudioCall.SampleRate + WordsAhead, start + position.Characters));
                    }
                }, cancel);
                lock (gate)
                {
                    Flush();
                    marks.Enqueue((received / (double)RtcAudioCall.SampleRate, start + passage.Length));
                }
            }
            if (stream != null) await stream.DrainAsync(cancel);
        }
        finally
        {
            // No progress may arrive after the reader reports the end.
            finished.Cancel();
            await following;
            stream?.Dispose();
            reopened?.Close();
        }

        async Task FollowAsync()
        {
            (string, int) shown = ("", 0);
            var characters = 0;
            while (!finished.IsCancellationRequested)
            {
                string current;
                lock (gate)
                {
                    current = text;
                    if (stream != null)
                        while (marks.TryPeek(out var mark) && mark.Seconds <= stream.PlayedSeconds) characters = Math.Max(characters, marks.Dequeue().Characters);
                }
                if (stream != null && !cancel.IsCancellationRequested && shown != (current, characters))
                {
                    shown = (current, characters);
                    progress(current, characters / (double)Math.Max(1, current.Length));
                }
                await Task.Delay(50, finished.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        // Codex can work for a while between lines. Do not keep the session open for that.
        async Task<string?> NextAsync()
        {
            var waiting = lines.WaitToReadAsync(cancel).AsTask();
            if (await Task.WhenAny(waiting, Task.Delay(IdleTimeout, cancel)) != waiting) speech.Dispose();
            if (!await waiting || !lines.TryRead(out var next)) return null;
            // Each request takes about a second to start, so read waiting lines together.
            while (lines.TryPeek(out var more) && next.Length + more.Length < LongestPassage && lines.TryRead(out more))
                next += "\n" + more;
            return next;
        }
    }

    /// <summary>Splits a long reply at sentence ends, so no request is too long to be read in full.</summary>
    internal static List<string> Passages(string text)
    {
        var passages = new List<string>();
        int start = 0, end = 0;
        foreach (var sentence in SpeechText.CompletedSentences(text, final: true).Sentences)
        {
            var next = text.IndexOf(sentence, end, StringComparison.Ordinal);
            if (end > start && next + sentence.Length - start > LongestPassage)
            {
                passages.Add(text[start..end]);
                start = next;
            }
            else if (end == start) start = next;
            end = next + sentence.Length;
        }
        if (end > start) passages.Add(text[start..end]);
        return passages;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _prepared?.Close();
            _prepared = null;
        }
    }
}

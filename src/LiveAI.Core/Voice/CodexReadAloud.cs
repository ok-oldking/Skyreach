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
    internal static int LongestPassage = 1200;

    private readonly Func<CancellationToken, Task<CodexSpeech>> _start;
    private readonly IAudioOutput _output;
    private readonly ICodexReadAloud? _fallback;
    private readonly Lock _gate = new();
    private Prepared? _prepared;
    private long _retryAt = long.MinValue;
    private bool _disposed;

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
        if (Take() is { } session)
        {
            var playing = false;
            try
            {
                SpeakAsync(session, target.Reply, () => { playing = true; started(); }, cancel).GetAwaiter().GetResult();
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
        return _fallback == null ? "Codex Read Aloud could not play this reply." : _fallback.Read(target, started, cancel);
    }

    private async Task SpeakAsync(Prepared session, string reply, Action started, CancellationToken cancel)
    {
        var speech = await session.Speech.WaitAsync(cancel);
        IAudioStream? stream = null;
        var gate = new Lock();
        var lead = new List<float>();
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
            foreach (var passage in Passages(reply))
            {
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
                        lead.AddRange(samples);
                        // Rebuild the lead whenever playback has caught up, such as between passages.
                        if (stream.BufferedSeconds > 0 || lead.Count >= LeadSeconds * RtcAudioCall.SampleRate) Flush();
                    }
                }, cancel);
                lock (gate) Flush();
            }
            if (stream != null) await stream.DrainAsync(cancel);
        }
        finally { stream?.Dispose(); }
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

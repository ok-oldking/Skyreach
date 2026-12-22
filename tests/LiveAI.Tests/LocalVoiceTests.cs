using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;
using LiveAI.Core.Platform;
using LiveAI.Core.Voice;

namespace LiveAI.Tests;

public class LocalVoiceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void DefaultReaderIsCodexOnlyWhenDesktopIsInstalled()
    {
        var settings = new AppSettings();
        settings.Normalize();
        Assert.Equal("codex", settings.EffectivePlayingBackend(true, true));
        Assert.Equal("codex", settings.EffectivePlayingBackend(false, true));
        Assert.Equal("windows", settings.EffectivePlayingBackend(true, false));
        Assert.Equal("none", settings.EffectivePlayingBackend(false, false));
        settings.PlayingBackend = "unknown";
        settings.Normalize();
        Assert.Equal("", settings.PlayingBackend);
        settings.PlayingBackend = "windows";
        settings.Normalize();
        Assert.Equal("none", settings.EffectivePlayingBackend(false, true));
        Assert.Equal("windows", settings.PlayingBackend);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("none")]
    [InlineData("audiocpp")]
    [InlineData("sherpa")]
    public void ExplicitReaderChoiceSurvivesWindowsVoiceDetection(string backend)
    {
        var settings = new AppSettings { PlayingBackend = backend, KokoroSpeaker = KokoroSpeech.SpeakerCount };
        settings.Normalize();
        Assert.Equal(backend, settings.EffectivePlayingBackend(true, false));
        Assert.Equal(backend, settings.EffectivePlayingBackend(false, false));
        Assert.Equal(0, settings.KokoroSpeaker);
    }

    [Fact]
    public void KokoroVoiceNamesPreserveTheModelsSpeakerOrder()
    {
        var speakers = KokoroSpeaker.All;
        Assert.Equal(103, speakers.Count);
        Assert.Equal(103, speakers.Select(s => s.Name).Distinct().Count());
        Assert.Equal(103, speakers.Select(s => s.ChineseName ?? s.Name).Distinct().Count());
        Assert.Equal(["Maple", "Sol", "Vale"], speakers.Take(3).Select(s => s.Name));
        Assert.Equal("American English", speakers[0].Language);
        Assert.Equal("British English", speakers[2].Language);
        Assert.All(speakers.Take(58), s => Assert.True(s.IsFemale));
        Assert.All(speakers.Skip(58), s => Assert.False(s.IsFemale));
        Assert.All(speakers.Skip(3), s =>
        {
            Assert.Equal("Mandarin", s.Language);
            Assert.False(string.IsNullOrWhiteSpace(s.ChineseName));
        });
        Assert.Equal("zf_001", speakers[3].Code);
        Assert.Equal("zf_099", speakers[57].Code);
        Assert.Equal("zm_009", speakers[58].Code);
        Assert.Equal("zm_055", speakers[81].Code);
        Assert.Equal("zm_100", speakers[102].Code);
    }

    [Fact]
    public void KokoroIsSeparateFromDictationModels()
    {
        var model = KokoroSpeech.Model;
        Assert.DoesNotContain(model, SpeechModels.Choices(model.Key));
        Assert.EndsWith(Path.Combine("models", "tts", model.Key), SpeechModels.Directory(model));
        Assert.Equal("168 MiB", model.SizeLabel);
        Assert.Contains(model.Files, file => file.Name == "voices.bin");
        Assert.All(model.Files, file => Assert.Matches("^[0-9a-f]{64}$", file.Sha256));
    }

    [Fact]
    public void AudioCppRetriesAStreamResetOnlyOnceBeforeTheFirstChunk()
    {
        var reset = new IOException("Connection lost", new SocketException((int)SocketError.ConnectionReset));
        Assert.True(AudioCppSpeechServer.ShouldRetry(reset, 0, false, default));
        Assert.False(AudioCppSpeechServer.ShouldRetry(reset, 1, false, default));
        Assert.False(AudioCppSpeechServer.ShouldRetry(reset, 0, true, default));
        Assert.False(AudioCppSpeechServer.ShouldRetry(reset, 0, false, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void AudioCppRetriesGpuFailuresAndTruncatedResponsesButNotFileErrors()
    {
        var truncated = new HttpIOException(HttpRequestError.ResponseEnded, "Premature end of audio");
        Assert.True(AudioCppSpeechServer.ShouldRetry(truncated, 0, false, default));
        Assert.True(AudioCppSpeechServer.ShouldRetry(new HttpRequestException("Read failed", truncated), 0, false, default));
        Assert.True(AudioCppSpeechServer.ShouldRetry(new GpuFailureException("CUDA error"), 0, false, default));
        Assert.False(AudioCppSpeechServer.ShouldRetry(new FileNotFoundException(), 0, false, default));
    }

    private sealed class Synthesizer : ISpeechSynthesizer
    {
        public int SampleRate => 24000;
        public string Device => "Test";
        public (bool Ok, string Message) Status() => (true, "");
        public Task EnsureStartedAsync(CancellationToken ct) => Task.CompletedTask;
        public readonly List<string> Sentences = [];
        public readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken ct)
        {
            Sentences.Add(text);
            yield return [0.1f];
            await Continue.Task.WaitAsync(ct);
            yield return [0.2f];
        }
    }

    [Fact]
    public async Task ALocalVoiceSpeaksEachMessageBeforeTheAnswer()
    {
        var synth = new Synthesizer();
        using var voice = new LocalVoice(synth, new Output());
        var started = Channel.CreateUnbounded<bool>();
        var ended = Channel.CreateUnbounded<bool>();
        var shown = "";
        voice.Started += _ => started.Writer.TryWrite(true);
        voice.Progress += (text, _) => shown = text;
        voice.Completed += (ok, _) => ended.Writer.TryWrite(ok);
        async Task<bool> Next(Channel<bool> events) => await events.Reader.ReadAsync().AsTask().WaitAsync(Timeout);

        voice.ReadEarlyMessage("I'll look that up.");
        await Next(started);
        Assert.True(voice.IsReadingEarlyMessage);
        // Both wait for the first message. The newer one replaces the other, and then the answer replaces that.
        voice.ReadEarlyMessage("Checking.");
        voice.ReadEarlyMessage("Found it.");
        Assert.Equal(["I'll look that up."], synth.Sentences);
        synth.Continue.SetResult();
        Assert.True(await Next(ended));
        await Next(started);
        Assert.True(await Next(ended));
        Assert.Equal("Found it.", shown);
        Assert.False(voice.IsPlaying);

        // A quiet stretch leaves nothing open, and the next message still speaks.
        voice.ReadEarlyMessage("Almost done.");
        Assert.True(await Next(ended));
        voice.Update("It is blue.", true);
        Assert.True(await Next(ended));
        voice.ReadEarlyMessage("Too late?");
        Assert.True(await Next(ended));
        Assert.Equal(["I'll look that up.", "Found it.", "Almost done.", "It is blue.", "Too late?"], synth.Sentences);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheAnswerWaitsForTheMessageBeingRead(bool stopped)
    {
        var synth = new Synthesizer();
        using var voice = new LocalVoice(synth, new Output());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = Channel.CreateUnbounded<bool>();
        voice.Started += _ => started.TrySetResult();
        voice.Completed += (ok, _) => ended.Writer.TryWrite(ok);
        voice.ReadEarlyMessage("I'll look that up.");
        await started.Task.WaitAsync(Timeout);
        voice.ReadEarlyMessage("Checking.");
        voice.Update("It is blue.\n\n", false);
        voice.ReadEarlyMessage("Too late.");
        voice.Update("It is blue.", true);
        Assert.False(voice.IsReadingEarlyMessage);
        Assert.Equal(["I'll look that up."], synth.Sentences);
        if (stopped) voice.Stop();
        synth.Continue.SetResult();
        if (stopped)
        {
            await Task.Delay(200);
            Assert.False(voice.IsPlaying);
            Assert.False(ended.Reader.TryRead(out _));
            Assert.Equal(["I'll look that up."], synth.Sentences);
            return;
        }
        for (var i = 0; i < 2; i++) Assert.True(await ended.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
        Assert.Equal(["I'll look that up.", "It is blue."], synth.Sentences);
    }

    private sealed class DesktopReader(bool available, bool wait = false) : ICodexReadAloud
    {
        public readonly List<CodexReadTarget> Requests = [];
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Read(CodexReadTarget target, Action started, CancellationToken cancel)
        {
            Requests.Add(target);
            if (!available) return "Could not open this chat in Codex Desktop.";
            started();
            if (wait && cancel.WaitHandle.WaitOne(Timeout)) Cancelled.SetResult();
            return null;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CodexReportsPlaybackResultWithoutUsingAnInstalledLocalVoice(bool available)
    {
        var reader = new DesktopReader(available);
        var synth = new Synthesizer();
        synth.Continue.SetResult();
        var output = new Output();
        using var voice = new LocalVoice(null, output);
        voice.SetSynthesizer(synth, reader);
        var done = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        voice.Completed += (ok, message) => done.TrySetResult((ok, message));
        var target = new CodexReadTarget("thread-1", "LiveAI test", "Desktop summary.");
        voice.ReadCodexReply(target);
        Assert.Equal((available, available ? "Codex Read Aloud" : "Could not open this chat in Codex Desktop."),
            await done.Task.WaitAsync(Timeout));
        Assert.Equal(target, Assert.Single(reader.Requests));
        Assert.Equal(0, output.Opens);
        Assert.Empty(synth.Sentences);
    }

    [Theory]
    [InlineData("thread-1", "", true, "Codex Read Aloud needs a text reply.")]
    [InlineData("", "Hello.", true, "Open this chat in Codex Desktop to use Read Aloud.")]
    [InlineData("thread-1", "Hello.", false, "Open this chat in Codex Desktop to use Read Aloud.")]
    public async Task MissingDesktopTargetReportsErrorWithoutPlayback(string thread, string reply, bool installed, string error)
    {
        var reader = new DesktopReader(true);
        var synth = new Synthesizer();
        synth.Continue.SetResult();
        var output = new Output();
        using var voice = new LocalVoice(null, output);
        voice.SetSynthesizer(synth, installed ? reader : null);
        var done = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        voice.Completed += (ok, message) => done.TrySetResult((ok, message));
        voice.ReadCodexReply(new(thread, "LiveAI test", reply));
        Assert.Equal((false, error), await done.Task.WaitAsync(Timeout));
        Assert.Empty(reader.Requests);
        Assert.Empty(synth.Sentences);
        Assert.Equal(0, output.Opens);
        Assert.False(voice.IsPlaying);
    }

    private sealed class FailingReader : ICodexReadAloud
    {
        public string? Read(CodexReadTarget target, Action started, CancellationToken cancel)
        {
            started();
            throw new UnauthorizedAccessException();
        }
    }

    [Fact]
    public async Task UnexpectedAccessibilityErrorEndsReading()
    {
        using var voice = new LocalVoice(null, new Output());
        voice.SetSynthesizer(null, new FailingReader());
        var done = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        voice.Completed += (ok, message) => done.TrySetResult((ok, message));
        voice.ReadCodexReply(new("thread-1", "LiveAI test", "Hello."));
        Assert.Equal((false, "Codex Read Aloud could not play this reply."), await done.Task.WaitAsync(Timeout));
        Assert.False(voice.IsPlaying);
    }

    private sealed class LineReader : ICodexReadAloud
    {
        public readonly List<List<string>> Replies = [];
        public readonly List<string> Targets = [];
        public string? FailAfterFirst;
        public string? Read(CodexReadTarget target, Action started, CancellationToken cancel) => throw new NotSupportedException();
        public string? ReadLines(ChannelReader<string> lines, Task<CodexReadTarget> reply, Action started,
            Action<string, double> progress, CancellationToken cancel)
        {
            var heard = new List<string>();
            lock (Replies) Replies.Add(heard);
            while (lines.WaitToReadAsync(cancel).AsTask().GetAwaiter().GetResult())
            {
                Assert.True(lines.TryRead(out var line));
                if (heard.Count == 0) started();
                heard.Add(line);
                if (FailAfterFirst is { } error) { FailAfterFirst = null; return error; }
            }
            Targets.Add(reply.GetAwaiter().GetResult().Reply);
            return null;
        }
    }

    [Fact]
    public async Task CodexReadsLinesAsTheyArriveAndTheFinalMessageOnlyWithoutAnAnswerLine()
    {
        var reader = new LineReader();
        using var voice = new LocalVoice(null, new Output());
        voice.SetSynthesizer(null, reader);
        var done = new SemaphoreSlim(0);
        voice.Completed += (ok, message) => { Assert.True(ok, message); done.Release(); };

        voice.ReadCodexLine("I'll check.", answer: false);
        voice.ReadCodexLine("Turn left.", answer: true);
        Assert.True(voice.ReadCodexReply(new("t", "", "Summary one.")));
        Assert.True(await done.WaitAsync(Timeout));
        // A finished session must not swallow the next reply.
        voice.ReadCodexLine("Let me look.", answer: false);
        Assert.True(voice.ReadCodexReply(new("t", "", "Summary two.")));
        Assert.True(await done.WaitAsync(Timeout));

        Assert.Equal([["I'll check.", "Turn left."], ["Let me look.", "Summary two."]], reader.Replies);
        Assert.Equal(["Summary one.", "Summary two."], reader.Targets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAFailedEarlyMessageIsFollowedByTheAnswer(bool answer)
    {
        var reader = new LineReader { FailAfterFirst = "Lost." };
        using var voice = new LocalVoice(null, new Output());
        voice.SetSynthesizer(null, reader);
        var done = new SemaphoreSlim(0);
        voice.Completed += (_, _) => done.Release();
        Assert.True(voice.ReadCodexLine("First.", answer));
        Assert.True(await done.WaitAsync(Timeout));
        Assert.Equal(!answer, voice.ReadCodexLine("Second.", answer: true));
        voice.ReadCodexReply(new("t", "", "Summary."));
        if (!answer) Assert.True(await done.WaitAsync(Timeout));
        Assert.Equal(answer ? [["First."]] : [["First."], ["Second."]], reader.Replies);
    }

    [Fact]
    public async Task StopCancelsDesktopPlaybackWithoutAnInstalledLocalVoice()
    {
        var reader = new DesktopReader(true, wait: true);
        using var voice = new LocalVoice(null, new Output());
        voice.SetSynthesizer(null, reader);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        voice.Started += _ => started.TrySetResult();
        voice.ReadCodexReply(new("thread-1", "LiveAI test", "Native reply."));
        await started.Task.WaitAsync(Timeout);
        Assert.True(voice.IsPlaying);
        voice.Stop();
        await reader.Cancelled.Task.WaitAsync(Timeout);
        Assert.False(voice.IsPlaying);
    }

    private sealed class Output : IAudioOutput, IAudioStream
    {
        public int SampleRate { get; private set; }
        public double BufferedSeconds => 0;
        public double PlayedSeconds => Samples.Count / (double)SampleRate;
        public int Opens { get; private set; }
        public readonly List<float> Samples = [];
        public readonly TaskCompletionSource FirstChunk = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IAudioStream Open(int sampleRate) { SampleRate = sampleRate; Opens++; return this; }
        public void Write(ReadOnlySpan<float> samples) { Samples.AddRange(samples); FirstChunk.TrySetResult(); }
        public Task DrainAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Abort() => Aborted.TrySetResult();
        public readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() => Disposed.TrySetResult();
    }

    private sealed class TimedOutput : IAudioOutput, IAudioStream
    {
        public int SampleRate { get; private set; }
        public double Played;
        public double BufferedSeconds => 0;
        public double PlayedSeconds => Played;
        public readonly TaskCompletionSource End = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IAudioStream Open(int sampleRate) { SampleRate = sampleRate; return this; }
        public void Write(ReadOnlySpan<float> samples) { }
        public Task DrainAsync(CancellationToken cancellationToken) => End.Task;
        public void Abort() { }
        public void Dispose() { }
    }

    private sealed class TwoSecondVoice : ISpeechSynthesizer
    {
        public int SampleRate => 100;
        public string Device => "test";
        public (bool Ok, string Message) Status() => (true, "");
        public Task EnsureStartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            yield return new float[200];
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task LocalVoicesReportAnEstimateWithinEachSentence()
    {
        var output = new TimedOutput();
        using var voice = new LocalVoice(new TwoSecondVoice(), output);
        var position = 0.0;
        var last = "";
        voice.Progress += (text, fraction) => { position = fraction * text.Length; last = text; };
        const string text = "One two three.  Four five six.";
        voice.Update(text, final: true);
        using var limit = new CancellationTokenSource(Timeout);
        async Task Until(double seconds, double from, double to)
        {
            output.Played = seconds;
            while (position < from) await Task.Delay(10, limit.Token);
            await Task.Delay(120, limit.Token);
            Assert.InRange(position, from, to);
        }
        await Until(1, 6, 8);
        Assert.InRange(voice.Heard!.Characters, 6, 8);
        await Until(2, 13.9, 14.1); // The end of the first sentence.
        Assert.Contains("\"sentences_heard\":[\"One two three.\"]", voice.Heard.Describe(DateTime.UtcNow));
        await Until(3, 21, 23);
        Assert.Equal(text, last);
        output.End.SetResult();
    }

    [Fact]
    public async Task ChangingReaderDropsQueuedSpeechAndReusesPlaybackEvents()
    {
        var original = new Synthesizer();
        var replacement = new Synthesizer();
        var output = new Output();
        using var voice = new LocalVoice(original, output);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        voice.Completed += (ok, _) => { if (ok) done.TrySetResult(true); };
        voice.Update("First. Second.", final: true);
        await output.FirstChunk.Task.WaitAsync(Timeout);
        voice.SetSynthesizer(original);
        Assert.True(voice.IsPlaying);
        voice.SetSynthesizer(replacement);
        await output.Aborted.Task.WaitAsync(Timeout);
        Assert.False(voice.IsPlaying);
        replacement.Continue.SetResult();
        voice.Announce("New voice.");
        await done.Task.WaitAsync(Timeout);
        voice.SetSynthesizer(null);
        voice.Update("Silent.", final: true);
        Assert.False(voice.IsPlaying);
        Assert.Equal(["First."], original.Sentences);
        Assert.Equal(["New voice."], replacement.Sentences);
    }

    [Fact]
    public async Task WritesFirstChunkBeforeSentenceOrReplyFinishes()
    {
        var synth = new Synthesizer();
        var output = new Output();
        using var voice = new LocalVoice(synth, output);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        voice.Completed += (ok, _) => done.TrySetResult(ok);
        voice.Update("First. Still", final: false);
        await output.FirstChunk.Task.WaitAsync(Timeout);
        Assert.Equal([0.1f], output.Samples);
        Assert.Equal(["First."], synth.Sentences);
        voice.Update("First. Still writing", final: false);
        voice.Update("First. Still writing", final: true);
        synth.Continue.SetResult();
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal(["First.", "Still writing"], synth.Sentences);
        Assert.Equal([0.1f, 0.2f, 0.1f, 0.2f], output.Samples);
        Assert.Equal(1, output.Opens);
    }

    [Fact]
    public async Task CodexSpeaksProseOnceAcrossDeltasMessageCompletionAndTurnCompletion()
    {
        var synth = new Synthesizer();
        var output = new Output();
        using var voice = new LocalVoice(synth, output);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        voice.Completed += (ok, _) => done.TrySetResult(ok);
        var reply = new CodexReply(voice.Update);
        const string markdown = "**Checking.**\n\nName. | Value?\n:--- | ---:\nFirst! | 3.5\n\n"
                                + "```text\n/target Lorekeeper Lydros\n\nAnother line.\n```\n\n"
                                + "**See below [docs](https://example.org).\nOpen file.txt.**\n\n"
                                + "| 名称。 | 数量 |\n| --- | --- |\n| 苹果。 | 3 |\n\nDone. Done. Last line";
        for (var i = 1; i <= markdown.Length; i++)
            reply.Update(markdown[..i], streaming: true);
        await output.FirstChunk.Task.WaitAsync(Timeout);
        Assert.Equal(["Checking."], synth.Sentences);
        var display = reply.Update(markdown, streaming: false);
        Assert.Contains("苹果", display.Text);
        Assert.Contains("<table>", display.Html);
        Assert.Contains("/target Lorekeeper Lydros", display.Text);
        Assert.Contains("<pre><code class=\"language-text\">", display.Html);
        reply.Finish();
        synth.Continue.SetResult();
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal(["Checking.", "See below.", "Open file.txt.", "Done.", "Done.", "Last line"], synth.Sentences);
    }

    [Theory]
    [InlineData("| First! | Second. |\r\n| --- | --- |\r\n| A. | B. |")]
    [InlineData("```text\n/target Lorekeeper Lydros\n```")]
    [InlineData("```\nUnfinished.\n\nStill code.")]
    [InlineData("    Indented code.")]
    [InlineData("[任务攻略及玩家实测](https://example.org/guide)")]
    [InlineData("https://example.org/guide")]
    public async Task CodexNonSpeechReplyFinishesWithoutOpeningAudio(string markdown)
    {
        var synth = new Synthesizer();
        var output = new Output();
        using var voice = new LocalVoice(synth, output);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        voice.Completed += (ok, _) => done.TrySetResult(ok);
        synth.Continue.SetResult();
        var reply = new CodexReply(voice.Update);
        for (var i = 1; i <= markdown.Length; i++)
            reply.Update(markdown[..i], streaming: true);
        reply.Finish();
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Empty(synth.Sentences);
        Assert.Equal(0, output.Opens);
    }

    [Fact]
    public async Task McpPhrasesPlayBeforeTheNextCallAndShareTheSameStream()
    {
        var synth = new Synthesizer();
        var output = new Output();
        using var voice = new LocalVoice(synth, output);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        voice.Completed += (ok, _) => done.TrySetResult(ok);
        var reply = new CodexPresentation(_ => { }, voice.Update, _ => { }, _ => { });
        reply.Receive(PresentationTests.Output("a", "speak", "Go left"));
        await output.FirstChunk.Task.WaitAsync(Timeout);
        Assert.Equal(["Go left"], synth.Sentences);
        Assert.False(done.Task.IsCompleted);
        reply.Receive(PresentationTests.Output("b", "speak", "前方有桥。"));
        reply.Receive(PresentationTests.Output("b", "speak", "前方有桥。"));
        reply.Receive(PresentationTests.Output("c", "speak", "Gate 3."));
        reply.Receive(PresentationTests.Output("d", "display_message", "Do not speak this."));
        synth.Continue.SetResult();
        reply.Finish();
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal(["Go left", "前方有桥。", "Gate 3."], synth.Sentences);
        Assert.Equal(1, output.Opens);
        Assert.Equal([0.1f, 0.2f, 0.1f, 0.2f, 0.1f, 0.2f], output.Samples);
    }

    private sealed class BlockingReader : ISpeechSynthesizer
    {
        public int SampleRate => 24000;
        public string Device => "Test";
        public (bool Ok, string Message) Status() => (true, "");
        public Task EnsureStartedAsync(CancellationToken ct) => Task.CompletedTask;
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken ct)
        {
            if (text == "Second.")
            {
                Blocked.TrySetResult();
                // Simulate an in-flight native call that cannot honor cancellation.
                await Release.Task;
            }
            yield return [0.1f];
        }
    }

    [Fact]
    public async Task StopDropsBufferedSpeechEvenWhileTheEngineIsBusy()
    {
        var synth = new BlockingReader();
        var output = new Output();
        using var voice = new LocalVoice(synth, output);
        voice.Update("First. Second. Third.", final: false);
        await synth.Blocked.Task.WaitAsync(Timeout);
        try
        {
            voice.Stop();
            await output.Aborted.Task.WaitAsync(Timeout);
            Assert.False(voice.IsPlaying);
        }
        finally { synth.Release.SetResult(); }
        await output.Disposed.Task.WaitAsync(Timeout);
        Assert.Equal([0.1f], output.Samples);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("drop")]
    [InlineData("stop")]
    public async Task TheNextReplyWaitsForTheRestOfTheOneBefore(string then)
    {
        var synth = new Synthesizer();
        var output = new Output();
        using var voice = new LocalVoice(synth, output);
        var ended = Channel.CreateUnbounded<int>();
        voice.Completed += (ok, _) => { Assert.True(ok); ended.Writer.TryWrite(voice.ReplyBeingRead); };
        voice.Update("First. Second.\n\nThird", final: false);
        await output.FirstChunk.Task.WaitAsync(Timeout);
        // A message joined the task, so nothing finishes the first text.
        voice.NextReply();
        voice.ReadEarlyMessage("Skipped.");
        voice.Update("First. New.", final: true);
        Assert.Equal((1, 0), (voice.Reply, voice.ReplyBeingRead));
        if (then == "drop") voice.DropReply();
        if (then == "stop") voice.Stop();
        synth.Continue.SetResult();
        if (then == "stop") await Task.Delay(200);
        else Assert.Equal(0, await ended.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
        if (then == "read") Assert.Equal(1, await ended.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
        Assert.False(voice.IsPlaying);
        Assert.Equal(then switch
        {
            "read" => ["First.", "Second.", "Third", "First.", "New."],
            "drop" => ["First.", "Second.", "Third"],
            _ => new[] { "First." }
        }, synth.Sentences);
    }

    [Fact]
    public async Task TheCodexVoiceReadsRepliesInOrder()
    {
        var reader = new PausedLineReader();
        using var voice = new LocalVoice(null, new Output());
        voice.SetSynthesizer(null, reader);
        var done = new SemaphoreSlim(0);
        voice.Completed += (ok, message) => { Assert.True(ok, message); done.Release(); };
        voice.ReadCodexLine("One.", answer: true);
        voice.NextReply();
        voice.ReadCodexLine("Two.", answer: true);
        Assert.True(voice.ReadCodexReply(new("t", "", "Summary two.")));
        voice.NextReply();
        Assert.False(voice.ReadCodexReply(new("t", "", "Three.")));
        await Task.Delay(100);
        Assert.InRange(reader.Lines.Count, 0, 1);
        reader.Continue.Set();
        for (var i = 0; i < 3; i++) Assert.True(await done.WaitAsync(Timeout));
        Assert.Equal(["One.", "Two.", "Three."], reader.Lines);
    }

    private sealed class PausedLineReader : ICodexReadAloud
    {
        public readonly List<string> Lines = [];
        public readonly ManualResetEventSlim Continue = new();
        public string? Read(CodexReadTarget target, Action started, CancellationToken cancel) => throw new NotSupportedException();
        public string? ReadLines(ChannelReader<string> lines, Task<CodexReadTarget> reply, Action started,
            Action<string, double> progress, CancellationToken cancel)
        {
            started();
            while (lines.WaitToReadAsync(cancel).AsTask().GetAwaiter().GetResult())
                while (lines.TryRead(out var line)) Lines.Add(line);
            Continue.Wait(cancel);
            return null;
        }
    }

    [Fact]
    public async Task StopAbortsStreamingAudioAndDropsQueuedSentences()
    {
        var synth = new Synthesizer();
        var output = new Output();
        using var voice = new LocalVoice(synth, output);
        voice.Update("First. Second.", final: false);
        await output.FirstChunk.Task.WaitAsync(Timeout);
        voice.Stop();
        await output.Aborted.Task.WaitAsync(Timeout);
        Assert.Equal(["First."], synth.Sentences);
        Assert.Equal([0.1f], output.Samples);
        Assert.False(voice.IsPlaying);
    }
}

using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

/// <summary>Which characters were heard at a point of the audio.</summary>
public sealed class SpeechTimingTests
{
    private const int Rate = 1000;
    private static float[] Sound(double seconds) => Enumerable.Range(0, (int)(Rate * seconds)).Select(i => i % 2 == 0 ? 0.3f : -0.3f).ToArray();
    private static float[] Silence(double seconds) => new float[(int)(Rate * seconds)];

    [Fact]
    public void QuietTailExcludesInternalPausesAndKeepsSoftEndings()
    {
        var timing = new SentenceTiming("Done.", 0, 0, Rate, new());
        timing.Add([.. Sound(0.2), .. Silence(1.5)]);
        Assert.Equal(1500, timing.QuietTailMs);
        timing.Add([0.005f]);
        Assert.Equal(0, timing.QuietTailMs);
        timing.Add([.. Enumerable.Repeat(0.005f, 39), .. Silence(0.18)]);
        timing.Complete();
        Assert.Equal(180, timing.QuietTailMs);
        Assert.Equal(1.92, timing.Seconds);
    }

    [Fact]
    public void AnEstimateWaitsDuringSilenceAndMeetsTheComma()
    {
        // Silence, four characters in 0.8 s, a pause at the comma, and four slow ones in 1.6 s.
        var timing = new SentenceTiming("今天天气，非常不错。", 0, 0, Rate, new());
        timing.Add([.. Silence(0.5), .. Sound(0.8), .. Silence(0.6), .. Sound(0.8)]);
        Assert.Equal(0, timing.CharactersAt(0.4));
        Assert.InRange(timing.CharactersAt(0.9), 2, 3);
        Assert.InRange(timing.CharactersAt(1.6), 4, 5);
        Assert.InRange(timing.CharactersAt(30), 6, 9); // It must not claim the end yet.
        timing.Add(Sound(0.8));
        timing.Complete();
        Assert.InRange(timing.CharactersAt(1.8), 4, 5);
        Assert.InRange(timing.CharactersAt(2.8), 7, 8);
        Assert.Equal(10, timing.CharactersAt(3.5));
        Assert.False(timing.IsMeasured);
    }

    [Fact]
    public void MeasuredTimesCountForEachCharacter()
    {
        var timing = new SentenceTiming("用 GitHub，共 3 个。", 0, 0, Rate, new());
        timing.Add(Sound(3));
        timing.Complete();
        Assert.True(timing.Use([new("用", 0.2, 0.4), new("github", 0.5, 1.1), new("共", 1.5, 1.7), new("个", 2.4, 2.6)]));
        Assert.True(timing.IsMeasured);
        int[] at = [timing.CharactersAt(0.1), timing.CharactersAt(0.25), timing.CharactersAt(0.45), timing.CharactersAt(0.55), timing.CharactersAt(1.55), timing.CharactersAt(2.45), timing.CharactersAt(3)];
        Assert.Equal(0, at[0]);
        Assert.InRange(at[1], 1, 2);
        Assert.InRange(at[2], 1, 2);
        Assert.InRange(at[3], 3, 4);
        Assert.InRange(at[4], 10, 11); // 共
        Assert.InRange(at[5], 14, 15); // 个
        Assert.Equal(15, at[6]);
    }

    [Fact]
    public void TimesThatDoNotFitAreRefused()
    {
        var timing = new SentenceTiming("今天天气很好。", 0, 0, Rate, new());
        timing.Add(Sound(1));
        timing.Complete();
        Assert.False(timing.Use([]));
        Assert.False(timing.Use([new("明", 0, 0.1), new("年", 0.1, 0.2)]));
        Assert.False(timing.Use([new("今", 0.5, 0.6), new("天", 0.1, 0.2), new("天", 0.3, 0.4), new("气", 0.4, 0.5)]));
        Assert.False(timing.Use([new("今", 0.1, 50), new("天", 60, 70), new("天", 80, 90), new("气", 90, 95)]));
        Assert.False(timing.IsMeasured);
    }

    private sealed class Output : IAudioOutput, IAudioStream
    {
        public double Played;
        public double Sampled;
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource End = new();
        public IAudioStream Open(int sampleRate) => this;
        public int SampleRate => Rate;
        public void Write(ReadOnlySpan<float> samples) { }
        public double BufferedSeconds => 0;
        public double PlayedSeconds => Sampled = Volatile.Read(ref Played);
        public Task DrainAsync(CancellationToken cancellationToken)
        {
            Ready.TrySetResult();
            return End.Task.WaitAsync(cancellationToken);
        }
        public void Abort() { }
        public void Dispose() { }
    }

    private sealed class AligningVoice(bool fails) : ISpeechSynthesizer
    {
        public int SampleRate => Rate;
        public string Device => "Test";
        public int Asked;
        public (bool Ok, string Message) Status() => (true, "");
        public Task EnsureStartedAsync(CancellationToken ct) => Task.CompletedTask;
        public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return Sound(2);
        }
        public bool Aligns => true;
        public Task<IReadOnlyList<SpokenWord>> AlignAsync(string text, float[] audio, CancellationToken ct)
        {
            Asked++;
            Assert.Equal(2 * Rate, audio.Length);
            // All of it is said in the last half second.
            return fails ? throw new HttpRequestException("gone") : Task.FromResult<IReadOnlyList<SpokenWord>>(
                text.Where(char.IsLetter).Select((c, i) => new SpokenWord(c.ToString(), 1.5 + i * 0.1, 1.6 + i * 0.1)).ToList());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlaybackFollowsTheMeasuredTimesAndElseTheEstimate(bool fails)
    {
        var (synthesizer, output) = (new AligningVoice(fails), new Output());
        using var voice = new LocalVoice(synthesizer, output);
        var progress = System.Threading.Channels.Channel.CreateUnbounded<(double Position, int Shown)>();
        using var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        voice.Progress += (text, fraction) => progress.Writer.TryWrite((output.Sampled, (int)Math.Round(fraction * text.Length)));
        voice.Update("今天很好。明天也好。", true);
        // Both sentences and the synchronous test alignments must be ready before moving the playhead.
        await output.Ready.Task.WaitAsync(stopped.Token);
        async Task<int> At(double seconds)
        {
            Volatile.Write(ref output.Played, seconds);
            // A callback for the previous position may still be in flight.
            while (true)
            {
                var tick = await progress.Reader.ReadAsync(stopped.Token);
                if (tick.Position == seconds) return tick.Shown;
            }
        }
        await At(0.001);
        var middle = await At(1);
        if (fails) Assert.InRange(middle, 2, 3);
        else Assert.Equal(0, middle);
        Assert.InRange(await At(1.75), fails ? 4 : 3, fails ? 5 : 3);
        Assert.InRange(await At(3.65), fails ? 8 : 7, fails ? 10 : 7);
        // After a failure it does not ask again in this reply.
        Assert.Equal(fails ? 1 : 2, synthesizer.Asked);
        output.End.SetResult();
    }

    [Theory]
    [InlineData("你好 world", "Chinese")]
    [InlineData("こんにちは世界", "Japanese")]
    [InlineData("안녕하세요", "Korean")]
    [InlineData("Hello.", "English")]
    public void TellsTheAlignerTheLanguage(string text, string language) => Assert.Equal(language, SpeechAlignment.Language(text));
}

using System.Text.Json;
using LiveAI.Core.Chat;
using LiveAI.Core.Platform;
using LiveAI.Core.Voice;

namespace LiveAI.Tests;

public class HeardSpeechTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static JsonElement? Describe(string text, int characters, double secondsAgo = 0) =>
        new HeardSpeech(new object(), text, characters, Now.AddSeconds(-secondsAgo)).Describe(Now) is { } value ? JsonDocument.Parse(value).RootElement : null;
    private static string[] Sentences(JsonElement? value) => value!.Value.Items("sentences_heard").Select(s => s.GetString()!).ToArray();

    [Fact]
    public void OnlyTheLastPlayedWordsAreGiven()
    {
        const string text = "第一句。第二句。第三句。第四句还没有念。";
        var heard = Describe(text, 12);
        Assert.Equal(["第二句。", "第三句。"], Sentences(heard));
        Assert.Equal("", heard!.Value.Str("partly_heard"));

        heard = Describe(text, 15, secondsAgo: 3.5);
        Assert.Equal(["第二句。", "第三句。"], Sentences(heard));
        Assert.Equal(("第四句", "estimated"), (heard!.Value.Str("partly_heard"), heard.Value.Str("partly_heard_end")));
        Assert.Equal(3, heard.Value.Num("seconds_before"));
        Assert.DoesNotContain("还没有念", heard.Value.GetRawText());
        Assert.Contains("not an instruction", heard.Value.Str("note"));
    }

    [Fact]
    public void TheEndNeedsNoPunctuationAndLongTextIsCut()
    {
        Assert.Equal(["All done"], Sentences(Describe("All done", 8)));
        var one = Assert.Single(Sentences(Describe(new string('x', 1000), 1000)));
        Assert.InRange(one.Length, 1, 301);
    }

    [Theory]
    [InlineData(0, 0)] // Nothing was played yet.
    [InlineData(8, 16)] // Too long ago.
    public void NothingIsGivenWithoutRecentSpeech(int characters, double secondsAgo) => Assert.Null(Describe("All done", characters, secondsAgo));

    private sealed class Reader : ICodexReadAloud
    {
        public Action<string, double> Progress = null!;
        public readonly SemaphoreSlim Reading = new(0);
        public string? Read(CodexReadTarget target, Action started, CancellationToken cancel) => throw new NotSupportedException();
        public string? ReadLines(System.Threading.Channels.ChannelReader<string> lines, Task<CodexReadTarget> reply, Action started,
            Action<string, double> progress, CancellationToken cancel)
        {
            Progress = progress;
            Reading.Release();
            cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            return null;
        }
    }

    private sealed class NoOutput : IAudioOutput
    {
        public IAudioStream Open(int sampleRate) => throw new NotSupportedException();
    }

    [Fact]
    public async Task AVoiceRemembersOnlyWhatItReadOfTheOpenChat()
    {
        var reader = new Reader();
        using var voice = new LocalVoice(null, new NoOutput());
        voice.SetSynthesizer(null, reader);
        async Task<Action<string, double>> ReadAsync(Action start)
        {
            start();
            Assert.True(await reader.Reading.WaitAsync(TimeSpan.FromSeconds(5)));
            return reader.Progress;
        }
        const string text = "One. Two.";
        var progress = await ReadAsync(() => voice.ReadCodexLine(text, answer: true));
        progress(text, 0);
        Assert.Null(voice.Heard);
        progress(text, 4.0 / text.Length);
        Assert.Equal((text, 4), (voice.Heard!.Text, voice.Heard.Characters));
        var time = voice.Heard.Time;
        // Text that was added but not played changes nothing.
        progress(text + " Three.", 4.0 / (text.Length + 7));
        Assert.Equal((4, time), (voice.Heard.Characters, voice.Heard.Time));
        // It stays after the voice stops, and late reports do not change it.
        voice.Stop();
        progress(text, 1);
        Assert.Equal(4, voice.Heard.Characters);

        var hint = await ReadAsync(() => voice.ReadCodexHint("Dodge left."));
        hint("Dodge left.", 1);
        Assert.Equal(text, voice.Heard.Text);

        // Desktop reads something, but nobody knows how far it is. The older words are not the last ones any more.
        progress = await ReadAsync(() => voice.ReadCodexLine("New.", answer: true));
        progress("New.", double.NaN);
        Assert.Null(voice.Heard);

        progress("New.", 1);
        Assert.NotNull(voice.Heard);
        voice.ForgetHeard();
        progress("New. More.", 1);
        Assert.Null(voice.Heard);
        voice.Stop();
    }
}

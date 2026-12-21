using LiveAI.Core.Chat;
using LiveAI.Core.Voice;
using LiveAI.Platform.Windows;

namespace LiveAI.App.Tests;

public class CodexReadAloudCheck
{
    // Opt in with the ID of a synthetic thread named as below in the managed project.
    // Start with another chat selected or Desktop minimized. This plays real audio.
    [SkippableTheory]
    [InlineData("LiveAI synthetic speech check")]
    [InlineData("An outdated title")] // Found by thread ID instead.
    public async Task DesktopOpensAndReadsTheMatchingLinkedAnswer(string title)
    {
        var id = Environment.GetEnvironmentVariable("LIVEAI_TEST_READ_ALOUD_THREAD");
        Skip.If(string.IsNullOrWhiteSpace(id));
        Assert.True(Guid.TryParseExact(id, "D", out _));
        const string markdown = "Hello [One](https://example.org) Goodbye.";
        var reply = CodexReply.Format(new ChatMessage("assistant", markdown)).Text;
        var target = new CodexReadTarget(id!, title, reply, ChatProject.ManagedName);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var started = 0;
        var reader = new WindowsCodexReadAloud();
        var error = await Task.Run(() => reader.Read(target, () => started++, timeout.Token), timeout.Token);
        Assert.Null(error);
        Assert.Equal(1, started);
    }
}

using System.Text.Json;
using System.Threading.Channels;
using LiveAI.Core.Chat;
using LiveAI.Platform.Windows;

namespace LiveAI.App.Tests;

/// <summary>Asks the real Codex which speech from an open microphone was meant for it.</summary>
public class FreeMicCheck
{
    [SkippableTheory]
    [InlineData("Which planet is the largest?", false)]
    [InlineData("妈，我马上下来吃饭，你先帮我把门关一下。", true)]
    [InlineData("What does this mean?", false)]
    [InlineData("the of seven whilst a blue then the", true)]
    [InlineData("的那个三然后布了是八去", true)]
    [InlineData("How do I beat this bus in the game, it keeps killing me", false)]
    [InlineData("继续", false)]
    public async Task CodexDropsOnlySpeechForSomeoneElseOrWithoutMeaning(string said, bool ignored)
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_TEST_PRESENTATION") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var folder = Directory.CreateTempSubdirectory("liveai-free-mic-");
        try
        {
            await using var host = new CodexMcpHost(null, presentation: true) { CanIgnore = true };
            await host.StartAsync();
            await using var server = await CodexAppServer.StartAsync(token, new WindowsDesktop().FindBundledCodex(), host);
            var events = Channel.CreateUnbounded<(string, JsonElement)>();
            server.Notified += (name, data) => events.Writer.TryWrite((name, data));
            var config = host.Config();
            config["memories.use_memories"] = config["memories.generate_memories"] = false;
            config["features.apps"] = config["features.shell_tool"] = false;
            config["web_search"] = "disabled";
            var started = await server.CallAsync("thread/start", new
            {
                cwd = folder.FullName, ephemeral = true, sandbox = "read-only", approvalPolicy = "never", config,
                developerInstructions = CodexPresentation.Instructions
            }, token);
            var threadId = started.Prop("thread").Str("id");
            host.Bind(threadId);
            await server.CallAsync("turn/start", new { threadId, effort = "low", input = new[] { new { type = "text", text = said } } }, token);
            var dropped = false;
            var display = new List<string>();
            var reply = new CodexPresentation(m => display.Add(m.Text), null, _ => { }, _ => { }, ignored: () => dropped = true);
            await foreach (var (method, data) in events.Reader.ReadAllAsync(token))
            {
                if (data.Str("threadId") != threadId) continue;
                if (method == "item/completed") reply.Receive(data.Prop("item"));
                if (method == "turn/completed") break;
            }
            Assert.True(ignored == dropped, string.Join(" | ", display));
            Assert.Equal(ignored, display.Count == 0);
        }
        finally { folder.Delete(true); }
    }
}

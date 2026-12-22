using System.Threading.Channels;
using System.Text.Json;
using LiveAI.Core.Chat;
using LiveAI.Core.Platform;
using LiveAI.Platform.Windows;
using SkiaSharp;

namespace LiveAI.App.Tests;

/// <summary>A real Codex chat with Auto screenshots: it looks only when the message needs it, and then at the start of speech.</summary>
public class AutoSnapshotsCheck
{
    /// <summary>Synthetic windows drawn with a line of text. The window in front changes after the first set.</summary>
    private sealed class Camera : ISnapshotCamera
    {
        public static readonly CaptureSource Screen = new("display:1", CaptureKind.Display, "Whole screen", 100, "1280×720");
        public static readonly CaptureSource Installer = new("window:setup.exe|Setup", CaptureKind.Window, "Setup Wizard", 1);
        public static readonly CaptureSource Notes = new("window:notes.exe|Notes", CaptureKind.Window, "Notes", 2);
        public volatile CaptureSource Front = Installer;
        public bool Enabled => true;
        public CaptureSource? Foreground() => Front;
        public CaptureSource? Pinned() => null;
        public string? MissingPin() => null;
        public IReadOnlyList<CaptureSource> Sources() => [Screen, Installer, Notes];

        public Task<byte[]?[]> CaptureAsync(IReadOnlyList<CaptureSource> sources, CancellationToken token) =>
            Task.FromResult(sources.Select(s => (byte[]?)Draw(s == Installer ? "Setup failed: error code 4711" : s == Notes ? "Shopping list: apples, bread" : "Desktop")).ToArray());

        private static byte[] Draw(string text)
        {
            using var bitmap = new SKBitmap(900, 300);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.White);
            using var font = new SKFont(SKTypeface.Default, 44);
            using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            canvas.DrawText(text, 30, 160, font, paint);
            using var data = bitmap.Encode(SKEncodedImageFormat.Webp, 100);
            return data.ToArray();
        }
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CodexLooksOnlyWhenItNeedsTo(bool needsScreen)
    {
        Skip.If(Environment.GetEnvironmentVariable("LIVEAI_TEST_SNAPSHOTS") != "1");
        var camera = new Camera();
        var snapshots = new SpeechSnapshots(camera);
        var utterance = snapshots.Begin();
        while (snapshots.Of(utterance).Count == 0) await Task.Delay(10);
        // The user went on to another window before the message arrived.
        camera.Front = Camera.Notes;
        await Task.Delay(1200);
        snapshots.End(utterance);
        await snapshots.Finished(utterance);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var token = timeout.Token;
        var folder = Directory.CreateTempSubdirectory("liveai-auto-");
        try
        {
            await using var host = new CodexMcpHost(null, presentation: true) { Snapshots = snapshots };
            await host.StartAsync();
            await using var server = await CodexAppServer.StartAsync(token, new WindowsDesktop().FindBundledCodex(), host);
            var events = Channel.CreateUnbounded<(string Method, JsonElement Data)>();
            server.Notified += (name, data) => events.Writer.TryWrite((name, data));
            var started = await server.CallAsync("thread/start", new
            {
                cwd = folder.FullName, ephemeral = true, sandbox = "read-only", approvalPolicy = "never", config = host.Config(),
                developerInstructions = CodexPresentation.Instructions + "\n\n" + SnapshotTools.Instructions
            }, token);
            var threadId = started.Prop("thread").Str("id");
            host.Bind(threadId);
            var calls = new List<string>();
            var answer = "";
            await server.CallAsync("turn/start", new
            {
                threadId, effort = "low", input = new[] { new { type = "text", text = needsScreen
                    ? "What error code was the installer showing when I started talking? Answer with the number."
                    : "What is seventeen plus twenty-five? Answer with the number." } }
            }, token);
            await foreach (var (method, data) in events.Reader.ReadAllAsync(token))
            {
                if (data.Str("threadId") != threadId) continue;
                if (method == "item/completed" && data.Prop("item") is var item)
                {
                    // Answers may also come through LiveAI's presentation tools.
                    if (item.Str("type") == "mcpToolCall") { calls.Add(item.Str("tool")); answer += item.Prop("arguments").ToString(); }
                    if (item.Str("type") == "agentMessage") answer += item.Str("text");
                }
                if (method == "turn/completed") break;
            }
            Console.WriteLine($"{(needsScreen ? "needs" : "no")} screen: calls {string.Join(", ", calls)}; answer {answer}");
            if (needsScreen)
            {
                Assert.Contains(SnapshotTools.Get, calls);
                Assert.Contains("4711", answer);
            }
            else
            {
                Assert.DoesNotContain(calls, c => SnapshotTools.All.ContainsKey(c));
                Assert.Contains("42", answer);
            }
        }
        finally { folder.Delete(true); }
    }
}

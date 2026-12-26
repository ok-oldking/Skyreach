using System.Threading.Channels;
using System.Text.Json;
using Skyreach.App.Services;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;
using Skyreach.Platform.Windows;
using SkiaSharp;

namespace Skyreach.App.Tests;

/// <summary>Opt-in: set SKYREACH_TEST_SNAPSHOTS=1. A real Codex chat finds and reads small text on a made-up 5K screen through the picture tools.</summary>
public class SmallTextCheck(Xunit.Abstractions.ITestOutputHelper log)
{
    private sealed class Camera(byte[] picture) : ISnapshotCamera
    {
        private static readonly CaptureSource Screen = new("display:1", CaptureKind.Display, "Whole screen", 100, "5120×2160");
        public bool Enabled => true;
        public CaptureSource? Foreground() => null;
        public IReadOnlyList<CaptureSource> Sources() => [Screen];
        public Task<byte[]?[]> CaptureAsync(IReadOnlyList<CaptureSource> sources, CancellationToken token) => Task.FromResult(sources.Select(_ => (byte[]?)picture).ToArray());
        public byte[] Compact(byte[] picture) => CompactPicture.Of(picture);
        public (int Width, int Height)? CompactSize(byte[] picture) => CompactPicture.Size(picture);
        public byte[]? Part(byte[] picture, PictureArea area) => CompactPicture.Part(picture, area);
    }

    private static byte[] Draw()
    {
        using var bitmap = new SKBitmap(5120, 2160);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(30, 34, 40));
        using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var big = new SKFont(SKTypeface.FromFamilyName("Segoe UI"), 64);
        using var small = new SKFont(SKTypeface.FromFamilyName("Segoe UI"), 18);
        foreach (var (name, code, x, y) in new[] { ("Fuel", "K7RM2X", 300, 400), ("Cargo", "W4HN9T", 3700, 500), ("Crew", "P3VC6D", 1500, 1500), ("Engine", "Z8GA5J", 4200, 1700) })
        {
            canvas.DrawText(name, x, y, big, white);
            canvas.DrawText("Serial " + code, x, y + 50, small, white);
        }
        return WindowsScreenCapture.EncodeSnapshot(bitmap);
    }

    [SkippableFact]
    public async Task CodexReadsSmallTextOnALargeScreen()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_TEST_SNAPSHOTS") != "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var token = timeout.Token;
        var folder = Directory.CreateTempSubdirectory("skyreach-small-");
        try
        {
            await using var host = new CodexMcpHost(presentation: true) { Snapshots = new SpeechSnapshots(new Camera(Draw())) };
            await host.StartAsync();
            await using var server = await CodexAppServer.StartAsync(token, host);
            var events = Channel.CreateUnbounded<(string Method, JsonElement Data)>();
            server.Notified += (name, data) => events.Writer.TryWrite((name, data));
            var started = await server.CallAsync("thread/start", new
            {
                cwd = folder.FullName, ephemeral = true, sandbox = "read-only", approvalPolicy = "never", config = host.Config(), developerInstructions = host.Instructions(null)
            }, token);
            var threadId = started.Prop("thread").Str("id");
            host.Bind(threadId);
            var answer = "";
            await server.CallAsync("turn/start", new
            {
                threadId, effort = "low", input = new[] { new { type = "text", text = "Look at my whole screen now. Which serial is under Engine? Answer with the serial." } }
            }, token);
            await foreach (var (method, data) in events.Reader.ReadAllAsync(token))
            {
                if (data.Str("threadId") != threadId) continue;
                if (method == "item/completed" && data.Prop("item") is var item)
                {
                    if (item.Str("type") == "mcpToolCall") { log.WriteLine($"{item.Str("tool")} {item.Prop("arguments")}"); answer += item.Prop("arguments").ToString(); }
                    if (item.Str("type") == "agentMessage") answer += item.Str("text");
                }
                if (method == "turn/completed") break;
            }
            log.WriteLine(answer);
            Assert.Contains("Z8GA5J", answer);
        }
        finally { folder.Delete(true); }
    }
}

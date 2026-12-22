using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using LiveAI.Core.Chat;
using LiveAI.Core.Platform;

namespace LiveAI.Tests;

public class SpeechSnapshotsTests
{
    /// <summary>A desktop whose window in front can be switched. Each picture names its window and when it was taken.</summary>
    private sealed class Camera : ISnapshotCamera
    {
        public static readonly CaptureSource Screen = new("display:1", CaptureKind.Display, "Whole screen", 100, "1920×1080");
        public static readonly CaptureSource Editor = new("window:code.exe|Editor", CaptureKind.Window, "Editor", 1);
        public static readonly CaptureSource Browser = new("window:chrome.exe|Browser", CaptureKind.Window, "Browser", 2);
        public static readonly CaptureSource Game = new("window:game.exe|Game", CaptureKind.Window, "Game", 3);

        public volatile bool On = true;
        public volatile CaptureSource? Front = Editor;
        public string PinKey = "";
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public readonly List<(TimeSpan At, string[] Titles)> Sets = [];
        public int Version;

        public bool Enabled => On;
        public CaptureSource? Foreground() => Front;
        public CaptureSource? Pinned() => Sources().FirstOrDefault(s => s.Key == PinKey && PinKey.Length > 0);
        public string? MissingPin() => PinKey.Length == 0 ? null : "Closed game";
        public IReadOnlyList<CaptureSource> Sources() => [Screen, Editor, Browser, Game];

        public Task<byte[]?[]> CaptureAsync(IReadOnlyList<CaptureSource> sources, CancellationToken token)
        {
            lock (Sets) Sets.Add((Clock.Elapsed, sources.Select(s => s.Title).ToArray()));
            return Task.FromResult(sources.Select(s => (byte[]?)Encoding.UTF8.GetBytes($"{s.Title} v{Version}")).ToArray());
        }
    }

    private static string Text(Snapshot picture) => Encoding.UTF8.GetString(picture.Webp);
    private static string Text(ToolResult result) => Encoding.UTF8.GetString(result.Image!);

    private static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

    [Fact]
    public async Task SpeechStartKeepsTheWindowInFrontAfterTheUserSwitches()
    {
        var camera = new Camera();
        var snapshots = new SpeechSnapshots(camera) { Interval = TimeSpan.FromMilliseconds(200) };
        var utterance = snapshots.Begin();
        while (snapshots.Of(utterance).Count < 2) await Task.Delay(5);
        // The user goes to another window while still speaking.
        camera.Front = Camera.Browser;
        while (!snapshots.Of(utterance).Any(p => p.Title == "Browser")) await Task.Delay(5);
        snapshots.End(utterance);
        await snapshots.Finished(utterance);

        var onset = snapshots.Of(utterance).Where(p => p.Set == 0).ToList();
        Assert.Equal(["foreground", "screen"], onset.Select(p => p.View));
        Assert.Equal("Editor", onset[0].Title);
        Assert.Equal(TimeSpan.Zero, onset[0].Offset);

        var first = await snapshots.CallAsync(SnapshotTools.Get, Args(new { utterance, second = 0, view = "foreground" }), default);
        Assert.False(first.Error);
        Assert.Equal("image/webp", first.ImageType);
        Assert.Equal("Editor v0", Text(first));
        Assert.Contains("not now", first.Text);
        var later = await snapshots.CallAsync(SnapshotTools.Get, Args(new { second = 60 }), default);
        Assert.Equal("Browser v0", Text(later));

        var list = (await snapshots.CallAsync(SnapshotTools.List, Args(new { }), default)).Text;
        Assert.Contains($"Utterance {utterance}", list);
        Assert.Contains("\"Editor\"", list);
        Assert.Contains("\"Browser\"", list);
        Assert.Contains("pinned: no window is pinned.", list);
        // Without a pinned window there is no such picture, and the agent is told which views exist.
        var pinned = await snapshots.CallAsync(SnapshotTools.Get, Args(new { view = "pinned" }), default);
        Assert.True(pinned.Error);
        Assert.Contains("foreground, screen", pinned.Text);
    }

    [Fact]
    public async Task APinnedWindowIsTakenAlsoWhenItIsNotInFront()
    {
        var camera = new Camera { PinKey = Camera.Game.Key };
        var snapshots = new SpeechSnapshots(camera);
        var utterance = snapshots.Begin();
        snapshots.End(utterance);
        await snapshots.Finished(utterance);
        Assert.Equal(["foreground", "pinned", "screen"], snapshots.Of(utterance).Select(p => p.View));
        Assert.Equal("Game v0", Text(await snapshots.CallAsync(SnapshotTools.Get, Args(new { view = "pinned" }), default)));

        // Pinned but closed: the list says so.
        camera.PinKey = "window:closed.exe|Closed";
        var second = snapshots.Begin();
        snapshots.End(second);
        await snapshots.Finished(second);
        Assert.DoesNotContain(snapshots.Of(second), p => p.View == "pinned");
        Assert.Contains("pinned: \"Closed game\" was not open.", snapshots.List(second));

        // The window in front and the pinned one are the same window: it is taken once, and both views show it.
        camera.PinKey = Camera.Editor.Key;
        var third = snapshots.Begin();
        snapshots.End(third);
        await snapshots.Finished(third);
        Assert.Equal(["foreground", "pinned", "screen"], snapshots.Of(third).Select(p => p.View));
        Assert.Equal(["Editor", "Whole screen"], camera.Sets[^1].Titles);
    }

    [Fact]
    public async Task SetsFollowEachSecondOfSpeechAndStopWhenItEnds()
    {
        var camera = new Camera();
        var snapshots = new SpeechSnapshots(camera);
        Assert.Equal(TimeSpan.FromSeconds(1), snapshots.Interval);
        var start = camera.Clock.Elapsed;
        var utterance = snapshots.Begin();
        while (camera.Sets.Count < 4) await Task.Delay(10);
        // Pictures change while the user speaks.
        camera.Version = 1;
        while (camera.Sets.Count < 5) await Task.Delay(10);
        snapshots.End(utterance);
        var ended = camera.Clock.Elapsed;
        await snapshots.Finished(utterance);
        await Task.Delay(1500);

        // Taken at 0, 1, 2, 3 and 4 seconds after speech began, and none after it ended.
        var times = camera.Sets.Select(s => (s.At - start).TotalSeconds).ToList();
        Assert.Equal(5, times.Count);
        for (var i = 0; i < times.Count; i++) Assert.InRange(times[i], i, i + 0.25);
        Assert.All(camera.Sets, s => Assert.True(s.At <= ended));

        var pictures = snapshots.Of(utterance);
        Assert.Equal([0, 1, 2, 3, 4], pictures.Where(p => p.View == "foreground").Select(p => (int)p.Offset.TotalSeconds));
        // The first set is still there with the later ones.
        Assert.Equal("Editor v0", Text(await snapshots.CallAsync(SnapshotTools.Get, Args(new { utterance, second = 0 }), default)));
        Assert.Equal("Editor v0", Text(await snapshots.CallAsync(SnapshotTools.Get, Args(new { utterance, second = 3.5 }), default)));
        Assert.Equal("Editor v1", Text(await snapshots.CallAsync(SnapshotTools.Get, Args(new { utterance, second = 4 }), default)));
        // Unchanged pictures share their bytes.
        Assert.Same(pictures[0].Webp, pictures.First(p => p.View == "foreground" && p.Set == 3).Webp);
        Assert.Contains("0-4s \"Editor\" (2 different pictures)", snapshots.List(utterance));
        Assert.Contains("spoke 4", snapshots.List(utterance));
    }

    [Fact]
    public async Task SpeechThatIsNotForLiveAIKeepsNoPictures()
    {
        var snapshots = new SpeechSnapshots(new Camera()) { Interval = TimeSpan.FromMilliseconds(50) };
        var utterance = snapshots.Begin();
        await Task.Delay(120);
        snapshots.Discard(utterance);
        await Task.Delay(100);
        Assert.Empty(snapshots.Of(utterance));
        Assert.Contains("No pictures yet", snapshots.List(null));
    }

    [Fact]
    public async Task AFreshCaptureIsNotFromSpeech()
    {
        var camera = new Camera();
        var snapshots = new SpeechSnapshots(camera);
        var windows = await snapshots.CallAsync(SnapshotTools.Capture, Args(new { }), default);
        Assert.Null(windows.Image);
        Assert.Contains("\"Browser\"", windows.Text);
        camera.Version = 7;
        var fresh = await snapshots.CallAsync(SnapshotTools.Capture, Args(new { window = "brow" }), default);
        Assert.Equal("Browser v7", Text(fresh));
        Assert.Equal("image/webp", fresh.ImageType);
        Assert.Contains("taken now", fresh.Text);
        Assert.Contains("not from when the user spoke", fresh.Text);
        Assert.Equal("Whole screen v7", Text(await snapshots.CallAsync(SnapshotTools.Capture, Args(new { window = "screen" }), default)));
        Assert.True((await snapshots.CallAsync(SnapshotTools.Capture, Args(new { window = "Paint" }), default)).Error);
        // Nothing of this is kept as speech pictures.
        Assert.Contains("No pictures yet", snapshots.List(null));
    }

    [Fact]
    public async Task OutsideAutoTheToolsTakeNoPictures()
    {
        var camera = new Camera { On = false };
        var snapshots = new SpeechSnapshots(camera);
        foreach (var tool in SnapshotTools.All.Keys)
        {
            var answer = await snapshots.CallAsync(tool, Args(new { window = "screen" }), default);
            Assert.True(answer.Error);
            Assert.Contains("not Auto", answer.Text);
        }
        Assert.Empty(camera.Sets);
    }

    [Fact]
    public async Task OldUtterancesAndPicturesGoFirst()
    {
        var camera = new Camera();
        var snapshots = new SpeechSnapshots(camera) { Interval = TimeSpan.FromMilliseconds(20), KeptUtterances = 2, KeptPerUtterance = 6 };
        var first = snapshots.Begin();
        snapshots.End(first);
        await snapshots.Finished(first);
        var second = snapshots.Begin();
        while (camera.Sets.Count < 8) await Task.Delay(5);
        snapshots.End(second);
        await snapshots.Finished(second);
        var kept = snapshots.Of(second);
        Assert.Equal(6, kept.Count);
        // The start of speech stays; the oldest pictures after it go.
        Assert.Equal(2, kept.Count(p => p.Set == 0));
        var third = snapshots.Begin();
        snapshots.End(third);
        await snapshots.Finished(third);
        Assert.Empty(snapshots.Of(first));
        Assert.NotEmpty(snapshots.Of(second));
    }

    [Fact]
    public async Task TheNoteTellsCodexWhereThePicturesAre()
    {
        var snapshots = new SpeechSnapshots(new Camera());
        var utterance = snapshots.Begin();
        snapshots.End(utterance);
        await snapshots.Finished(utterance);
        var note = snapshots.Note(utterance);
        Assert.Contains($"utterance {utterance}", note);
        Assert.Contains("Auto", note);
        Assert.Contains("list_snapshots", note);
        Assert.Contains("views: foreground, screen", note);
    }

    [Fact]
    public async Task LiveAIsToolServerReturnsThePicturesAsWebp()
    {
        var snapshots = new SpeechSnapshots(new Camera());
        var utterance = snapshots.Begin();
        snapshots.End(utterance);
        await snapshots.Finished(utterance);
        await using var host = new CodexMcpHost(null, presentation: true) { Snapshots = snapshots };
        await host.StartAsync();
        var process = new ProcessStartInfo();
        host.ConfigureProcess(process);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", process.Environment["LIVEAI_MCP_KEY"]);
        async Task<JsonElement> Rpc(string method, object parameters)
        {
            using var response = await client.PostAsJsonAsync(host.Url, new { jsonrpc = "2.0", id = 1, method, @params = parameters });
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).Prop("result");
        }
        var tools = (await Rpc("tools/list", new { })).Items("tools").ToDictionary(t => t.Str("name"));
        Assert.All(SnapshotTools.All.Keys, name => Assert.Contains(name, tools.Keys));
        Assert.Empty(tools[SnapshotTools.Get].Prop("inputSchema").Items("required"));
        var enabled = JsonSerializer.SerializeToElement(host.Config()).Prop("mcp_servers").Prop("liveai").Items("enabled_tools").Select(t => t.GetString());
        Assert.Contains(SnapshotTools.Get, enabled);

        object Call(object arguments, string thread = "chat") => new { name = SnapshotTools.Get, arguments, _meta = new { threadId = thread } };
        // Only the chat in progress can read them.
        Assert.True((await Rpc("tools/call", Call(new { }))).Bool("isError"));
        host.Bind("chat");
        Assert.True((await Rpc("tools/call", Call(new { }, "other"))).Bool("isError"));
        var answer = await Rpc("tools/call", Call(new { utterance, view = "screen" }));
        Assert.False(answer.Bool("isError"));
        var image = answer.Items("content").Single(c => c.Str("type") == "image");
        Assert.Equal("image/webp", image.Str("mimeType"));
        Assert.Equal("Whole screen v0", Encoding.UTF8.GetString(Convert.FromBase64String(image.Str("data"))));
    }
}

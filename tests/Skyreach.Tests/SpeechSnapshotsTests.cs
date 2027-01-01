using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Platform;

namespace Skyreach.Tests;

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
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public readonly List<(TimeSpan At, string[] Titles)> Sets = [];
        public int Version;
        public Task<byte[]?[]>? Pending;

        public bool Enabled => On;
        public CaptureSource? Foreground() => Front;
        public byte[] Compact(byte[] webp) => Small ? Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(webp) + " small") : webp;
        public bool Small;
        public (int Width, int Height)? CompactSize(byte[] picture) => (100, 50);
        public byte[]? Part(byte[] picture, PictureArea area) => area.X >= 100 ? null : [0xFF, 0xD8, (byte)area.X, (byte)area.Y, (byte)area.Width, (byte)area.Height];
        public IReadOnlyList<CaptureSource> Sources() => [Screen, Editor, Browser, Game];

        public Task<byte[]?[]> CaptureAsync(IReadOnlyList<CaptureSource> sources, CancellationToken token)
        {
            lock (Sets) Sets.Add((Clock.Elapsed, sources.Select(s => s.Title).ToArray()));
            if (Pending != null) return Pending;
            return Task.FromResult(sources.Select(s => (byte[]?)Encoding.UTF8.GetBytes($"{s.Title} v{Version}")).ToArray());
        }
    }

    /// <summary>Moves only by hand, with one timer at a time.</summary>
    private sealed class HandTime : TimeProvider
    {
        private readonly object _gate = new();
        private TimeSpan _now;
        private Timer? _timer;
        private TaskCompletionSource<TimeSpan> _armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (_gate) return _now.Ticks; }

        /// <summary>Waits until something is due, which has to be at this time.</summary>
        public async Task NextAsync(TimeSpan due)
        {
            Task<TimeSpan> armed;
            lock (_gate) armed = _armed.Task;
            Assert.Equal(due, await armed.WaitAsync(TimeSpan.FromSeconds(30)));
        }

        public void Advance(TimeSpan by)
        {
            Timer? due;
            lock (_gate)
            {
                _now += by;
                due = _timer?.Due <= _now ? _timer : null;
                if (due != null) (_timer, _armed) = (null, new(TaskCreationOptions.RunContinuationsAsynchronously));
            }
            due?.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                _timer = new(this, () => callback(state), _now + dueTime);
                _armed.TrySetResult(_timer.Due);
                return _timer;
            }
        }

        private sealed class Timer(HandTime owner, Action fire, TimeSpan due) : ITimer
        {
            public TimeSpan Due => due;
            public void Fire() => fire();
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { lock (owner._gate) if (owner._timer == this) owner._timer = null; }
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
    }

    private static string Text(Snapshot picture) => Encoding.UTF8.GetString(picture.Image);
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
        // A view that does not exist: the agent is told which views do.
        var missing = await snapshots.CallAsync(SnapshotTools.Get, Args(new { view = "screen2" }), default);
        Assert.True(missing.Error);
        Assert.Contains("foreground, screen", missing.Text);
    }

    [Fact]
    public async Task TurningThemOffStopsThePicturesAndForgetsThem()
    {
        var camera = new Camera();
        var snapshots = new SpeechSnapshots(camera) { Interval = TimeSpan.FromMilliseconds(50) };
        var kept = snapshots.Begin();
        snapshots.End(kept);
        await snapshots.Finished(kept);
        var running = snapshots.Begin();
        while (snapshots.Of(running).Count == 0) await Task.Delay(5);
        camera.On = false;
        snapshots.Clear();
        var sets = camera.Sets.Count;
        await Task.Delay(300);
        Assert.InRange(camera.Sets.Count, sets, sets + 1);
        Assert.Empty(snapshots.Of(kept));
        Assert.Empty(snapshots.Of(running));
        Assert.True((await snapshots.CallAsync(SnapshotTools.List, Args(new { }), default)).Error);
    }

    [Fact]
    public async Task SetsFollowEachSecondOfSpeechAndStopWhenItEnds()
    {
        var camera = new Camera();
        var time = new HandTime();
        var snapshots = new SpeechSnapshots(camera) { Time = time };
        Assert.Equal(TimeSpan.FromSeconds(1), snapshots.Interval);
        var utterance = snapshots.Begin();
        // Taken at 0, 1, 2, 3 and 4 seconds after speech began, and none after it ended.
        for (var second = 1; second <= 5; second++)
        {
            // The set before is published once the next one is due.
            await time.NextAsync(TimeSpan.FromSeconds(second));
            Assert.Equal(second, camera.Sets.Count);
            if (second == 5) break;
            // Pictures change while the user speaks.
            if (second == 4) camera.Version = 1;
            time.Advance(TimeSpan.FromSeconds(1));
        }
        snapshots.End(utterance);
        time.Advance(TimeSpan.FromSeconds(3));
        await snapshots.Finished(utterance).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(5, camera.Sets.Count);

        var pictures = snapshots.Of(utterance);
        Assert.Equal([0, 1, 2, 3, 4], pictures.Where(p => p.View == "foreground").Select(p => (int)p.Offset.TotalSeconds));
        // The first set is still there with the later ones.
        Assert.Equal("Editor v0", Text(await snapshots.CallAsync(SnapshotTools.Get, Args(new { utterance, second = 0 }), default)));
        Assert.Equal("Editor v0", Text(await snapshots.CallAsync(SnapshotTools.Get, Args(new { utterance, second = 3.5 }), default)));
        Assert.Equal("Editor v1", Text(await snapshots.CallAsync(SnapshotTools.Get, Args(new { utterance, second = 4 }), default)));
        // Unchanged pictures share their bytes.
        Assert.Same(pictures[0].Image, pictures.First(p => p.View == "foreground" && p.Set == 3).Image);
        Assert.Contains("0-4s \"Editor\" (2 different pictures)", snapshots.List(utterance));
        Assert.Contains("spoke 4", snapshots.List(utterance));
    }

    [Fact]
    public async Task SpeechThatIsNotForSkyreachKeepsNoPictures()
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
    public async Task PicturesAreCompactUnlessTheAgentAsksForAllDetails()
    {
        var snapshots = new SpeechSnapshots(new Camera { Small = true });
        var utterance = snapshots.Begin();
        snapshots.End(utterance);
        await snapshots.Finished(utterance);
        foreach (var (tool, whole) in new[] { (SnapshotTools.Get, "Editor v0"), (SnapshotTools.Capture, "Editor v0") })
        {
            foreach (var args in new[] { Args(new { window = "Editor" }), Args(new { window = "Editor", detail = "low" }) })
            {
                var compact = await snapshots.CallAsync(tool, args, default);
                Assert.Equal(whole + " small", Text(compact));
                Assert.Contains("detail \"high\"", compact.Text);
            }
            var all = await snapshots.CallAsync(tool, Args(new { window = "Editor", detail = "high" }), default);
            Assert.Equal(whole, Text(all));
            Assert.DoesNotContain("compact copy", all.Text);
            var wrong = await snapshots.CallAsync(tool, Args(new { window = "Editor", detail = "best" }), default);
            Assert.True(wrong.Error);
            Assert.Null(wrong.Image);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TurningOffDiscardsAnInFlightCapture(bool turnBackOn)
    {
        var frame = new TaskCompletionSource<byte[]?[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var camera = new Camera { Pending = frame.Task };
        var snapshots = new SpeechSnapshots(camera);
        var args = Args(new { window = "screen" });
        var capture = snapshots.CallAsync(SnapshotTools.Capture, args, default);
        Assert.False(capture.IsCompleted);

        camera.On = false;
        snapshots.Clear();
        camera.On = turnBackOn;
        frame.SetResult([[1, 2]]);
        var result = await capture;
        Assert.Null(result.Image);
        Assert.True(result.Error);

        camera.On = true;
        camera.Pending = null;
        Assert.Equal("Whole screen v0", Text(await snapshots.CallAsync(SnapshotTools.Capture, args, default)));
    }

    [Fact]
    public async Task TheAgentGetsAPartWithAllDetails()
    {
        var snapshots = new SpeechSnapshots(new Camera { Small = true });
        var utterance = snapshots.Begin();
        snapshots.End(utterance);
        await snapshots.Finished(utterance);
        foreach (var tool in new[] { SnapshotTools.Get, SnapshotTools.Capture })
        {
            Assert.Contains("100 x 50", (await snapshots.CallAsync(tool, Args(new { window = "Editor" }), default)).Text);
            foreach (var detail in new[] { "low", "high" })
            {
                var part = await snapshots.CallAsync(tool, Args(new { window = "Editor", detail, region = new[] { 10, 20, 30, 15 } }), default);
                Assert.False(part.Error);
                Assert.Equal([0xFF, 0xD8, 10, 20, 30, 15], part.Image!);
                Assert.Equal("image/jpeg", part.ImageType);
                Assert.Contains("[10, 20, 30, 15]", part.Text);
            }
            var outside = await snapshots.CallAsync(tool, Args(new { window = "Editor", region = new[] { 100, 0, 5, 5 } }), default);
            Assert.True(outside.Error);
            Assert.Null(outside.Image);
            foreach (var region in new object[] { new[] { 1, 2, 3 }, new[] { -1, 0, 5, 5 }, new[] { 0, 0, 0, 5 }, "all", new object[] { "a", 0, 5, 5 } })
            {
                var wrong = await snapshots.CallAsync(tool, Args(new { window = "Editor", region }), default);
                Assert.True(wrong.Error);
                Assert.Null(wrong.Image);
            }
        }
    }

    [Fact]
    public async Task PicturesAreForgottenAfterAWhile()
    {
        var snapshots = new SpeechSnapshots(new Camera()) { KeptFor = TimeSpan.FromMilliseconds(300) };
        var spoken = snapshots.Begin();
        var speaking = snapshots.Begin();
        snapshots.End(spoken);
        while (snapshots.Of(spoken).Count == 0) await Task.Delay(5);
        for (var i = 0; i < 400 && snapshots.Of(spoken).Count > 0; i++) await Task.Delay(10);
        Assert.Empty(snapshots.Of(spoken));
        Assert.True((await snapshots.CallAsync(SnapshotTools.Get, Args(new { utterance = spoken }), default)).Error);
        // The time counts from the end of speech, so what the user is still saying stays.
        Assert.NotEmpty(snapshots.Of(speaking));
        snapshots.End(speaking);
    }

    [Fact]
    public async Task WhenTurnedOffTheToolsTakeNoPictures()
    {
        var camera = new Camera { On = false };
        var snapshots = new SpeechSnapshots(camera);
        foreach (var tool in SnapshotTools.All.Keys)
        {
            var answer = await snapshots.CallAsync(tool, Args(new { window = "screen" }), default);
            Assert.True(answer.Error);
            Assert.Contains("turned automatic screenshots off", answer.Text);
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
        Assert.Contains("automatic screenshots on", note);
        Assert.Contains("list_snapshots", note);
        Assert.Contains("views: foreground, screen", note);
    }

    [Fact]
    public async Task SkyreachsToolServerReturnsThePicturesAsWebp()
    {
        var snapshots = new SpeechSnapshots(new Camera());
        var utterance = snapshots.Begin();
        snapshots.End(utterance);
        await snapshots.Finished(utterance);
        await using var host = new CodexMcpHost(presentation: true) { Snapshots = snapshots };
        await host.StartAsync();
        var process = new ProcessStartInfo();
        host.ConfigureProcess(process);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", process.Environment["SKYREACH_MCP_KEY"]);
        async Task<JsonElement> Rpc(string method, object parameters)
        {
            using var response = await client.PostAsJsonAsync(host.Url, new { jsonrpc = "2.0", id = 1, method, @params = parameters });
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).Prop("result");
        }
        var tools = (await Rpc("tools/list", new { })).Items("tools").ToDictionary(t => t.Str("name"));
        Assert.All([SnapshotTools.List, SnapshotTools.Get], name => Assert.Contains(name, tools.Keys));
        Assert.Contains(SnapshotTools.Capture, host.Instructions(null));
        Assert.Empty(tools[SnapshotTools.Get].Prop("inputSchema").Items("required"));
        var enabled = JsonSerializer.SerializeToElement(host.Config()).Prop("mcp_servers").Prop("skyreach").Items("enabled_tools").Select(t => t.GetString());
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

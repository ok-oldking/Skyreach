using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Platform;

namespace Skyreach.Tests;

public class CompanionTests
{
    internal sealed class Recorder : IAppTools
    {
        public readonly List<(string Tool, string Args, bool MayChange)> Calls = [];
        public Task<ToolResult> CallAsync(string tool, JsonElement args, bool mayChange, CancellationToken token)
        {
            Calls.Add((tool, args.ValueKind == JsonValueKind.Undefined ? "" : args.GetRawText(), mayChange));
            return Task.FromResult(new ToolResult(tool, Image: [42]));
        }
    }

    [Fact]
    public async Task HostedMcpRequiresBothKeyAndThreadAndNeverAcceptsBrowserOrigins()
    {
        var app = new Recorder();
        await using var host = new CodexMcpHost { App = app };
        await host.StartAsync();
        host.Bind("allowed");
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        Task<HttpResponseMessage> Rpc(string method, object parameters) => client.PostAsJsonAsync(host.Url, new { jsonrpc = "2.0", id = 1, method, @params = parameters });
        Task<HttpResponseMessage> Send(string thread, string name = AppTools.Status, object? args = null) =>
            Rpc("tools/call", new { name, arguments = args ?? new { }, _meta = new { threadId = thread } });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("allowed")).StatusCode);
        var start = new ProcessStartInfo();
        host.ConfigureProcess(start);
        var key = start.Environment["SKYREACH_MCP_KEY"]!;
        Assert.DoesNotContain(key, JsonSerializer.Serialize(host.Config()));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        client.DefaultRequestHeaders.Add("Origin", "https://example.org");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("allowed")).StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        async Task<JsonElement> Read(Task<HttpResponseMessage> call) => (await (await call).Content.ReadFromJsonAsync<JsonElement>()).Prop("result");

        var listed = (await Read(Rpc("tools/list", new { }))).Items("tools").ToList();
        Assert.Equal([AppTools.Status, AppTools.List, AppTools.Change, AppTools.Act], listed.Select(t => t.Str("name")));
        Assert.Equal(["action"], listed[3].Prop("inputSchema").Items("required").Select(r => r.GetString()!));
        Assert.True((await Read(Send("different"))).Prop("isError").GetBoolean());
        Assert.Empty(app.Calls);
        var content = (await Read(Send("allowed"))).Items("content").ToArray();
        Assert.Equal(AppTools.Status, content[0].Str("text"));
        Assert.Equal("Kg==", content[1].Str("data"));
        Assert.True(app.Calls.Single().MayChange);

        // Text from another agent may neither change anything nor count as the user's yes.
        host.IsReport = true;
        await Read(Send("allowed", AppTools.Act, new { action = AppTools.Quit, confirmed = true }));
        Assert.False(app.Calls[^1].MayChange);
        host.IsReport = false;
        host.Bind(null);
        Assert.True((await Read(Send("allowed"))).Prop("isError").GetBoolean());
        Assert.Equal(2, app.Calls.Count);
    }

    [Fact]
    public void PreferencesCanBeAddedForgottenAndBroughtBack()
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "settings.json");
        var store = new SettingsStore(path);
        try
        {
            var learner = new PreferenceLearner(store);
            var item = new ReviewedPreference("gaming", "Mention mistakes only");
            Assert.True(item.Valid);
            Assert.False(new ReviewedPreference("gaming", "two\nlines").Valid);
            Assert.False(new ReviewedPreference("cooking", "Mention mistakes only").Valid);
            learner.Accept(item);
            store.SaveNow();
            Assert.Contains("Mention mistakes only", new SettingsStore(path).Settings.Instructions);
            learner.Forget(item);
            Assert.DoesNotContain("Mention mistakes only", store.Settings.Instructions);
            learner.Undo();
            Assert.Contains(item, store.Settings.ReviewedPreferences);
            learner.Clear();
            Assert.Empty(store.Settings.ReviewedPreferences);
        }
        finally { store.SaveNow(); folder.Delete(true); }
    }

    [Fact]
    public void ReloadTakesOnlyTheAudioCppValuesFromTheFile()
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "config.json");
        var store = new SettingsStore(path);
        try
        {
            store.Update(s => { s.AudiocppSeed = 5; s.PetIdleSeconds = 20; });
            store.SaveNow();
            var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            (saved["audiocpp_installation"], saved["audiocpp_gpu_index"], saved["audiocpp_seed"]) = ("C:/audio", 2, 7);
            (saved["pc_control"], saved["pet_idle_seconds"], saved["mirror_cdk"]) = (false, 99, "stolen");
            File.WriteAllText(path, saved.ToJsonString());
            store.ReloadAudioCpp();
            var now = store.Settings;
            Assert.Equal(("C:/audio", 2, 7L), (now.AudiocppInstallation, now.AudiocppGpuIndex, now.AudiocppSeed));
            Assert.Equal((true, 20, ""), (now.PcControl, now.PetIdleSeconds, now.MirrorCdk));

            // A file that cannot be read changes nothing.
            File.WriteAllText(path, "{ broken");
            Assert.ThrowsAny<JsonException>(store.ReloadAudioCpp);
            Assert.Equal("C:/audio", now.AudiocppInstallation);
        }
        finally { store.SaveNow(); folder.Delete(true); }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void ObservationRequiresSettlingAndSuppressesStaleDuplicateOrRapidAlerts()
    {
        var time = new TestClock();
        var run = new ObservationRun(5, time);
        Assert.False(run.ShouldCheck([0]));
        Assert.False(run.ShouldCheck([150]));
        Assert.True(run.ShouldCheck([150]));
        Assert.False(run.ShouldNotify(null, [150]));
        Assert.False(run.ShouldNotify("test", [215]));
        Assert.Equal("the window changed", run.Rejection);
        Assert.True(run.ShouldNotify("test", [150]));
        Assert.False(run.ShouldCheck([100]));
        time.Now += TimeSpan.FromSeconds(16);
        // A hint could not be shown this soon after the last one, so no check is spent on it.
        Assert.False(run.ShouldCheck([100]));
        Assert.False(run.ShouldCheck([100]));
        Assert.False(run.ShouldNotify("too soon", [150]));
        time.Now += TimeSpan.FromSeconds(16);
        Assert.False(run.ShouldCheck([150]));
        Assert.False(run.ShouldCheck([100]));
        Assert.True(run.ShouldCheck([100]));
        Assert.False(run.ShouldNotify("TEST", [100]));
        Assert.True(run.ShouldNotify("new", [100]));
        time.Now += TimeSpan.FromSeconds(32);
        Assert.False(run.ShouldNotify("too late", [100]));
        Assert.Equal(3, run.Remaining);
        Assert.True(run.TryShare([5]));
        Assert.False(run.TryShare([6]));
        Assert.Equal(2, run.Remaining);
        var limited = new ObservationRun(1, time);
        Assert.False(limited.ShouldCheck([1]));
        Assert.True(limited.ShouldCheck([1]));
        time.Now += TimeSpan.FromMinutes(1);
        Assert.False(limited.ShouldCheck([101]));
        Assert.False(limited.ShouldCheck([101]));
    }

    [Fact]
    public void ChecksSlowDownWhileNothingIsWorthSayingAndSpeedUpAfterAHintOrRequest()
    {
        var time = new TestClock();
        var run = new ObservationRun(60, time);
        byte view = 0;
        bool Check()
        {
            view = (byte)(view == 0 ? 200 : 0);
            time.Now += run.Interval;
            run.ShouldCheck([view]);
            return run.ShouldCheck([view]);
        }
        for (var i = 0; i < 9; i++) Assert.True(Check());
        Assert.Equal(TimeSpan.FromSeconds(30), run.Interval);
        Assert.True(run.ShouldNotify("hint", [view]));
        Assert.Equal(TimeSpan.FromSeconds(15), run.Interval);
        time.Now += TimeSpan.FromSeconds(10);
        for (var i = 0; i < 3; i++) Assert.True(Check());
        Assert.Equal(TimeSpan.FromSeconds(20), run.Interval);
        run.Refocus();
        time.Now += TimeSpan.FromSeconds(15);
        Assert.False(run.ShouldCheck([view]));
        Assert.True(run.ShouldCheck([view]));
    }

    [Fact]
    public void SmallButImportantChangesAndMovingGamesAreChecked()
    {
        static byte[] View(byte level, int changedCells = 0, byte change = 0)
        {
            var sample = new byte[32 * 18 * 4];
            for (var i = 0; i < sample.Length; i++) sample[i] = i % 4 == 3 ? (byte)255 : i / 4 < changedCells ? (byte)(level + change) : level;
            return sample;
        }
        var time = new TestClock();
        var run = new ObservationRun(60, time);
        Assert.False(run.ShouldCheck(View(50)));
        Assert.True(run.ShouldCheck(View(50)));
        time.Now += TimeSpan.FromSeconds(16);
        // Noise, such as a blinking cursor, is not worth a check.
        Assert.False(run.ShouldCheck(View(50, 1, 30)));
        Assert.False(run.ShouldCheck(View(50, 1, 30)));
        // An emptying health bar covers a few cells.
        Assert.False(run.ShouldCheck(View(50, 5, 60)));
        Assert.True(run.ShouldCheck(View(50, 5, 60)));
        // After a minute, even a small change counts. An unchanged window never does.
        time.Now += TimeSpan.FromSeconds(61);
        Assert.False(run.ShouldCheck(View(50, 5, 60)));
        Assert.False(run.ShouldCheck(View(50, 5, 60)));
        Assert.False(run.ShouldCheck(View(50, 6, 60)));
        Assert.True(run.ShouldCheck(View(50, 6, 60)));
        // A game that keeps moving is checked after a few looks, and its hint survives a turning camera.
        time.Now += TimeSpan.FromSeconds(61);
        Assert.False(run.ShouldCheck(View(100)));
        Assert.False(run.ShouldCheck(View(140)));
        Assert.False(run.ShouldCheck(View(100)));
        Assert.True(run.ShouldCheck(View(140)));
        Assert.True(run.ShouldNotify("Dodge", View(100)));
    }

    private sealed class ObserverServer : ICodexAppServer
    {
        public event Action<string, JsonElement>? Notified;
        public int Starts;
        public bool Hold;
        public Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
        {
            var p = JsonSerializer.SerializeToElement(parameters);
            switch (method)
            {
                case "config/read": return Task.FromResult(JsonSerializer.SerializeToElement(new
                    { config = new { mcp_servers = new { other = new { enabled = true } } } }));
                case "thread/start":
                    Starts++;
                    Assert.True(p.Prop("ephemeral").GetBoolean());
                    Assert.False(p.Prop("config").Prop("memories.generate_memories").GetBoolean());
                    Assert.False(p.Prop("config").Prop("mcp_servers").Prop("other").Prop("enabled").GetBoolean());
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { thread = new { id = "watch", ephemeral = true } }));
                case "turn/start":
                    Assert.Empty(p.Items("input"));
                    Assert.False(p.Prop("toolOutput").Prop("retain").GetBoolean());
                    Assert.Equal("input_image", p.Prop("toolOutput").Items("output").Last().Str("type"));
                    void Notify(string name, object value) => Notified?.Invoke(name, JsonSerializer.SerializeToElement(value));
                    Notify("turn/completed", new { threadId = "normal", turn = new { id = "1", status = "completed" } });
                    Notify("item/completed", new { threadId = "watch", turnId = "1",
                        item = new { type = "agentMessage", phase = "commentary", text = "do not speak" } });
                    if (!Hold)
                    {
                        Notify("item/completed", new { threadId = "watch", turnId = "1",
                            item = new { type = "agentMessage", text = """{"action":"notify","message":"test"}""" } });
                        Notify("turn/completed", new { threadId = "watch", turn = new { id = "1", status = "completed" } });
                    }
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { turn = new { id = "1" } }));
                default: throw new InvalidOperationException(method);
            }
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ObservationsUsePrivateTurnsAndReloadChangedGuidance()
    {
        var server = new ObserverServer();
        await using var observer = new CodexObserver(".") { Connect = _ => Task.FromResult<ICodexAppServer>(server) };
        var input = new Observation("goal", "v1", "", new WindowFrame([1], [2]));
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Assert.Equal("test", await observer.CheckAsync(input, ct.Token));
        Assert.Equal("test", await observer.CheckAsync(input, ct.Token));
        Assert.Equal(1, server.Starts);
        Assert.Equal("test", await observer.CheckAsync(input with { Instructions = "v2" }, ct.Token));
        Assert.Equal(2, server.Starts);
        server.Hold = true;
        var check = observer.CheckAsync(input, ct.Token);
        ct.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
    }
}

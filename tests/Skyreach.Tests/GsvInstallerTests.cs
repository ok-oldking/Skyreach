using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Skyreach.Core.Configuration;
using Skyreach.Core.Localization;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

public sealed class GsvInstallerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("skyreach-gsv-").FullName;
    private readonly FileServer _server = new();
    public void Dispose()
    {
        _server.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void OnlySimplifiedChineseStartsWithMirrors()
    {
        Assert.Equal(new GsvSources("tencent", "tencent", "tencent", SpeechModelSource.ModelScope), GsvSources.From(new(), "zh"));
        foreach (var language in new[] { "en", "ja", "" })
        {
            var sources = GsvSources.From(new(), language);
            Assert.Equal(new GsvSources("official", "official", "official", SpeechModelSource.HuggingFace), sources);
            // And no failure sends them to one either.
            foreach (var part in Enum.GetValues<GsvPart>())
                foreach (var source in GsvCatalog.Order(part, sources.Of(part)))
                    Assert.All(GsvCatalog.Files(part, source), f => Assert.DoesNotContain(new[] { "tencent", "aliyun", ".cn/", "hf-mirror" }, m => f.Url(source).Contains(m)));
        }
        // The language of the app decides, not the one of Windows.
        try
        {
            Localizer.Instance.SetLanguage("zh");
            Assert.Equal("tencent", GsvSources.From(new(), Localizer.Instance.Language).PyTorch);
            Localizer.Instance.SetLanguage("en");
            Assert.Equal("official", GsvSources.From(new(), Localizer.Instance.Language).PyTorch);
        }
        finally { Localizer.Instance.SetLanguage("en"); }
    }

    [Fact]
    public void EachPartCanHaveASourceOfItsOwn()
    {
        var settings = new AppSettings { GsvTorchSource = "nju", GsvPackageSource = "official", GsvPythonSource = "gone", SttDownloadSource = SpeechModelSource.HuggingFaceMirror };
        settings.Normalize();
        Assert.Equal("", settings.GsvPythonSource);
        Assert.Equal(new GsvSources("tencent", "official", "nju", SpeechModelSource.HuggingFaceMirror), GsvSources.From(settings, "zh"));
        Assert.Equal("nju", GsvSources.From(settings, "en").PyTorch);
        Assert.Equal(["nju", "tencent", "aliyun", "official"], GsvCatalog.Order(GsvPart.PyTorch, "nju"));
        Assert.Equal(["official"], GsvCatalog.Order(GsvPart.PyTorch, "official"));
    }

    [Fact]
    public void EveryFileHasAHashAndAnAddressAtEverySource()
    {
        foreach (var part in Enum.GetValues<GsvPart>())
            foreach (var source in GsvCatalog.SourcesOf(part))
                foreach (var file in GsvCatalog.Files(part, source.Key))
                {
                    Assert.True(file.Size > 0 && file.Sha256.Length == 64 && file.Sha256.All(char.IsAsciiHexDigitLower), file.Name);
                    Assert.True(Uri.TryCreate(file.Url(source.Key), UriKind.Absolute, out var url) && url.Scheme == "https", file.Name);
                }
        var packages = GsvCatalog.Files(GsvPart.Packages, "tencent").Select(f => f.Name).ToList();
        Assert.Contains("gsv_tts_lite-0.4.8-py3-none-any.whl", packages);
        // The tools that build jieba come first, and nothing may open the speakers but Skyreach.
        Assert.StartsWith("setuptools-", packages[0]);
        Assert.StartsWith("wheel-", packages[1]);
        Assert.DoesNotContain(packages, p => p.StartsWith("sounddevice", StringComparison.Ordinal) || p.StartsWith("torch", StringComparison.Ordinal));
        Assert.All(GsvCatalog.Files(GsvPart.PyTorch, "tencent"), f => Assert.Contains("cu128-cp312", f.Name));
    }

    [Theory]
    [InlineData("7.5", "528.33", true)]
    [InlineData("12.0", "610.0", true)]
    [InlineData("8.9", "527.41", false)]
    [InlineData("6.1", "610.0", false)]
    public void OnlyCardsThatPyTorchHasCodeForAreOffered(string compute, string driver, bool runs) =>
        Assert.Equal(runs, GsvCatalog.Runs(new(0, "Card", Version.Parse(compute), Version.Parse(driver), 8L << 30)));

    private GsvFile File_(string name, byte[] data) => new(name, data.Length, Convert.ToHexStringLower(SHA256.HashData(data)), source => $"http://127.0.0.1:{_server.Port}/{source}/{name}");
    private static byte[] Noise(int size) { var data = new byte[size]; new Random(size).NextBytes(data); return data; }

    [Fact]
    public async Task AMissingOrChangedFileComesFromTheNextSourceWhichIsNoted()
    {
        var (good, missing, changed) = (Noise(1000), Noise(2000), Noise(3000));
        _server.Files["tencent/good.whl"] = good;
        _server.Files["official/missing.whl"] = missing;
        _server.Files["tencent/changed.whl"] = Noise(2999).Append((byte)1).ToArray();
        _server.Files["aliyun/changed.whl"] = changed;
        GsvFile[] files = [File_("good.whl", good), File_("missing.whl", missing), File_("changed.whl", changed)];
        var got = await GsvInstaller.DownloadAsync(GsvPart.Packages, files, ["tencent", "aliyun", "official"], _folder, 0, null, default);
        Assert.Equal(["tencent", "official", "aliyun"], got.Select(f => f.Source));
        Assert.Equal(changed, await File.ReadAllBytesAsync(got[2].Path));

        // Another try takes nothing twice, and still knows where they came from.
        _server.Files.Clear();
        got = await GsvInstaller.DownloadAsync(GsvPart.Packages, files, ["official"], _folder, 0, null, default);
        Assert.Equal(["tencent", "official", "aliyun"], got.Select(f => f.Source));
    }

    [Fact]
    public async Task ALargeFileComesInPartsAndGoesOnWhereItStopped()
    {
        var data = Noise(70 << 20);
        var file = File_("torch.whl", data);
        _server.Files["tencent/torch.whl"] = data;
        _server.StopAfter = 5 << 20;
        var got = Assert.Single(await GsvInstaller.DownloadAsync(GsvPart.PyTorch, [file], ["tencent"], _folder, 0, null, default));
        Assert.Equal(file.Sha256, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(got.Path))));
        // Each of the four parts broke off several times, and was never sent again from its start.
        Assert.True(_server.Requests > 8);
        Assert.InRange(_server.Sent, data.Length, data.Length + (4 << 20));
        Assert.Equal(["torch.whl", "torch.whl.source"], Directory.GetFiles(Path.GetDirectoryName(got.Path)!).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task WhenNoSourceHasItTheErrorNamesTheFile()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => GsvInstaller.DownloadAsync(GsvPart.Packages, [File_("gone.whl", [1, 2, 3])], ["tencent", "official"], _folder, 0, null, default));
        Assert.StartsWith("Could not download gone.whl", error.Message);
    }

    [Fact]
    public void TheVoiceNeedsASampleAndItsText()
    {
        using var server = new GsvSpeechServer();
        string Problem(GsvSettings settings) { server.Configure(settings); return server.Status().Message; }
        var sample = Path.Combine(_folder, "sample.wav");
        File.WriteAllText(sample, "");
        Assert.Contains("Download", Problem(new(false, "", sample, "你好")));
        Assert.Contains("Choose a voice sample", Problem(new(true, "", "", "你好")));
        Assert.Contains("Enter what is said", Problem(new(true, "", sample, " ")));
        Assert.Contains("not there any more", Problem(new(true, "", sample + "x", "你好")));
        server.Configure(new(true, "", sample, "你好"));
        Assert.True(server.Status().Ok);
    }

    [Fact]
    public void WeightsAreUsedAsAPair()
    {
        string Write(string name, string start) { var path = Path.Combine(_folder, name); File.WriteAllText(path, start + "rest"); return path; }
        var (gpt, pro, zip) = (Write("声音-e10.ckpt", "PK"), Write("声音_e10_s52.pth", "06"), Write("v2.pth", "PK"));
        Assert.Null(GsvSettings.WeightsProblem("", ""));
        Assert.Null(GsvSettings.WeightsProblem(gpt, pro));
        Assert.Null(GsvSettings.WeightsProblem(gpt, zip));
        Assert.Contains("both files", GsvSettings.WeightsProblem(gpt, ""));
        Assert.Contains("both files", GsvSettings.WeightsProblem("", pro));
        Assert.Contains(".ckpt", GsvSettings.WeightsProblem(pro, gpt));
        Assert.Contains(".pth", GsvSettings.WeightsProblem(gpt, gpt));
        Assert.Contains("not there", GsvSettings.WeightsProblem(gpt, pro.Replace("s52", "s53")));
        Assert.Contains("another version", GsvSettings.WeightsProblem(gpt, Write("v4.pth", "04")));

        using var server = new GsvSpeechServer();
        server.Configure(new(true, "", zip, "你好", gpt, pro));
        Assert.Equal((true, "GPT-SoVITS, 声音_e10_s52"), server.Status());
        // Never the voice of somebody else instead.
        File.Delete(pro);
        Assert.False(server.Status().Ok);
    }

    [Fact]
    public void SettingsThatWaitForTheNextStartAreAppliedOnce()
    {
        var (config, pending) = (Path.Combine(_folder, "config.json"), Path.Combine(_folder, "config.pending.json"));
        File.WriteAllText(config, """{ "language": "zh", "playing_backend": "audiocpp", "audiocpp_seed": 7 }""");
        var running = new SettingsStore(config);
        File.WriteAllText(pending, """{ "playing_backend": "gsv", "gsv_gpt_path": "E:\\声音.ckpt", "gsv_sovits_path": "E:\\声音.pth" }""");
        // A copy that still runs writes what it has in memory, and leaves the file alone.
        running.Settings.AudiocppSeed = 8;
        Assert.True(running.SaveNow() && File.Exists(pending));

        for (var start = 0; start < 2; start++)
        {
            var settings = new SettingsStore(config).Settings;
            Assert.Equal(("zh", "gsv", 8L, "E:\\声音.ckpt", "E:\\声音.pth"), (settings.Language, settings.PlayingBackend, (long)settings.AudiocppSeed, settings.GsvGptPath, settings.GsvSovitsPath));
            Assert.False(File.Exists(pending));
        }

        // What cannot be read changes nothing.
        File.WriteAllText(pending, "{ \"playing_backend\": ");
        Assert.Equal("gsv", new SettingsStore(config).Settings.PlayingBackend);
    }

    [Theory]
    // The engine that reads decides, and a sample keeps its own text.
    [InlineData("""{ "playing_backend": "audiocpp", "audiocpp_ref_audio_path": "C:/a.wav", "audiocpp_prompt_text": "a", "gsv_ref_audio_path": "C:/g.wav", "gsv_prompt_text": "g" }""", "C:/a.wav", "a")]
    [InlineData("""{ "playing_backend": "gsv", "audiocpp_ref_audio_path": "C:/a.wav", "audiocpp_prompt_text": "a", "gsv_ref_audio_path": "C:/g.wav", "gsv_prompt_text": "" }""", "C:/g.wav", "")]
    [InlineData("""{ "playing_backend": "none", "previous_reader": "gsv", "audiocpp_ref_audio_path": "C:/a.wav", "gsv_ref_audio_path": "C:/g.wav", "gsv_prompt_text": "g" }""", "C:/g.wav", "g")]
    [InlineData("""{ "playing_backend": "gsv", "audiocpp_ref_audio_path": "C:/a.wav", "audiocpp_prompt_text": "a", "gsv_ref_audio_path": "", "gsv_prompt_text": "" }""", "C:/a.wav", "a")]
    [InlineData("""{ "playing_backend": "gsv", "audiocpp_ref_audio_path": "C:/a.wav", "audiocpp_prompt_text": "a", "gsv_ref_audio_path": "C:\\A.wav" }""", "C:\\A.wav", "a")]
    [InlineData("""{ "playing_backend": "windows", "audiocpp_ref_audio_path": null }""", "", "")]
    // What is shared already stays, also when it was cleared.
    [InlineData("""{ "playing_backend": "gsv", "voice_sample_path": "", "voice_sample_text": "", "gsv_ref_audio_path": "C:/g.wav", "gsv_prompt_text": "g" }""", "", "")]
    public void TheSamplesFromBeforeBecomeOne(string json, string path, string text)
    {
        var config = Path.Combine(_folder, "config.json");
        File.WriteAllText(config, json);
        for (var start = 0; start < 2; start++)
        {
            var store = new SettingsStore(config);
            Assert.Equal((path, text), (store.Settings.VoiceSamplePath, store.Settings.VoiceSampleText));
            Assert.Equal((path, text), (GsvSettings.Of(store.Settings).ReferenceAudio, GsvSettings.Of(store.Settings).ReferenceText));
            // Another engine later changes nothing, and the values from before are still in the file.
            store.Settings.PlayingBackend = "audiocpp";
            Assert.True(store.SaveNow());
        }
        if (json.Contains("C:/g.wav")) Assert.Contains("C:/g.wav", File.ReadAllText(config));
        if (json.Contains("C:/a.wav")) Assert.Contains("C:/a.wav", File.ReadAllText(config));
    }

    [Theory]
    [InlineData("""{ "audiocpp_ref_audio_path": "C:/a.wav", "audiocpp_prompt_text": "a" }""", """{ "gsv_ref_audio_path": "C:/g.wav", "gsv_prompt_text": "g" }""", "C:/g.wav", "g")]
    [InlineData("""{ "voice_sample_path": "C:/s.wav", "voice_sample_text": "s" }""", """{ "gsv_ref_audio_path": "C:/g.wav", "gsv_prompt_text": "g" }""", "C:/g.wav", "g")]
    [InlineData("""{ "voice_sample_path": "C:/s.wav", "voice_sample_text": "s" }""", """{ "gsv_ref_audio_path": "C:/g.wav" }""", "C:/g.wav", "")]
    [InlineData("""{ "voice_sample_path": "C:/s.wav", "voice_sample_text": "s" }""", """{ "gsv_prompt_text": "g" }""", "C:/s.wav", "g")]
    [InlineData("""{ "voice_sample_path": "C:/s.wav", "voice_sample_text": "s" }""", """{ "language": "zh" }""", "C:/s.wav", "s")]
    [InlineData("""{ "audiocpp_ref_audio_path": "C:/a.wav" }""", """{ "voice_sample_path": "C:/n.wav", "voice_sample_text": "n", "gsv_ref_audio_path": "C:/g.wav" }""", "C:/n.wav", "n")]
    public void AWaitingSampleOfOneEngineBecomesTheSharedOne(string saved, string waiting, string path, string text)
    {
        var (config, pending) = (Path.Combine(_folder, "config.json"), Path.Combine(_folder, "config.pending.json"));
        File.WriteAllText(config, saved);
        File.WriteAllText(pending, waiting);
        for (var start = 0; start < 2; start++)
        {
            var settings = new SettingsStore(config).Settings;
            Assert.Equal((path, text), (settings.VoiceSamplePath, settings.VoiceSampleText));
            Assert.False(File.Exists(pending));
        }
    }

    /// <summary>Sends files with ranges, and can break off each answer.</summary>
    private sealed class FileServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> Files = new();
        public int StopAfter = int.MaxValue, Requests;
        public long Sent;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public FileServer()
        {
            _listener.Start();
            _ = Task.Run(async () => { while (true) _ = AnswerAsync(await _listener.AcceptTcpClientAsync()); });
        }

        private async Task AnswerAsync(TcpClient client)
        {
            using var _ = client;
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            var path = (await reader.ReadLineAsync())!.Split(' ')[1].TrimStart('/');
            (int From, int To)? range = null;
            while (await reader.ReadLineAsync() is { Length: > 0 } header)
                if (header.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase) && header[13..].Split('-') is [var from, var to]) range = (int.Parse(from), int.Parse(to));
            Interlocked.Increment(ref Requests);
            if (!Files.TryGetValue(path, out var data)) { await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray()); return; }
            var part = range is { } r ? data.AsMemory(r.From, r.To - r.From + 1) : data;
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {(range == null ? "200 OK" : "206 Partial Content")}\r\nContent-Length: {part.Length}\r\nConnection: close\r\n\r\n"));
            var send = part[..Math.Min(part.Length, StopAfter)];
            await stream.WriteAsync(send);
            Interlocked.Add(ref Sent, send.Length);
        }

        public void Dispose() => _listener.Stop();
    }
}

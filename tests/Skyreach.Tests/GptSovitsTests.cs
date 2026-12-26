using System.Text.Json;
using Skyreach.Core.Configuration;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

public sealed class GptSovitsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("skyreach-sovits-").FullName;
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>The files that a package with a Python of its own has.</summary>
    private string Installation()
    {
        var folder = Path.Combine(_folder, "GPT-SoVITS 整合包");
        foreach (var name in new[] { "chinese-hubert-base", "chinese-roberta-wwm-ext-large" }) Directory.CreateDirectory(Path.Combine(folder, "GPT_SoVITS", "pretrained_models", name));
        foreach (var file in new[] { "runtime/python.exe", "GPT_SoVITS/TTS_infer_pack/TTS.py" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
            File.WriteAllText(Path.Combine(folder, file), "");
        }
        return folder;
    }

    [Fact]
    public void OnlyACompletePackageWithItsOwnPythonIsUsed()
    {
        var folder = Installation();
        Assert.Null(GptSovitsSettings.FolderProblem(folder));
        Assert.Contains("Choose the folder", GptSovitsSettings.FolderProblem(""));
        Assert.Contains("not there", GptSovitsSettings.FolderProblem(folder + "x"));
        Assert.Contains("not there", GptSovitsSettings.FolderProblem("GPT-SoVITS"));
        Assert.Contains("not a folder of GPT-SoVITS", GptSovitsSettings.FolderProblem(_folder));
        Directory.Delete(Path.Combine(folder, "GPT_SoVITS", "pretrained_models", "chinese-hubert-base"));
        Assert.Contains("pretrained models", GptSovitsSettings.FolderProblem(folder));
        File.Delete(GptSovitsSettings.PythonExe(folder));
        Assert.Contains("no Python of its own", GptSovitsSettings.FolderProblem(folder));
    }

    [Fact]
    public void ItRunsInItsOwnPythonAndFolderWithoutWritingThere()
    {
        var folder = Installation();
        var start = GptSovitsSpeechServer.Command(folder);
        Assert.Equal((Path.Combine(folder, "runtime", "python.exe"), folder), (start.FileName, start.WorkingDirectory));
        Assert.StartsWith(Path.Combine(folder, "runtime") + ";", start.Environment["PATH"]);
        Assert.Equal(["-I", "-B"], start.ArgumentList.Take(2));
        Assert.DoesNotContain(start.Environment.Keys, k => k.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SettingsFromTheEngineBeforeKeepTheVoiceAndAskForTheFolder()
    {
        var config = Path.Combine(_folder, "config.json");
        File.WriteAllText(config, """{ "playing_backend": "gsv", "gsv_gpt_path": "E:\\声音.ckpt", "gsv_sovits_path": "E:\\声音.pth", "gsv_gpu": "Test card", "gsv_python_source": "tencent", "gsv_package_source": 5, "gsv_torch_source": null, "gsv_folder": null }""");
        var store = new SettingsStore(config);
        var settings = GptSovitsSettings.Of(store.Settings);
        Assert.Equal(("gsv", "", "Test card", "E:\\声音.ckpt", "E:\\声音.pth"), (store.Settings.PlayingBackend, settings.Folder, settings.Device, settings.GptWeights, settings.SovitsWeights));
        using var server = new GptSovitsSpeechServer();
        server.Configure(settings);
        Assert.Equal((false, "Choose the folder of your GPT-SoVITS."), server.Status());

        store.Settings.GsvFolder = Installation();
        Assert.True(store.SaveNow());
        using var saved = JsonDocument.Parse(File.ReadAllText(config));
        Assert.DoesNotContain(saved.RootElement.EnumerateObject(), p => p.Name.EndsWith("_source") && p.Name.StartsWith("gsv_"));
        Assert.Equal(Installation(), new SettingsStore(config).Settings.GsvFolder);
    }

    [Fact]
    public void TheVoiceNeedsASampleAndItsText()
    {
        using var server = new GptSovitsSpeechServer();
        string Problem(GptSovitsSettings settings) { server.Configure(settings); return server.Status().Message; }
        var sample = Path.Combine(_folder, "sample.wav");
        File.WriteAllText(sample, "");
        var folder = Installation();
        Assert.Contains("Choose the folder", Problem(new("", "", sample, "你好")));
        Assert.Contains("Choose a voice sample", Problem(new(folder, "", "", "你好")));
        Assert.Contains("Enter what is said", Problem(new(folder, "", sample, " ")));
        Assert.Contains("not there any more", Problem(new(folder, "", sample + "x", "你好")));
        server.Configure(new(folder, "", sample, "你好"));
        Assert.True(server.Status().Ok);
    }

    [Fact]
    public void WeightsAreUsedAsAPair()
    {
        string Write(string name, string start) { var path = Path.Combine(_folder, name); File.WriteAllText(path, start + "rest"); return path; }
        var (gpt, pro, zip) = (Write("声音-e10.ckpt", "PK"), Write("声音_e10_s52.pth", "06"), Write("v2.pth", "PK"));
        Assert.Null(GptSovitsSettings.WeightsProblem("", ""));
        Assert.Null(GptSovitsSettings.WeightsProblem(gpt, pro));
        Assert.Null(GptSovitsSettings.WeightsProblem(gpt, zip));
        Assert.Contains("both files", GptSovitsSettings.WeightsProblem(gpt, ""));
        Assert.Contains("both files", GptSovitsSettings.WeightsProblem("", pro));
        Assert.Contains(".ckpt", GptSovitsSettings.WeightsProblem(pro, gpt));
        Assert.Contains(".pth", GptSovitsSettings.WeightsProblem(gpt, gpt));
        Assert.Contains("not there", GptSovitsSettings.WeightsProblem(gpt, pro.Replace("s52", "s53")));

        using var server = new GptSovitsSpeechServer();
        server.Configure(new(Installation(), "", zip, "你好", gpt, pro));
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
            Assert.Equal((path, text), (GptSovitsSettings.Of(store.Settings).ReferenceAudio, GptSovitsSettings.Of(store.Settings).ReferenceText));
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
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Skyreach.Core.Configuration;

namespace Skyreach.Core.Voice;

/// <summary>What GSV-TTS-Lite is put together from. Each part has sources of its own.</summary>
public enum GsvPart { Python, Packages, PyTorch, Model }

/// <param name="InChina">A mirror in mainland China, which is only the default for Simplified Chinese.</param>
public sealed record GsvSource(string Key, string Label, bool InChina);

/// <param name="Url">Where a source has the file.</param>
public sealed record GsvFile(string Name, long Size, string Sha256, Func<string, string> Url);

/// <summary>The source to try first for each part.</summary>
public sealed record GsvSources(string Python, string Packages, string PyTorch, string Model)
{
    public string Of(GsvPart part) => part switch { GsvPart.Python => Python, GsvPart.Packages => Packages, GsvPart.PyTorch => PyTorch, _ => Model };

    /// <summary>What the user chose, and the default for the language of the app where nothing was chosen.</summary>
    public static GsvSources From(AppSettings s, string language)
    {
        string Pick(GsvPart part, string chosen) => GsvCatalog.SourcesOf(part).Any(x => x.Key == chosen) ? chosen : GsvCatalog.Default(part, language);
        return new(Pick(GsvPart.Python, s.GsvPythonSource), Pick(GsvPart.Packages, s.GsvPackageSource), Pick(GsvPart.PyTorch, s.GsvTorchSource), Pick(GsvPart.Model, s.SttDownloadSource));
    }
}

/// <summary>
/// GSV-TTS-Lite, an engine for GPT-SoVITS (MIT license), with a Python of its own. Every file has a fixed version and is checked against its
/// SHA-256, so a mirror can only ever deliver the same files as the original.
/// </summary>
public static class GsvCatalog
{
    public const string Version = "0.4.8", Torch = "2.11.0+cu128", Python = "3.12.10", Name = "GSV-TTS-Lite";
    private const string Tencent = "tencent", Aliyun = "aliyun", Nanjing = "nju", Official = "official", GitHub = "github";

    public static string Folder => Path.Combine(AppPaths.ConfigDirectory, "gsv-tts-lite");
    /// <summary>Short, because PyTorch has very long paths.</summary>
    public static string Staging => Path.Combine(AppPaths.ConfigDirectory, ".gsv");
    public static string PythonExe(string folder) => Path.Combine(folder, "python", "python.exe");

    public static IReadOnlyList<GsvSource> SourcesOf(GsvPart part) => part switch
    {
        GsvPart.Python => [new(Tencent, "Tencent Cloud", true), new(Official, "nuget.org", false)],
        GsvPart.Packages => [new(Tencent, "Tencent Cloud", true), new(Aliyun, "Alibaba Cloud", true), new(Official, "PyPI", false)],
        GsvPart.PyTorch => [new(Tencent, "Tencent Cloud", true), new(Nanjing, "Nanjing University", true), new(Aliyun, "Alibaba Cloud", true), new(Official, "pytorch.org", false)],
        _ => [new(SpeechModelSource.ModelScope, "ModelScope (魔搭)", true), new(SpeechModelSource.HuggingFaceMirror, "Hugging Face mirror (hf-mirror.com)", true), new(SpeechModelSource.HuggingFace, "Hugging Face", false)],
    };

    /// <summary>The name of a source that delivered something.</summary>
    public static string LabelOf(GsvPart part, string source) => SourcesOf(part).FirstOrDefault(s => s.Key == source)?.Label ?? "GitHub";

    /// <summary>The mirrors in China for Simplified Chinese, and what the projects themselves use for every other language.</summary>
    public static string Default(GsvPart part, string language) => (language == "zh" ? SourcesOf(part).First(s => s.InChina) : SourcesOf(part).Single(s => !s.InChina)).Key;

    /// <summary>The chosen source, then the others. Whoever starts with the original is never sent to a mirror.</summary>
    public static IReadOnlyList<string> Order(GsvPart part, string first) => SourcesOf(part).Single(s => s.Key == first).InChina
        ? [first, .. SourcesOf(part).Where(s => s.Key != first).Select(s => s.Key)] : [first];

    /// <summary>The package that python.org publishes for tools. Unlike the installer, it changes nothing outside its folder.</summary>
    private static readonly GsvFile PythonFile = new($"python.{Python}.nupkg", 14_515_433, "0eb85c2dfccccf1b17352de4c397f69194035b7d37149eacc16f1147d93de3b8",
        source => source == Tencent ? $"https://mirrors.cloud.tencent.com/nuget/python/{Python}" : $"https://api.nuget.org/v3-flatcontainer/python/{Python}/python.{Python}.nupkg");

    private static GsvFile Wheel(string package, long size, string hash)
    {
        var name = $"{package}-{Torch}-cp312-cp312-win_amd64.whl";
        var file = name.Replace("+", "%2B");
        return new(name, size, hash, source => source switch
        {
            Tencent => $"https://mirrors.cloud.tencent.com/pytorch/cu128/{package}/{file}",
            Nanjing => $"https://mirror.nju.edu.cn/pytorch/whl/cu128/{file}",
            Aliyun => $"https://mirrors.aliyun.com/pytorch-wheels/cu128/{file}",
            _ => $"https://download.pytorch.org/whl/cu128/{file}",
        });
    }

    private static readonly IReadOnlyList<GsvFile> TorchFiles =
    [
        Wheel("torch", 2_753_189_216, "7c78215c3af4f62e63f2b2e360f1722fc719b0853c7ac22666483d9810613a4c"),
        Wheel("torchaudio", 1_671_595, "e0203d44b6dcf4c59f2ce38f997616e663b2a23a9e0b20ebb90ea0c787b5e86a"),
    ];

    /// <summary>
    /// GSV-TTS-Lite and what it needs, in the order to install. sounddevice is left out on purpose: with it, the engine would open the speakers itself.
    /// </summary>
    private static readonly IReadOnlyList<GsvFile> PackageFiles = Resource("gsv-packages.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line =>
    {
        var (path, size, hash) = line.Split(' ') is [var p, var s, var h] ? (p, long.Parse(s), h) : throw new InvalidDataException(line);
        return new GsvFile(path[(path.LastIndexOf('/') + 1)..], size, hash, source => source switch
        {
            Tencent => "https://mirrors.cloud.tencent.com/pypi/packages/",
            Aliyun => "https://mirrors.aliyun.com/pypi/packages/",
            _ => "https://files.pythonhosted.org/packages/",
        } + path);
    }).ToList();

    // The two sites pack the same files in different ways, so each has its own archives. Hugging Face refuses one of them, which is on GitHub.
    private static readonly IReadOnlyList<GsvFile> ModelScopeFiles = new[]
    {
        ("pretrained_models5.zip", 616_207_760L, "534d4fc57fde79e83dcd7af311a47f58530861665bcbd75c6c4c8da0b677648c"),
        ("chinese-roberta.zip", 600_645_339L, "ec528d59d435212279e44287549e35f0af71e8e4f01264953d11be8ca91c194d"),
    }.Select(f => new GsvFile(f.Item1, f.Item2, f.Item3, _ => $"https://modelscope.cn/models/chinokiki/GPTSoVITS-RT/resolve/master/{f.Item1}")).ToList();
    private static readonly IReadOnlyList<GsvFile> HuggingFaceFiles =
    [
        .. new[]
        {
            ("pretrained_models6.zip", 603_202_860L, "640ab803939912c3b96bee1aa7271100225dbea16341075a9f9c6079c0be097d"),
            ("chinese-roberta.zip", 600_645_339L, "6845c4d96b8cb20e788b49117502a4f2e3f156e6d7da37464181e37365a3d86a"),
        }.Select(f => new GsvFile(f.Item1, f.Item2, f.Item3, source =>
            $"https://{(source == SpeechModelSource.HuggingFaceMirror ? "hf-mirror.com" : "huggingface.co")}/cnmds/GPTSoVITS-RT/resolve/0978701405063b68206b7b5784fe628b84637a6d/{f.Item1}")),
        new("g2p.zip", 13_004_922, "8bb1d58798c49c7913f24ca53ebe1ed2f69d0fda5c7c6e158b7a36d4a160e148", _ => "https://github.com/chinokikiss/GSV-TTS-Lite/releases/download/g2p/g2p.zip"),
    ];

    public static IReadOnlyList<GsvFile> Files(GsvPart part, string source) => part switch
    {
        GsvPart.Python => [PythonFile],
        GsvPart.Packages => PackageFiles,
        GsvPart.PyTorch => TorchFiles,
        _ => source == SpeechModelSource.ModelScope ? ModelScopeFiles : HuggingFaceFiles,
    };

    /// <summary>Who really has a file: one of the Hugging Face files is on GitHub.</summary>
    public static string HostOf(GsvFile file, string source) => file.Url(source).StartsWith("https://github.com/", StringComparison.Ordinal) ? GitHub : source;

    /// <summary>What it is for the lists of downloads. Its files are gone once they are unpacked.</summary>
    public static SpeechModel Model { get; } = new($"gsv-tts-lite-{Version}", Name, "Chinese + English + Japanese", SpeechModelKind.Gsv, "", null,
        Enum.GetValues<GsvPart>().SelectMany(part => Files(part, SpeechModelSource.ModelScope)).Select(f => new SpeechModelFile(f.Name, f.Size, f.Sha256)).ToList());

    /// <summary>The downloads and the unpacked files exist side by side for a moment.</summary>
    public const long SpaceToInstall = 14L << 30;

    /// <summary>The PyTorch build has code for GTX 16 and RTX 20 to RTX 50. Its CUDA 12.8 needs a driver from the time of CUDA 12.</summary>
    public static bool Covers(NvidiaCard card) => card.Compute >= new Version(7, 5) && card.Compute.Major <= 12;
    public static readonly Version LeastDriver = new(528, 33);
    public static bool Runs(NvidiaCard card) => Covers(card) && card.Driver >= LeastDriver;

    /// <summary>The cards that can run it, the best one first, by the names that the settings use.</summary>
    public static IReadOnlyList<(string Name, NvidiaCard Card)> Cards(IEnumerable<NvidiaCard> all) =>
        AudioCppCatalog.Numbered(all.Where(Runs), c => c.Name).OrderByDescending(c => c.Item.Memory).ToList();

    public static bool Installed => File.Exists(PythonExe(Folder)) && (string?)ReadManifest()?["model"] == Model.Key;

    /// <summary>Which sources delivered each part, as the installer wrote it down.</summary>
    public static IReadOnlyList<(GsvPart Part, IReadOnlyList<string> Labels)> InstalledFrom() => ReadManifest()?["sources"] is JsonObject sources
        ? Enum.GetValues<GsvPart>().Where(p => sources[p.ToString()] is JsonArray)
            .Select(p => (p, (IReadOnlyList<string>)sources[p.ToString()]!.AsArray().Select(s => LabelOf(p, (string?)s ?? "")).ToList())).ToList() : [];

    private static JsonNode? ReadManifest()
    {
        try { return JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, SpeechModelInstaller.Manifest))); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static string Resource(string name)
    {
        using var reader = new StreamReader(typeof(GsvCatalog).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }
}

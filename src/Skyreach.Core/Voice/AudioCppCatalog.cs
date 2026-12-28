using System.Globalization;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Voice;

/// <summary>A graphics card as the system lists it.</summary>
/// <param name="HardwareId">Where it is connected, such as PCI\VEN_10DE&amp;DEV_2782.</param>
/// <param name="Memory">Its own memory in bytes. 0 when it shares the memory of the PC, or when that is unknown.</param>
/// <param name="Vulkan">The Vulkan version of its driver, or null without one.</param>
public sealed record GraphicsCard(string Name, string HardwareId, long Memory, Version? Vulkan)
{
    /// <summary>A virtual display adapter, which some program installed, is not on the PCI bus.</summary>
    public bool IsReal => HardwareId.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase);
}

/// <summary>An NVIDIA card as nvidia-smi lists it.</summary>
/// <param name="Compute">The generation: 6.1 is GTX 10, 7.5 is GTX 16 and RTX 20, 8.6 is RTX 30, 8.9 is RTX 40 and 12.0 is RTX 50.</param>
public sealed record NvidiaCard(int Index, string Name, Version Compute, Version Driver, long Memory)
{
    /// <summary>Empty without an NVIDIA driver, or with one that is too old to tell the generation. That one cannot run the CUDA builds either.</summary>
    public static async Task<IReadOnlyList<NvidiaCard>> ListAsync()
    {
        var installed = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        var info = CliProcess.Command(File.Exists(installed) ? installed : "nvidia-smi", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "--query-gpu=index,name,compute_cap,driver_version,memory.total", "--format=csv,noheader,nounits");
        try { return await CliProcess.RunAsync(info, TimeSpan.FromSeconds(15), default) is { Code: 0, Output: var output } ? Read(output) : []; }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Warning($"Could not ask nvidia-smi for the graphics cards: {error.Message}");
            return [];
        }
    }

    internal static IReadOnlyList<NvidiaCard> Read(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Split(',', StringSplitOptions.TrimEntries))
        .Where(p => p.Length == 5 && int.TryParse(p[0], out _) && Version.TryParse(p[2], out _) && Version.TryParse(p[3], out _))
        .Select(p => new NvidiaCard(int.Parse(p[0]), p[1], Version.Parse(p[2]), Version.Parse(p[3]),
            long.TryParse(p[4], NumberStyles.None, CultureInfo.InvariantCulture, out var mebibytes) ? mebibytes << 20 : 0))
        .OrderBy(c => c.Index).ToList();
}

/// <summary>One of the packages that the audio.cpp project publishes.</summary>
/// <param name="Oldest">For CUDA: the first and the last generation that it was built for, and the driver that it needs.</param>
public sealed record AudioCppBuild(string Label, string Backend, SpeechModel Download, Version? Oldest = null, int NewestMajor = 0, Version? Driver = null)
{
    /// <summary>The card would do, whatever its driver.</summary>
    public bool Covers(NvidiaCard card) => Oldest != null && card.Compute >= Oldest && card.Compute.Major <= NewestMajor;
    public bool Runs(NvidiaCard card) => Covers(card) && card.Driver >= Driver;
}

/// <summary>A voice that a model brings along.</summary>
public sealed record AudioCppSpeaker(string Id, string Name, bool IsFemale, string Language);

/// <summary>
/// How a voice model did with 41 sentences, 20 in Chinese, 20 mixed with English and 1 in English, on an RTX 4070 Ti with audio.cpp 0.9.9 for CUDA 13.3 on 2026-12-27.
/// Each file was the one that Skyreach downloads. They ran offline, one after the other.
/// </summary>
/// <param name="PeakMiB">The most graphics memory of the whole card, less what was in use before.</param>
/// <param name="Speed">Seconds of sound per second of work, without loading the model.</param>
public sealed record AudioCppMeasurement(int PeakMiB, double Speed)
{
    /// <summary>In GB of 1000 MB, like the size on the disk.</summary>
    public string MemoryLabel => (PeakMiB * 1048576d / 1e9).ToString("F2", CultureInfo.InvariantCulture);
    public string SpeedLabel => Speed.ToString("F2", CultureInfo.InvariantCulture);
}

/// <summary>Inputs required when a model is loaded specifically for cloning.</summary>
public enum AudioCppReference { Optional, Audio, AudioAndText }

/// <summary>A voice model for audio.cpp.</summary>
/// <param name="Family">What audio.cpp calls this kind of model.</param>
/// <param name="Note">What the user should know before choosing it.</param>
/// <param name="Speakers">Its own voices. A model without any copies the voice of a sample.</param>
/// <param name="Measured">Null when exactly this file was not measured, such as when only another quantization was.</param>
/// <param name="Streams">Sends the sound while it makes it. audio.cpp refuses to load the other models for streaming, and they send each sentence as a whole.</param>
/// <param name="Reference">The general TTS task can run without a sample. The clone task needs one.</param>
public sealed record AudioCppVoice(SpeechModel Download, string Family, string Note, IReadOnlyList<AudioCppSpeaker> Speakers,
    AudioCppMeasurement? Measured = null, bool Streams = true, AudioCppReference Reference = AudioCppReference.Optional)
{
    /// <summary>What it takes on the disk, in GB of 1000 MB.</summary>
    public string DiskLabel => (Download.Size / 1e9).ToString("F2", CultureInfo.InvariantCulture);
    public string Key => Download.Key;
    public bool CopiesSample => Speakers.Count == 0;
    public bool RequiresSample => Reference != AudioCppReference.Optional;
    public bool UsesSampleText => CopiesSample && Reference != AudioCppReference.Audio;
    public string? SampleError(string path, string text) => !RequiresSample ? null
        : !File.Exists(path) ? "Choose an existing voice sample."
        : UsesSampleText && string.IsNullOrWhiteSpace(text) ? "Enter what is said in the voice sample."
        : null;
    public AudioCppSpeaker? Speaker(string id) => Speakers.FirstOrDefault(s => s.Id == id) ?? Speakers.FirstOrDefault();
}

/// <summary>What fits a PC.</summary>
/// <param name="Cards">The cards that the build can use, the best one first. Empty when it runs on the processor.</param>
/// <param name="Suggested">A voice model that is fast enough here.</param>
/// <param name="OldDriver">A newer NVIDIA driver would allow a faster build.</param>
public sealed record AudioCppFit(AudioCppBuild Build, IReadOnlyList<string> Cards, AudioCppVoice Suggested, bool OldDriver);

/// <summary>The audio.cpp program and the voice models that Skyreach downloads. Both are fixed versions, checked against their SHA-256.</summary>
public static class AudioCppCatalog
{
    private const string Release = "v0.9.9";
    public static string ServerName => OperatingSystem.IsWindows() ? "audiocpp_server.exe" : "audiocpp_server";
    public static string ProgramsDirectory => Path.Combine(AppPaths.ConfigDirectory, "audio.cpp");

    private static SpeechModel Program(string build, params SpeechModelFile[] files) => new($"audio.cpp-{Release}-{build}", "audio.cpp", "", SpeechModelKind.AudioCppProgram,
        "", null, files, GitHubRelease: $"0xShug0/audio.cpp/releases/download/{Release}");

    public static AudioCppBuild Cuda13 { get; } = new("CUDA 13.3", "cuda", Program("cuda13.3",
        new("audio-v0.9.9-bin-windows-x64-cuda13.3.zip", 289_479_192, "fa125a53e4218e71927d7aaa2e879e0c619fa911a4f56adf2c680632992cd3f0"),
        new("audio-v0.9.9-cudart-windows-x64-cuda13.3.zip", 575_457_454, "a93baa4b3807e32eac5aa7024fbaff2a7a4091d1b65cfac15b84e91382375c89")),
        new(7, 5), 12, new(580, 0));
    public static AudioCppBuild Cuda12 { get; } = new("CUDA 12.4", "cuda", Program("cuda12.4",
        new("audio-v0.9.9-bin-windows-x64-cuda12.4.zip", 479_185_945, "76410953f6097e766d4d2c7898839da9de444da4ce47e0853f9caeca9c512645"),
        new("audio-v0.9.9-cudart-windows-x64-cuda12.4.zip", 607_273_675, "e395a4bbbb25222abc8af420d5cc29f8dedd0795a23ee3bd675c737572338dc4")),
        new(6, 1), 9, new(551, 61));
    // The packages without "portable" use instructions of the computer that built them, such as AVX-512, and crash on many PCs.
    public static AudioCppBuild Vulkan { get; } = new("Vulkan", "vulkan", Program("vulkan",
        new SpeechModelFile("audio-v0.9.9-bin-windows-x64-vulkan-portable.zip", 59_411_087, "99e8a05111441e504b9c3df7a4f8c4a3d79abc3fd2c4ea14e50d09e11718295f")));
    public static AudioCppBuild Cpu { get; } = new("CPU", "cpu", Program("cpu",
        new SpeechModelFile("audio-v0.9.9-bin-windows-x64-cpu-portable.zip", 42_075_187, "ff5bd6f59d5ab11b765f0b1253df74da63b4edf153845d68064ddfa2decc410f")));
    public static IReadOnlyList<AudioCppBuild> Builds { get; } = [Cuda13, Cuda12, Vulkan, Cpu];

    // Both sites replace files in place, so the revisions are fixed too.
    private static SpeechModel Model(string key, string label, string folder, string file, long size, string hash) => new(key, label, "Chinese + English", SpeechModelKind.AudioCppVoice,
        "audio-cpp/audio.cpp-gguf", "HereIsMark/audio.cpp-gguf", [new(file, size, hash)], ModelScopePathPrefix: folder + "/", HuggingFacePathPrefix: folder + "/",
        HuggingFaceRevision: "b0cc520b36ebcf0434a97184224a670677379895", ModelScopeRevision: "c5046e531f656253f082b7f74384ca59ec6d2a4c");

    public static AudioCppVoice Qwen { get; } = new(Model("qwen3-tts-1.7b-customvoice", "Qwen3-TTS 1.7B CustomVoice", "Qwen3-TTS-12Hz-1.7B-CustomVoice-GGUF",
        "qwen3-tts-12hz-1.7b-customvoice-q8_0.gguf", 2_817_055_200, "c8ac3f94b6e73f137c0e7ecc9270bc8faec7a476ff799b87e48844d1d0987ac3"), "qwen3_tts",
        "Has its own voices and needs no voice sample. For graphics cards with 4 GB of memory or more.",
        [
            new("serena", "Serena", true, "Mandarin"), new("vivian", "Vivian", true, "Mandarin"), new("uncle_fu", "Uncle Fu", false, "Mandarin"),
            new("dylan", "Dylan", false, "Beijing accent"), new("eric", "Eric", false, "Sichuan accent"),
            new("ryan", "Ryan", false, "American English"), new("aiden", "Aiden", false, "American English")
        ], new(4159, 5.45));
    public static AudioCppVoice Magpie { get; } = new(Model("magpie-tts-multilingual-357m", "Magpie TTS 357M Q8", "MagpieTTS-Multilingual-357M-GGUF",
        "magpie-tts-multilingual-357m-q8_0.gguf", 1_562_142_912, "c762503a80f9af75db33379763b923c5c8a00ca79374e1e0d4051e6d68151377"), "magpie_tts",
        "Has its own voices, needs no voice sample and rarely misreads words. Each sentence starts a little later, because it is made as a whole first.",
        [
            new("Aria", "Aria", true, "Chinese + English"), new("Sofia", "Sofia", true, "Chinese + English"), new("Jason", "Jason", false, "Chinese + English"),
            new("John", "John", false, "Chinese + English"), new("Leo", "Leo", false, "Chinese + English")
        ], new(1907, 3.67), Streams: false);
    public static AudioCppVoice VoxCpm { get; } = new(Model("voxcpm2", "VoxCPM2", "VoxCPM2-GGUF",
        "voxcpm2-q8_0.gguf", 2_955_007_488, "8df1faf274e1bdeedef1fd9ddd6aba6632536f66f2e080991d2352af35ceef72"), "voxcpm2",
        "Copies the voice of a sample, quickly and with a clear sound. For graphics cards with 6 GB of memory or more.", [], new(3801, 5.96));
    public static AudioCppVoice Higgs { get; } = new(Model("higgs-audio-v3-tts-4b", "Higgs Audio v3 4B", "Higgs-Audio-v3-TTS-4B-GGUF",
        "higgs-audio-v3-tts-4b-q8_0.gguf", 5_095_359_136, "cfa5cc01adcd199dfcf1baf0f610aa474cda83418fd1802aa6defa82d956a0e4"), "higgs_audio_tts",
        "Copies the voice of a sample most closely. For graphics cards with 8 GB of memory or more. Its license allows no commercial use.", [], new(5685, 3.65));
    // Only its Q8 file was measured, not this one.
    public static AudioCppVoice Moss { get; } = new(Model("moss-tts-nano-100m", "MOSS-TTS-Nano 100M", "MOSS-TTS-Nano-100M-GGUF",
        "moss-tts-nano-100m-bf16.gguf", 332_428_384, "ea44b602f3fbd6e18d505c48533035bf2db604e929117abcd05d2d77b8f786c8"), "moss_tts_nano",
        "Copies the voice of a sample. Small and fast enough without a graphics card, but it misreads words more often.", []);
    // Measured with a reference recording. Each GGUF includes its own encoders and tokenizer.
    public static AudioCppVoice OmniVoice { get; } = new(Model("omnivoice", "OmniVoice", "OmniVoice-GGUF",
        "omnivoice-q8_0.gguf", 1_350_296_096, "0e5a721edd1b08d9067ef66f40ded609a6b14f5a8445c703f9869736cabd350a"), "omnivoice",
        "Fast at reading Chinese mixed with English. Needs a voice sample and its text.", [], new(2509, 11.46), Reference: AudioCppReference.AudioAndText);
    public static AudioCppVoice QwenBase { get; } = new(Model("qwen3-tts-1.7b-base", "Qwen3-TTS 1.7B Base", "Qwen3-TTS-12Hz-1.7B-Base-GGUF",
        "qwen3-tts-12hz-1.7b-base-q8_0_v2.gguf", 2_695_186_240, "92641a8022d521efd79a5db45e952589b3f2b781680f9abfcf26f075d37b86c6"), "qwen3_tts",
        "Needs a voice sample and its text. For built-in voices, choose CustomVoice.", [], new(4435, 5.24), Reference: AudioCppReference.AudioAndText);
    public static AudioCppVoice VoxCpm1 { get; } = new(Model("voxcpm-0.5b", "VoxCPM 0.5B", "VoxCPM1-GGUF",
        "voxcpm-0.5b-q8_0-audiovae-f16.gguf", 847_888_768, "c5cd54e0b011a1f5c43cce41f7deb24d2dfbd74b635fcc6b5229b57a4ec37d11"), "voxcpm1",
        "Uses less memory than VoxCPM2. Needs a voice sample and its text.", [], new(2919, 5.04), Reference: AudioCppReference.AudioAndText);
    public static AudioCppVoice Chatterbox { get; } = new(Model("chatterbox", "Chatterbox", "Chatterbox-GGUF",
        "chatterbox-q8_0.gguf", 2_088_399_204, "45d71d8d248ba831014813bbbbba74c7d786dd9447c02090fe05c44344f69453"), "chatterbox",
        "Needs only the recording. Makes each sentence in full before playing it.", [], new(7465, 3.11), Streams: false, Reference: AudioCppReference.Audio);

    // Higgs first, then the remaining clones by the 4070 Ti benchmark rank, then the preset voices.
    public static IReadOnlyList<AudioCppVoice> Voices { get; } = [Higgs, OmniVoice, VoxCpm, QwenBase, VoxCpm1, Chatterbox, Moss, Magpie, Qwen];
    /// <summary>Measures when each word is said. From the time before Hugging Face changed the file, because ModelScope still has that one.</summary>
    public static SpeechModel Aligner { get; } = Model("qwen3-forced-aligner-0.6b", "Qwen3 Forced Aligner", "Qwen3-ForcedAligner-0.6B-GGUF",
        "qwen3-forced-aligner-0.6b-q8_0.gguf", 1_129_969_856, "bf4fec616f77a20d89a649cd1c97bda269644eeb3cf906d1f7488a52d71f7cb2")
        with { Kind = SpeechModelKind.AudioCppAligner, HuggingFaceRevision = "32c1ce1fea57a513eb9386aa62408d47b1cf7ab2" };
    public static AudioCppVoice? Voice(string key) => Voices.FirstOrDefault(v => v.Key == key);

    /// <summary>What Vulkan needs to run audio.cpp.</summary>
    private static readonly Version LeastVulkan = new(1, 2);
    /// <summary>A card sold with 4 GB has a little less for programs.</summary>
    private const long EnoughForQwen = 3584L << 20;

    /// <summary>NVIDIA cards get the newest CUDA build that one of them can run, any other real card with a Vulkan driver gets Vulkan, and the rest the processor.</summary>
    public static AudioCppFit Choose(IReadOnlyList<GraphicsCard> cards, IReadOnlyList<NvidiaCard> nvidia)
    {
        AudioCppFit Fit(AudioCppBuild build, IEnumerable<(string Name, long Memory)> usable, bool oldDriver)
        {
            var best = Numbered(usable, c => c.Name).OrderByDescending(c => c.Item.Memory).ToList();
            return new(build, best.Select(c => c.Name).ToList(), best.Count > 0 && best[0].Item.Memory >= EnoughForQwen ? Qwen : Moss, oldDriver);
        }
        foreach (var build in Builds.Where(b => b.Backend == "cuda"))
            if (nvidia.Any(build.Runs)) return Fit(build, nvidia.Where(build.Runs).Select(c => (c.Name, c.Memory)), false);
        var old = nvidia.Any(card => Builds.Any(b => b.Covers(card)));
        var vulkan = cards.Where(c => c.IsReal && c.Vulkan >= LeastVulkan).ToList();
        return Fit(vulkan.Count > 0 ? Vulkan : Cpu, vulkan.Select(c => (c.Name, c.Memory)), old);
    }

    /// <summary>The second card of the same name is "Name (2)".</summary>
    internal static IEnumerable<(string Name, T Item)> Numbered<T>(IEnumerable<T> items, Func<T, string> name) => items.GroupBy(name)
        .SelectMany(same => same.Select((item, i) => (i == 0 ? same.Key : $"{same.Key} ({i + 1})", item)));

    /// <summary>The program that Skyreach starts: the one that was installed last.</summary>
    public static AudioCppBuild? Installed => Builds.Where(b => SpeechModels.IsInstalled(b.Download))
        .MaxBy(b => File.GetLastWriteTimeUtc(ManifestOf(SpeechModels.Directory(b.Download))));
    private static string ManifestOf(string folder) => Path.Combine(folder, SpeechModelInstaller.Manifest);

    /// <summary>Delete what another build or version left behind. Its server must have ended.</summary>
    public static void DeleteOthers(AudioCppBuild keep)
    {
        if (!Directory.Exists(ProgramsDirectory)) return;
        foreach (var folder in Directory.GetDirectories(ProgramsDirectory).Where(f => Path.GetFileName(f) != keep.Download.Key))
            try
            {
                // First, so that half of a program never counts as installed.
                File.Delete(ManifestOf(folder));
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log.Warning($"Could not delete {folder}: {error.Message}"); }
    }
}

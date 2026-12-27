using Skyreach.Core.Voice;

namespace Skyreach.Tests;

public class AudioCppCatalogTests
{
    private const long Gigabyte = 1L << 30;
    private static readonly Version Vulkan = new(1, 3, 280);
    private static GraphicsCard Card(string name, long memory = 8, bool vulkan = true) => new(name, @"PCI\VEN_0000&DEV_0000\1", memory * Gigabyte, vulkan ? Vulkan : null);
    private static readonly GraphicsCard Virtual = new("MuMu Virtual Display Adapter", @"ROOT\DISPLAY\0000", 8 * Gigabyte, Vulkan);
    private static readonly GraphicsCard Intel = Card("Intel(R) Graphics", 0);
    private static NvidiaCard Nvidia(string compute, int memory = 8, string driver = "581.10", string name = "NVIDIA", int index = 0) =>
        new(index, name, Version.Parse(compute), Version.Parse(driver), memory * Gigabyte);

    [Theory]
    [InlineData("12.0", "CUDA 13.3")] // RTX 50
    [InlineData("8.9", "CUDA 13.3")] // RTX 40
    [InlineData("7.5", "CUDA 13.3")] // GTX 16 and RTX 20
    [InlineData("7.0", "CUDA 12.4")] // Volta
    [InlineData("6.1", "CUDA 12.4")] // GTX 10
    [InlineData("5.2", "Vulkan")] // GTX 900
    [InlineData("13.0", "Vulkan")] // Newer than what the packages were built for
    public void AnNvidiaCardGetsTheBuildOfItsGeneration(string compute, string build)
    {
        var fit = AudioCppCatalog.Choose([Card("NVIDIA"), Intel], [Nvidia(compute)]);
        Assert.Equal((build, false, "NVIDIA"), (fit.Build.Label, fit.OldDriver, fit.Cards[0]));
        Assert.Equal(AudioCppCatalog.Qwen, fit.Suggested);
    }

    [Theory]
    [InlineData("8.9", "560.94", "CUDA 12.4", false)] // The older build does not need the newest driver.
    [InlineData("12.0", "572.16", "Vulkan", true)]
    [InlineData("6.1", "531.0", "Vulkan", true)]
    public void AnOldDriverLimitsTheChoice(string compute, string driver, string build, bool hint)
    {
        var fit = AudioCppCatalog.Choose([Card("NVIDIA")], [Nvidia(compute, driver: driver)]);
        Assert.Equal((build, hint), (fit.Build.Label, fit.OldDriver));
    }

    [Fact]
    public void AmdAndIntelGetVulkan()
    {
        var amd = AudioCppCatalog.Choose([Intel, Card("AMD Radeon RX 7800 XT", 16)], []);
        Assert.Equal(("Vulkan", AudioCppCatalog.Qwen), (amd.Build.Label, amd.Suggested));
        Assert.Equal(["AMD Radeon RX 7800 XT", "Intel(R) Graphics"], amd.Cards);
        // A processor's own graphics is too slow for the large models.
        var intel = AudioCppCatalog.Choose([Intel], []);
        Assert.Equal(("Vulkan", AudioCppCatalog.Moss), (intel.Build.Label, intel.Suggested));
    }

    [Fact]
    public void NoCardAndAVirtualAdapterGetTheProcessor()
    {
        foreach (var cards in new GraphicsCard[][] { [], [Virtual], [Card("Old", vulkan: false)], [Card("Old") with { Vulkan = new(1, 1) }] })
        {
            var fit = AudioCppCatalog.Choose(cards, []);
            Assert.Equal(("CPU", AudioCppCatalog.Moss), (fit.Build.Label, fit.Suggested));
            Assert.Empty(fit.Cards);
        }
        Assert.DoesNotContain(Virtual.Name, AudioCppCatalog.Choose([Virtual, Intel], []).Cards);
    }

    [Fact]
    public void OfSeveralCardsTheOnesThatTheBuildCanUseAreOfferedLargestFirst()
    {
        var fit = AudioCppCatalog.Choose([Intel, Virtual], [Nvidia("6.1", 11, name: "GTX 1080 Ti"), Nvidia("8.9", 12, name: "RTX 4070 Ti", index: 1), Nvidia("12.0", 24, name: "RTX 5090", index: 2)]);
        Assert.Equal("CUDA 13.3", fit.Build.Label);
        Assert.Equal(["RTX 5090", "RTX 4070 Ti"], fit.Cards);
        Assert.Equal(["Twin", "Twin (2)"], AudioCppCatalog.Choose([], [Nvidia("8.9", name: "Twin"), Nvidia("8.9", name: "Twin", index: 1)]).Cards);
    }

    [Fact]
    public void ReadsWhatTheToolsPrint()
    {
        var cards = NvidiaCard.Read("1, NVIDIA GeForce RTX 4070 Ti, 8.9, 621.47, 12282\r\n0, NVIDIA GeForce RTX 5090 Laptop GPU, 12.0, 621.47, 24463\r\n2, Broken, [N/A], 621.47, 1\r\nField \"x\" is not valid\r\n");
        Assert.Equal([0, 1], cards.Select(c => c.Index));
        Assert.Equal((new Version(12, 0), 24463L << 20), (cards[0].Compute, cards[0].Memory));
        Assert.Empty(AudioCppSpeechServer.ReadVulkanCards("nothing"));
    }

    [Fact]
    public void ModelsShowDecimalGigabytesAndOnlyWhatWasMeasured()
    {
        Assert.Equal([("2.82", "4.36", "5.45"), ("1.56", "2.00", "3.67"), ("2.96", "3.99", "5.96"), ("5.10", "5.96", "3.65"), ("0.33", null, null)],
            AudioCppCatalog.Voices.Select(v => (v.DiskLabel, v.Measured?.MemoryLabel, v.Measured?.SpeedLabel)));
        Assert.Equal([AudioCppCatalog.Magpie], AudioCppCatalog.Voices.Where(v => !v.Streams));
        Assert.Equal([AudioCppCatalog.VoxCpm, AudioCppCatalog.Higgs, AudioCppCatalog.Moss], AudioCppCatalog.Voices.Where(v => v.CopiesSample));
        Assert.Equal(["serena", "vivian", "uncle_fu", "dylan", "eric", "ryan", "aiden"], AudioCppCatalog.Qwen.Speakers.Select(s => s.Id));
        Assert.Equal(["Aria", "Sofia", "Jason", "John", "Leo"], AudioCppCatalog.Magpie.Speakers.Select(s => s.Id));
        // The settings know by the id of a voice which model it belongs to.
        Assert.Distinct(AudioCppCatalog.Voices.SelectMany(v => v.Speakers).Select(s => s.Id));
    }

    [Fact]
    public void EveryFileIsPinnedAndHasOneAddressPerSource()
    {
        foreach (var build in AudioCppCatalog.Builds)
            Assert.All(build.Download.Files, f =>
            {
                Assert.Equal($"https://github.com/0xShug0/audio.cpp/releases/download/v0.9.9/{f.Name}", SpeechModelSource.Url(SpeechModelSource.GitHub, build.Download, f.Name));
                Assert.Null(SpeechModelSource.Url(SpeechModelSource.ModelScope, build.Download, f.Name));
            });
        foreach (var voice in AudioCppCatalog.Voices)
        {
            var file = voice.Download.Files.Single();
            Assert.Matches("^https://huggingface.co/audio-cpp/audio.cpp-gguf/resolve/[0-9a-f]{40}/[^/]+-GGUF/[^/]+\\.gguf$", SpeechModelSource.Url(SpeechModelSource.HuggingFace, voice.Download, file.Name)!);
            Assert.Matches("^https://modelscope.cn/models/HereIsMark/audio.cpp-gguf/resolve/[0-9a-f]{40}/[^/]+-GGUF/[^/]+\\.gguf$", SpeechModelSource.Url(SpeechModelSource.ModelScope, voice.Download, file.Name)!);
        }
        Assert.All(AudioCppCatalog.Builds.SelectMany(b => b.Download.Files).Concat(AudioCppCatalog.Voices.SelectMany(v => v.Download.Files)), f => Assert.Matches("^[0-9a-f]{64}$", f.Sha256));
    }
}

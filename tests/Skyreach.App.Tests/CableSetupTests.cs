using Skyreach.Core.Platform;
using System.ComponentModel;
using System.IO.Compression;
using NAudio.CoreAudioApi;
using Skyreach.Platform.Windows;
using Xunit.Abstractions;

namespace Skyreach.App.Tests;

[Collection("Local audio devices")]
public sealed class CableSetupTests(ITestOutputHelper log)
{
    [Fact]
    public async Task OnlyMissingCanLaunchAndExitAloneDoesNotProveInstallation()
    {
        foreach (var existing in new[] { CableState.Ready, CableState.Unavailable })
            Assert.Equal(existing, await CableSetup.RunAsync(() => existing, () => throw new Exception(),
                () => throw new Exception(), _ => throw new Exception()));
        foreach (var (code, detected, expected) in new[]
        {
            (0, CableState.Ready, CableState.Ready),
            (0, CableState.Missing, CableState.Incomplete),
            (0, CableState.Unavailable, CableState.Unavailable),
            (1602, CableState.Missing, CableState.Cancelled),
            (3010, CableState.Missing, CableState.Restart)
        })
        {
            var state = CableState.Missing;
            var restored = false;
            var result = await CableSetup.RunAsync(() => state, () => [],
                () => { state = detected; return Task.FromResult(code); }, _ => restored = true);
            Assert.True(restored);
            Assert.Equal(expected, result);
        }
    }

    [Fact]
    public async Task UacCancellationAndSetupFailurePreserveDefaults()
    {
        var restored = 0;
        Task<CableState> Attempt(int code) => CableSetup.RunAsync(() => CableState.Missing,
            () => [], () => throw new Win32Exception(code), _ => restored++);
        Assert.Equal(CableState.Cancelled, await Attempt(1223));
        await Assert.ThrowsAsync<Win32Exception>(() => Attempt(5));
        Assert.Equal(2, restored);
        var before = (from flow in new[] { DataFlow.Render, DataFlow.Capture }
                      from role in new[] { Role.Console, Role.Multimedia, Role.Communications }
                      select new AudioDefault(flow, role, "physical", false)).ToArray();
        var after = before.Select(d => d with { Id = "cable", IsCable = true }).ToArray();
        Assert.Equal(before, AudioDefault.Changed(before, after));
        after[0] = before[0] with { Id = "new speakers" };
        Assert.Equal(before.Skip(1), AudioDefault.Changed(before, after));
    }

    [Fact]
    public void RejectsUnreviewedPackage() =>
        Assert.Throws<InvalidDataException>(() => CableSetup.VerifyPackage([0x50, 0x4b]));

    [Fact]
    public async Task BundledPackMatchesPinnedHashAndKeepsVendorTerms()
    {
        var bytes = await CableSetup.LoadPackageAsync(CableSetup.PackagePath, default);
        using var zip = new ZipArchive(new MemoryStream(bytes));
        Assert.NotNull(zip.GetEntry("VBCABLE_Setup_x64.exe"));
        Assert.NotNull(zip.GetEntry("vbaudio_cable64_win10.cat"));
        Assert.NotNull(zip.GetEntry("readme.txt"));
        var notice = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "vb-cable", "NOTICE.txt"));
        Assert.Contains("www.vb-cable.com", notice);
        Assert.Contains("donationware", notice);
    }

    [Fact]
    public async Task MissingUnreadableOrCorruptBundlesNeverReachSetup()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "missing", "pack.zip");
            Task<CableState> Attempt(CancellationToken cancel = default) =>
                CableSetup.WithVerifiedSetupAsync(path, _ => throw new InvalidOperationException("Unexpected setup"), cancel);

            await Assert.ThrowsAsync<DirectoryNotFoundException>(() => Attempt());
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await Assert.ThrowsAsync<FileNotFoundException>(() => Attempt());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Attempt(new CancellationToken(true)));

            var corrupt = File.ReadAllBytes(CableSetup.PackagePath);
            corrupt[^1] ^= 1;
            File.WriteAllBytes(path, corrupt);
            await Assert.ThrowsAsync<InvalidDataException>(() => Attempt());
            using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            await Assert.ThrowsAsync<IOException>(() => Attempt());
        }
        finally { dir.Delete(recursive: true); }
    }

    [SkippableFact]
    public async Task VerifiedBundleReachesSimulatedSetupAndCleansUp()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_CHECK_CABLE_PACK") == null);
        string? extracted = null;
        var state = await CableSetup.WithVerifiedSetupAsync(CableSetup.PackagePath, path =>
        {
            extracted = path;
            Assert.True(File.Exists(Path.Combine(path, "VBCABLE_Setup_x64.exe")));
            Assert.True(File.Exists(Path.Combine(path, "vbMmeCable64_win10.inf")));
            return Task.FromResult(CableState.Cancelled);
        }, default);
        Assert.Equal(CableState.Cancelled, state);
        Assert.NotNull(extracted);
        Assert.False(Directory.Exists(extracted));
    }

    [SkippableFact]
    public void CheckLocalVendorSignaturesWithoutLaunching()
    {
        var dir = Environment.GetEnvironmentVariable("SKYREACH_CHECK_CABLE_PACK");
        Skip.If(string.IsNullOrEmpty(dir));
        CableSetup.VerifyPackage(File.ReadAllBytes(Path.Combine(dir!, "pack.zip")));
        CableSetup.VerifySignatures(Path.Combine(dir!, "pkg"));
    }

    [SkippableFact]
    public void BothRealEndpointsOpenWithoutChangingDefaults()
    {
        Skip.If(Environment.GetEnvironmentVariable("SKYREACH_CHECK_CABLE") != "1");
        var before = AudioDefault.Read();
        Assert.Equal(CableState.Ready, CableSetup.Probe());
        Assert.Equal(before, AudioDefault.Read());
        using var devices = new MMDeviceEnumerator();
        foreach (var d in before)
        {
            using var device = devices.GetDevice(d.Id);
            log.WriteLine($"{d.Flow} {d.Role}: {device.FriendlyName}");
        }
    }
}

public partial class CompanionOverlayTests
{
    [Fact]
    public Task CheckingMissingCableNeverInstallsWithoutAnExplicitClick() => Run(async (host, vm, _) =>
    {
        var panel = host.MicPanel;
        var count = 0;
        panel.Probe = () => CableState.Missing;
        panel.Install = _ => { count++; return Task.FromResult(CableState.Cancelled); };
        await panel.InstallCableCommand.ExecuteAsync(null);
        await panel.CheckCableCommand.ExecuteAsync(null);
        Assert.True(panel.CanInstall);
        Assert.Contains("only the bundled installer", panel.CableStatus);
        Assert.Contains("Install Driver", panel.CableStatus);
        Assert.Equal(0, count);
        await panel.InstallCableCommand.ExecuteAsync(null);
        Assert.Equal(1, count);
        Assert.False(panel.Installing || panel.CanInstall || panel.Active);
        Assert.Contains("cancelled", panel.CableStatus);
        foreach (var error in new Exception[] { new FileNotFoundException(), new DirectoryNotFoundException(), new InvalidDataException() })
        {
            panel.Install = _ => throw error;
            await panel.CheckCableCommand.ExecuteAsync(null);
            await panel.InstallCableCommand.ExecuteAsync(null);
            Assert.Contains(error is InvalidDataException ? "verification failed" : "installer is missing", panel.CableStatus);
            Assert.Contains("Repair or reinstall Skyreach", panel.CableStatus);
            Assert.False(panel.CanInstall || panel.Installing);
        }
        panel.Probe = () => CableState.Ready;
        await panel.CheckCableCommand.ExecuteAsync(null);
        Assert.False(panel.CanInstall);
        Assert.Contains("CABLE Output", panel.CableStatus);
    }, provider: Fake(new SkilledChat()));
}

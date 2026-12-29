using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using Skyreach.Core.Platform;
using static Skyreach.Platform.Windows.LocalAudioDevices;

namespace Skyreach.Platform.Windows;

internal static class CableSetup
{
    internal static CableState Probe()
    {
        using var devices = new MMDeviceEnumerator();
        try
        {
            using var input = Find(devices, DataFlow.Render, Cable, "CABLE Input");
            using var output = Find(devices, DataFlow.Capture, Cable, "CABLE Output");
            using var render = Open(input);
            using var capture = Open(output);
            return CableState.Ready;
        }
        catch (Exception e) when (e is IOException or COMException)
        {
            // Disabled, renamed or busy endpoints must not invite a second install.
            using var driver = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\VBAudioVACMME");
            if (driver != null) return CableState.Unavailable;
            foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.All, DeviceState.All))
            {
                using (device)
                    if (device.DeviceFriendlyName.Equals(Cable, StringComparison.OrdinalIgnoreCase))
                        return CableState.Unavailable;
            }
            if (e is COMException) throw;
            return CableState.Missing;
        }
    }

    private const string Package = "VBCABLE_Driver_Pack46.zip";
    private const string Url = "https://download.vb-audio.com/Download_CABLE/" + Package;
    private const int MaxPackageBytes = 16 * 1024 * 1024;
    internal static string PackagePath => Path.Combine(AppContext.BaseDirectory, "vb-cable", Package);
    private const string PackageHash = "BC44E8974191A5A2427D6C979E2DAB08DBB09925F3F435DFA2F0BA3E45B6EB90";
    private const string Installer = "VBCABLE_Setup_x64.exe";
    private const string Catalog = "vbaudio_cable64_win10.cat";

    // Pin the reviewed vendor bundle including both the INF and SYS files.
    internal static void VerifyPackage(byte[] bytes)
    {
        if (Convert.ToHexString(SHA256.HashData(bytes)) != PackageHash)
            throw new InvalidDataException("VB-CABLE Pack46 SHA-256 mismatch.");
    }

    private static async Task<byte[]> DownloadAsync(CancellationToken cancel)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { MaxResponseContentBufferSize = MaxPackageBytes };
        return await http.GetByteArrayAsync(Url, cancel);
    }

    internal static async Task<byte[]> LoadPackageAsync(string path, Func<CancellationToken, Task<byte[]>> download,
        CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        byte[] bytes;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > MaxPackageBytes) throw new InvalidDataException("VB-CABLE package too large.");
            bytes = new byte[file.Length];
            await file.ReadExactlyAsync(bytes, cancel);
        }
        catch (IOException e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // A corrupt or unreadable local package must never trigger a network retry.
            bytes = await download(cancel);
        }
        VerifyPackage(bytes);
        return bytes;
    }

    internal static void VerifySignatures(string path)
    {
        VerifyTrust(Path.Combine(path, Installer));
        VerifyTrust(Path.Combine(path, Catalog));
    }

    internal static async Task<CableState> InstallAsync(CancellationToken cancel)
    {
        var state = Probe();
        if (state != CableState.Missing) return state;
        if (RuntimeInformation.OSArchitecture != Architecture.X64 || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("VB-CABLE setup requires Windows x64.");
        var bytes = await LoadPackageAsync(PackagePath, DownloadAsync, cancel);
        var dir = Directory.CreateTempSubdirectory("Skyreach-VBCABLE-");
        try
        {
            using var zip = new ZipArchive(new MemoryStream(bytes));
            zip.ExtractToDirectory(dir.FullName);
            // Lock and compare the extracted files before elevation.
            var locks = new List<FileStream>();
            try
            {
                foreach (var entry in zip.Entries)
                {
                    if (entry.Name.Length == 0) continue;
                    var file = File.OpenRead(Path.Combine(dir.FullName, entry.FullName));
                    locks.Add(file);
                    using var original = entry.Open();
                    if (!SHA256.HashData(file).AsSpan().SequenceEqual(SHA256.HashData(original)))
                        throw new InvalidDataException("VB-CABLE file changed.");
                }
                VerifySignatures(dir.FullName);
                cancel.ThrowIfCancellationRequested();
                return await RunAsync(Probe, AudioDefault.Read, () =>
                {
                    cancel.ThrowIfCancellationRequested();
                    return LaunchAsync(dir.FullName);
                }, AudioDefault.Restore);
            }
            finally { foreach (var file in locks) file.Dispose(); }
        }
        finally
        {
            try { dir.Delete(recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static async Task<CableState> RunAsync(Func<CableState> probe, Func<AudioDefault[]> snapshot,
        Func<Task<int>> launch, Action<AudioDefault[]> restore)
    {
        var state = probe();
        if (state != CableState.Missing) return state;
        var before = snapshot();
        int code;
        try { code = await launch(); }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { return CableState.Cancelled; }
        finally { restore(before); }
        state = probe();
        if (code is 3010 or 1641) return CableState.Restart;
        if (state != CableState.Missing) return state;
        if (code is 1223 or 1602) return CableState.Cancelled;
        if (code != 0) throw new Win32Exception(code);
        return CableState.Incomplete;
    }

    private static async Task<int> LaunchAsync(string path)
    {
        using var setup = Process.Start(new ProcessStartInfo(Path.Combine(path, Installer))
        {
            WorkingDirectory = path, UseShellExecute = true, Verb = "runas"
        }) ?? throw new IOException("Cannot start VB-CABLE setup.");
        // Once elevated leave cancellation to the installer, then restore defaults.
        await setup.WaitForExitAsync();
        await Task.Delay(1500); // Allow Windows to publish the new defaults.
        return setup.ExitCode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFile
    {
        internal uint Size;
        internal nint Path, Handle, Subject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        internal uint Size;
        internal nint Policy, Sip;
        internal uint Ui, Revocation, Choice;
        internal nint File;
        internal uint StateAction;
        internal nint State, Url;
        internal uint Flags, Context;
        internal nint Signature;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WinVerifyTrust(nint window, ref Guid action, ref TrustData data);

    private static unsafe void VerifyTrust(string path)
    {
        fixed (char* name = path)
        {
            var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
            var file = new TrustFile { Size = (uint)sizeof(TrustFile), Path = (nint)name };
            var data = new TrustData { Size = (uint)sizeof(TrustData), Ui = 2, Choice = 1,
                File = (nint)(&file), Flags = 0x80 }; // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
            int result = WinVerifyTrust(-1, ref action, ref data);
            if (result != 0) throw new CryptographicException($"{Path.GetFileName(path)}: 0x{result:X8}");
        }
    }
}

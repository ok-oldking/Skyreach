using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

/// <summary>Downloads from a small server on this PC.</summary>
public sealed class SpeechModelInstallerTests : IDisposable
{
    private readonly string _key = $"test-{Guid.NewGuid():N}";
    private readonly Server _server = new();
    private SpeechModel? _model;

    public void Dispose()
    {
        _server.Dispose();
        if (_model == null) return;
        foreach (var folder in new[] { SpeechModels.Directory(_model), Staging }) if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    private string Staging => Path.Combine(Path.GetDirectoryName(SpeechModels.Directory(_model!))!, $".{_key}.download");
    private SpeechModel Model(SpeechModelKind kind, params (string Name, byte[] Data)[] files) => _model = new(_key, "Test", "", kind, "", null,
        files.Select(f => new SpeechModelFile(f.Name, f.Data.Length, Convert.ToHexStringLower(SHA256.HashData(f.Data)))).ToList());
    private Task Install(IProgress<SpeechDownloadProgress>? progress = null, CancellationToken cancel = default) => SpeechModelInstaller.InstallAsync(_model!, SpeechModelSource.ModelScope, progress,
        (source, _, file) => _server.Files.ContainsKey($"{source}/{file}") ? $"http://127.0.0.1:{_server.Port}/{source}/{file}" : null, cancel);

    private static byte[] Noise(int size)
    {
        var data = new byte[size];
        new Random(1).NextBytes(data);
        return data;
    }

    private static byte[] Zip(params (string Name, string Text)[] files)
    {
        var data = new MemoryStream();
        using (var zip = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        return data.ToArray();
    }

    private sealed class OnReport(Action<SpeechDownloadProgress> action) : IProgress<SpeechDownloadProgress> { public void Report(SpeechDownloadProgress value) => action(value); }

    [Fact]
    public async Task ACancelledDownloadGoesOnWhereItStopped()
    {
        var data = Noise(3_000_000);
        Model(SpeechModelKind.AudioCppVoice, ("voice.gguf", data));
        _server.Files["modelscope/voice.gguf"] = data;
        // The server stops in the middle, and the user gives up.
        _server.HoldAfter = 1_000_000;
        using var cancel = new CancellationTokenSource();
        var first = Install(cancel: cancel.Token);
        var part = Path.Combine(Staging, "voice.gguf");
        for (var i = 0; i < 500 && !(File.Exists(part) && new FileInfo(part).Length > 900_000); i++) await Task.Delay(10);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var had = new FileInfo(part).Length;
        Assert.InRange(had, 900_000, 1_000_000);
        Assert.False(SpeechModels.IsInstalled(_model!));

        _server.HoldAfter = null;
        await Install();
        Assert.Equal($"modelscope/voice.gguf from {had}", _server.Requests[^1]);
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(SpeechModels.Directory(_model!), "voice.gguf")));
        Assert.True(SpeechModels.IsInstalled(_model!));
        Assert.False(Directory.Exists(Staging));
    }

    [Fact]
    public async Task ABrokenConnectionGoesOnWithTheSameSource()
    {
        var data = Noise(5_000_000);
        Model(SpeechModelKind.AudioCppVoice, ("voice.gguf", data));
        _server.Files["github/voice.gguf"] = data;
        _server.BreakAfter = 2_000_000;
        await Install();
        Assert.Equal(["github/voice.gguf from 0", "github/voice.gguf from 2000000", "github/voice.gguf from 4000000"], _server.Requests);
        Assert.True(SpeechModels.IsInstalled(_model!));
    }

    [Fact]
    public async Task AWrongChecksumIsNeverInstalled()
    {
        var data = Noise(200_000);
        var wrong = data.ToArray();
        wrong[100]++;
        Model(SpeechModelKind.AudioCppVoice, ("voice.gguf", data));
        _server.Files["modelscope/voice.gguf"] = wrong;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Install());
        Assert.Contains("SHA-256", error.Message);
        Assert.False(SpeechModels.IsInstalled(_model!));
        Assert.False(File.Exists(Path.Combine(Staging, "voice.gguf")));

        // The next source has the right one.
        _server.Files["huggingface/voice.gguf"] = data;
        await Install();
        Assert.True(SpeechModels.IsInstalled(_model!));
    }

    [Fact]
    public async Task TheArchivesOfAProgramAreUnpackedTogetherAndRemoved()
    {
        var program = Zip((AudioCppCatalog.ServerName, "server"), ("model_specs/a.json", "{}"));
        var runtime = Zip(("runtime.dll", "dll"));
        Model(SpeechModelKind.AudioCppProgram, ("program.zip", program), ("runtime.zip", runtime));
        (_server.Files["github/program.zip"], _server.Files["github/runtime.zip"]) = (program, runtime);
        // Left behind by a try that ended while it was unpacking.
        Directory.CreateDirectory(Path.Combine(Staging, "unpacked"));
        File.WriteAllText(Path.Combine(Staging, "unpacked", "old.txt"), "");
        var unpacking = false;
        await Install(new OnReport(p => unpacking |= p.Unpacking));
        var folder = SpeechModels.Directory(_model!);
        Assert.True(unpacking && SpeechModels.IsInstalled(_model!));
        Assert.Equal(["a.json", AudioCppCatalog.ServerName, "manifest.json", "runtime.dll"], Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(Staging));
        SpeechModels.Delete(_model!);
        Assert.False(Directory.Exists(folder));
    }

    /// <summary>Knows ranges, and can stop or break off in the middle.</summary>
    private sealed class Server : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public readonly Dictionary<string, byte[]> Files = [];
        public readonly List<string> Requests = [];
        public int? HoldAfter, BreakAfter;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public Server()
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(); }
                    catch (Exception error) when (error is SocketException or ObjectDisposedException) { return; }
                    _ = Task.Run(() => Answer(client));
                }
            });
        }

        private async Task Answer(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII);
                var path = (await reader.ReadLineAsync())!.Split(' ')[1].TrimStart('/');
                var from = 0;
                while (await reader.ReadLineAsync() is { Length: > 0 } line)
                    if (line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase)) from = int.Parse(line[13..].TrimEnd('-'));
                Requests.Add($"{path} from {from}");
                var data = Files[path];
                var head = $"HTTP/1.1 {(from > 0 ? "206 Partial Content" : "200 OK")}\r\nConnection: close\r\nContent-Length: {data.Length - from}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                await stream.WriteAsync(data.AsMemory(from, Math.Min(data.Length - from, HoldAfter ?? BreakAfter ?? int.MaxValue)));
                if (HoldAfter != null) await reader.ReadLineAsync();
            }
            catch (IOException) { } // The other side left.
        }

        public void Dispose() => _listener.Stop();
    }
}

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Voice;

/// <summary>
/// Puts GSV-TTS-Lite together in one folder: downloads every file itself, checks it, and lets the private Python install them without network.
/// Nothing outside that folder changes, neither another Python nor PATH, the registry or the settings and the cache of pip.
/// </summary>
public static class GsvInstaller
{
    public const string Unpacking = "Unpacking the files…", Installing = "Installing PyTorch and the packages…", Checking = "Checking the graphics card…";

    private const int Connections = 4;
    /// <summary>Mirrors limit each connection, so large files come in parts.</summary>
    private const long LargeFile = 64L << 20;
    private const long WorthAnotherTry = 1 << 20;
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(45);
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, ConnectTimeout = TimeSpan.FromSeconds(20) }) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Skyreach-model-downloader/1.0");
        return client;
    }

    public static async Task InstallAsync(GsvSources sources, IProgress<SpeechDownloadProgress>? progress, CancellationToken cancel)
    {
        var started = Stopwatch.StartNew();
        var (staging, target) = (GsvCatalog.Staging, GsvCatalog.Folder);
        Directory.CreateDirectory(staging);
        CheckSpace(staging);
        var files = await DownloadAsync(sources, Path.Combine(staging, "files"), progress, cancel);
        var downloaded = started.Elapsed;

        void Step(string text) => progress?.Report(new(GsvCatalog.Model.Size, GsvCatalog.Model.Size, "", Unpacking: true) { Step = text });
        Step(Unpacking);
        var app = Path.Combine(staging, "app");
        // One that was cancelled halfway.
        if (Directory.Exists(app)) await Task.Run(() => Directory.Delete(app, recursive: true), cancel);
        var package = Path.Combine(app, "package");
        await ZipFile.ExtractToDirectoryAsync(files.Single(f => f.Part == GsvPart.Python).Path, package, cancel);
        Directory.Move(Path.Combine(package, "tools"), Path.Combine(app, "python"));
        Directory.Delete(package, recursive: true);
        foreach (var file in files.Where(f => f.Part == GsvPart.Model))
            await ZipFile.ExtractToDirectoryAsync(file.Path, Path.Combine(app, "models"), overwriteFiles: true, cancel);

        Step(Installing);
        // jieba is only published as source, and is built with the setuptools that are installed first.
        string[] tools = files.Where(f => f.Part == GsvPart.Packages).Take(2).Select(f => f.Path).ToArray();
        await PipAsync(app, tools, cancel);
        await PipAsync(app, files.Where(f => f.Part is GsvPart.Packages or GsvPart.PyTorch).Select(f => f.Path).Except(tools).ToArray(), cancel);

        Step(Checking);
        var check = await CheckAsync(app, cancel);
        await File.WriteAllTextAsync(Path.Combine(app, SpeechModelInstaller.Manifest), new JsonObject
        {
            ["model"] = GsvCatalog.Model.Key,
            ["check"] = check,
            ["sources"] = new JsonObject(files.GroupBy(f => f.Part).Select(g => KeyValuePair.Create(g.Key.ToString(), (JsonNode?)new JsonArray(g.Select(f => f.Source).Distinct().Select(s => (JsonNode?)s).ToArray())))),
            ["files"] = new JsonObject(files.Select(f => KeyValuePair.Create(f.File.Name, (JsonNode?)new JsonObject { ["sha256"] = f.File.Sha256, ["source"] = f.Source }))),
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancel);
        await Task.Run(() => SpeechModels.Delete(GsvCatalog.Model), cancel);
        await MoveAsync(app, target, cancel);
        await Task.Run(() => Directory.Delete(staging, recursive: true), CancellationToken.None);
        Log.Info($"Installed {GsvCatalog.Model.Key} in {started.Elapsed.TotalSeconds:F0} s, of which {downloaded.TotalSeconds:F0} s for the download");
    }

    private static void CheckSpace(string folder)
    {
        // What was downloaded before is on the disk already.
        var there = new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
        if (free + there < GsvCatalog.SpaceToInstall)
            throw new IOException($"GSV-TTS-Lite needs {GsvCatalog.SpaceToInstall >> 30} GB of free disk space to install, but only {free >> 30} GB are free.");
    }

    internal sealed record Downloaded(GsvPart Part, GsvFile File, string Path, string Source);

    private static async Task<List<Downloaded>> DownloadAsync(GsvSources sources, string folder, IProgress<SpeechDownloadProgress>? progress, CancellationToken cancel)
    {
        var done = new List<Downloaded>();
        foreach (var part in Enum.GetValues<GsvPart>())
        {
            var order = GsvCatalog.Order(part, sources.Of(part));
            // Every source has the same files, except for the model, which comes from one site as a whole.
            var ways = part == GsvPart.Model ? order.Select(s => (Files: GsvCatalog.Files(part, s), Order: (IReadOnlyList<string>)[s])) : [(GsvCatalog.Files(part, order[0]), order)];
            Exception? last = null;
            var before = done.Sum(f => f.File.Size);
            foreach (var way in ways)
                try
                {
                    var got = await DownloadAsync(part, way.Files, way.Order, folder, before, progress, cancel);
                    done.AddRange(got);
                    last = null;
                    break;
                }
                catch (InvalidOperationException error) { last = error; }
            if (last != null) throw last;
        }
        return done;
    }

    /// <summary>Small files come side by side. A file goes to the next source when one lacks it, fails or delivers something else.</summary>
    internal static async Task<IReadOnlyList<Downloaded>> DownloadAsync(GsvPart part, IReadOnlyList<GsvFile> files, IReadOnlyList<string> order, string folder, long before,
        IProgress<SpeechDownloadProgress>? progress, CancellationToken cancel)
    {
        var sizes = new ConcurrentDictionary<string, long>();
        var total = GsvCatalog.Model.Size;
        var clock = Stopwatch.StartNew();
        long shown = -1000;
        void Report(string source)
        {
            var now = clock.ElapsedMilliseconds;
            var then = Interlocked.Read(ref shown);
            if (now - then < 200 || Interlocked.CompareExchange(ref shown, now, then) != then) return;
            progress?.Report(new(Math.Min(before + sizes.Values.Sum(), total), total, source) { Step = part.ToString() });
        }
        var results = new Downloaded[files.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, files.Count), new ParallelOptions { MaxDegreeOfParallelism = files.Any(f => f.Size >= LargeFile) ? 1 : Connections, CancellationToken = cancel }, async (i, token) =>
        {
            var file = files[i];
            // By its hash, because two sources have different files of the same name.
            var path = Path.Combine(folder, file.Sha256[..12], file.Name);
            results[i] = new(part, file, path, await DownloadAsync(file, path, order, (source, size) => { sizes[file.Sha256] = size; Report(source); }, token));
        });
        return results;
    }

    /// <returns>The source that delivered it.</returns>
    private static async Task<string> DownloadAsync(GsvFile file, string path, IReadOnlyList<string> order, Action<string, long> report, CancellationToken cancel)
    {
        var note = path + ".source";
        if (File.Exists(path) && File.Exists(note) && await HashAsync(path, cancel) == file.Sha256)
        {
            var from = await File.ReadAllTextAsync(note, cancel);
            report(from, file.Size);
            return from;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Exception? last = null;
        foreach (var source in order)
        {
            var host = GsvCatalog.HostOf(file, source);
            long had;
            do
            {
                had = Parts(file, path).Sum(p => Length(p.Path));
                try
                {
                    Log.Info($"Downloading {file.Name} from {host}");
                    await FetchAsync(file.Url(source), file, path, size => report(host, size), cancel);
                    if (await JoinAsync(file, path, cancel))
                    {
                        await File.WriteAllTextAsync(note, host, cancel);
                        return host;
                    }
                    last = new InvalidDataException($"{file.Name} from {host} failed its SHA-256 check");
                    had = long.MaxValue / 2; // The next source starts from nothing.
                }
                catch (Exception error) when (error is HttpRequestException or IOException || error is OperationCanceledException && !cancel.IsCancellationRequested) { last = error; }
                Log.Warning($"Could not download {file.Name} from {host}: {last.Message}");
            }
            while (Parts(file, path).Sum(p => Length(p.Path)) >= had + WorthAnotherTry);
        }
        throw new InvalidOperationException($"Could not download {file.Name}: {last?.Message}", last);
    }

    private static long Length(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    private static IReadOnlyList<(string Path, long From, long Size)> Parts(GsvFile file, string path)
    {
        var count = file.Size >= LargeFile ? Connections : 1;
        return Enumerable.Range(0, count).Select(i => ($"{path}.{i}", file.Size * i / count, file.Size * (i + 1) / count - file.Size * i / count)).ToList();
    }

    private static async Task FetchAsync(string url, GsvFile file, string path, Action<long> report, CancellationToken cancel)
    {
        var parts = Parts(file, path);
        foreach (var part in parts) if (Length(part.Path) > part.Size) File.Delete(part.Path);
        var total = parts.Sum(p => Length(p.Path));
        report(total);
        await Task.WhenAll(parts.Select(async part =>
        {
            var have = Length(part.Path);
            if (have == part.Size) return;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(Silence);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            var ranged = have > 0 || parts.Count > 1;
            if (ranged) request.Headers.Range = new RangeHeaderValue(part.From + have, part.From + part.Size - 1);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            response.EnsureSuccessStatusCode();
            if (ranged && response.StatusCode != HttpStatusCode.PartialContent)
            {
                if (parts.Count > 1) throw new IOException("The server does not send parts of a file");
                Interlocked.Add(ref total, -have);
                have = 0;
            }
            await using var input = await response.Content.ReadAsStreamAsync(limit.Token);
            await using var output = new FileStream(part.Path, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16, useAsync: true);
            var buffer = new byte[1 << 16];
            int read;
            while ((read = await input.ReadAsync(buffer, limit.Token)) > 0)
            {
                limit.CancelAfter(Silence);
                if ((have += read) > part.Size) throw new IOException("The download is larger than expected");
                await output.WriteAsync(buffer.AsMemory(0, read), cancel);
                report(Interlocked.Add(ref total, read));
            }
            if (have != part.Size) throw new IOException($"The download ended early ({have} of {part.Size} bytes)");
        }));
    }

    /// <summary>Put the parts together while checking them. Returns false, with nothing left of them, when this is another file.</summary>
    private static async Task<bool> JoinAsync(GsvFile file, string path, CancellationToken cancel)
    {
        var parts = Parts(file, path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var joined = path + ".joined";
        await using (var output = new FileStream(joined, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
        {
            var buffer = new byte[1 << 20];
            foreach (var part in parts)
            {
                await using var input = new FileStream(part.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
                int read;
                while ((read = await input.ReadAsync(buffer, cancel)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancel);
                }
            }
        }
        var right = Convert.ToHexStringLower(hash.GetHashAndReset()) == file.Sha256;
        if (right) File.Move(joined, path, overwrite: true); else File.Delete(joined);
        foreach (var part in parts) File.Delete(part.Path);
        return right;
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancel)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel));
    }

    /// <summary>The private Python, which sees no other Python and none of the user's settings for Python or pip.</summary>
    internal static ProcessStartInfo Command(string folder, params ReadOnlySpan<string> arguments)
    {
        var info = CliProcess.Command(GsvCatalog.PythonExe(folder), folder, ["-I", "-X", "utf8", .. arguments]);
        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase) || k.StartsWith("PIP_", StringComparison.OrdinalIgnoreCase)
            || k.StartsWith("CUDA_", StringComparison.OrdinalIgnoreCase)).ToList()) info.Environment.Remove(name);
        // The models are here, so nothing has to ask Hugging Face.
        info.Environment["HF_HUB_OFFLINE"] = info.Environment["TRANSFORMERS_OFFLINE"] = "1";
        return info;
    }

    private static async Task PipAsync(string app, string[] files, CancellationToken cancel) =>
        await RunAsync("pip", Command(app, ["-m", "pip", "--isolated", "--disable-pip-version-check", "--no-input", "install", "--no-index", "--no-deps", "--no-cache-dir",
            "--no-build-isolation", "--no-warn-script-location", "--progress-bar", "off", "--quiet", .. files]), TimeSpan.FromMinutes(30), cancel);

    private static async Task<JsonNode> CheckAsync(string app, CancellationToken cancel)
    {
        WriteServer(app);
        var start = Command(app, ServerFile(app), "--check");
        start.Environment["CUDA_DEVICE_ORDER"] = "PCI_BUS_ID";
        var output = await RunAsync("the check", start, TimeSpan.FromMinutes(5), cancel);
        var check = output.Split('\n').FirstOrDefault(l => l.StartsWith(Answer, StringComparison.Ordinal)) is { } line ? JsonNode.Parse(line[Answer.Length..])! : throw new InvalidOperationException("GSV-TTS-Lite installation: the check said nothing.");
        Log.Info($"GSV-TTS-Lite check: {check.ToJsonString()}");
        if (!check["cards"]!.AsArray().Any(c => (string?)c!["error"] == ""))
            throw new InvalidOperationException($"GSV-TTS-Lite installation: PyTorch {check["torch"]} cannot use a graphics card of this PC. {string.Join(" ", check["cards"]!.AsArray().Select(c => $"{c!["name"]}: {c["error"]}"))}".Trim());
        return check;
    }

    /// <summary>What the server puts before the lines that are for Skyreach.</summary>
    internal const string Answer = "SKYREACH ";
    internal static string ServerFile(string folder) => Path.Combine(folder, "server.py");

    /// <summary>The server belongs to this version of Skyreach, not to the one that installed the rest.</summary>
    internal static void WriteServer(string folder)
    {
        var text = GsvCatalog.Resource("gsv-server.py");
        var path = ServerFile(folder);
        if (!File.Exists(path) || File.ReadAllText(path) != text) File.WriteAllText(path, text);
    }

    private static async Task<string> RunAsync(string what, ProcessStartInfo start, TimeSpan limit, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stop.CancelAfter(limit);
        CliProcess process;
        try { process = CliProcess.Start(start); }
        catch (Win32Exception error) { throw new InvalidOperationException($"GSV-TTS-Lite installation: {what} could not start: {error.Message}", error); }
        using (process)
            try
            {
                process.StandardInput.Close();
                var errors = process.StandardError.ReadToEndAsync(stop.Token);
                var output = await process.StandardOutput.ReadToEndAsync(stop.Token);
                var said = (await errors).Trim();
                await process.WaitForExitAsync(stop.Token);
                if (process.ExitCode == 0) return output;
                Log.Warning($"{what} failed with code {process.ExitCode}: {said}");
                throw new InvalidOperationException($"GSV-TTS-Lite installation: {what} failed: {said.Split('\n').LastOrDefault(l => l.Trim().Length > 0)?.Trim() ?? $"code {process.ExitCode}"}");
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new TimeoutException($"GSV-TTS-Lite installation: {what} took longer than {limit.TotalMinutes:0} minutes."); }
            finally { if (!process.HasExited) process.Kill(); }
    }

    /// <summary>A virus scanner can hold new files for a moment.</summary>
    private static async Task MoveAsync(string from, string to, CancellationToken cancel)
    {
        for (var attempt = 0; ; attempt++)
            try { Directory.Move(from, to); return; }
            catch (Exception error) when (attempt < 20 && error is IOException or UnauthorizedAccessException && !Directory.Exists(to)) { await Task.Delay(1000, cancel); }
    }
}

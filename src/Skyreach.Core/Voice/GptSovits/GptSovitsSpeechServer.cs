using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Voice;

/// <param name="Folder">Where the user has GPT-SoVITS, in the package that comes with a Python of its own. "" until it was chosen.</param>
/// <param name="Device">"" is the best graphics card, or the processor without one that works. <see cref="Processor"/>, or a card by name.</param>
/// <param name="ReferenceAudio">Whose voice to copy. GPT-SoVITS has no voice of its own.</param>
/// <param name="ReferenceText">What is said in it.</param>
/// <param name="GptWeights">A trained voice: its .ckpt file, with its .pth file in <paramref name="SovitsWeights"/>. "" for both is the model that comes with the installation.</param>
public sealed record GptSovitsSettings(string Folder, string Device, string ReferenceAudio, string ReferenceText, string GptWeights = "", string SovitsWeights = "")
{
    public const string Processor = "cpu";

    public static GptSovitsSettings Of(AppSettings s) => new(s.GsvFolder, s.GsvGpu, s.VoiceSamplePath, s.VoiceSampleText, s.GsvGptPath, s.GsvSovitsPath);

    public static string PythonExe(string folder) => Path.Combine(folder, "runtime", "python.exe");

    /// <summary>Why Skyreach cannot read with the GPT-SoVITS in this folder, or null. Only starting it shows whether it works.</summary>
    public static string? FolderProblem(string folder)
    {
        if (folder.Length == 0) return "Choose the folder of your GPT-SoVITS.";
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder)) return "The folder of GPT-SoVITS is not there. Choose it again.";
        if (!File.Exists(Path.Combine(folder, "GPT_SoVITS", "TTS_infer_pack", "TTS.py"))) return "This is not a folder of GPT-SoVITS. Choose the one with go-webui.bat in it.";
        if (!File.Exists(PythonExe(folder))) return "This GPT-SoVITS has no Python of its own (runtime\\python.exe). Skyreach needs the package for Windows that includes it.";
        var models = Path.Combine(folder, "GPT_SoVITS", "pretrained_models");
        return new[] { "chinese-hubert-base", "chinese-roberta-wwm-ext-large" }.All(name => Directory.Exists(Path.Combine(models, name))) ? null
            : "This GPT-SoVITS lacks its pretrained models. Unpack the complete package again.";
    }

    /// <summary>The NVIDIA cards by the names that the settings use, the best one first. Which of them the installation can use depends on its PyTorch.</summary>
    public static IReadOnlyList<(string Name, NvidiaCard Card)> Cards(IEnumerable<NvidiaCard> all) =>
        AudioCppCatalog.Numbered(all, c => c.Name).OrderByDescending(c => c.Item.Memory).ToList();

    /// <summary>Why these weights cannot be used together, or null. Only loading them shows whether they fit the installation.</summary>
    public static string? WeightsProblem(string gpt, string sovits)
    {
        if (gpt.Length == 0 && sovits.Length == 0) return null;
        if (gpt.Length == 0 || sovits.Length == 0) return "Choose both files of the voice, GPT (.ckpt) and SoVITS (.pth), or neither.";
        if (!gpt.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase)) return "The GPT weights have to be a .ckpt file.";
        if (!sovits.EndsWith(".pth", StringComparison.OrdinalIgnoreCase)) return "The SoVITS weights have to be a .pth file.";
        return new[] { gpt, sovits }.Any(path => !Path.IsPathFullyQualified(path) || !File.Exists(path)) ? "The files of the voice are not there. Choose them again." : null;
    }
}

/// <summary>
/// Runs the GPT-SoVITS that the user has installed, in the Python that comes with it. Skyreach neither installs it nor writes into its folder.
/// </summary>
public sealed class GptSovitsSpeechServer : ISpeechSynthesizer, IDisposable
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(5), AudioTimeout = TimeSpan.FromMinutes(3);
    /// <summary>What the server puts before the line that is for Skyreach.</summary>
    private const string Answer = "SKYREACH ";

    /// <summary>Called with each server process right after it starts (the platform ends it with the app).</summary>
    public Action<Process>? ServerStarted { get; init; }

    private readonly SemaphoreSlim _gate = new(1, 1);
    // The server is on this PC, so no proxy may come between.
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Queue<string> _errors = new();
    private CliProcess? _process;
    private Task _reading = Task.CompletedTask;
    private string _token = "";
    /// <summary>The folder and the device that the server was started with.</summary>
    private (string, string) _started;
    private int _port;
    /// <summary>The sample that the server has analyzed, and the weights that it has loaded.</summary>
    private (string, string, string, string)? _warm;

    public GptSovitsSettings Settings { get; private set; } = new("", "", "", "");
    public int SampleRate { get; private set; }
    public string Device { get; private set; } = "";
    /// <summary>For measurements and tests.</summary>
    internal int? ProcessId => _process is { HasExited: false } process ? process.Id : null;

    public void Configure(GptSovitsSettings settings) => Settings = settings;

    public (bool Ok, string Message) Status() => Settings switch
    {
        { Folder: var folder } when GptSovitsSettings.FolderProblem(folder) is { } problem => (false, problem),
        { ReferenceAudio: "" } => (false, "Choose a voice sample of 3 to 10 seconds."),
        { ReferenceText: var text } when text.Trim().Length == 0 => (false, "Enter what is said in the voice sample."),
        { ReferenceAudio: var audio } when !File.Exists(audio) => (false, "The voice sample is not there any more. Choose another one."),
        { GptWeights: var gpt, SovitsWeights: var sovits } when GptSovitsSettings.WeightsProblem(gpt, sovits) is { } problem => (false, problem),
        { GptWeights.Length: > 0 } => (true, "GPT-SoVITS, " + Path.GetFileNameWithoutExtension(Settings.SovitsWeights)),
        _ => (true, "GPT-SoVITS"),
    };

    public async Task EnsureStartedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var settings = Settings;
            if (Status() is { Ok: false, Message: var problem }) throw new InvalidOperationException(problem);
            if (_process is not { HasExited: false } || _started != (settings.Folder, settings.Device) || _port == 0) await StartAsync(settings, ct);
            var sample = (settings.ReferenceAudio, settings.ReferenceText, settings.GptWeights, settings.SovitsWeights);
            if (_warm == sample) return;
            // The first request is slow: it loads the weights, analyzes the sample and loads what the language needs.
            var clock = Stopwatch.StartNew();
            await foreach (var _ in RequestAsync("你好。", settings, StartupTimeout, ct)) { }
            _warm = sample;
            Log.Info($"GPT-SoVITS loaded {(settings.GptWeights.Length == 0 ? "its own weights" : $"{Path.GetFileName(settings.GptWeights)} and {Path.GetFileName(settings.SovitsWeights)}")} and analyzed the voice sample in {clock.ElapsedMilliseconds} ms");
        }
        finally { _gate.Release(); }
    }

    private async Task StartAsync(GptSovitsSettings settings, CancellationToken ct)
    {
        Stop();
        var clock = Stopwatch.StartNew();
        var cards = settings.Device == GptSovitsSettings.Processor ? [] : GptSovitsSettings.Cards(await NvidiaCard.ListAsync());
        var (name, card) = cards.FirstOrDefault(c => c.Name.Equals(settings.Device, StringComparison.OrdinalIgnoreCase));
        var chosen = card != null;
        if (!chosen && settings.Device is not ("" or GptSovitsSettings.Processor)) Log.Warning($"The graphics card {settings.Device} is not there; using {(cards.Count > 0 ? cards[0].Name : "the processor")}");
        if (!chosen && cards.Count > 0) (name, card) = cards[0];

        var start = Command(settings.Folder);
        // Number GPUs like nvidia-smi and show the server only the chosen one.
        start.Environment["CUDA_DEVICE_ORDER"] = "PCI_BUS_ID";
        start.Environment["CUDA_VISIBLE_DEVICES"] = card?.Index.ToString() ?? "-1";
        // A card that nobody chose may turn out not to work. Then the processor reads.
        start.Environment["SKYREACH_GSV_DEVICE"] = card == null ? "cpu" : chosen ? "cuda" : "";
        start.Environment["SKYREACH_GSV_TOKEN"] = _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        lock (_errors) _errors.Clear();
        Log.Info($"Starting GPT-SoVITS in {settings.Folder} on {name ?? "the processor"}");
        var process = _process = CliProcess.Start(start);
        ServerStarted?.Invoke(process.Process);
        var ready = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        _reading = Task.WhenAll(ReadAsync(process.StandardOutput, line =>
        {
            if (!line.StartsWith(Answer, StringComparison.Ordinal)) return;
            try { ready.TrySetResult(JsonNode.Parse(line[Answer.Length..])!); } catch (JsonException) { }
        }), ReadAsync(process.StandardError, line =>
        {
            lock (_errors)
            {
                _errors.Enqueue(line);
                while (_errors.Count > 3) _errors.Dequeue();
            }
        }));
        try
        {
            try
            {
                await process.StandardInput.WriteAsync(Script);
                process.StandardInput.Close();
            }
            catch (IOException) { } // It has ended already, and says why below.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(StartupTimeout);
            if (await Task.WhenAny(ready.Task, _reading, Task.Delay(Timeout.Infinite, limit.Token)) is var first && first == _reading)
                throw new InvalidOperationException(Failed("the server ended while it was loading"));
            ct.ThrowIfCancellationRequested();
            if (first != ready.Task) throw new TimeoutException(Failed($"loading took longer than {StartupTimeout.TotalMinutes:0} minutes"));
            var answer = await ready.Task;
            Device = (string?)answer["device"] == GptSovitsSettings.Processor ? "CPU" : name!;
            if (card != null && Device == "CPU") Log.Warning($"The PyTorch of this GPT-SoVITS cannot use {name}; using the processor");
            (_port, _started) = ((int)answer["port"]!, (settings.Folder, settings.Device));
            Log.Info($"GPT-SoVITS is ready on {Device} after {clock.ElapsedMilliseconds} ms");
        }
        catch
        {
            Stop();
            throw;
        }
    }

    private static string Script
    {
        get
        {
            using var reader = new StreamReader(typeof(GptSovitsSpeechServer).Assembly.GetManifestResourceStream("gpt-sovits-server.py")!);
            return reader.ReadToEnd();
        }
    }

    /// <summary>The Python of the installation, which sees no other Python and leaves no file behind. It gets the server through its input.</summary>
    internal static ProcessStartInfo Command(string folder)
    {
        var info = CliProcess.Command(GptSovitsSettings.PythonExe(folder), folder, "-I", "-B", "-X", "utf8", "-u", "-c", "import sys; exec(compile(sys.stdin.buffer.read(), 'skyreach', 'exec'))");
        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase) || k.StartsWith("CUDA_", StringComparison.OrdinalIgnoreCase)).ToList())
            info.Environment.Remove(name);
        // Its ffmpeg is there, and its own start file does the same.
        info.Environment["PATH"] = Path.Combine(folder, "runtime") + Path.PathSeparator + info.Environment["PATH"];
        // The models are here, so nothing has to ask Hugging Face.
        info.Environment["HF_HUB_OFFLINE"] = info.Environment["TRANSFORMERS_OFFLINE"] = "1";
        return info;
    }

    private static async Task ReadAsync(StreamReader output, Action<string> line)
    {
        try { while (await output.ReadLineAsync() is { } text) if (text.Trim().Length > 0) line(text.Trim()); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { } // The server was stopped.
    }

    private string Failed(string what)
    {
        lock (_errors) return $"GPT-SoVITS: {what}{(_errors.Count > 0 ? $": {string.Join(" | ", _errors)}" : "")}";
    }

    public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken ct)
    {
        var cleaned = SpeechText.PrepareForTts(text);
        if (cleaned.Length == 0) yield break;
        for (var attempt = 0; ; attempt++)
        {
            await EnsureStartedAsync(ct);
            var produced = false;
            await using var chunks = RequestAsync(cleaned, Settings, AudioTimeout, ct).GetAsyncEnumerator(ct);
            while (true)
            {
                try { if (!await chunks.MoveNextAsync()) yield break; }
                // Only when the server is gone, and never for audio that was already handed to the player.
                catch (Exception error) when (attempt == 0 && !produced && !ct.IsCancellationRequested && error is HttpRequestException or IOException)
                {
                    Log.Warning($"Restarting GPT-SoVITS and retrying the sentence: {error.Message}");
                    await StopAsync();
                    break;
                }
                produced = true;
                yield return chunks.Current;
            }
        }
    }

    private async IAsyncEnumerable<float[]> RequestAsync(string text, GptSovitsSettings settings, TimeSpan patience, [EnumeratorCancellation] CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_port}/speech")
        {
            Content = new StringContent(new JsonObject { ["text"] = text, ["audio"] = Path.GetFullPath(settings.ReferenceAudio), ["audio_text"] = settings.ReferenceText.Trim(), ["gpt"] = settings.GptWeights, ["sovits"] = settings.SovitsWeights }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        using var response = await Wait(_http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token));
        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(ct);
            try { detail = JsonNode.Parse(detail)?["error"]?["message"]?.ToString() ?? detail; } catch (JsonException) { }
            throw new InvalidOperationException($"GPT-SoVITS could not read this: {detail}");
        }
        if (response.Headers.TryGetValues("X-Sample-Rate", out var rates) && int.TryParse(rates.First(), out var rate) && rate > 0) SampleRate = rate;
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await using var parts = Wav.ReadPcmAsync(stream, 1, [], long.MaxValue, limit.Token).GetAsyncEnumerator(limit.Token);
        while (await Wait(parts.MoveNextAsync().AsTask())) yield return parts.Current;

        // The timeout is for each part, however long the whole takes.
        async Task<T> Wait<T>(Task<T> part)
        {
            limit.CancelAfter(patience);
            try { return await part; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"GPT-SoVITS: no audio arrived within {patience.TotalSeconds:0} seconds."); }
            finally { limit.CancelAfter(Timeout.InfiniteTimeSpan); }
        }
    }

    private void Stop()
    {
        var process = _process;
        (_process, _port, _warm, SampleRate, Device) = (null, 0, null, 0, "");
        if (process == null) return;
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
                process.WaitForExit(5_000);
            }
        }
        catch (InvalidOperationException) { }
        process.Dispose();
    }

    /// <summary>End the server.</summary>
    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try { await Task.Run(Stop); }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        // Switching readers cancels the start. Let it leave that section before stopping the process.
        _gate.Wait();
        try
        {
            Stop();
            _http.Dispose();
        }
        finally { _gate.Release(); }
    }
}

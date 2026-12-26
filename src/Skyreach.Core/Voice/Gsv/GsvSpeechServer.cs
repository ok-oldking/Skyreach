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

/// <param name="Card">The graphics card by name. "" is the best one.</param>
/// <param name="ReferenceAudio">Whose voice to copy. GPT-SoVITS has no voice of its own.</param>
/// <param name="ReferenceText">What is said in it, which the engine needs.</param>
/// <param name="GptWeights">A trained voice: its .ckpt file, with its .pth file in <paramref name="SovitsWeights"/>. "" for both is the model that comes with the engine.</param>
public sealed record GsvSettings(bool Installed, string Card, string ReferenceAudio, string ReferenceText, string GptWeights = "", string SovitsWeights = "")
{
    public static GsvSettings Of(AppSettings s) => new(GsvCatalog.Installed, s.GsvGpu, s.VoiceSamplePath, s.VoiceSampleText, s.GsvGptPath, s.GsvSovitsPath);

    /// <summary>Why these weights cannot be used together, or null. Only loading them shows whether they fit the engine.</summary>
    public static string? WeightsProblem(string gpt, string sovits)
    {
        if (gpt.Length == 0 && sovits.Length == 0) return null;
        if (gpt.Length == 0 || sovits.Length == 0) return "Choose both files of the voice, GPT (.ckpt) and SoVITS (.pth), or neither.";
        if (!gpt.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase)) return "The GPT weights have to be a .ckpt file.";
        if (!sovits.EndsWith(".pth", StringComparison.OrdinalIgnoreCase)) return "The SoVITS weights have to be a .pth file.";
        if (new[] { gpt, sovits }.Any(path => !Path.IsPathFullyQualified(path) || !File.Exists(path))) return "The files of the voice are not there. Choose them again.";
        try
        {
            using var file = new FileStream(sovits, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // GPT-SoVITS marks the versions after v2 in the first two bytes. The engine has no v1, v3 and v4.
            if (file.ReadByte() == '0' && file.ReadByte() is not ('1' or '5' or '6')) return "The SoVITS weights are of another version. GSV-TTS-Lite can use v2, v2Pro and v2ProPlus.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return "The files of the voice cannot be read."; }
        return null;
    }
}

/// <summary>Runs GSV-TTS-Lite in its private Python and plays each sentence while it is still being made.</summary>
public sealed class GsvSpeechServer : ISpeechSynthesizer, IDisposable
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(5), AudioTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Called with each server process right after it starts (the platform ends it with the app).</summary>
    public Action<Process>? ServerStarted { get; init; }

    private readonly SemaphoreSlim _gate = new(1, 1);
    // The server is on this PC, so no proxy may come between.
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Queue<string> _errors = new();
    private CliProcess? _process;
    private Task _reading = Task.CompletedTask;
    private string _card = "", _token = "";
    private int _port;
    /// <summary>The sample that the server has analyzed, and the weights that it has loaded.</summary>
    private (string, string, string, string)? _warm;

    public GsvSettings Settings { get; private set; } = new(false, "", "", "");
    public int SampleRate { get; private set; }
    public string Device { get; private set; } = "";
    /// <summary>For measurements and tests.</summary>
    internal int? ProcessId => _process is { HasExited: false } process ? process.Id : null;

    public void Configure(GsvSettings settings) => Settings = settings;

    public (bool Ok, string Message) Status() => Settings switch
    {
        { Installed: false } => (false, "Download GSV-TTS-Lite to use this voice."),
        { ReferenceAudio: "" } => (false, "Choose a voice sample of 3 to 10 seconds."),
        { ReferenceText: var text } when text.Trim().Length == 0 => (false, "Enter what is said in the voice sample."),
        { ReferenceAudio: var audio } when !File.Exists(audio) => (false, "The voice sample is not there any more. Choose another one."),
        { GptWeights: var gpt, SovitsWeights: var sovits } when GsvSettings.WeightsProblem(gpt, sovits) is { } problem => (false, problem),
        { GptWeights.Length: > 0 } => (true, "GPT-SoVITS, " + Path.GetFileNameWithoutExtension(Settings.SovitsWeights)),
        _ => (true, "GPT-SoVITS v2ProPlus"),
    };

    public async Task EnsureStartedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var settings = Settings;
            if (Status() is { Ok: false, Message: var problem }) throw new InvalidOperationException(problem);
            if (_process is not { HasExited: false } || settings.Card != _card || _port == 0) await StartAsync(settings, ct);
            var sample = (settings.ReferenceAudio, settings.ReferenceText, settings.GptWeights, settings.SovitsWeights);
            if (_warm == sample) return;
            // The first request is slow: it loads the weights, analyzes the sample and loads what the language needs.
            var clock = Stopwatch.StartNew();
            await foreach (var _ in RequestAsync("你好。", settings, ct)) { }
            _warm = sample;
            Log.Info($"GSV-TTS-Lite loaded {(settings.GptWeights.Length == 0 ? "its own weights" : $"{Path.GetFileName(settings.GptWeights)} and {Path.GetFileName(settings.SovitsWeights)}")} and analyzed the voice sample in {clock.ElapsedMilliseconds} ms");
        }
        finally { _gate.Release(); }
    }

    private async Task StartAsync(GsvSettings settings, CancellationToken ct)
    {
        Stop();
        var clock = Stopwatch.StartNew();
        var cards = GsvCatalog.Cards(await NvidiaCard.ListAsync());
        if (cards.Count == 0) throw new InvalidOperationException("GSV-TTS-Lite needs an NVIDIA graphics card from GTX 16 or RTX 20 on, with a current driver.");
        var (name, card) = cards.FirstOrDefault(c => c.Name.Equals(settings.Card, StringComparison.OrdinalIgnoreCase)) is { Name: not null } match ? match : cards[0];
        if (settings.Card.Length > 0 && !name.Equals(settings.Card, StringComparison.OrdinalIgnoreCase)) Log.Warning($"The graphics card {settings.Card} is not there; using {name}");

        GsvInstaller.WriteServer(GsvCatalog.Folder);
        var start = GsvInstaller.Command(GsvCatalog.Folder, "-u", GsvInstaller.ServerFile(GsvCatalog.Folder), "--models", Path.Combine(GsvCatalog.Folder, "models"));
        // Number GPUs like nvidia-smi and show the server only the chosen one.
        start.Environment["CUDA_DEVICE_ORDER"] = "PCI_BUS_ID";
        start.Environment["CUDA_VISIBLE_DEVICES"] = card.Index.ToString();
        start.Environment["SKYREACH_GSV_TOKEN"] = _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        lock (_errors) _errors.Clear();
        Log.Info($"Starting GSV-TTS-Lite {GsvCatalog.Version} on {name}");
        var process = _process = CliProcess.Start(start);
        ServerStarted?.Invoke(process.Process);
        var ready = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        _reading = Task.WhenAll(ReadAsync(process.StandardOutput, line =>
        {
            if (!line.StartsWith(GsvInstaller.Answer, StringComparison.Ordinal)) return;
            try { ready.TrySetResult(JsonNode.Parse(line[GsvInstaller.Answer.Length..])!); } catch (JsonException) { }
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
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(StartupTimeout);
            if (await Task.WhenAny(ready.Task, _reading, Task.Delay(Timeout.Infinite, limit.Token)) is var first && first == _reading)
                throw new InvalidOperationException(Failed("the server ended while it was loading"));
            ct.ThrowIfCancellationRequested();
            if (first != ready.Task) throw new TimeoutException(Failed($"loading took longer than {StartupTimeout.TotalMinutes:0} minutes"));
            var answer = await ready.Task;
            (_port, SampleRate, Device, _card) = ((int)answer["port"]!, (int)answer["rate"]!, name, settings.Card);
            Log.Info($"GSV-TTS-Lite is ready on {name} after {clock.ElapsedMilliseconds} ms{((bool?)answer["flash_attention"] == true ? " with Flash Attention" : "")}");
        }
        catch
        {
            Stop();
            throw;
        }
    }

    private static async Task ReadAsync(StreamReader output, Action<string> line)
    {
        try { while (await output.ReadLineAsync() is { } text) if (text.Trim().Length > 0) line(text.Trim()); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { } // The server was stopped.
    }

    private string Failed(string what)
    {
        lock (_errors) return $"GSV-TTS-Lite: {what}{(_errors.Count > 0 ? $": {string.Join(" | ", _errors)}" : "")}";
    }

    public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken ct)
    {
        var cleaned = SpeechText.PrepareForTts(text);
        if (cleaned.Length == 0) yield break;
        for (var attempt = 0; ; attempt++)
        {
            await EnsureStartedAsync(ct);
            var produced = false;
            await using var chunks = RequestAsync(cleaned, Settings, ct).GetAsyncEnumerator(ct);
            while (true)
            {
                try { if (!await chunks.MoveNextAsync()) yield break; }
                // Only when the server is gone, and never for audio that was already handed to the player.
                catch (Exception error) when (attempt == 0 && !produced && !ct.IsCancellationRequested && error is HttpRequestException or IOException)
                {
                    Log.Warning($"Restarting GSV-TTS-Lite and retrying the sentence: {error.Message}");
                    await StopAsync();
                    break;
                }
                produced = true;
                yield return chunks.Current;
            }
        }
    }

    private async IAsyncEnumerable<float[]> RequestAsync(string text, GsvSettings settings, [EnumeratorCancellation] CancellationToken ct)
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
            throw new InvalidOperationException($"GSV-TTS-Lite could not read this: {detail}");
        }
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await using var parts = Wav.ReadPcmAsync(stream, 1, [], long.MaxValue, limit.Token).GetAsyncEnumerator(limit.Token);
        while (await Wait(parts.MoveNextAsync().AsTask())) yield return parts.Current;

        // The timeout is for each part, however long the whole takes.
        async Task<T> Wait<T>(Task<T> part)
        {
            limit.CancelAfter(AudioTimeout);
            try { return await part; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"GSV-TTS-Lite: no audio arrived within {AudioTimeout.TotalSeconds:0} seconds."); }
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

    /// <summary>End the server, so that its files can be deleted.</summary>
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

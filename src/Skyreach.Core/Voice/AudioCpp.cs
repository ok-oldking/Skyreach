using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Voice;

public sealed class GpuFailureException(string message) : Exception(message);

/// <param name="Build">The installed program, or null.</param>
/// <param name="Card">The graphics card by name. "" is the best one.</param>
/// <param name="Speaker">One of the model's own voices, for a model that has some.</param>
/// <param name="Measures">Also load the aligner, which measures when each word is said.</param>
public sealed record AudioCppSettings(AudioCppBuild? Build, AudioCppVoice? Voice, string Card, string Speaker, string ReferenceAudio, string ReferenceText, long Seed, bool Measures = false);

/// <summary>
/// Runs the audiocpp_server that Skyreach downloaded, with a config for the chosen model,
/// and requests speech from its OpenAI-style /v1/audio/speech endpoint. The server never gets administrator rights, because
/// any program of the user could have replaced its files.
/// </summary>
public sealed class AudioCppSpeechServer : ISpeechSynthesizer, IDisposable
{
    private const string ModelId = "skyreach", AlignerId = "skyreach-align";

    /// <summary>Called with each server process right after it starts (the platform ends it with the app).</summary>
    public Action<Process>? ServerStarted { get; init; }
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan AudioTimeout = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    // Apart, because the two outputs are read independently: many ordinary lines must not push out the reason of a failure.
    private readonly Queue<string> _serverOutput = new(), _serverErrors = new();
    private CliProcess? _process;
    private Task _output = Task.CompletedTask;
    private int _port;
    private string _serverKey = "";
    private bool _ready;
    /// <summary>The model that the server has loaded. The settings may name another one already.</summary>
    private AudioCppVoice? _voice;
    private int _channels = 1;
    public bool Aligns { get; private set; }

    public AudioCppSettings Settings { get; private set; } = new(null, null, "", "", "", "", -1);
    public int SampleRate { get; private set; }
    public string Device { get; private set; } = "";

    public void Configure(AudioCppSettings settings) => Settings = settings;

    public (bool Ok, string Message) Status() => Settings switch
    {
        { Build: null } => (false, "The audio.cpp program is not installed."),
        { Voice: null } => (false, "No voice model for audio.cpp is chosen."),
        { Voice: { } voice } when !SpeechModels.IsInstalled(voice.Download) => (false, $"The voice model {voice.Download.Label} is not installed."),
        { Voice: { } voice } s when voice.SampleError(s.ReferenceAudio, s.ReferenceText) is { } error => (false, error),
        { Voice: { } voice, Build: { } build } => (true, $"{voice.Download.Label} · {build.Label}")
    };

    /// <summary>Start (or reuse) the server and warm the model.</summary>
    public async Task EnsureStartedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var settings = Settings;
            var key = $"{settings.Build?.Download.Key}|{settings.Voice?.Key}|{settings.Card}|{settings.Measures}";
            if (_process is not { HasExited: false } || key != _serverKey) await StartAsync(settings, key, ct);
            // Whoever started it may have given up while the model was loading.
            if (!_ready) await WarmAsync(ct);
        }
        finally { _gate.Release(); }
    }

    private async Task StartAsync(AudioCppSettings settings, string key, CancellationToken ct)
    {
        Stop();
        var (ok, message) = Status();
        if (!ok) throw new InvalidOperationException($"audio.cpp: {message}");
        var (build, voice) = (settings.Build!, settings.Voice!);
        var folder = SpeechModels.Directory(build.Download);
        var server = Path.Combine(folder, AudioCppCatalog.ServerName);
        var card = await FindCardAsync(build, settings.Card, ct);
        _port = FreePort();
        var start = CliProcess.Command(server, folder, "--config", WriteConfig(voice, settings.Measures, build.Backend, build.Backend == "vulkan" ? card?.Index ?? 0 : 0), "--no-ui");
        if (build.Backend == "cuda" && card is { } chosen)
        {
            // Number GPUs like nvidia-smi and show the server only the chosen one.
            start.Environment["CUDA_DEVICE_ORDER"] = "PCI_BUS_ID";
            start.Environment["CUDA_VISIBLE_DEVICES"] = chosen.Index.ToString();
        }
        lock (_serverOutput)
        {
            _serverOutput.Clear();
            _serverErrors.Clear();
        }
        Log.Info($"Starting audio.cpp {build.Label} with {voice.Key} on {card?.Name ?? "the default device"}");
        _process = CliProcess.Start(start);
        ServerStarted?.Invoke(_process.Process);
        _output = Task.WhenAll(RememberOutputAsync(_process.StandardOutput), RememberOutputAsync(_process.StandardError));
        (_serverKey, _voice, Device, Aligns) = (key, voice, card?.Name ?? build.Label, settings.Measures);
    }

    private async Task WarmAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + StartupTimeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_process!.HasExited)
            {
                await Task.WhenAny(_output, Task.Delay(2_000, ct)); // What it said last is the reason.
                var error = ServerError($"audio.cpp server exited with code {_process.ExitCode}");
                Stop();
                throw new InvalidOperationException(error);
            }
            if (await HealthyAsync(ct)) break;
            if (DateTime.UtcNow > deadline)
            {
                var error = ServerError($"audio.cpp model loading timed out after {StartupTimeout.TotalSeconds:0} seconds");
                Stop();
                throw new TimeoutException(error);
            }
            await Task.Delay(250, ct);
        }
        // A short request warms the GPU and reports the sample rate raw PCM does not carry.
        using (var response = await RequestAsync("Hello.", streaming: false, -1, ct))
        {
            var wav = await response.Content.ReadAsByteArrayAsync(ct);
            (_, SampleRate, _channels) = Wav.Decode(wav);
        }
        _ready = true;
        Log.Info($"audio.cpp server is ready on {Device} at {SampleRate} Hz");
    }

    /// <summary>The chosen card, or the best one when it is gone, such as an external card that was unplugged. Null when none is known.</summary>
    private static async Task<(int Index, string Name)?> FindCardAsync(AudioCppBuild build, string wanted, CancellationToken ct)
    {
        if (build.Backend == "cpu") return null;
        var cards = build.Backend == "cuda"
            ? (await NvidiaCard.ListAsync()).Where(build.Runs).Select(c => (c.Index, c.Name, c.Memory, Own: true)).ToList()
            // Vulkan numbers the cards in its own way, which only the program knows.
            : await CliProcess.RunAsync(CliProcess.Command(Path.Combine(SpeechModels.Directory(build.Download), AudioCppCatalog.ServerName), SpeechModels.Directory(build.Download),
                "--list-devices", "--json"), TimeSpan.FromSeconds(30), ct) is { Code: 0, Output: var output } ? ReadVulkanCards(output) : [];
        var named = AudioCppCatalog.Numbered(cards, c => c.Name).ToList();
        if (named.Count == 0) return null;
        var (name, card) = named.FirstOrDefault(c => c.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)) is { Name: not null } match ? match
            : named.OrderByDescending(c => c.Item.Own).ThenByDescending(c => c.Item.Memory).First();
        if (wanted.Length > 0 && !name.Equals(wanted, StringComparison.OrdinalIgnoreCase)) Log.Warning($"The graphics card {wanted} is not there; using {name}");
        return (card.Index, name);
    }

    /// <param name="output">What audiocpp_server --list-devices --json prints.</param>
    internal static List<(int Index, string Name, long Memory, bool Own)> ReadVulkanCards(string output)
    {
        try
        {
            return (JsonNode.Parse(output)?["devices"] as JsonArray ?? []).Where(d => (string?)d?["backend"] == "vulkan")
                .Select(d => ((int)d!["index"]!, (string?)d["description"] ?? "", (long?)d["memory"]?["total_bytes"] ?? 0, (string?)d["type"] == "gpu")).ToList();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            Log.Warning($"audio.cpp listed its devices in an unknown way: {error.Message}");
            return [];
        }
    }

    private async Task RememberOutputAsync(StreamReader output)
    {
        try { while (await output.ReadLineAsync() is { } line) RememberOutput(line); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { } // The server was stopped.
    }

    private void RememberOutput(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_serverOutput)
        {
            var isError = line.Contains("error", StringComparison.OrdinalIgnoreCase) || line.Contains("failed", StringComparison.OrdinalIgnoreCase);
            var (lines, kept) = isError ? (_serverErrors, 3) : (_serverOutput, 2);
            lines.Enqueue(line);
            while (lines.Count > kept) lines.Dequeue();
        }
    }

    private string ServerError(string message)
    {
        lock (_serverOutput)
        {
            var tail = _serverErrors.Count > 0 ? _serverErrors : _serverOutput;
            return tail.Count > 0 ? $"{message}: {string.Join(" | ", tail)}" : message;
        }
    }

    private async Task<bool> HealthyAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(1_000);
            var health = await _http.GetFromJsonAsync<JsonElement>($"http://127.0.0.1:{_port}/health", timeout.Token);
            return health.ValueKind == JsonValueKind.Object && health.TryGetProperty("status", out var s) && s.GetString() == "ok";
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException) { return false; }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private string ConfigPath => Path.Combine(Path.GetTempPath(), "skyreach-audiocpp", $"server-{_port}.json");

    private string WriteConfig(AudioCppVoice voice, bool measures, string backend, int device)
    {
        var entry = new JsonObject
        {
            ["id"] = ModelId,
            ["family"] = voice.Family,
            ["path"] = Path.Combine(SpeechModels.Directory(voice.Download), voice.Download.Files[0].Name),
            ["task"] = voice.RequiresSample ? "clon" : "tts",
            ["mode"] = voice.Streams ? "streaming" : "offline",
        };
        var models = new JsonArray(entry);
        if (measures)
            models.Add(new JsonObject
            {
                ["id"] = AlignerId,
                ["family"] = "qwen3_forced_aligner",
                ["path"] = Path.Combine(SpeechModels.Directory(AudioCppCatalog.Aligner), AudioCppCatalog.Aligner.Files[0].Name),
                ["task"] = "align",
                ["mode"] = "offline",
            });
        var config = new JsonObject
        {
            ["host"] = "127.0.0.1",
            ["port"] = _port,
            ["backend"] = backend,
            ["device"] = device,
            ["lazy_load"] = false,
            ["max_loaded_models"] = models.Count,
            ["ui"] = false,
            ["models"] = models,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return ConfigPath;
    }

    private static int HiggsMaxTokens(string text)
    {
        var cjk = text.Count(c => c is >= '一' and <= '鿿');
        var other = text.Count(c => !char.IsWhiteSpace(c) && c is not (>= '一' and <= '鿿'));
        return Math.Clamp(cjk * 14 + other * 4 + 100, 160, 1024);
    }

    private async Task<HttpResponseMessage> RequestAsync(string text, bool streaming, long seed, CancellationToken ct)
    {
        var payload = new JsonObject { ["model"] = ModelId, ["input"] = text };
        if (streaming) { payload["response_format"] = "pcm"; payload["stream_format"] = "audio"; }
        else payload["response_format"] = "wav";
        var voice = _voice!;
        if (voice.Family == "higgs_audio_tts")
        {
            payload["max_tokens"] = HiggsMaxTokens(text);
            // Avoid repeated CUDA graph re-warmups from the default "grow" policy.
            if (streaming) payload["options"] = new JsonObject { ["stream_chunk_policy"] = "fixed" };
        }
        if (voice.Family is "magpie_tts" or "chatterbox")
        {
            // It takes everything for English otherwise and leaves out most of a Chinese sentence. As Chinese, it reads mixed text too.
            payload["language"] = text.Any(c => c is >= '一' and <= '鿿') ? "zh" : "en";
            // Without a seed it always takes 0.
            if (voice.Family == "magpie_tts" && seed < 0) seed = Random.Shared.Next();
        }
        var settings = Settings;
        // The shared recording can change while the server is running.
        if (voice.SampleError(settings.ReferenceAudio, settings.ReferenceText) is { } error)
            throw new InvalidOperationException($"audio.cpp: {error}");
        var hasText = voice.UsesSampleText && settings.ReferenceAudio.Length > 0 && !string.IsNullOrWhiteSpace(settings.ReferenceText);
        // It cannot take back what was already heard.
        if (voice.Family == "voxcpm2") payload["options"] = new JsonObject { ["retry_badcase"] = false, ["ultimate_clone"] = hasText };
        if (voice.Speaker(settings.Speaker) is { } speaker) payload["voice"] = speaker.Id;
        else if (settings.ReferenceAudio.Length > 0)
        {
            payload["voice_ref"] = Path.GetFullPath(settings.ReferenceAudio);
            if (hasText) payload["reference_text"] = settings.ReferenceText;
        }
        // audio.cpp takes the seed as a string so it can hold any uint64.
        if (seed >= 0) payload["seed"] = seed.ToString();
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_port}/v1/audio/speech")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        var detail = await response.Content.ReadAsStringAsync(ct);
        response.Dispose();
        try { detail = JsonNode.Parse(detail)?["error"]?["message"]?.ToString() ?? detail; } catch (JsonException) { }
        if (detail.Contains("CUDA error")) throw new GpuFailureException($"audio.cpp request failed: {detail}");
        throw new InvalidOperationException($"audio.cpp request failed: {detail}");
    }

    private string? SpeakerLanguage => Settings.Voice?.Speaker(Settings.Speaker)?.Language switch
    {
        "Mandarin" or "Beijing accent" or "Sichuan accent" => "zh",
        "American English" => "en",
        _ => null
    };

    /// <summary>Synthesize one sentence; yields mono float chunks at <see cref="SampleRate"/>.</summary>
    public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken ct)
    {
        var cleaned = SpeechText.PrepareForTts(text, SpeakerLanguage);
        if (cleaned.Length == 0) yield break;
        for (var attempt = 0; ; attempt++)
        {
            var produced = false;
            await using var chunks = SynthesizeOnceAsync(cleaned, ct).GetAsyncEnumerator(ct);
            while (true)
            {
                float[] chunk;
                try
                {
                    if (!await chunks.MoveNextAsync()) yield break;
                    chunk = chunks.Current;
                }
                catch (Exception error) when (ShouldRetry(error, attempt, produced, ct))
                {
                    Log.Warning($"Restarting audio.cpp and retrying the sentence: {error.Message}");
                    Stop();
                    break;
                }
                produced = true;
                yield return chunk;
            }
        }
    }

    public Task<IReadOnlyList<SpokenWord>> AlignAsync(string text, float[] audio, CancellationToken ct) => _ready
        ? SpeechAlignment.AlignAsync((content, token) => _http.PostAsync($"http://127.0.0.1:{_port}/v1/audio/alignments", content, token), AlignerId, text, audio, SampleRate, ct, SpeakerLanguage)
        : throw new InvalidOperationException("the server has stopped");

    internal static bool ShouldRetry(Exception error, int attempt, bool produced, CancellationToken ct)
    {
        // Never replay audio already handed to the player.
        if (attempt != 0 || produced || ct.IsCancellationRequested) return false;
        // A GPU reset can kill the server after HTTP headers but before the first audio chunk.
        if (error is HttpRequestException { InnerException: IOException io }) error = io;
        return error is GpuFailureException
            or HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded }
            or IOException { InnerException: SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted } };
    }

    private async IAsyncEnumerable<float[]> SynthesizeOnceAsync(string text, [EnumeratorCancellation] CancellationToken ct)
    {
        await EnsureStartedAsync(ct);
        ct.ThrowIfCancellationRequested();
        HttpResponseMessage response;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(AudioTimeout);
            response = await RequestAsync(text, streaming: _voice!.Streams, Settings.Seed, timeout.Token);
        }
        catch (HttpRequestException error) when (!ct.IsCancellationRequested)
        {
            // A CUDA failure can abort the server mid-request instead of answering.
            if (_process is { HasExited: true }) throw new GpuFailureException(ServerError($"audio.cpp server stopped: {error.Message}"));
            throw;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            Stop();
            throw new TimeoutException($"audio.cpp did not return audio within {AudioTimeout.TotalSeconds:0} seconds. The speech server was stopped; try again.");
        }
        using (response)
        {
            if (!_voice.Streams)
            {
                yield return Wav.Decode(await response.Content.ReadAsByteArrayAsync(ct)).Samples;
                yield break;
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            await foreach (var samples in Wav.ReadPcmAsync(stream, _channels, [], long.MaxValue, ct)) yield return samples;
        }
    }

    public void Stop()
    {
        var process = _process;
        _process = null;
        _serverKey = "";
        _ready = Aligns = false;
        SampleRate = 0;
        Device = "";
        if (process is not null)
        {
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
        if (_port != 0)
        {
            try { File.Delete(ConfigPath); } catch (IOException) { }
        }
    }

    /// <summary>End the server once nobody starts it any more, so that its files can be deleted.</summary>
    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try { await Task.Run(Stop); }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        // Switching readers cancels warmup. Let it leave the startup section before stopping the process.
        _gate.Wait();
        try
        {
            Stop();
            _http.Dispose();
        }
        finally { _gate.Release(); }
    }
}

public static class Wav
{
    public static (float[] Samples, int SampleRate, int Channels) Decode(byte[] data)
    {
        using var reader = new BinaryReader(new MemoryStream(data));
        if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "RIFF") throw new InvalidDataException("Not a WAV file");
        reader.ReadUInt32();
        if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "WAVE") throw new InvalidDataException("Not a WAV file");
        int channels = 1, rate = 0, bits = 16;
        while (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
        {
            var id = Encoding.ASCII.GetString(reader.ReadBytes(4));
            var size = (int)reader.ReadUInt32();
            if (id == "fmt ")
            {
                reader.ReadUInt16();
                channels = reader.ReadUInt16();
                rate = (int)reader.ReadUInt32();
                reader.ReadUInt32();
                reader.ReadUInt16();
                bits = reader.ReadUInt16();
                reader.BaseStream.Seek(size - 16, SeekOrigin.Current);
            }
            else if (id == "data")
            {
                if (bits != 16) throw new InvalidDataException($"Unsupported {bits}-bit WAV audio");
                // Streamed WAVs can carry a placeholder size; read what is there.
                var available = (int)Math.Min(size <= 0 ? int.MaxValue : size, reader.BaseStream.Length - reader.BaseStream.Position);
                var raw = reader.ReadBytes(available);
                var frames = raw.Length / 2 / channels;
                var samples = new float[frames];
                for (var f = 0; f < frames; f++)
                {
                    float sum = 0;
                    for (var c = 0; c < channels; c++)
                        sum += BitConverter.ToInt16(raw, (f * channels + c) * 2) / 32768f;
                    samples[f] = sum / channels;
                }
                return (samples, rate, channels);
            }
            else reader.BaseStream.Seek(size + (size & 1), SeekOrigin.Current);
        }
        throw new InvalidDataException("The WAV file has no audio data");
    }

    /// <summary>A mono file with 16 bits.</summary>
    public static byte[] Encode(ReadOnlySpan<float> samples, int rate)
    {
        var file = new MemoryStream(44 + samples.Length * 2);
        using var writer = new BinaryWriter(file);
        writer.Write("RIFF"u8); writer.Write(36 + samples.Length * 2); writer.Write("WAVEfmt "u8); writer.Write(16);
        writer.Write((short)1); writer.Write((short)1); writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(samples.Length * 2);
        foreach (var sample in samples) writer.Write((short)Math.Clamp(sample * 32767, short.MinValue, short.MaxValue));
        return file.ToArray();
    }

    /// <summary>
    /// The audio of a response that is still arriving: WAV, or else raw PCM with 16 bits, which has no header. Then the rate and the channels are 0.
    /// </summary>
    public static async Task<(int SampleRate, int Channels, Func<int, IAsyncEnumerable<float[]>> Chunks)> OpenAsync(Stream stream, CancellationToken ct)
    {
        var head = new byte[12];
        var read = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        if (read < head.Length || !head.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !head.AsSpan(8).SequenceEqual("WAVE"u8))
        {
            foreach (var other in new[] { "ID3", "OggS", "fLaC" })
                if (head.AsSpan().StartsWith(Encoding.ASCII.GetBytes(other))) throw new InvalidDataException("Remote voice: the server sent a compressed file instead of PCM or WAV.");
            return (0, 0, channels => ReadPcmAsync(stream, channels, head[..read], long.MaxValue, ct));
        }
        int rate = 0, channels = 0;
        while (true)
        {
            await stream.ReadExactlyAsync(head.AsMemory(0, 8), ct);
            var size = BitConverter.ToUInt32(head, 4);
            if (head.AsSpan(0, 4).SequenceEqual("data"u8))
            {
                if (rate <= 0 || channels <= 0) throw new InvalidDataException("The WAV file does not tell its format");
                // The size is a placeholder when the server did not know it yet.
                return (rate, channels, _ => ReadPcmAsync(stream, channels, [], size is 0 or > int.MaxValue ? long.MaxValue : size, ct));
            }
            if (size > 1 << 20) throw new InvalidDataException("Not a WAV file");
            var part = new byte[size + (size & 1)];
            await stream.ReadExactlyAsync(part, ct);
            if (!head.AsSpan(0, 4).SequenceEqual("fmt "u8) || size < 16) continue;
            (channels, rate) = (BitConverter.ToInt16(part, 2), BitConverter.ToInt32(part, 4));
            if (BitConverter.ToInt16(part, 14) is not 16 and var bits) throw new InvalidDataException($"Unsupported {bits}-bit WAV audio");
        }
    }

    /// <summary>Mono samples as they arrive.</summary>
    /// <param name="first">Bytes that were read already.</param>
    /// <param name="length">How many bytes belong to the audio.</param>
    internal static async IAsyncEnumerable<float[]> ReadPcmAsync(Stream stream, int channels, byte[] first, long length, [EnumeratorCancellation] CancellationToken ct)
    {
        var frame = 2 * channels;
        var buffer = new byte[16384];
        first.CopyTo(buffer, 0);
        var (held, read) = (0, first.Length);
        if (read == 0) read = await NextAsync();
        for (; read > 0; read = await NextAsync())
        {
            // A chunk can end inside a sample.
            var bytes = held + read;
            var samples = new float[bytes / frame];
            for (var i = 0; i < samples.Length; i++)
            {
                float sum = 0;
                for (var c = 0; c < channels; c++) sum += BitConverter.ToInt16(buffer, i * frame + c * 2) / 32768f;
                samples[i] = sum / channels;
            }
            held = bytes % frame;
            buffer.AsSpan(bytes - held, held).CopyTo(buffer);
            if (samples.Length > 0) yield return samples;
        }

        async ValueTask<int> NextAsync()
        {
            var count = await stream.ReadAsync(buffer.AsMemory(held, (int)Math.Min(buffer.Length - held, length)), ct);
            length -= count;
            return count;
        }
    }
}

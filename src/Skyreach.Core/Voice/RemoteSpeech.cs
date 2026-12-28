using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Skyreach.Core.Configuration;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Voice;

/// <param name="Address">The base address, such as https://api.openai.com/v1. The full one of the speech endpoint does too.</param>
/// <param name="ProtectedKey">What <see cref="RemoteSpeech.ProtectKey"/> returned, or "" without a key.</param>
/// <param name="Voice">"" leaves it to the server.</param>
/// <param name="AlignmentModel">A model of the server that measures when each word is said, or "".</param>
public sealed record RemoteSpeechSettings(string Address, string ProtectedKey, string Model, string Voice, string AlignmentModel = "")
{
    public static RemoteSpeechSettings Of(AppSettings s) => new(s.RemoteTtsUrl, s.RemoteTtsKey, s.RemoteTtsModel, s.RemoteTtsVoice, s.RemoteTtsAlignModel);
}

/// <summary>
/// Reads with a server that has the speech API of OpenAI (POST /v1/audio/speech). It asks for raw PCM and plays it as it arrives. The API
/// tells no times of words, so these are estimated, unless the server also has the alignment endpoint of audio.cpp.
/// </summary>
public sealed class RemoteSpeech : ISpeechSynthesizer, IDisposable
{
    private static readonly TimeSpan AudioTimeout = TimeSpan.FromSeconds(60);
    /// <summary>What OpenAI documents for PCM.</summary>
    private const int UsualRate = 24000;

    // A redirect could take the key and the text to somebody else.
    private readonly HttpClient _http = Client(proxy: true), _local = Client(proxy: false);
    private static HttpClient Client(bool proxy) => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = proxy, ConnectTimeout = TimeSpan.FromSeconds(15) }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>What the server turned out to do, as long as the settings stay the same.</summary>
    private sealed class Server(RemoteSpeechSettings settings)
    {
        public RemoteSpeechSettings Settings { get; } = settings;
        public int Format;
        /// <summary>The rate and channels of its raw PCM, which has no header.</summary>
        public (int Rate, int Channels)? Pcm;
    }
    private Server _server = new(new("", "", "", ""));

    /// <summary>From the best to the most widely understood. Only the first plays while a sentence is still being synthesized, at every server.</summary>
    private static readonly (string Response, string? Stream)[] Formats = [("pcm", "audio"), ("pcm", null), ("wav", null)];

    public RemoteSpeechSettings Settings => _server.Settings;
    public void Configure(RemoteSpeechSettings settings) { if (settings != _server.Settings) _server = new(settings); }

    public int SampleRate { get; private set; }
    public string Device => Endpoint(Settings.Address)?.Host ?? "";
    public bool Aligns => Settings.AlignmentModel.Length > 0;

    public (bool Ok, string Message) Status()
    {
        var s = Settings;
        if (s.Address.Length == 0) return (false, "Enter the address of the voice server.");
        if (Endpoint(s.Address) is not { } address) return (false, "This is not a web address that starts with https:// or http://.");
        if (s.Model.Length == 0) return (false, "Enter the model that the voice server should use.");
        if (s.ProtectedKey.Length > 0)
        {
            if (!MayCarryKey(address)) return (false, "The API key is only sent over https or to this PC. Use an https address, or remove the key.");
            if (UserSecret.Unprotect(s.ProtectedKey, Purpose(address)) == null) return (false, "The API key was saved for another address. Enter it again.");
        }
        return (true, address.Host);
    }

    /// <summary>The key for the settings file: only this Windows user can read it, and only for this server. Null when it cannot be protected.</summary>
    public static string? ProtectKey(string key, string address) => key.Trim() is not { Length: > 0 } trimmed ? ""
        : Endpoint(address) is { } server ? UserSecret.Protect(trimmed, Purpose(server)) : null;

    /// <summary>What is wrong with an address, or null. It never repeats the address, which can hold a password.</summary>
    public static string? AddressProblem(string address) => Endpoint(address) != null ? null
        : "It has to be a web address that starts with https:// or http://, without a user name, password, query or fragment, such as http://192.168.1.20:8080.";

    /// <summary>Whether a saved key was entered for the server at this address. Another server never gets it.</summary>
    public static bool KeyIsFor(string protectedKey, string address) => Endpoint(address) is { } server && UserSecret.Unprotect(protectedKey, Purpose(server)) != null;

    private static string Purpose(Uri address) => "Skyreach voice server " + address.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
    private static bool MayCarryKey(Uri address) => address.Scheme == Uri.UriSchemeHttps || address.IsLoopback;

    /// <summary>The base address for every kind of address that people copy, or null.</summary>
    internal static Uri? Endpoint(string address)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0) return null;
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/audio/speech", StringComparison.OrdinalIgnoreCase)) path = path[..^"/audio/speech".Length];
        else if (path.Length == 0) path = "/v1";
        return new Uri(uri.GetLeftPart(UriPartial.Authority) + path + "/");
    }

    /// <summary>Nothing is sent before there is something to read: a server can charge for each request.</summary>
    public Task EnsureStartedAsync(CancellationToken ct) => Status() is { Ok: false, Message: var problem } ? throw new InvalidOperationException(problem) : Task.CompletedTask;

    public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken ct)
    {
        var cleaned = SpeechText.PrepareForTts(text);
        if (cleaned.Length == 0) yield break;
        await EnsureStartedAsync(ct);
        var server = _server;
        using var response = await AskAsync(server, cleaned, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        // The timeout is for each part, however long the whole takes.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sound = Wait(Wav.OpenAsync(stream, limit.Token));
        var (rate, channels, chunks) = await sound;
        if (rate == 0) (rate, channels) = FromHeader(response.Content.Headers.ContentType) ?? (server.Pcm ??= await FindPcmFormatAsync(server, ct));
        SampleRate = rate;
        await using var parts = chunks(channels).GetAsyncEnumerator(limit.Token);
        while (await Wait(parts.MoveNextAsync().AsTask())) yield return parts.Current;

        async Task<T> Wait<T>(Task<T> part)
        {
            limit.CancelAfter(AudioTimeout);
            try { return await part; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw TimedOut(); }
            finally { limit.CancelAfter(Timeout.InfiniteTimeSpan); }
        }
    }

    private static TimeoutException TimedOut() => new($"Remote voice: no audio arrived within {AudioTimeout.TotalSeconds:0} seconds.");

    /// <summary>Some servers name the format, such as audio/pcm;rate=24000;channels=1.</summary>
    private static (int, int)? FromHeader(MediaTypeHeaderValue? type)
    {
        int? Number(string name) => int.TryParse(type?.Parameters.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value?.Trim('"'), out var value) ? value : null;
        return (Number("rate") ?? Number("sample_rate")) is >= 8000 and <= 192_000 and var rate ? (rate, Number("channels") is >= 1 and <= 8 and var channels ? channels : 1) : null;
    }

    /// <summary>
    /// Raw PCM does not tell its rate, and a wrong one makes the voice deep or shrill. A WAV file of the same voice does tell it, so ask for a
    /// very short one, once. OpenAI's own rate is documented.
    /// </summary>
    private async Task<(int, int)> FindPcmFormatAsync(Server server, CancellationToken ct)
    {
        if (Endpoint(server.Settings.Address)!.Host.EndsWith("api.openai.com", StringComparison.OrdinalIgnoreCase)) return (UsualRate, 1);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(AudioTimeout);
            using var response = await SendAsync(server, Speech(server.Settings, "Hello.", "wav", null), limit.Token);
            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
                var (rate, channels, _) = await Wav.OpenAsync(stream, limit.Token);
                if (rate > 0) return (rate, channels);
            }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            Log.Warning($"The voice server did not tell its sample rate ({error.GetType().Name}).");
        }
        Log.Info($"The sample rate of the voice server is unknown; using {UsualRate} Hz");
        return (UsualRate, 1);
    }

    private static JsonObject Speech(RemoteSpeechSettings settings, string text, string format, string? stream)
    {
        var payload = new JsonObject { ["model"] = settings.Model, ["input"] = text, ["response_format"] = format };
        if (settings.Voice.Length > 0) payload["voice"] = settings.Voice;
        if (stream != null) payload["stream_format"] = stream;
        return payload;
    }

    /// <summary>Ask for audio, in a simpler format when the server refuses the request.</summary>
    private async Task<HttpResponseMessage> AskAsync(Server server, string text, CancellationToken ct)
    {
        string? first = null;
        for (var format = server.Format; ; format++)
        {
            HttpResponseMessage response;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                limit.CancelAfter(AudioTimeout);
                try { response = await SendAsync(server, Speech(server.Settings, text, Formats[format].Response, Formats[format].Stream), limit.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw TimedOut(); }
                catch (HttpRequestException error) { throw new HttpRequestException($"Remote voice: could not connect to {Device}: {error.Message}", error); }
            }
            if (response.IsSuccessStatusCode && IsAudio(response.Content.Headers.ContentType?.MediaType))
            {
                if (server.Format != format) Log.Info($"The voice server takes the format {Formats[format].Response}{(Formats[format].Stream == null ? "" : " as a stream")}");
                server.Format = format;
                return response;
            }
            using (response)
            {
                first ??= await DescribeAsync(server, response, ct);
                var refused = response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnsupportedMediaType or HttpStatusCode.UnprocessableEntity or HttpStatusCode.NotImplemented;
                // The first answer is about what was really wanted.
                if (!refused || format == Formats.Length - 1) throw new InvalidOperationException(first);
            }
        }
    }

    private static bool IsAudio(string? type) => type is null || !(type.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || type.Contains("json", StringComparison.OrdinalIgnoreCase));

    private async Task<string> DescribeAsync(Server server, HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return $"Remote voice: the key was refused (HTTP {status}).";
        if (status is >= 300 and < 400) return $"Remote voice: the server redirects to another address, which Skyreach does not follow (HTTP {status}).";
        if (response.IsSuccessStatusCode) return $"Remote voice: the server answered with {response.Content.Headers.ContentType?.MediaType} instead of audio.";
        var detail = "";
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            var buffer = new byte[16384];
            detail = Encoding.UTF8.GetString(buffer, 0, await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, limit.Token));
            var answer = JsonNode.Parse(detail);
            detail = (answer?["error"] is JsonObject error ? error["message"] : answer?["error"] ?? answer?["detail"] ?? answer?["message"])?.ToString() ?? detail;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or IOException or HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested) { }
        if (Key(server.Settings) is { Length: > 0 } key) detail = detail.Replace(key, "…");
        detail = string.Join(' ', detail.Split(default(char[]), StringSplitOptions.RemoveEmptyEntries));
        return $"Remote voice: HTTP {status}{(detail.Length > 0 ? $": {(detail.Length > 300 ? detail[..300] + "…" : detail)}" : ".")}";
    }

    private static string? Key(RemoteSpeechSettings settings) => settings.ProtectedKey.Length > 0 && Endpoint(settings.Address) is { } address && MayCarryKey(address)
        ? UserSecret.Unprotect(settings.ProtectedKey, Purpose(address)) : null;

    private Task<HttpResponseMessage> SendAsync(Server server, JsonObject payload, CancellationToken ct) =>
        SendAsync(server.Settings, "audio/speech", new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"), ct);

    private async Task<HttpResponseMessage> SendAsync(RemoteSpeechSettings settings, string path, HttpContent content, CancellationToken ct)
    {
        var address = Endpoint(settings.Address)!;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, path)) { Content = content };
        if (Key(settings) is { } key)
        {
            // A pasted key can contain what a header cannot. The message of that error would repeat it.
            if (key.Any(c => c is < '!' or > '~')) throw new InvalidOperationException("Remote voice: the key was refused, because it contains other characters than letters, digits and symbols.");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        return await (address.IsLoopback ? _local : _http).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    public Task<IReadOnlyList<SpokenWord>> AlignAsync(string text, float[] audio, CancellationToken ct)
    {
        var settings = Settings;
        return SpeechAlignment.AlignAsync((content, token) => SendAsync(settings, "audio/alignments", content, token), settings.AlignmentModel, text, audio, SampleRate, ct);
    }

    public void Dispose()
    {
        _http.Dispose();
        _local.Dispose();
    }
}

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Skyreach.Core.Configuration;
using Skyreach.Core.Localization;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

public sealed class RemoteSpeechTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>A voice server on this PC. <paramref name="answer"/> gets the path, the headers and the body, and writes the response.</summary>
    private sealed class Server : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public readonly List<(string Path, string Headers, string Body)> Requests = [];
        public string Address => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public Server(Func<string, string, NetworkStream, Task> answer)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            var stream = client.GetStream();
                            var head = new List<byte>();
                            while (head.Count < 4 || Encoding.ASCII.GetString(head.ToArray(), head.Count - 4, 4) != "\r\n\r\n") head.Add((byte)stream.ReadByte());
                            var headers = Encoding.ASCII.GetString(head.ToArray());
                            var length = headers.Split("\r\n").Where(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Select(l => int.Parse(l[15..])).FirstOrDefault();
                            var body = new byte[length];
                            await stream.ReadExactlyAsync(body);
                            var (path, text) = (headers.Split(' ')[1], Encoding.UTF8.GetString(body));
                            lock (Requests) Requests.Add((path, headers, text));
                            await answer(path, text, stream);
                        }
                    });
                }
            });
        }

        public void Dispose() => _listener.Dispose();
    }

    private static async Task SendAsync(Stream stream, string status, string type, byte[] body, string more = "")
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Type: {type}\r\n{more}Content-Length: {body.Length}\r\n\r\n"));
        await stream.WriteAsync(body);
    }
    private static byte[] Pcm(params short[] samples) => samples.SelectMany(BitConverter.GetBytes).ToArray();

    private static RemoteSpeech Voice(string address, string key = "", string align = "")
    {
        var voice = new RemoteSpeech();
        voice.Configure(new(address, key, "tts-model", "alloy", align));
        return voice;
    }

    private static async Task<List<float>> ReadAsync(RemoteSpeech voice, string text = "你好。")
    {
        var samples = new List<float>();
        await foreach (var chunk in voice.SynthesizeAsync(text, default)) samples.AddRange(chunk);
        return samples;
    }

    [Theory]
    [InlineData("我会按你的要求直接处理 OK-WW 的 #1996 和 #2008，OK-Script 3.0.39 已完成 12.5%。",
        "我会按你的要求直接处理 OK WW的一九九六号和二零零八号，OK Script三点零点三九已完成百分之十二点五。")]
    [InlineData("Fix OK-WW #1996 and #2008 in OK-Script v3.0.39 at 12.5%.",
        "Fix OK WW number 1996 and number 2008 in OK Script three point zero point thirty-nine at twelve point five percent.")]
    public async Task SendsOnlySpokenFormsToTheVoiceServer(string input, string spoken)
    {
        using var server = new Server((_, _, stream) => SendAsync(stream, "200 OK", "audio/pcm;rate=16000", Pcm(new short[10])));
        using var voice = Voice(server.Address);
        var sentence = Assert.Single(SpeechText.CompletedSentences(input, final: true).Sentences);
        await ReadAsync(voice, sentence);
        using var request = JsonDocument.Parse(Assert.Single(server.Requests).Body);
        Assert.Equal(spoken, request.RootElement.GetProperty("input").GetString());
    }

    [Fact]
    public async Task PlaysAudioWhileTheResponseIsStillArriving()
    {
        var heard = new TaskCompletionSource();
        using var server = new Server(async (_, _, stream) =>
        {
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: audio/pcm;rate=16000;channels=1\r\nTransfer-Encoding: chunked\r\n\r\n"u8.ToArray());
            // The first part ends inside a sample.
            await stream.WriteAsync((byte[])[.. "f\r\n"u8, .. Pcm(8192, 8192, 8192, 8192, 8192, 8192, 8192), 0, .. "\r\n"u8]);
            await heard.Task.WaitAsync(Timeout);
            await stream.WriteAsync((byte[])[.. "1\r\n"u8, 0x40, .. "\r\n0\r\n\r\n"u8]);
        });
        using var voice = Voice(server.Address);
        await using var chunks = voice.SynthesizeAsync("你好。", default).GetAsyncEnumerator();
        // The server ends the response only after this.
        Assert.True(await chunks.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.Equal((16000, 6, 0.25f), (voice.SampleRate, chunks.Current.Length, chunks.Current[0])); // As much as a header would be.
        Assert.True(await chunks.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.Equal([0.25f], chunks.Current);
        heard.SetResult();
        Assert.True(await chunks.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.Equal([0.5f], chunks.Current);
        Assert.False(await chunks.MoveNextAsync());

        var (path, _, body) = Assert.Single(server.Requests);
        using var asked = JsonDocument.Parse(body);
        Assert.Equal("/v1/audio/speech", path);
        Assert.Equal(["tts-model", "你好。", "pcm", "alloy", "audio"], new[] { "model", "input", "response_format", "voice", "stream_format" }.Select(n => asked.RootElement.GetProperty(n).GetString()));
    }

    [Fact]
    public async Task FallsBackToWhatTheServerUnderstands()
    {
        using var server = new Server((_, body, stream) => body.Contains("\"wav\"") ? SendAsync(stream, "200 OK", "audio/wav", Wav.Encode([0.5f, 0.5f, 0.5f], 22050))
            : SendAsync(stream, "400 Bad Request", "application/json", """{"error":{"message":"only wav"}}"""u8.ToArray()));
        using var voice = Voice(server.Address + "/v1/audio/speech");
        Assert.Equal(3, (await ReadAsync(voice)).Count);
        Assert.Equal(22050, voice.SampleRate);
        await ReadAsync(voice);
        // It remembers the format.
        Assert.Equal(4, server.Requests.Count);
        Assert.All(server.Requests, r => Assert.Equal("/v1/audio/speech", r.Path));
    }

    [Fact]
    public async Task AsksForTheRateOfRawAudioOnce()
    {
        using var server = new Server((_, body, stream) => body.Contains("\"wav\"") ? SendAsync(stream, "200 OK", "audio/wav", Wav.Encode(new float[100], 48000))
            : SendAsync(stream, "200 OK", "application/octet-stream", Pcm(new short[10])));
        using var voice = Voice(server.Address);
        Assert.Equal(10, (await ReadAsync(voice)).Count);
        await ReadAsync(voice);
        Assert.Equal(48000, voice.SampleRate);
        Assert.Equal(3, server.Requests.Count);
        // Preparing sends nothing, because a server can charge for it.
        await voice.EnsureStartedAsync(default);
        Assert.Equal(3, server.Requests.Count);
    }

    [Fact]
    public async Task ExplainsWhatTheServerRefused()
    {
        var answer = ("400 Bad Request", "application/json", """{"error":{"message":"unknown voice"}}""");
        using var server = new Server((_, _, stream) => SendAsync(stream, answer.Item1, answer.Item2, Encoding.UTF8.GetBytes(answer.Item3), "Location: http://example.invalid/\r\n"));
        async Task<string> Fails()
        {
            using var voice = Voice(server.Address);
            return (await Assert.ThrowsAnyAsync<InvalidOperationException>(() => ReadAsync(voice))).Message;
        }
        Assert.Equal("Remote voice: HTTP 400: unknown voice", await Fails());
        Assert.Equal(3, server.Requests.Count);
        Assert.EndsWith("It said: HTTP 400: unknown voice", UserErrors.Explain("Local voice failed: " + await Fails()));
        answer = ("200 OK", "text/html", "<html>");
        Assert.Contains("text/html instead of audio", await Fails());
        answer = ("401 Unauthorized", "application/json", "{}");
        Assert.Contains("refused the API key", UserErrors.Explain("Local voice failed: " + await Fails()));
        // It would take the key and the text along.
        answer = ("307 Temporary Redirect", "text/plain", "");
        server.Requests.Clear();
        Assert.Contains("redirects", await Fails());
        Assert.Single(server.Requests);
    }

    [SkippableFact]
    public async Task TheKeyIsEncryptedAndOnlySentToItsServer()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        const string key = "sk-test-1234567890";
        using var server = new Server((_, _, stream) => SendAsync(stream, "500 Internal Server Error", "text/plain", Encoding.UTF8.GetBytes($"bad key {key}")));
        var stored = RemoteSpeech.ProtectKey($" {key}\n", server.Address)!;
        Assert.DoesNotContain(key, stored);
        Assert.DoesNotContain(Convert.ToHexStringLower(Encoding.UTF8.GetBytes(key)), stored);
        Assert.Equal("", RemoteSpeech.ProtectKey(" ", server.Address));
        Assert.Null(RemoteSpeech.ProtectKey(key, "nonsense"));

        using var voice = Voice(server.Address, stored);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(voice));
        Assert.Contains($"Authorization: Bearer {key}\r\n", server.Requests[0].Headers);
        Assert.DoesNotContain(key, error.Message);

        // The same key for another server, and over a connection that others can read.
        voice.Configure(voice.Settings with { Address = "https://voice.example.com/v1" });
        Assert.Contains("another address", voice.Status().Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(voice));
        voice.Configure(voice.Settings with { Address = "http://voice.example.com/v1", ProtectedKey = RemoteSpeech.ProtectKey(key, "http://voice.example.com/v1")! });
        Assert.Contains("only sent over https", voice.Status().Message);
        voice.Configure(voice.Settings with { ProtectedKey = "" });
        Assert.True(voice.Status().Ok);
        Assert.Null(UserSecret.Unprotect("not hex", "x"));
    }

    [Theory]
    [InlineData("https://api.openai.com", "https://api.openai.com/v1/")]
    [InlineData("https://api.openai.com/v1/", "https://api.openai.com/v1/")]
    [InlineData(" http://localhost:8080/v1/audio/speech ", "http://localhost:8080/v1/")]
    [InlineData("https://example.com/proxy/openai", "https://example.com/proxy/openai/")]
    [InlineData("api.openai.com", null)]
    [InlineData("file:///c:/x", null)]
    [InlineData("https://user:secret@example.com/v1", null)]
    [InlineData("https://example.com/v1?key=secret", null)]
    public void TakesEveryUsualFormOfTheAddress(string address, string? expected) => Assert.Equal(expected, RemoteSpeech.Endpoint(address)?.ToString());

    [Fact]
    public async Task AlignsWithTheServersOwnModel()
    {
        using var server = new Server((_, _, stream) => SendAsync(stream, "200 OK", "application/json",
            """{"words":[{"word":"你","start":0.1,"end":0.3},{"word":"好","start_sample":7200,"end_sample":9600,"confidence":0}]}"""u8.ToArray()));
        using var voice = Voice(server.Address, align: "aligner");
        Assert.True(voice.Aligns);
        // The rate comes from the speech before.
        await Assert.ThrowsAnyAsync<Exception>(() => ReadAsync(voice));
        typeof(RemoteSpeech).GetProperty(nameof(RemoteSpeech.SampleRate))!.SetValue(voice, 24000);
        var words = await voice.AlignAsync("你好。", new float[24000], default);
        Assert.Equal([new("你", 0.1, 0.3), new SpokenWord("好", 0.3, 0.4)], words);
        var (path, _, body) = server.Requests[^1];
        Assert.Equal("/v1/audio/alignments", path);
        foreach (var part in new[] { "aligner", "Chinese", "你好。", "RIFF" }) Assert.Contains(part, body);
    }
}

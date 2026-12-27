using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Phone;

/// <summary>Keeps this PC reachable at the signaling service. Only signed signals pass here, never the conversation or sound.</summary>
internal sealed class PhoneSignalClient : IPhoneWay, IDisposable
{
    private const int LongestMessage = 64 * 1024;
    private static readonly int[] Waits = [1, 2, 4, 8, 16, 30];
    private readonly Uri _service;
    private readonly PhoneKeys _keys;
    private readonly CancellationTokenSource _stop = new();
    private volatile Channel<string>? _out;

    /// <summary>Comes from a worker thread, in order.</summary>
    public event Action<PhoneSignal>? Received;
    /// <summary>Whether the service is reached, and otherwise why not.</summary>
    public event Action<bool, string>? StateChanged;
    /// <summary>From the service, for finding a direct way through a router. Never a relay.</summary>
    public IReadOnlyList<string> StunServers { get; private set; } = [];

    public PhoneSignalClient(Uri service, PhoneKeys keys) => (_service, _keys) = (service, keys);

    public bool IsNear => false;

    public void Start() => _ = Task.Run(RunAsync);

    /// <summary>False when the service is not reached. A signal is worthless later, so nothing waits.</summary>
    public bool Send(PhoneSignal signal) => _out?.Writer.TryWrite(signal.Encode()) == true;

    private async Task RunAsync()
    {
        for (var attempt = 0; !_stop.IsCancellationRequested; attempt++)
        {
            var problem = "";
            try
            {
                if (await ServeAsync()) attempt = 0;
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception error) when (error is WebSocketException or IOException or OperationCanceledException or JsonException or InvalidDataException or HttpRequestException)
            {
                problem = error is InvalidDataException ? error.Message : "";
            }
            if (_stop.IsCancellationRequested) return;
            StateChanged?.Invoke(false, problem);
            try { await Task.Delay(TimeSpan.FromSeconds(Waits[Math.Min(attempt, Waits.Length - 1)] * (0.8 + 0.4 * Random.Shared.NextDouble())), _stop.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <returns>Whether the login worked, once the connection has ended.</returns>
    private async Task<bool> ServeAsync()
    {
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            await socket.ConnectAsync(_service, limit.Token);
            if (await ReceiveAsync(socket, limit.Token) is not { } challenge || challenge.Text("type") != "service.challenge" || challenge.Text("nonce") is not { Length: >= 22 and <= 128 } nonce)
                throw new InvalidDataException("This address is no Skyreach signaling service.");
            await SendAsync(socket, new JsonObject
            {
                ["v"] = 1, ["type"] = "service.auth", ["id"] = _keys.Id, ["key"] = _keys.PublicKey, ["sig"] = _keys.Sign(PhoneSignal.LoginBytes(_service.Authority, nonce, _keys.Id))
            }.ToJsonString(), limit.Token);
            if (await ReceiveAsync(socket, limit.Token) is not { } ready || ready.Text("type") != "service.ready")
                throw new InvalidDataException("The signaling service did not accept this PC.");
            StunServers = OnlyStun(ready["stun"] as JsonArray);
        }
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var waiting = Channel.CreateBounded<string>(256);
        var sending = Task.Run(async () =>
        {
            try { await foreach (var text in waiting.Reader.ReadAllAsync(ended.Token)) await SendAsync(socket, text, ended.Token); }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException) { }
        });
        _out = waiting;
        Log.Info("Phone access: the signaling service is reached");
        StateChanged?.Invoke(true, "");
        try
        {
            while (await ReceiveAsync(socket, _stop.Token) is { } message)
                if (PhoneSignal.Decode(message) is { } signal)
                    try { Received?.Invoke(signal); }
                    // One message of a stranger must not end the service for all.
                    catch (Exception error) { Log.Error("Phone access: a signal could not be handled", error); }
            if (socket.CloseStatusDescription is { Length: > 0 } reason) Log.Warning($"Phone access: the signaling service closed the connection ({reason})");
        }
        catch (Exception error) when (error is WebSocketException or IOException) { }
        finally
        {
            _out = null;
            ended.Cancel();
            await sending;
        }
        return true;
    }

    internal static IReadOnlyList<string> OnlyStun(JsonArray? servers) => (servers ?? []).Select(s => s is JsonValue value && value.TryGetValue<string>(out var text) ? text : "")
        .Where(s => s.StartsWith("stun:", StringComparison.Ordinal) && s.Length < 256).Take(4).ToList();

    private static Task SendAsync(ClientWebSocket socket, string text, CancellationToken token) => socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, token);

    private static async Task<JsonObject?> ReceiveAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), token);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, part.Count);
            if (message.Length > LongestMessage) throw new InvalidDataException("The signaling service sent too much.");
            if (part.EndOfMessage) return JsonNode.Parse(message.ToArray()) as JsonObject ?? throw new JsonException();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _out = null;
    }
}

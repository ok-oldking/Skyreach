using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Skyreach.Core.Phone;

/// <summary>
/// One signed message on its way through the signaling service, which nobody has to trust. The payload stays the text that was signed.
/// </summary>
internal sealed record PhoneSignal(string Type, string ConnectionId, string From, string To, string At, string Payload, string Signature)
{
    public const string PairRequest = "pair.request", PairAccept = "pair.accept", Offer = "offer", Answer = "answer", Candidate = "candidate", Reject = "reject";
    /// <summary>Pairing with a PC that was picked from a list, without a code to read. Only on a way that <see cref="IPhoneWay.IsNear"/>.</summary>
    public const string PairHello = "pair.hello", PairNonce = "pair.nonce", PairReveal = "pair.reveal";

    public byte[] SignedBytes => Encoding.UTF8.GetBytes(string.Join('\n', "skyreach-signal-v1", Type, ConnectionId, From, To, At, Payload));

    public static PhoneSignal Create(PhoneKeys from, string to, string connectionId, string type, JsonObject payload, DateTime now)
    {
        var signal = new PhoneSignal(type, connectionId, from.Id, to, now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture), payload.ToJsonString(PhoneJson.Options), "");
        return signal with { Signature = from.Sign(signal.SignedBytes) };
    }

    public bool IsSignedBy(string publicKey) => PhoneKeys.Verify(publicKey, Signature, SignedBytes);

    public static readonly TimeSpan LongestSkew = TimeSpan.FromMinutes(2);

    public bool IsFresh(DateTime now) =>
        DateTime.TryParse(At, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) && (now - at).Duration() <= LongestSkew;

    /// <summary>What was signed. Only after the signature was checked.</summary>
    public JsonObject? Open()
    {
        try { return JsonNode.Parse(Payload) as JsonObject; }
        catch (JsonException) { return null; }
    }

    public string Encode() => new JsonObject
    {
        ["v"] = 1, ["type"] = Type, ["connectionId"] = ConnectionId, ["from"] = From, ["to"] = To, ["at"] = At, ["payload"] = Payload, ["sig"] = Signature
    }.ToJsonString(PhoneJson.Options);

    public static PhoneSignal? Decode(JsonObject json)
    {
        if (json.Number("v") != 1) return null;
        return (json.Text("type"), json.Text("connectionId"), json.Text("from"), json.Text("to"), json.Text("at"), json.Text("payload"), json.Text("sig")) is
            ({ } type, { Length: > 0 and <= 64 } connection, { } from, { } to, { } at, { } payload, { } sig) ? new(type, connection, from, to, at, payload, sig) : null;
    }

    /// <summary>What an endpoint signs to log in at a service. The address keeps another service from passing its challenge on.</summary>
    public static byte[] LoginBytes(string place, string nonce, string id) =>
        Encoding.UTF8.GetBytes(string.Join('\n', "skyreach-signal-auth-v1", place.ToLowerInvariant(), nonce, id));

    /// <summary>The service sees every message, so it must be encrypted on the way to it. Only a service on this PC needs no TLS.</summary>
    public static Uri? ServiceAddress(string text) =>
        Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.UserInfo.Length == 0 && (uri.Scheme == "wss" || uri.Scheme == "ws" && uri.IsLoopback) ? uri : null;
}

/// <summary>What the QR code tells a phone. It comes from this screen and not through the service, so the phone can trust the key in it.</summary>
/// <param name="Service">The signaling service, or null when this PC uses none.</param>
/// <param name="Lan">Where this PC is reached in its own network, as "address:port".</param>
/// <param name="Bluetooth">This PC can also be reached with Bluetooth.</param>
internal sealed record PhonePairing(string HostId, string HostName, string HostKey, string Secret, Uri? Service, DateTime Expires, IReadOnlyList<string> Lan, bool Bluetooth)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public static PhonePairing Create(PhoneKeys host, string name, Uri? service, DateTime now, IReadOnlyList<string>? lan = null, bool bluetooth = false) =>
        new(host.Id, name, host.PublicKey, Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)), service, now + Lifetime, lan ?? [], bluetooth);

    public string ToUri() => "skyreach://pair?" + string.Join('&', new[]
    {
        ("v", "1"), ("host", HostId), ("name", HostName), ("key", HostKey), ("secret", Secret), ("signal", Service?.ToString() ?? ""), ("lan", string.Join(',', Lan)), ("ble", Bluetooth ? "1" : ""),
        ("exp", Expires.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))
    }.Where(p => p.Item2.Length > 0).Select(p => $"{p.Item1}={Uri.EscapeDataString(p.Item2)}"));

    /// <summary>Proves that a phone read the code, for exactly this PC and the key of that phone.</summary>
    public string Proof(string deviceId, string deviceKey) =>
        Base64Url.EncodeToString(HMACSHA256.HashData(Base64Url.DecodeFromChars(Secret), Encoding.UTF8.GetBytes(string.Join('\n', "skyreach-pair-v1", HostId, deviceId, deviceKey))));

    public bool Accepts(string deviceId, string deviceKey, string proof) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Proof(deviceId, deviceKey)), Encoding.UTF8.GetBytes(proof));
}

internal static class PhoneJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        // It is never put into a web page, and Chinese text stays short.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string? Text(this JsonObject json, string name) => json[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    public static long? Number(this JsonObject json, string name) => json[name] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;
    public static bool? Flag(this JsonObject json, string name) => json[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
}

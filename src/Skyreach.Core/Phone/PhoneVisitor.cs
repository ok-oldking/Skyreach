using System.Buffers.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Phone;

/// <summary>A way on which signed signals reach a phone. What is said on it is checked the same everywhere.</summary>
internal interface IPhoneWay
{
    /// <summary>The phone is in the same network or a few metres away, and no service is in between.</summary>
    bool IsNear { get; }
    /// <summary>False when nobody is there. A signal is worthless later, so nothing waits.</summary>
    bool Send(PhoneSignal signal);
}

/// <summary>Where phones reach this PC without the signaling service: its network, or Bluetooth.</summary>
internal interface IPhoneEntrance : IDisposable
{
    /// <summary>"lan", "ipv6" or "ble".</summary>
    string Kind { get; }
    bool IsOpen { get; }
    /// <summary>Comes from any thread.</summary>
    event Action? Changed;
    /// <param name="welcome">Makes a visitor for each phone that comes: from the place it signs in at, how to send to it, and how to hang up.</param>
    void Start(Func<string, Action<string>, Action, PhoneVisitor> welcome);
}

/// <summary>
/// One phone at an entrance of this PC. It signs in just as at the signaling service, so that the phone needs only one way to talk. That proves its key,
/// not that it may do anything: <see cref="PhoneGate"/> decides that.
/// </summary>
internal sealed class PhoneVisitor(string place, PhoneKeys host, Func<IReadOnlyList<string>> stunServers, Action<PhoneVisitor, PhoneSignal> received, Action<string> send, Action hangUp, PhoneDevices? pairedOnly = null) : IPhoneWay
{
    public const int LongestMessage = 32 * 1024;
    private const double Burst = 60, PerSecond = 10;
    private readonly string _nonce = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    private double _allowance = Burst;
    private long _last = Stopwatch.GetTimestamp();
    private volatile bool _gone;

    public bool IsNear => pairedOnly == null;
    /// <summary>Proven by its signature, or null before.</summary>
    public string? Id { get; private set; }
    public event Action? Left;

    public void Greet(string? proof = null)
    {
        var challenge = new JsonObject { ["v"] = 1, ["type"] = "service.challenge", ["nonce"] = _nonce };
        if (proof != null) challenge["tlsProof"] = proof;
        send(challenge.ToJsonString());
    }

    /// <summary>One message after the other.</summary>
    public void Hear(string text)
    {
        if (_gone) return;
        var now = Stopwatch.GetTimestamp();
        _allowance = Math.Min(Burst, _allowance + Stopwatch.GetElapsedTime(_last, now).TotalSeconds * PerSecond) - 1;
        _last = now;
        if (_allowance < 0 || text.Length > LongestMessage || Read(text) is not { } json) { End(); return; }
        if (Id == null)
        {
            if (json.Text("type") != "service.auth" || json.Text("id") is not { } id || json.Text("key") is not { } key || PhoneKeys.IdOf(key) != id
                || !PhoneKeys.Verify(key, json.Text("sig") ?? "", PhoneSignal.LoginBytes(place, _nonce, id))) { End(); return; }
            if (pairedOnly != null && pairedOnly.Find(id)?.Key != key)
            {
                send(new JsonObject { ["type"] = "service.denied", ["code"] = pairedOnly.WasRevoked(id) ? "revoked" : "unauthorized" }.ToJsonString());
                End();
                return;
            }
            Id = id;
            // The ID tells a phone that looks for its PC at an old address whether this is the one. It is no proof; the signed answers are.
            send(new JsonObject { ["v"] = 1, ["type"] = "service.ready", ["host"] = host.Id, ["stun"] = new JsonArray([.. stunServers().Select(s => (JsonNode)s)]) }.ToJsonString());
            return;
        }
        if (PhoneSignal.Decode(json) is not { } signal || signal.From != Id) { End(); return; }
        if (pairedOnly != null && (signal.Type is not (PhoneSignal.Offer or PhoneSignal.Candidate) || pairedOnly.Find(Id) == null))
        {
            End();
            return;
        }
        if (signal.To != host.Id)
        {
            send(new JsonObject { ["v"] = 1, ["type"] = "service.undeliverable", ["to"] = signal.To, ["connectionId"] = signal.ConnectionId }.ToJsonString());
            return;
        }
        try { received(this, signal); }
        catch (Exception error) { Log.Error("Phone access: a signal could not be handled", error); }
    }

    private static JsonObject? Read(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    public bool Send(PhoneSignal signal)
    {
        if (_gone || signal.To != Id) return false;
        send(signal.Encode());
        return true;
    }

    private void End()
    {
        Leave();
        hangUp();
    }

    /// <summary>The connection has ended.</summary>
    public void Leave()
    {
        if (_gone) return;
        _gone = true;
        Left?.Invoke();
    }
}

/// <summary>Bluetooth carries a few hundred bytes at a time. Each part begins with 1 when it is the last one of a message, and with 0 otherwise.</summary>
internal sealed class PhoneParts
{
    private readonly MemoryStream _message = new();

    public static IEnumerable<byte[]> Split(string text, int size)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var room = Math.Max(1, size - 1);
        for (var start = 0; start == 0 || start < bytes.Length; start += room)
        {
            var length = Math.Min(room, bytes.Length - start);
            yield return [(byte)(start + length >= bytes.Length ? 1 : 0), .. bytes.AsSpan(start, length)];
        }
    }

    /// <returns>The whole message, or null while more is to come.</returns>
    /// <exception cref="InvalidDataException">This is no part of a message.</exception>
    public string? Add(ReadOnlySpan<byte> part)
    {
        if (part.Length < 1 || part[0] > 1 || _message.Length + part.Length > PhoneVisitor.LongestMessage) throw new InvalidDataException();
        _message.Write(part[1..]);
        if (part[0] == 0) return null;
        var text = Encoding.UTF8.GetString(_message.ToArray());
        _message.SetLength(0);
        return text;
    }
}

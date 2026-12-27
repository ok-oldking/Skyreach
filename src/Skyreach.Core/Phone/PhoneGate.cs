using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Phone;

/// <summary>A phone that read the code and waits for the user of this PC.</summary>
public sealed record PairingRequest(string Id, string Name, string Key, string ConnectionId)
{
    /// <summary>The phone shows the same characters.</summary>
    public string Code => PhoneKeys.Short(Id);
}

/// <summary>What to do with a message from the signaling service.</summary>
internal abstract record GateDecision
{
    /// <summary>Nobody is told, because nothing proves who sent it.</summary>
    public sealed record Ignore(string Reason) : GateDecision;
    public sealed record Refuse(string To, string ConnectionId, string Code) : GateDecision;
    public sealed record AskUser(PairingRequest Request) : GateDecision;
    public sealed record Connect(PairedPhone Phone, string ConnectionId, string Sdp) : GateDecision;
    public sealed record AddCandidate(string DeviceId, string ConnectionId, string? Candidate, string? Mid) : GateDecision;
}

/// <summary>
/// Decides who may connect. The service in between can drop or delay messages, but it cannot make one up, change one or use an old one again:
/// each is signed by a key that the user trusted on this PC, and the signed SDP names the certificate of the encrypted connection.
/// </summary>
internal sealed partial class PhoneGate(string hostId, PhoneDevices devices, Func<DateTime> now)
{
    private readonly Dictionary<(string From, string Connection), DateTime> _used = [];
    private readonly Dictionary<string, DateTime> _refused = [];
    /// <summary>The code on the screen, or null. It works for one phone.</summary>
    public PhonePairing? Pairing { get; set; }

    public GateDecision Decide(PhoneSignal signal)
    {
        if (signal.To != hostId) return new GateDecision.Ignore("not for this PC");
        return signal.Type switch
        {
            PhoneSignal.PairRequest => Pair(signal),
            PhoneSignal.Offer => Offer(signal),
            PhoneSignal.Candidate => Candidate(signal),
            _ => new GateDecision.Ignore("unexpected type")
        };
    }

    private GateDecision Pair(PhoneSignal signal)
    {
        if (signal.Open() is not { } payload || payload.Text("deviceKey") is not { } key || payload.Text("proof") is not { } proof
            || PhoneKeys.IdOf(key) != signal.From || !signal.IsSignedBy(key)) return new GateDecision.Ignore("wrong signature");
        if (!signal.IsFresh(now())) return Refuse(signal, "clock_skew");
        if (!Use(signal)) return new GateDecision.Ignore("used before");
        if (Pairing is not { } pairing || now() >= pairing.Expires || !pairing.Accepts(signal.From, key, proof)) return Refuse(signal, "pair_expired");
        Pairing = null;
        var name = new string((payload.Text("deviceName") ?? "").Where(c => !char.IsControl(c)).Take(40).ToArray()).Trim();
        return new GateDecision.AskUser(new(signal.From, name.Length > 0 ? name : "?", key, signal.ConnectionId));
    }

    private GateDecision Offer(PhoneSignal signal)
    {
        if (devices.Find(signal.From) is not { } phone)
            // Its key is not known here, so this may come from anyone. The answer tells only what the phone needs to know, and not often.
            return Refuse(signal, devices.WasRevoked(signal.From) ? "revoked" : "unauthorized");
        if (!signal.IsSignedBy(phone.Key)) return new GateDecision.Ignore("wrong signature");
        if (!signal.IsFresh(now())) return Refuse(signal, "clock_skew");
        if (!Use(signal)) return new GateDecision.Ignore("used before");
        if (signal.Open()?.Text("sdp") is not { } sdp || !IsDirect(sdp) || !HasOneCertificate(sdp)) return Refuse(signal, "bad_message");
        return new GateDecision.Connect(phone, signal.ConnectionId, sdp);
    }

    private GateDecision Candidate(PhoneSignal signal)
    {
        if (devices.Find(signal.From) is not { } phone) return new GateDecision.Ignore("not paired");
        if (!signal.IsSignedBy(phone.Key)) return new GateDecision.Ignore("wrong signature");
        if (!signal.IsFresh(now()) || signal.Open() is not { } payload) return new GateDecision.Ignore("old or unreadable");
        var candidate = payload.Text("candidate");
        if (candidate != null && !IsDirect(candidate)) return new GateDecision.Ignore("relay candidate");
        return new GateDecision.AddCandidate(signal.From, signal.ConnectionId, candidate, payload.Text("sdpMid"));
    }

    private GateDecision Refuse(PhoneSignal signal, string code)
    {
        var time = now();
        foreach (var old in _refused.Where(r => time - r.Value > TimeSpan.FromSeconds(1)).Select(r => r.Key).ToList()) _refused.Remove(old);
        // The same sender gets an answer once a second, and many senders cannot make this PC send without end.
        return _refused.Count >= 20 || !_refused.TryAdd(signal.From, time) ? new GateDecision.Ignore("refused already") : new GateDecision.Refuse(signal.From, signal.ConnectionId, code);
    }

    /// <summary>Each connection ID works once. Older messages fail the check of their time, so nothing has to be kept for long.</summary>
    private bool Use(PhoneSignal signal)
    {
        var time = now();
        foreach (var old in _used.Where(u => time - u.Value > 3 * PhoneSignal.LongestSkew).Select(u => u.Key).ToList()) _used.Remove(old);
        return _used.TryAdd((signal.From, signal.ConnectionId), time);
    }

    /// <summary>A relay would carry the conversation through another computer. Skyreach has none, and takes no address of one.</summary>
    public static bool IsDirect(string text) => !RelayPattern().IsMatch(text);

    private static bool HasOneCertificate(string sdp) => FingerprintPattern().Matches(sdp).Select(m => m.Groups[1].Value.Trim().ToUpperInvariant()).Distinct().ToList() is [{ } only] && only.StartsWith("SHA-256 ", StringComparison.Ordinal);

    [GeneratedRegex(@"\btyp\s+relay\b", RegexOptions.IgnoreCase)] private static partial Regex RelayPattern();
    [GeneratedRegex(@"^a=fingerprint:(.+)$", RegexOptions.Multiline)] private static partial Regex FingerprintPattern();
}

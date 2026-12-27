using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Phone;

/// <summary>A phone that read the code and waits for the user of this PC.</summary>
/// <param name="Code">The phone shows the same characters.</param>
public sealed record PairingRequest(string Id, string Name, string Key, string ConnectionId, string Code);

/// <summary>What to do with a signal of a phone.</summary>
internal abstract record GateDecision
{
    /// <summary>Nobody is told, because nothing proves who sent it.</summary>
    public sealed record Ignore(string Reason) : GateDecision;
    public sealed record Refuse(string To, string ConnectionId, string Code) : GateDecision;
    public sealed record AskUser(PairingRequest Request) : GateDecision;
    /// <summary>Tell a phone that picked this PC from a list the key and the random number of this PC.</summary>
    public sealed record Introduce(string To, string ConnectionId, string Nonce) : GateDecision;
    /// <summary>The phone does not want to be paired any more.</summary>
    public sealed record Withdraw(string DeviceId, string ConnectionId) : GateDecision;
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
    public PhonePairing? Pairing
    {
        get;
        set
        {
            field = value;
            _hellos.Clear();
            _greeted = 0;
        }
    }
    // Phones that picked this PC from a list and have not shown their random number yet.
    private readonly Dictionary<(string From, string Connection), (string Name, string Key, string Commit, string Nonce)> _hellos = [];
    private int _greeted;
    /// <summary>Each try is one chance in four billion that the characters agree although someone sits in between. A few are enough for an honest phone.</summary>
    private const int MostHellos = 10;

    /// <param name="near">It came on a way without the signaling service.</param>
    public GateDecision Decide(PhoneSignal signal, bool near)
    {
        if (signal.To != hostId) return new GateDecision.Ignore("not for this PC");
        return signal.Type switch
        {
            PhoneSignal.PairRequest => Pair(signal),
            PhoneSignal.PairHello when near => Hello(signal),
            PhoneSignal.PairReveal when near => Reveal(signal),
            PhoneSignal.Reject when near => new GateDecision.Withdraw(signal.From, signal.ConnectionId),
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
        return new GateDecision.AskUser(new(signal.From, NameIn(payload), key, signal.ConnectionId, PhoneKeys.Short(signal.From)));
    }

    private static string NameIn(JsonObject payload) => new string((payload.Text("deviceName") ?? "").Where(c => !char.IsControl(c)).Take(40).ToArray()).Trim() is { Length: > 0 } name ? name : "?";

    /// <summary>
    /// A phone that picked this PC from a list has read no code, so neither end knows the key of the other. Both show characters made from both keys and two random
    /// numbers, and the user compares them. The phone is bound to its number before it sees the one of this PC, so whoever sits in between cannot try numbers
    /// until the characters agree.
    /// </summary>
    private GateDecision Hello(PhoneSignal signal)
    {
        if (signal.Open() is not { } payload || payload.Text("deviceKey") is not { } key || payload.Text("commit") is not { Length: 43 } commit
            || PhoneKeys.IdOf(key) != signal.From || !signal.IsSignedBy(key)) return new GateDecision.Ignore("wrong signature");
        if (!signal.IsFresh(now())) return Refuse(signal, "clock_skew");
        if (!Use(signal)) return new GateDecision.Ignore("used before");
        // Being in the same network is no permission. The user starts it on this PC.
        if (Pairing is not { } pairing || now() >= pairing.Expires) return Refuse(signal, "pair_closed");
        if (++_greeted > MostHellos)
        {
            Pairing = null;
            return Refuse(signal, "pair_closed");
        }
        var nonce = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        _hellos[(signal.From, signal.ConnectionId)] = (NameIn(payload), key, commit, nonce);
        return new GateDecision.Introduce(signal.From, signal.ConnectionId, nonce);
    }

    private GateDecision Reveal(PhoneSignal signal)
    {
        if (!_hellos.Remove((signal.From, signal.ConnectionId), out var hello)) return new GateDecision.Ignore("no greeting before");
        if (!signal.IsSignedBy(hello.Key) || !signal.IsFresh(now())) return new GateDecision.Ignore("wrong signature");
        if (Pairing is not { } pairing || now() >= pairing.Expires) return Refuse(signal, "pair_closed");
        if (signal.Open()?.Text("nonce") is not { Length: 43 } nonce || Commitment(signal.From, nonce) != hello.Commit) return Refuse(signal, "bad_message");
        Pairing = null;
        return new GateDecision.AskUser(new(signal.From, hello.Name, hello.Key, signal.ConnectionId, PhoneKeys.Short(string.Join('\n', "skyreach-near-code-v1", hostId, signal.From, nonce, hello.Nonce))));
    }

    /// <summary>Binds a phone to its random number without showing it.</summary>
    internal static string Commitment(string deviceId, string nonce) => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', "skyreach-near-commit-v1", deviceId, nonce))));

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

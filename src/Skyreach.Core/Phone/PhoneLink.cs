using System.Text.Json.Nodes;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Phone;

/// <summary>Lets the paired phones reach this PC: it answers their signals and hands over each direct connection. Events come from any thread.</summary>
internal sealed class PhoneLink : IDisposable
{
    private readonly Lock _gate = new();
    private readonly PhoneKeys _keys;
    private readonly PhoneDevices _devices;
    private readonly PhoneGate _doors;
    private readonly PhoneSignalClient _signals;
    private readonly Uri _service;
    private readonly string _name;
    // At most one for each phone, until it is open. A phone that tries again has given up on the one before.
    private readonly Dictionary<string, (string ConnectionId, PhonePeer Peer)> _opening = [];
    private bool _disposed;

    /// <summary>Whether the signaling service is reached, and otherwise why not.</summary>
    public event Action<bool, string>? StateChanged;
    /// <summary>A phone read the code. The user has to agree on this PC.</summary>
    public event Action<PairingRequest>? PairingRequested;
    /// <summary>A direct, encrypted connection to a paired phone. The receiver owns it.</summary>
    public event Action<PairedPhone, IPhonePeer, string>? Connected;

    public PhoneLink(Uri service, PhoneKeys keys, PhoneDevices devices, string name)
    {
        (_service, _keys, _devices, _name) = (service, keys, devices, name);
        _doors = new(keys.Id, devices, () => DateTime.UtcNow);
        _signals = new(service, keys);
        _signals.StateChanged += (reached, problem) => StateChanged?.Invoke(reached, problem);
        _signals.Received += OnSignal;
    }

    public void Start() => _signals.Start();

    public PhonePairing StartPairing()
    {
        lock (_gate) return _doors.Pairing = PhonePairing.Create(_keys, _name, _service, DateTime.UtcNow);
    }

    public void StopPairing()
    {
        lock (_gate) _doors.Pairing = null;
    }

    public void Answer(PairingRequest request, bool accept)
    {
        if (accept) _devices.Add(new(request.Id, request.Name, request.Key, DateTime.UtcNow));
        Send(request.Id, request.ConnectionId, accept ? PhoneSignal.PairAccept : PhoneSignal.Reject, accept ? [] : new() { ["code"] = "pair_refused" });
        Log.Info($"Phone access: a phone was {(accept ? "paired" : "refused")}");
    }

    /// <summary>It can never connect again. A connection that is open is ended by its owner.</summary>
    public void Revoke(string id)
    {
        _devices.Revoke(id);
        lock (_gate)
            if (_opening.Remove(id, out var opening)) opening.Peer.Dispose();
    }

    private bool Send(string to, string connectionId, string type, JsonObject payload) => _signals.Send(PhoneSignal.Create(_keys, to, connectionId, type, payload, DateTime.UtcNow));

    private void OnSignal(PhoneSignal signal)
    {
        GateDecision decision;
        lock (_gate)
        {
            if (_disposed) return;
            decision = _doors.Decide(signal);
        }
        switch (decision)
        {
            case GateDecision.Ignore ignore:
                Log.Warning($"Phone access: a signal of type {signal.Type.Length switch { > 20 => "?", _ => signal.Type }} was dropped ({ignore.Reason})");
                break;
            case GateDecision.Refuse refuse:
                Log.Warning($"Phone access: a phone was refused ({refuse.Code})");
                Send(refuse.To, refuse.ConnectionId, PhoneSignal.Reject, new() { ["code"] = refuse.Code });
                break;
            case GateDecision.AskUser ask: PairingRequested?.Invoke(ask.Request); break;
            case GateDecision.Connect connect: Connect(connect); break;
            case GateDecision.AddCandidate add:
                PhonePeer? peer = null;
                lock (_gate)
                    if (_opening.TryGetValue(add.DeviceId, out var opening) && opening.ConnectionId == add.ConnectionId) peer = opening.Peer;
                peer?.AddCandidate(add.Candidate, add.Mid);
                break;
        }
    }

    private void Connect(GateDecision.Connect connect)
    {
        var (phone, id) = (connect.Phone, connect.ConnectionId);
        PhonePeer peer;
        try { peer = new PhonePeer(_signals.StunServers, connect.Sdp); }
        catch (Exception error)
        {
            Log.Warning($"Phone access: an offer could not be used ({error.GetType().Name}: {error.Message})");
            Send(phone.Id, id, PhoneSignal.Reject, new() { ["code"] = "bad_message" });
            return;
        }
        peer.Answered += sdp => Send(phone.Id, id, PhoneSignal.Answer, new() { ["sdp"] = sdp });
        peer.CandidateFound += (candidate, mid) => Send(phone.Id, id, PhoneSignal.Candidate, candidate == null ? [] : new() { ["candidate"] = candidate, ["sdpMid"] = mid, ["sdpMLineIndex"] = 0 });
        peer.Closed += () => Forget(phone.Id, peer);
        peer.Opened += () =>
        {
            Forget(phone.Id, peer);
            // It may have been taken away since the offer.
            if (_disposed || _devices.Find(phone.Id) is not { } paired) { peer.Dispose(); return; }
            Log.Info($"Phone access: a phone is connected directly ({peer.Path}, DTLS)");
            Connected?.Invoke(paired, peer, peer.Path);
        };
        lock (_gate)
        {
            if (_disposed) { peer.Dispose(); return; }
            if (_opening.Remove(phone.Id, out var before)) before.Peer.Dispose();
            _opening[phone.Id] = (id, peer);
        }
        peer.Start();
    }

    private void Forget(string id, PhonePeer peer)
    {
        lock (_gate)
            if (_opening.TryGetValue(id, out var opening) && opening.Peer == peer) _opening.Remove(id);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var (_, peer) in _opening.Values) peer.Dispose();
            _opening.Clear();
        }
        _signals.Dispose();
    }
}

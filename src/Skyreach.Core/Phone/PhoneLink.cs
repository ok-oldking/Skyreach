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
    private readonly PhoneSignalClient? _signals;
    private readonly Uri? _service;
    private readonly IReadOnlyList<IPhoneEntrance> _entrances;
    private readonly IPhoneBeacon? _beacon;
    // Who waits for the user, and how to tell the phone what the user said.
    private (PairingRequest Request, IPhoneWay Way)? _asking;
    private readonly string _name;
    // At most one for each phone, until it is open. A phone that tries again has given up on the one before.
    private readonly Dictionary<string, (string ConnectionId, PhonePeer Peer)> _opening = [];
    private bool _disposed;

    /// <summary>Whether the signaling service is reached.</summary>
    public bool IsServiceReached { get; private set; }
    /// <summary>Why it is not reached, in English, when that is known.</summary>
    public string ServiceProblem { get; private set; } = "";
    /// <summary>Phones in the same network can come.</summary>
    public bool IsOpenInNetwork => _entrances.Any(e => e is { Kind: "lan", IsOpen: true });
    public bool IsOpenForBluetooth => _entrances.Any(e => e is { Kind: "ble", IsOpen: true });
    /// <summary>One of the ways above has changed.</summary>
    public event Action? StateChanged;
    /// <summary>The phone that the user was asked about has gone or changed its mind.</summary>
    public event Action<PairingRequest>? PairingWithdrawn;
    /// <summary>A phone read the code. The user has to agree on this PC.</summary>
    public event Action<PairingRequest>? PairingRequested;
    /// <summary>A direct, encrypted connection to a paired phone. The receiver owns it.</summary>
    public event Action<PairedPhone, IPhonePeer, string>? Connected;

    /// <param name="service">The signaling service, for phones that are elsewhere. Null for serverless access.</param>
    /// <param name="entrances">The ways without that service. This owns them.</param>
    /// <param name="beacon">Tells the network that this PC is here. This owns it.</param>
    public PhoneLink(Uri? service, PhoneKeys keys, PhoneDevices devices, string name, IReadOnlyList<IPhoneEntrance> entrances, IPhoneBeacon? beacon = null)
    {
        (_service, _keys, _devices, _name, _entrances, _beacon) = (service, keys, devices, name, entrances, beacon);
        _doors = new(keys.Id, devices, () => DateTime.UtcNow);
        foreach (var entrance in entrances) entrance.Changed += () => { Announce(); StateChanged?.Invoke(); };
        if (service == null) return;
        var signals = _signals = new(service, keys);
        signals.StateChanged += (reached, problem) =>
        {
            (IsServiceReached, ServiceProblem) = (reached, problem);
            StateChanged?.Invoke();
        };
        signals.Received += signal => OnSignal(signals, signal);
    }

    public void Start()
    {
        foreach (var entrance in _entrances)
            entrance.Start((place, send, hangUp) => Welcome(place, send, hangUp, entrance is PhoneResumeDoor));
        _signals?.Start();
    }

    private PhoneVisitor Welcome(string place, Action<string> send, Action hangUp, bool resume)
    {
        var visitor = new PhoneVisitor(place, _keys, () => _signals?.StunServers ?? [], OnSignal, send, hangUp, resume ? _devices : null);
        // Without it, the phone would never hear that it was let in, and this PC would list a phone that does not know it.
        visitor.Left += () => Withdraw(a => a.Way == visitor);
        return visitor;
    }

    private IReadOnlyList<string> Lan => _entrances.OfType<PhoneLanDoor>().FirstOrDefault()?.Addresses ?? [];

    private void Announce()
    {
        lock (_gate)
            if (!_disposed) _beacon?.Announce(_entrances.OfType<PhoneLanDoor>().FirstOrDefault() is { IsOpen: true } door ? new(_keys.Id, _name, door.Port, _doors.Pairing != null) : null);
    }

    public PhonePairing StartPairing()
    {
        PhonePairing pairing;
        lock (_gate) _doors.Pairing = pairing = PhonePairing.Create(_keys, _name, _service, DateTime.UtcNow, Lan, IsOpenForBluetooth);
        Announce();
        return pairing;
    }

    public void StopPairing()
    {
        lock (_gate) _doors.Pairing = null;
        Announce();
    }

    /// <returns>False when the phone is gone, so that nothing was changed.</returns>
    public bool Answer(PairingRequest request, bool accept)
    {
        IPhoneWay way;
        lock (_gate)
        {
            if (_asking is not { } asking || asking.Request != request) return false;
            way = asking.Way;
            _asking = null;
        }
        if (accept) _devices.Add(new(request.Id, request.Name, request.Key, DateTime.UtcNow));
        var told = Send(way, request.Id, request.ConnectionId, accept ? PhoneSignal.PairAccept : PhoneSignal.Reject, accept ? Routes(way, []) : new() { ["code"] = "pair_refused" });
        if (accept && !told) _devices.Revoke(request.Id);
        Log.Info($"Phone access: a phone was {(accept ? told ? "paired" : "gone before it was paired" : "refused")}");
        return told;
    }

    /// <summary>Where a paired phone finds this PC from now on. Its network may have given it another address since the last time.</summary>
    private JsonObject Routes(IPhoneWay way, JsonObject payload)
    {
        // The optional service has a strict schema. Only send these addresses directly to a paired phone.
        if (way is PhoneVisitor && _entrances.OfType<PhoneResumeDoor>().FirstOrDefault() is { IsOpen: true } door)
            payload["ipv6"] = new JsonArray([.. door.Addresses().Select(a => (JsonNode)a)]);
        payload["lan"] = new JsonArray([.. Lan.Select(a => (JsonNode)a)]);
        payload["signal"] = _service?.ToString() ?? "";
        return payload;
    }

    private void Withdraw(Func<(PairingRequest Request, IPhoneWay Way), bool> which)
    {
        PairingRequest request;
        lock (_gate)
        {
            if (_asking is not { } asking || !which(asking)) return;
            request = asking.Request;
            _asking = null;
        }
        PairingWithdrawn?.Invoke(request);
    }

    /// <summary>It can never connect again. A connection that is open is ended by its owner.</summary>
    public void Revoke(string id)
    {
        _devices.Revoke(id);
        lock (_gate)
            if (_opening.Remove(id, out var opening)) opening.Peer.Dispose();
    }

    private bool Send(IPhoneWay way, string to, string connectionId, string type, JsonObject payload)
    {
        var queued = way.Send(PhoneSignal.Create(_keys, to, connectionId, type, payload, DateTime.UtcNow));
        if (payload["ipv6"] is JsonArray endpoints)
        {
            var summary = PhoneResumeDoor.Summary([.. endpoints.Select(e => e!.GetValue<string>())]);
            Log.Info($"Phone access: signed {type} via {(way.IsNear ? "nearby" : "IPv6")} queued={queued} IPv6 {summary}");
        }
        return queued;
    }

    private void OnSignal(IPhoneWay way, PhoneSignal signal)
    {
        GateDecision decision;
        lock (_gate)
        {
            if (_disposed) return;
            decision = _doors.Decide(signal, way.IsNear);
            if (decision is GateDecision.AskUser { Request: var asked }) _asking = (asked, way);
        }
        switch (decision)
        {
            case GateDecision.Ignore ignore:
                Log.Warning($"Phone access: a signal of type {signal.Type.Length switch { > 20 => "?", _ => signal.Type }} was dropped ({ignore.Reason})");
                break;
            case GateDecision.Refuse refuse:
                Log.Warning($"Phone access: a phone was refused ({refuse.Code})");
                Send(way, refuse.To, refuse.ConnectionId, PhoneSignal.Reject, new() { ["code"] = refuse.Code });
                break;
            case GateDecision.Introduce hello:
                Send(way, hello.To, hello.ConnectionId, PhoneSignal.PairNonce, new() { ["hostKey"] = _keys.PublicKey, ["hostName"] = _name, ["nonce"] = hello.Nonce });
                break;
            case GateDecision.AskUser ask:
                Announce();
                PairingRequested?.Invoke(ask.Request);
                break;
            case GateDecision.Withdraw back: Withdraw(a => a.Request.Id == back.DeviceId && a.Request.ConnectionId == back.ConnectionId); break;
            case GateDecision.Connect connect: Connect(connect, way); break;
            case GateDecision.AddCandidate add:
                PhonePeer? peer = null;
                lock (_gate)
                    if (_opening.TryGetValue(add.DeviceId, out var opening) && opening.ConnectionId == add.ConnectionId) peer = opening.Peer;
                peer?.AddCandidate(add.Candidate, add.Mid);
                break;
        }
    }

    private void Connect(GateDecision.Connect connect, IPhoneWay way)
    {
        var (phone, id) = (connect.Phone, connect.ConnectionId);
        PhonePeer peer;
        if (way is PhoneVisitor { IsNear: false }) Log.Info("Phone access: IPv6 resume verified offer");
        try { peer = new PhonePeer(_signals?.StunServers ?? [], connect.Sdp); }
        catch (Exception error)
        {
            Log.Warning($"Phone access: an offer could not be used ({error.GetType().Name})");
            Send(way, phone.Id, id, PhoneSignal.Reject, new() { ["code"] = "bad_message" });
            return;
        }
        peer.Answered += sdp => Send(way, phone.Id, id, PhoneSignal.Answer, Routes(way, new() { ["sdp"] = sdp }));
        peer.CandidateFound += (candidate, mid) => Send(way, phone.Id, id, PhoneSignal.Candidate, candidate == null ? [] : new() { ["candidate"] = candidate, ["sdpMid"] = mid, ["sdpMLineIndex"] = 0 });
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
            _asking = null;
            foreach (var (_, peer) in _opening.Values) peer.Dispose();
            _opening.Clear();
        }
        _beacon?.Dispose();
        foreach (var entrance in _entrances) entrance.Dispose();
        _signals?.Dispose();
    }
}

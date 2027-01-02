using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Concentus;
using Concentus.Enums;
using DataChannelDotnet.Bindings;
using DataChannelDotnet.Data;
using DataChannelDotnet.Impl;
using Skyreach.Core.Phone;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

/// <summary>What keeps strangers out, and the protocol that a phone speaks. The app for phones checks the same example of the keys.</summary>
public class PhoneTests : IDisposable
{
    private static readonly PhoneKeys Host = new([.. Enumerable.Range(0, 32).Select(i => (byte)i)]), Phone = new([.. Enumerable.Range(32, 32).Select(i => (byte)i)]);
    private readonly string _folder = Directory.CreateTempSubdirectory("skyreach-phone").FullName;
    private DateTime _now = new(2026, 12, 27, 3, 0, 0, DateTimeKind.Utc);
    public void Dispose() => Directory.Delete(_folder, true);

    private PhoneDevices Devices() => new(Path.Combine(_folder, "phones.json"));
    private static readonly PairedPhone Paired = new(Phone.Id, "Phone", Phone.PublicKey, DateTime.UnixEpoch);
    private const string Sdp = "v=0\r\na=fingerprint:sha-256 AA:BB\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=mid:0\r\na=rtpmap:111 opus/48000/2\r\n";
    private PhoneSignal Offer(string sdp = Sdp, string connection = "c1", PhoneKeys? from = null) => PhoneSignal.Create(from ?? Phone, Host.Id, connection, PhoneSignal.Offer, new() { ["sdp"] = sdp }, _now);
    private const string PhoneNumber = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";
    private PhoneGate Gate(PhoneDevices devices) => new(Host.Id, devices, () => _now);

    [Fact]
    public void KeysAndProofsAreWhatTheAppForPhonesComputes()
    {
        Assert.Equal("A6EHv_POEL4dcN0Y50vAmWfk1jCbpQ1fHdyGZBJVMbg", Host.PublicKey);
        var pairing = new PhonePairing(Host.Id, "PC", Host.PublicKey, "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8", new("wss://signal.example/v1/signal"), _now.AddMinutes(5), [], false);
        var example = string.Join('\n', Host.Id, Phone.Id, PhoneKeys.Short(Phone.Id), pairing.Proof(Phone.Id, Phone.PublicKey),
            new PhoneSignal("offer", "c1", Phone.Id, Host.Id, "2026-12-27T03:00:00.000Z", "{\"sdp\":\"v=0\"}", "") is var signal ? Phone.Sign(signal.SignedBytes) : "",
            PhoneGate.Commitment(Phone.Id, PhoneNumber), PhoneKeys.Short(string.Join('\n', "skyreach-near-code-v1", Host.Id, Phone.Id, PhoneNumber, "ICEiIyQlJicoKSorLC0uLzAxMjM0NTY3ODk6Ozw9Pj8")));
        Assert.Equal(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "phone-example.txt")).ReplaceLineEndings("\n").Trim(), example);
    }

    [Fact]
    public void OnlyAPairedPhoneConnectsAndNothingWorksTwice()
    {
        var devices = Devices();
        var gate = Gate(devices);
        Assert.Equal("unauthorized", Assert.IsType<GateDecision.Refuse>(gate.Decide(near: false, signal: Offer())).Code);
        // The same sender is not answered all the time.
        Assert.IsType<GateDecision.Ignore>(gate.Decide(near: false, signal: Offer()));

        devices.Add(Paired);
        Assert.Equal(Phone.Id, Assert.IsType<GateDecision.Connect>(gate.Decide(near: false, signal: Offer())).Phone.Id);
        Assert.Equal("used before", Assert.IsType<GateDecision.Ignore>(gate.Decide(near: false, signal: Offer())).Reason);
        Assert.IsType<GateDecision.Connect>(gate.Decide(near: false, signal: Offer(connection: "c2")));
        var old = Offer(connection: "c3");
        _now += PhoneSignal.LongestSkew + TimeSpan.FromSeconds(1);
        Assert.Equal("clock_skew", Assert.IsType<GateDecision.Refuse>(gate.Decide(near: false, signal: old)).Code);

        // After a restart it is known who was taken away.
        devices.Revoke(Phone.Id);
        _now += TimeSpan.FromSeconds(5);
        Assert.Equal("revoked", Assert.IsType<GateDecision.Refuse>(Gate(Devices()).Decide(near: false, signal: Offer(connection: "c4"))).Code);
    }

    [Fact]
    public void TheServiceCannotChangeAnything()
    {
        var devices = Devices();
        devices.Add(Paired);
        var gate = Gate(devices);
        var offer = Offer();
        var stranger = PhoneKeys.Create();
        foreach (var changed in new[]
        {
            offer with { Payload = offer.Payload.Replace("AA:BB", "AA:CC") }, offer with { ConnectionId = "c9" }, offer with { At = "2026-12-27T03:00:01.000Z" },
            offer with { Signature = "" }, Offer(from: stranger) with { From = Phone.Id }
        }) Assert.Equal("wrong signature", Assert.IsType<GateDecision.Ignore>(gate.Decide(near: false, signal: changed)).Reason);
        Assert.IsType<GateDecision.Ignore>(gate.Decide(near: false, signal: offer with { To = stranger.Id }));

        var relay = "candidate:1 1 UDP 1 203.0.113.1 5000 typ relay raddr 0.0.0.0 rport 0";
        Assert.Equal("bad_message", Assert.IsType<GateDecision.Refuse>(gate.Decide(near: false, signal: Offer(Sdp + "a=" + relay + "\r\n", "c5"))).Code);
        _now += TimeSpan.FromSeconds(2);
        Assert.Equal("bad_message", Assert.IsType<GateDecision.Refuse>(gate.Decide(near: false, signal: Offer(Sdp + "a=fingerprint:sha-256 CC:DD\r\n", "c6"))).Code);
        Assert.IsType<GateDecision.Ignore>(gate.Decide(near: false, signal: PhoneSignal.Create(Phone, Host.Id, "c1", PhoneSignal.Candidate, new() { ["candidate"] = relay }, _now)));
        Assert.IsType<GateDecision.AddCandidate>(gate.Decide(near: false, signal: PhoneSignal.Create(Phone, Host.Id, "c1", PhoneSignal.Candidate, new() { ["candidate"] = relay.Replace("relay", "host") }, _now)));
    }

    [Fact]
    public void ACodeOnTheScreenWorksOnceAndOnlyForWhoReadIt()
    {
        var gate = Gate(Devices());
        PhoneSignal Ask(PhonePairing code, PhoneKeys from, string connection, string? proof = null) => PhoneSignal.Create(from, Host.Id, connection, PhoneSignal.PairRequest,
            new() { ["deviceName"] = "My\nphone", ["deviceKey"] = from.PublicKey, ["proof"] = proof ?? code.Proof(from.Id, from.PublicKey) }, _now);
        string Refused(PhoneSignal signal) { _now += TimeSpan.FromSeconds(2); return Assert.IsType<GateDecision.Refuse>(gate.Decide(near: false, signal: signal)).Code; }
        PhonePairing Show() => (gate.Pairing = PhonePairing.Create(Host, "PC", new("wss://signal.example/v1/signal"), _now))!;

        var code = Show();
        var other = PhoneKeys.Create();
        // A proof that was seen on the way is worth nothing with another key.
        Assert.Equal("pair_expired", Refused(Ask(code, other, "p1", code.Proof(Phone.Id, Phone.PublicKey))));
        var request = Assert.IsType<GateDecision.AskUser>(gate.Decide(near: false, signal: Ask(code, Phone, "p2"))).Request;
        Assert.Equal((Phone.Id, "Myphone", PhoneKeys.Short(Phone.Id)), (request.Id, request.Name, request.Code));
        Assert.Equal("pair_expired", Refused(Ask(code, Phone, "p3")));
        code = Show();
        _now = code.Expires;
        Assert.Equal("pair_expired", Refused(Ask(code, Phone, "p4")));
        var foreign = Ask(Show(), other, "p5") with { From = Phone.Id };
        Assert.IsType<GateDecision.Ignore>(gate.Decide(near: false, signal: foreign));
    }

    private PhoneSignal Hello(PhoneKeys from, string connection, string? commit = null) => PhoneSignal.Create(from, Host.Id, connection, PhoneSignal.PairHello,
        new() { ["deviceName"] = "Phone", ["deviceKey"] = from.PublicKey, ["commit"] = commit ?? PhoneGate.Commitment(from.Id, PhoneNumber) }, _now);
    private PhoneSignal Reveal(PhoneKeys from, string connection, string number = PhoneNumber) => PhoneSignal.Create(from, Host.Id, connection, PhoneSignal.PairReveal, new() { ["nonce"] = number }, _now);

    [Fact]
    public void APhoneInTheSameNetworkIsPairedOnlyWhenTheUserAskedForIt()
    {
        var gate = Gate(Devices());
        string Refused(PhoneSignal signal) { _now += TimeSpan.FromSeconds(2); return Assert.IsType<GateDecision.Refuse>(gate.Decide(near: true, signal: signal)).Code; }
        void Show() => gate.Pairing = PhonePairing.Create(Host, "PC", null, _now);

        Assert.Equal("pair_closed", Refused(Hello(Phone, "a1")));
        Show();
        // Never through the service, which could play both ends.
        Assert.IsType<GateDecision.Ignore>(gate.Decide(near: false, signal: Hello(Phone, "a2")));
        Assert.IsType<GateDecision.Ignore>(gate.Decide(near: true, signal: Reveal(Phone, "a2")));
        var number = Assert.IsType<GateDecision.Introduce>(gate.Decide(near: true, signal: Hello(Phone, "a3"))).Nonce;
        Assert.IsType<GateDecision.Ignore>(gate.Decide(near: true, signal: Hello(Phone, "a3")));
        var request = Assert.IsType<GateDecision.AskUser>(gate.Decide(near: true, signal: Reveal(Phone, "a3"))).Request;
        Assert.Equal(PhoneKeys.Short(string.Join('\n', "skyreach-near-code-v1", Host.Id, Phone.Id, PhoneNumber, number)), request.Code);
        // One phone for each time that the user asked.
        Assert.Equal("pair_closed", Refused(Hello(Phone, "a4")));

        // Whoever sits in between cannot choose the number after seeing the one of this PC, or sign for another phone.
        Show();
        gate.Decide(near: true, signal: Hello(Phone, "b1"));
        Assert.Equal("bad_message", Refused(Reveal(Phone, "b1", "ICEiIyQlJicoKSorLC0uLzAxMjM0NTY3ODk6Ozw9Pj8")));
        gate.Decide(near: true, signal: Hello(Phone, "b2"));
        Assert.IsType<GateDecision.Ignore>(gate.Decide(near: true, signal: Reveal(PhoneKeys.Create(), "b2") with { From = Phone.Id }));
        Show();
        for (var i = 0; i < 10; i++) Assert.IsType<GateDecision.Introduce>(gate.Decide(near: true, signal: Hello(PhoneKeys.Create(), $"c{i}")));
        Assert.Equal("pair_closed", Refused(Hello(PhoneKeys.Create(), "c10")));
        Assert.Null(gate.Pairing);
        Show();
        gate.Decide(near: true, signal: Hello(Phone, "d1"));
        _now += PhonePairing.Lifetime;
        Assert.Equal("pair_closed", Refused(Reveal(Phone, "d1")));
    }

    [Fact]
    public void BluetoothCarriesAMessageInParts()
    {
        var text = string.Concat(Enumerable.Repeat("候选 a", 100));
        var parts = PhoneParts.Split(text, 20).ToList();
        Assert.True(parts.All(p => p.Length <= 20) && parts.Count > 30);
        var reader = new PhoneParts();
        Assert.All(parts.SkipLast(1), p => Assert.Null(reader.Add(p)));
        Assert.Equal(text, reader.Add(parts[^1]));
        Assert.Equal("", reader.Add(PhoneParts.Split("", 20).Single()));
        Assert.Throws<InvalidDataException>(() => reader.Add([2, 1]));
        Assert.Throws<InvalidDataException>(() => { for (var i = 0; i < 100; i++) reader.Add([0, .. new byte[500]]); });
    }

    [Theory]
    [InlineData("192.168.0.9", true), InlineData("10.1.2.3", true), InlineData("172.31.0.1", true), InlineData("::ffff:192.168.0.9", true), InlineData("fd00::1", true), InlineData("fe80::1", true)]
    [InlineData("172.32.0.1", false), InlineData("8.8.8.8", false), InlineData("198.18.0.1", false), InlineData("100.64.0.1", false), InlineData("2001:db8::1", false)]
    public void OnlyTheOwnNetworkReachesTheDoor(string address, bool allowed) => Assert.Equal(allowed, PhoneLanDoor.IsNearby(IPAddress.Parse(address)));

    // ---- The door of this PC in its network, with real connections

    [Fact]
    public void ResumeSummaryMatchesThePhoneWithoutDisclosingAddresses()
    {
        Assert.Equal("count=2 set=A25A8277", PhoneResumeDoor.Summary(["[2001:db8::1]:47841", "[2001:db8::2]:47842"]));
    }

    [Fact]
    public async Task OnlyPairedPhonesCanResumeOverIPv6WithoutAService()
    {
        Assert.False(PhoneResumeDoor.Global(IPAddress.IPv6Loopback));
        Assert.False(PhoneResumeDoor.Global(IPAddress.Parse("fd00::1")));
        Assert.True(PhoneResumeDoor.Global(IPAddress.Parse("2001:db8::1")));
        var devices = Devices();
        var door = new PhoneResumeDoor(Host, loopback: true);
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connected = new TaskCompletionSource<IPhonePeer>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var link = new PhoneLink(null, Host, devices, "PC", [door]);
        link.StateChanged += () => { if (door.IsOpen) open.TrySetResult(); };
        link.Connected += (_, peer, _) => connected.TrySetResult(peer);
        link.Start();
        await open.Task.WaitAsync(Soon);
        Assert.False(link.IsOpenInNetwork);
        link.StartPairing();

        static async Task Write(SslStream stream, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var size = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size, bytes.Length);
            await stream.WriteAsync(size);
            await stream.WriteAsync(bytes);
        }
        static async Task<JsonObject> Read(SslStream stream)
        {
            var size = new byte[4];
            await stream.ReadExactlyAsync(size).AsTask().WaitAsync(Soon);
            var bytes = new byte[BinaryPrimitives.ReadInt32BigEndian(size)];
            await stream.ReadExactlyAsync(bytes).AsTask().WaitAsync(Soon);
            return (JsonObject)JsonNode.Parse(bytes)!;
        }
        async Task<SslStream> Login(string expected)
        {
            var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.IPv6Loopback, door.Port);
            var stream = new SslStream(new NetworkStream(socket, ownsSocket: true), false, (_, _, _, _) => true);
            await stream.AuthenticateAsClientAsync("Skyreach").WaitAsync(Soon);
            var challenge = await Read(stream);
            var hash = Base64Url.EncodeToString(stream.RemoteCertificate!.GetCertHash(HashAlgorithmName.SHA256));
            Assert.True(PhoneKeys.Verify(Host.PublicKey, challenge.Text("tlsProof")!, Encoding.UTF8.GetBytes("skyreach-resume-tls-v1\n" + hash)));
            var login = PhoneSignal.LoginBytes($"resume:[::1]:{door.Port}", challenge.Text("nonce")!, Phone.Id);
            await Write(stream, new JsonObject { ["type"] = "service.auth", ["id"] = Phone.Id, ["key"] = Phone.PublicKey, ["sig"] = Phone.Sign(login) }.ToJsonString());
            var ready = await Read(stream);
            Assert.Equal(expected, ready.Text("code") ?? ready.Text("host"));
            return stream;
        }

        using (await Login("unauthorized")) { }
        devices.Add(Paired);
        using (var forbidden = await Login(Host.Id))
        {
            await Write(forbidden, Hello(Phone, "near").Encode());
            await Assert.ThrowsAnyAsync<IOException>(() => Read(forbidden));
        }
        using var phone = await Login(Host.Id);
        using var caller = new Caller();
        var sdp = await caller.Description.Task.WaitAsync(Soon);
        _now = DateTime.UtcNow;
        await Write(phone, Offer(sdp, "resume").Encode());
        while (true)
        {
            var signal = PhoneSignal.Decode(await Read(phone))!;
            Assert.True(signal.IsSignedBy(Host.PublicKey));
            if (signal.Type != PhoneSignal.Answer) continue;
            Assert.NotNull(signal.Open()!["ipv6"]);
            caller.Connection.SetRemoteDescription(new() { Sdp = signal.Open()!.Text("sdp")!, Type = RtcDescriptionType.Answer });
            break;
        }
        using var peer = await connected.Task.WaitAsync(Soon);
        await caller.Open.Task.WaitAsync(Soon);
        link.Revoke(Phone.Id);
        using (await Login("revoked")) { }
    }

    /// <summary>Plays a phone that signs in at an address.</summary>
    private sealed class Walker : IDisposable
    {
        private readonly ClientWebSocket _socket = new();
        public string Host = "";
        public static async Task<Walker> SignIn(string address, PhoneKeys keys, string? place = null, string? origin = null, string? hostHeader = null)
        {
            var walker = new Walker();
            if (origin != null) walker._socket.Options.SetRequestHeader("Origin", origin);
            if (hostHeader != null) walker._socket.Options.SetRequestHeader("Host", hostHeader);
            await walker._socket.ConnectAsync(new($"ws://{address}{PhoneLanDoor.Path}"), CancellationToken.None).WaitAsync(Soon);
            var nonce = (string)(await walker.Read())!["nonce"]!;
            await walker.Write(new JsonObject { ["v"] = 1, ["type"] = "service.auth", ["id"] = keys.Id, ["key"] = keys.PublicKey, ["sig"] = keys.Sign(PhoneSignal.LoginBytes(place ?? address, nonce, keys.Id)) }.ToJsonString());
            walker.Host = (string?)(await walker.Read())?["host"] ?? "";
            return walker;
        }
        public Task Write(string text) => _socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None).WaitAsync(Soon);
        public async Task<JsonObject?> Read()
        {
            var buffer = new byte[40_000];
            var size = 0;
            try
            {
                while (true)
                {
                    var part = await _socket.ReceiveAsync(buffer.AsMemory(size), CancellationToken.None).AsTask().WaitAsync(Soon);
                    if (part.MessageType == WebSocketMessageType.Close) return null;
                    size += part.Count;
                    if (part.EndOfMessage) return (JsonObject)JsonNode.Parse(buffer.AsSpan(0, size))!;
                }
            }
            catch (WebSocketException) { return null; }
        }
        public async Task<PhoneSignal> Signal() => PhoneSignal.Decode((await Read())!)!;
        public void Dispose() => _socket.Dispose();
    }

    [Fact]
    public async Task APhoneIsPairedAndConnectedWithoutAnyService()
    {
        var devices = Devices();
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = System.Threading.Channels.Channel.CreateUnbounded<PairingRequest>();
        var gone = new TaskCompletionSource<PairingRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connected = new TaskCompletionSource<IPhonePeer>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var link = new PhoneLink(null, Host, devices, "PC", [new PhoneLanDoor(IPAddress.Loopback)]);
        link.StateChanged += () => { if (link.IsOpenInNetwork) open.TrySetResult(); };
        link.PairingRequested += request => asked.Writer.TryWrite(request);
        link.PairingWithdrawn += request => gone.TrySetResult(request);
        link.Connected += (_, peer, _) => connected.TrySetResult(peer);
        link.Start();
        await open.Task.WaitAsync(Soon);
        var pairing = link.StartPairing();
        var address = Assert.Single(pairing.Lan);
        Assert.Contains("lan=127.0.0.1%3A", pairing.ToUri());
        Assert.DoesNotContain("signal=", pairing.ToUri());

        // Web pages, foreign names and sign-ins that were meant for another place.
        await Assert.ThrowsAsync<WebSocketException>(() => Walker.SignIn(address, Phone, origin: "http://evil.example"));
        await Assert.ThrowsAsync<WebSocketException>(() => Walker.SignIn(address, Phone, hostHeader: "evil.example:" + address.Split(':')[1]));
        using (var relayed = await Walker.SignIn(address, Phone, place: "signal.example")) Assert.Equal("", relayed.Host);

        _now = DateTime.UtcNow;
        using var phone = await Walker.SignIn(address, Phone);
        Assert.Equal(Host.Id, phone.Host);
        await phone.Write((Offer(connection: "early") with { To = Phone.Id }).Encode());
        Assert.Equal("service.undeliverable", (string)(await phone.Read())!["type"]!);
        await phone.Write(Offer(connection: "early").Encode());
        Assert.Contains("unauthorized", (await phone.Signal()).Payload);

        // A phone that leaves before the user answers is not asked about any more.
        using (var shy = await Walker.SignIn(address, Phone))
        {
            await shy.Write(Hello(Phone, "shy").Encode());
            await shy.Signal();
            await shy.Write(Reveal(Phone, "shy").Encode());
            await asked.Reader.ReadAsync().AsTask().WaitAsync(Soon);
        }
        Assert.False(link.Answer(await gone.Task.WaitAsync(Soon), true));
        Assert.Empty(devices.All);

        link.StartPairing();
        await phone.Write(Hello(Phone, "near").Encode());
        var met = await phone.Signal();
        Assert.True(met.Type == PhoneSignal.PairNonce && met.IsSignedBy(Host.PublicKey));
        await phone.Write(Reveal(Phone, "near").Encode());
        var request = await asked.Reader.ReadAsync().AsTask().WaitAsync(Soon);
        Assert.Empty(devices.All);
        Assert.True(link.Answer(request, true));
        var accepted = await phone.Signal();
        Assert.True(accepted.Type == PhoneSignal.PairAccept && accepted.IsSignedBy(Host.PublicKey));
        Assert.Equal(address, (string?)accepted.Open()!["lan"]![0]);

        using var caller = new Caller();
        var offer = Offer(await caller.Description.Task.WaitAsync(Soon), "direct");
        await phone.Write(offer.Encode());
        _ = Task.Run(async () =>
        {
            while (await phone.Read() is { } json && PhoneSignal.Decode(json) is { } signal)
                if (signal.Type == PhoneSignal.Answer) caller.Connection.SetRemoteDescription(new() { Sdp = signal.Open()!.Text("sdp")!, Type = RtcDescriptionType.Answer });
                else if (signal.Open()!.Text("candidate") is { } candidate) caller.Connection.AddRemoteCandidate(new() { Content = candidate, Mid = "0" });
        });
        using var peer = await connected.Task.WaitAsync(Soon);
        await caller.Open.Task.WaitAsync(Soon);

        // The same offer again, now from another connection.
        using var again = await Walker.SignIn(address, Phone);
        await again.Write(offer.Encode());
        link.Revoke(Phone.Id);
        await Task.Delay(1100);
        await again.Write(Offer(connection: "late").Encode());
        Assert.Contains("revoked", (await again.Signal()).Payload);
    }

    [Theory]
    [InlineData("wss://signal.example/v1/signal", true), InlineData("ws://127.0.0.1:5480/v1/signal", true), InlineData("ws://signal.example/v1/signal", false)]
    [InlineData("https://signal.example", false), InlineData("wss://user@signal.example/", false), InlineData("", false)]
    public void TheServiceHasToBeEncrypted(string address, bool allowed) => Assert.Equal(allowed, PhoneSignal.ServiceAddress(address) != null);

    [Fact]
    public void LongMessagesAreSplitAndPutTogether()
    {
        var text = new JsonObject { ["text"] = string.Concat(Enumerable.Repeat("直连。", 30_000)) }.ToJsonString(PhoneJson.Options);
        var frames = PhoneFrames.Split(text)!;
        Assert.True(frames.Count > 1 && frames.All(f => f.Length <= PhoneFrames.LongestFrame));
        var reader = new PhoneFrames();
        Assert.All(frames.SkipLast(1), f => Assert.Null(reader.Add(f)));
        Assert.Equal(text, reader.Add(frames[^1])!.ToJsonString(PhoneJson.Options));
        Assert.Throws<InvalidDataException>(() => reader.Add(frames[1]));
        Assert.Throws<InvalidDataException>(() => reader.Add("[]"));
        Assert.Null(PhoneFrames.Split(new string('a', PhoneFrames.LongestMessage + 1)));
    }

    [Fact]
    public void TheKeyOfThisPcIsProtectedAndStays()
    {
        var path = Path.Combine(_folder, "phone-identity.json");
        var keys = PhoneKeys.Load(path)!;
        Assert.Equal(keys.Id, PhoneKeys.Load(path)!.Id);
        // A damaged file must not silently become another PC.
        File.WriteAllText(path, "{}");
        try { Assert.NotEqual(keys.Id, PhoneKeys.Load(path)?.Id); }
        catch (System.Text.Json.JsonException) { }
    }

    // ---- The conversation

    private sealed class Desk : IPhoneDesk, IPhoneSpeech
    {
        public List<PhoneMessage> Messages = [];
        public List<(PhoneOrigin Origin, string Text)> Sent = [];
        public string? Problem;
        public JsonObject TurnNow = new() { ["state"] = "idle" };
        public List<string> Board = [];
        public JsonArray Projects = [];
        public List<string> Asked = [];
        public Func<string?>? Answer;
        public PhoneView Look() => new([.. Messages], false, [.. Board.Select(t => (t, new JsonObject { ["id"] = t, ["title"] = t, ["stage"] = "queued" }))],
            new() { ["agents"] = new JsonArray() }, (JsonObject)TurnNow.DeepClone(), []) { Projects = (JsonArray)Projects.DeepClone() };
        private string? Ask(string what) { Asked.Add(what); return Answer?.Invoke(); }
        public string? PauseQueue(string project, bool paused) => Ask($"pause {project} {paused}");
        public string? MoveTask(string project, string id, string neighbor, bool after) => Ask($"move {project} {id} {neighbor} {after}");
        public string? SelectDraft(string id, string field, string value) => Ask($"select {id} {field} {value}");
        public (IReadOnlyList<PhoneMessage>, bool)? History(string beforeId, int limit) => null;
        public JsonObject? TaskDetail(string id) => null;
        public string? Send(PhoneOrigin origin, string text)
        {
            if (Problem == null) Sent.Add((origin, text));
            return Problem;
        }
        public string? StopReply() => null;
        public string? Continue(string noticeId) => null;
        public string? DismissNotice(string noticeId) => null;
        public string? TaskAction(string id, string action) => null;
        public string? HandOffTask(string id, string choice) => "not_found";
        public void ClearTasks(IReadOnlyList<string> ids) { }
        public string? Select(string agent, string model, string? effort) => null;
        public IPhoneSpeech CreateSpeech(string device) => this;
        public string AudioEpoch => "route";
        public JsonObject? Scenes { get; private set; }
        public string? SceneAction(JsonObject action) { Scenes = action.DeepClone().AsObject(); return null; }
        public JsonObject? AudioChoices { get; private set; }
        public void NegotiateAudio(JsonObject? edits) => AudioChoices = edits;
        public string? ApplyAudio(JsonObject edits) { AudioChoices = edits; return null; }
        public bool CanListen => true;
        public bool CanFreeMic { get; set; }
        public bool FreeMicOn { get; private set; }
        public string? SetFreeMic(bool on)
        {
            if (on && !CanFreeMic) return "unavailable";
            FreeMicOn = on;
            return null;
        }
        public bool CanRead => true;
        public bool ReadAloud { get; set; }
        public IPhonePeer? Peer
        {
            get;
            set { field = value; if (value == null) FreeMicOn = false; }
        }
        public string? Start(string turn) => null;
        public string? Stop(string turn, bool commit) => null;
        public void StopReading() { }
        public readonly List<string> States = [];
        public void ReportState(PhoneState state) => States.Add(state.Full);
        public JsonObject Voice => new() { ["state"] = "idle" };
        public JsonObject Speech => [];
        public event Action? Changed { add { } remove { } }
        public void Dispose() { }
    }

    private sealed class Peer : IPhonePeer
    {
        public readonly List<JsonObject> Got = [];
        public bool Closed;
        public void Send(string frame) => Got.Add((JsonObject)JsonNode.Parse(frame)!);
        public void SendAudio(ReadOnlySpan<byte> opus, uint timestamp, bool first, int queuedMs = 0) { }
        public event Action<DecodedAudio>? Audio { add { } remove { } }
        public event Action<string>? Received;
        event Action? IPhonePeer.Closed { add { } remove { } }
        public void Say(string type, string id, JsonObject? data = null) => Received?.Invoke(new JsonObject { ["v"] = 1, ["id"] = id, ["type"] = type, ["at"] = "2026-12-27T03:00:00.000Z", ["data"] = data }.ToJsonString());
        public IEnumerable<string> Types => Got.Select(g => (string)g["type"]!);
        public JsonObject Last(string type) => Got.Last(g => (string)g["type"]! == type);
        public void Dispose() => Closed = true;
    }

    private static PhoneMessage Message(string id, string text, string status = "complete") => new(id, text, status, new() { ["role"] = "assistant" });

    private Peer Connect(PhoneSession session, string? stream = null, long? last = null, string? device = null)
    {
        var peer = new Peer();
        session.Attach(peer);
        peer.Say("hello", "h", new() { ["deviceId"] = device ?? Phone.Id, ["stream"] = stream, ["lastSeq"] = last });
        return peer;
    }

    [Fact]
    public void ThePhoneStateIsPassedOnAndChangesNothing()
    {
        var desk = new Desk { CanFreeMic = true };
        using var session = new PhoneSession(Phone.Id, "PC", desk, action => action(), () => _now);
        var peer = Connect(session);
        peer.Say("options.set", "on", new() { ["freeMic"] = true });
        // Without "audioEpoch", also right after the audio has moved.
        peer.Say("options.set", "p1", new() { ["phoneState"] = new JsonObject { ["foreground"] = false, ["power"] = true, ["mic"] = "held" } });
        Assert.Equal("p1", (string)peer.Last("ack")["replyTo"]!);
        Assert.Equal(["app=background power=on mic=held hold=unlimited"], desk.States);
        Assert.True(desk.FreeMicOn);
        // Not an object, and a phone that sends none: as before.
        peer.Say("options.set", "p2", new() { ["phoneState"] = "held" });
        peer.Say("options.set", "p3", new() { ["freeMic"] = false });
        Assert.Equal("p3", (string)peer.Last("ack")["replyTo"]!);
        Assert.Single(desk.States);
        Assert.False(desk.FreeMicOn || peer.Closed);
        Assert.DoesNotContain("error", peer.Types);
    }

    [Fact]
    public void AudioEditsAreNegotiatedOnlyAfterThePairedDeviceMatches()
    {
        var desk = new Desk();
        using var session = new PhoneSession(Phone.Id, "PC", desk, action => action(), () => _now);
        Peer HelloFrom(string device)
        {
            var peer = new Peer();
            session.Attach(peer);
            peer.Say("hello", "start", new()
            {
                ["app"] = "skyreach-client/2", ["deviceId"] = device, ["platform"] = "iOS",
                ["audioChoices"] = new JsonObject { ["seen"] = 1 }
            });
            return peer;
        }
        var wrong = HelloFrom("not-paired");
        Assert.True(wrong.Closed);
        Assert.Null(desk.AudioChoices);
        var current = HelloFrom(Phone.Id);
        Assert.Contains("audioChoices", current.Last("welcome")["data"]!["capabilities"]!.ToJsonString());
        Assert.Equal(1, (int)current.Last("snapshot")["data"]!["options"]!["audioChoices"]!["seen"]!);
        current.Say("options.set", "stale", new() { ["audioEpoch"] = "old", ["scene"] = new JsonObject { ["target"] = "pc" } });
        Assert.Null(desk.Scenes);
        current.Say("options.set", "pick", new() { ["audioEpoch"] = "route", ["scene"] = new JsonObject { ["target"] = "hybrid" } });
        Assert.Equal("hybrid", (string?)current.Last("options.changed")["data"]!["scenes"]!["target"]);
        current.Say("options.set", "edit", new() { ["audioChoices"] = new JsonObject { ["seen"] = 2 } });
        Assert.Equal(2, (int)current.Last("options.changed")["data"]!["audioChoices"]!["seen"]!);
        session.Detach(null);
        current.Say("options.set", "old", new() { ["audioChoices"] = new JsonObject { ["seen"] = 3 } });
        Assert.Equal(2, (int)desk.AudioChoices!["seen"]!);
    }

    private static JsonArray Queue(bool paused) => [new JsonObject { ["key"] = "k", ["name"] = "Empty", ["paused"] = paused, ["canPause"] = true }];

    [Fact]
    public void QueuesAndDraftsAreOnlyForAPhoneThatCanShowThem()
    {
        var desk = new Desk { Board = ["a", "b"], Projects = Queue(true) };
        using var session = new PhoneSession(Phone.Id, "PC", desk, action => action(), () => _now);
        var peer = new Peer();
        session.Attach(peer);
        // Nobody has said hello yet, and then somebody else does.
        peer.Say("queue.pause", "early", new() { ["projectKey"] = "k", ["paused"] = false });
        Assert.Equal("bad_message", (string?)peer.Last("error")["data"]!["code"]);
        peer = Connect(session, device: "not-paired");
        peer.Say("queue.pause", "foreign", new() { ["projectKey"] = "k", ["paused"] = false });
        Assert.Empty(desk.Asked);
        // An older app.
        peer = Connect(session);
        Assert.DoesNotContain("queuePause", peer.Last("welcome").ToJsonString());
        Assert.DoesNotContain("taskMarkRead", peer.Last("welcome").ToJsonString());
        peer.Say("task.action", "old-read", new() { ["taskId"] = "a", ["action"] = "markRead" });
        Assert.Equal("unavailable", (string?)peer.Last("error")["data"]!["code"]);
        foreach (var type in new[] { "queue.pause", "queue.move", "draft.select" })
        {
            peer.Say(type, "old-" + type, new() { ["projectKey"] = "k", ["paused"] = false });
            Assert.Equal("unavailable", (string?)peer.Last("error")["data"]!["code"]);
        }
        (desk.Board, desk.Projects) = (["b", "a"], Queue(false));
        session.Tick();
        Assert.DoesNotContain("board.changed", peer.Types);
        Assert.Empty(desk.Asked);
    }

    [Fact]
    public void AQueueChangeIsToldBeforeItsAnswerAndAgainAfterABreak()
    {
        var desk = new Desk { Board = ["a", "b"], Projects = Queue(true) };
        using var session = new PhoneSession(Phone.Id, "PC", desk, action => action(), () => _now);
        Peer Hello(string? stream = null, long? last = null)
        {
            var peer = new Peer();
            session.Attach(peer);
            peer.Say("hello", "h", new() { ["deviceId"] = Phone.Id, ["board"] = true, ["stream"] = stream, ["lastSeq"] = last });
            return peer;
        }
        var peer = Hello();
        var capabilities = peer.Last("welcome")["data"]!["capabilities"]!.AsArray().Select(c => (string)c!).ToList();
        Assert.Empty(new[] { "queuePause", "queueMove", "draftAssignment" }.Except(capabilities));
        // A paused project without a single task is there as well.
        Assert.True((bool)peer.Last("snapshot")["data"]!["projects"]![0]!["paused"]!);

        desk.Answer = () => { desk.Projects = Queue(false); return null; };
        peer.Say("queue.pause", "p", new() { ["projectKey"] = "k", ["paused"] = false });
        Assert.Equal(["board.changed", "ack"], peer.Types.TakeLast(2));
        Assert.False((bool)peer.Last("board.changed")["data"]!["projects"]![0]!["paused"]!);
        desk.Answer = () => { desk.Board = ["b", "a"]; return null; };
        peer.Say("queue.move", "m", new() { ["projectKey"] = "k", ["taskId"] = "b", ["relative"] = "a", ["after"] = false });
        Assert.Equal(["board.changed", "ack"], peer.Types.TakeLast(2));
        Assert.Equal(["b", "a"], peer.Last("board.changed")["data"]!["order"]!.AsArray().Select(i => (string)i!));
        // What made it impossible comes before the refusal.
        desk.Answer = () => { desk.Board = ["b"]; return "conflict"; };
        peer.Say("queue.move", "late", new() { ["projectKey"] = "k", ["taskId"] = "b", ["relative"] = "a", ["after"] = true });
        Assert.Equal(["task.removed", "error"], peer.Types.TakeLast(2));
        desk.Answer = null;
        peer.Say("draft.select", "d", new() { ["taskId"] = "b", ["field"] = "effort", ["value"] = "" });
        Assert.Equal(["pause k False", "move k b a False", "move k b a True", "select b effort "], desk.Asked);
        // The same message again is answered and not carried out again.
        peer.Say("queue.move", "m", new() { ["projectKey"] = "k", ["taskId"] = "b", ["relative"] = "a", ["after"] = false });
        Assert.Equal(("ack", "m", 4), (peer.Types.Last(), (string)peer.Got[^1]["replyTo"]!, desk.Asked.Count));

        foreach (var (type, data) in new (string, JsonObject)[]
        {
            ("queue.pause", new() { ["projectKey"] = "k" }), ("queue.pause", new() { ["projectKey"] = "k", ["paused"] = "yes" }),
            ("queue.move", new() { ["projectKey"] = "k", ["taskId"] = "b", ["relative"] = "a" }), ("queue.move", new() { ["taskId"] = "b", ["relative"] = "a", ["after"] = true }),
            ("draft.select", new() { ["taskId"] = "b", ["field"] = "project", ["value"] = "x" }), ("draft.select", new() { ["taskId"] = "b", ["field"] = "effort" })
        })
        {
            peer.Say(type, Guid.NewGuid().ToString("N"), data);
            Assert.Equal("bad_message", (string?)peer.Last("error")["data"]!["code"]);
        }
        Assert.Equal(4, desk.Asked.Count);

        // Only what has changed meanwhile, and the whole board when the phone knows too little.
        var (stream, seen) = ((string)peer.Got[0]["data"]!["stream"]!, (long)peer.Got.Last(g => g["seq"] != null)["seq"]!);
        session.Detach(null);
        (desk.Board, desk.Projects) = (["c", "b"], Queue(true));
        peer = Hello(stream, seen);
        Assert.Equal(["welcome", "task.changed", "board.changed"], peer.Types);
        Assert.Equal(["c", "b"], peer.Last("board.changed")["data"]!["order"]!.AsArray().Select(i => (string)i!));
        Assert.Equal(["welcome", "snapshot"], Hello("old", 1).Types);
    }

    [Fact]
    public void CorrectedUserMessageIsSentAgainWithTheSameId()
    {
        var user = new PhoneMessage("v", "AB store", "complete", new() { ["role"] = "user" });
        var desk = new Desk { Messages = [user, Message("2", "OK")] };
        using var session = new PhoneSession(Phone.Id, "PC", desk, action => action(), () => _now);
        var peer = Connect(session);
        desk.Messages[0] = user with { Text = "App Store" };
        session.Tick();
        var update = peer.Last("message.added")["data"]!["message"]!;
        Assert.Equal(("v", "App Store"), ((string)update["id"]!, (string)update["text"]!));
    }

    [Fact]
    public void APhoneSeesTheConversationAndGoesOnAfterABreak()
    {
        var desk = new Desk { Messages = [Message("1", "Hello")] };
        using var session = new PhoneSession(Phone.Id, "PC", desk, action => action(), () => _now);
        var peer = Connect(session);
        Assert.Equal(["welcome", "snapshot"], peer.Types);
        var stream = (string)peer.Got[0]["data"]!["stream"]!;

        desk.Messages.Add(Message("2", "Th", "streaming"));
        session.Tick();
        desk.Messages[1] = Message("2", "This", "streaming");
        session.Tick();
        Assert.Equal(("reply.delta", "is"), ((string)peer.Got[^1]["type"]!, (string)peer.Got[^1]["data"]!["text"]!));
        var seen = (long)peer.Got[^1]["seq"]!;
        session.Detach(null);
        Assert.True(peer.Closed);
        Assert.Null(desk.Peer);
        desk.Messages[1] = Message("2", "This works.");

        // Only what it missed.
        peer = Connect(session, stream, seen);
        Assert.Same(peer, desk.Peer);
        Assert.Equal(["welcome", "reply.ended"], peer.Types);
        Assert.Equal((true, seen + 1), ((bool)peer.Got[0]["data"]!["resumed"]!, (long)peer.Got[1]["seq"]!));
        // Another conversation is told as a whole, and so is one from before a restart of this PC.
        desk.Messages = [Message("x", "New")];
        session.Tick();
        Assert.Equal("snapshot", peer.Types.Last());
        Assert.Equal(["welcome", "snapshot"], Connect(session, "old", 3).Types);
        Assert.Contains("bye", peer.Types);
    }

    [Fact]
    public void FreeMicIsOptInAndNeverFollowsAReconnectedPhone()
    {
        var desk = new Desk { CanFreeMic = true };
        using var session = new PhoneSession(Phone.Id, "PC", desk, a => a());
        var peer = Connect(session);
        Assert.Contains("freeMic", peer.Got[0].ToJsonString());
        peer.Say("options.set", "on", new() { ["freeMic"] = true });
        Assert.True(desk.FreeMicOn);
        Assert.True((bool)peer.Last("options.changed")["data"]!["freeMic"]!);
        peer.Say("options.set", "off", new() { ["freeMic"] = false });
        Assert.False(desk.FreeMicOn);
        peer.Say("options.set", "again", new() { ["freeMic"] = true });
        session.Detach(null);
        Connect(session);
        Assert.False(desk.FreeMicOn);
    }

    [Fact]
    public void AMessageThatIsSentAgainIsCarriedOutOnce()
    {
        var desk = new Desk();
        using var session = new PhoneSession(Phone.Id, "PC", desk, action => action(), () => _now);
        var peer = Connect(session);
        peer.Say("message.send", "m1", new() { ["text"] = "Hello" });
        session.Detach(null);
        peer = Connect(session);
        peer.Say("message.send", "m1", new() { ["text"] = "Hello" });
        Assert.Equal((Phone.Id, "m1", "Hello"), (Assert.Single(desk.Sent).Origin.Device, desk.Sent[0].Origin.ClientId, desk.Sent[0].Text));
        Assert.Equal("m1", (string?)peer.Last("ack")["replyTo"]);

        desk.Problem = "busy";
        peer.Say("message.send", "m2", new() { ["text"] = "Now" });
        Assert.Equal("busy", (string?)peer.Last("error")["data"]!["code"]);
        session.TellFailed("m1", "agent_error");
        Assert.Equal("m1", (string?)peer.Last("message.failed")["data"]!["clientId"]);
        // What this PC does not let a phone do.
        peer.Say("options.set", "o1", new() { ["freeMic"] = true });
        Assert.Equal("unavailable", (string?)peer.Last("error")["data"]!["code"]);
        for (var i = 0; i < 60; i++) peer.Say("reply.stop", $"s{i}");
        Assert.Equal("rate_limited", (string?)peer.Last("error")["data"]!["code"]);
    }

    [Fact]
    public void WifiProbeKeepsCurrentPeerUntilVerifiedHello()
    {
        using var session = new PhoneSession(Phone.Id, "PC", new Desk(), action => action(), () => _now);
        var original = Connect(session);
        var candidate = new Peer();
        session.Attach(candidate);
        candidate.Say("ping", "probe");
        Assert.Equal("probe", (string?)candidate.Last("pong")["replyTo"]);
        Assert.False(original.Closed);
        _now += TimeSpan.FromSeconds(16);
        session.Tick();
        Assert.True(candidate.Closed);
        original.Say("ping", "still-live");
        Assert.Equal("still-live", (string?)original.Last("pong")["replyTo"]);
        var replacement = Connect(session, (string?)original.Last("welcome")["data"]!["stream"], 0);
        Assert.True(original.Closed);
        Assert.True((bool)replacement.Last("welcome")["data"]!["resumed"]!);
    }

    [Fact]
    public void AConfusedOrSilentPhoneIsDisconnected()
    {
        using var session = new PhoneSession(Phone.Id, "PC", new Desk(), action => action(), () => _now);
        Assert.True(Connect(session, device: Host.Id).Closed);
        var peer = Connect(session);
        for (var i = 0; i < 3; i++) peer.Say("something", $"b{i}", null);
        Assert.False(peer.Closed);
        session.Attach(peer = new Peer());
        for (var i = 0; i < 3; i++) peer.Say("message.send", $"c{i}");
        // Nothing before the greeting.
        Assert.True(peer.Closed);
        peer = Connect(session);
        _now += TimeSpan.FromSeconds(46);
        session.Tick();
        Assert.True(peer.Closed);
        Assert.False(session.IsConnected);
    }

    // ---- The real connection, on this PC only

    /// <summary>Plays the phone with the same library.</summary>
    private sealed class Caller : IDisposable
    {
        public readonly RtcPeerConnection Connection = new(new RtcPeerConfiguration { DisableAutoNegotiation = true });
        public readonly TaskCompletionSource<string> Description = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<string> Text = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly DataChannelDotnet.IRtcDataChannel Channel;
        public readonly DataChannelDotnet.IRtcTrack Track;
        public int Packets;

        public Caller()
        {
            Connection.OnGatheringStateChange += (_, state) => { if (state == rtcGatheringState.RTC_GATHERING_COMPLETE) Task.Run(() => Description.TrySetResult(Connection.LocalDescription!)); };
            Track = Connection.CreateTrack(new() { Direction = rtcDirection.RTC_DIRECTION_SENDRECV, Codec = rtcCodec.RTC_CODEC_OPUS, PayloadType = 111, Ssrc = 7, Mid = "0", Name = "a", Msid = "a", TrackId = "a" });
            Track.OnBinaryReceivedSafe += (_, _) => Interlocked.Increment(ref Packets);
            Channel = Connection.CreateDataChannel(new() { Label = PhonePeer.ChannelName });
            Channel.OnOpen += _ => Open.TrySetResult();
            Channel.OnTextReceivedSafe += (_, message) => Text.TrySetResult(message.Text);
            Connection.SetLocalDescription(RtcDescriptionType.Offer);
        }
        public void Dispose() { Track.Dispose(); Channel.Dispose(); Connection.Dispose(); }
    }

    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(15);

    private static async Task<(PhonePeer Peer, Task<string> Answer)> Answering(Caller caller, Action<PhonePeer> wire)
    {
        var peer = new PhonePeer([], await caller.Description.Task.WaitAsync(Soon));
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Answered += sdp => answer.TrySetResult(sdp);
        peer.CandidateFound += (candidate, mid) => { if (candidate != null) _ = answer.Task.ContinueWith(_ => caller.Connection.AddRemoteCandidate(new() { Content = candidate, Mid = mid ?? "" }), TaskScheduler.Default); };
        wire(peer);
        peer.Start();
        return (peer, answer.Task);
    }

    [Fact]
    public void PhoneEchoCancellationRequiresAReferenceForEachTrack()
    {
        var phone = new PhoneMicrophone(deliver => new Voice(deliver));
        using var listener = phone.Listen("", _ => { }, _ => { });
        Assert.False(listener.CancelsEcho);
        phone.Feed(new(1, 0, 0, [0.2f]));
        Assert.True(listener.CancelsEcho);
        phone.Forget();
        using var next = phone.Listen("", _ => { }, _ => { });
        Assert.False(next.CancelsEcho);
    }

    private sealed class Voice(Action<float[]> deliver) : IPhoneVoice
    {
        public bool CancelsEcho { get; private set; }
        public void Add(DecodedAudio block) { CancelsEcho = true; deliver(block.Samples); }
        public void Finish() { }
        public void Dispose() { }
    }

    [Fact]
    public void ANewPhoneRecordingCanDistinguishMissingSilentAndAudibleSamples()
    {
        var microphone = new PhoneMicrophone();
        using var empty = microphone.Start("");
        Assert.Empty(empty.Stop());
        using var quiet = microphone.Start("");
        microphone.Feed(new(1, 0, 0, new float[320]));
        Assert.Null(Skyreach.Core.Voice.VoiceMessage.Encode(quiet.Stop()));
        using var speech = microphone.Start("");
        microphone.Feed(new(1, 960, 0, Enumerable.Repeat(0.1f, 3200).ToArray()));
        Assert.NotNull(Skyreach.Core.Voice.VoiceMessage.Encode(speech.Stop()));
    }

    [Fact]
    public void UplinkTimingDistinguishesMissingPacketsFromAQueuedWorker()
    {
        var stats = new PhoneAudioStats("up");
        const long ms = TimeSpan.TicksPerMillisecond;
        stats.Arrived(100 * ms);
        stats.Add(1, 0, [0xf8, 0xff, 0xfe], 100 * ms, dispatch: 2 * ms);
        stats.Arrived(180 * ms);
        stats.Add(1, 960, [0xf8, 0xff, 0xfe], 180 * ms, dispatch: 35 * ms);
        Assert.Contains("max_gap_ms=80 ", stats.Summary);
        Assert.Contains("max_dispatch_ms=35 ", stats.Summary);
        Assert.Equal("callback_age_ms=2000 processed_packet_age_ms=2000", stats.Timing(2180 * ms));
        stats.Report();
        stats.Arrived(2190 * ms);
        Assert.Equal("callback_age_ms=10 processed_packet_age_ms=2020", stats.Timing(2200 * ms));
    }

    [Fact]
    public void OpusStatsReadThePacketChannelsAndExcludePlaybackPauses()
    {
        var stats = new PhoneAudioStats("down");
        stats.Add(1, 0, [0xf8, 0xff, 0xfe], 1000000, queuedMs: 45);
        stats.Add(1, 960, [0xfc, 0xff, 0xfe], 1250000, dispatch: 50000);
        stats.Add(1, 96000, [0xf8, 0xff, 0xfe], 21000000, first: true);
        stats.Add(1, 0, [0xff], 21200000);
        Assert.Contains("packets=3 mono=2 stereo=1 invalid=1 payload_bytes=9 audio_ms=60", stats.Summary);
        Assert.Contains("max_gap_ms=25 jitter_ms=0.0 max_dispatch_ms=5 max_mix_queue_ms=45", stats.Summary);
    }

    [Theory]
    [InlineData(null, 32000)]
    [InlineData("24", 24000)]
    [InlineData("28", 28000)]
    [InlineData("12", 32000)]
    [InlineData("64", 32000)]
    public void OpusUplinkExperimentIsBounded(string? setting, int rate) =>
        Assert.Equal($"stereo=0;sprop-stereo=0;maxaveragebitrate={rate};useinbandfec=1", PhonePeer.OpusProfile(setting));

    [Fact]
    public async Task VirtualMicUsesTheEncryptedAudioTrackWithoutAPlaybackStream()
    {
        using var caller = new Caller();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource<(uint Source, uint Timestamp, byte[] Payload, long Arrival)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (peer, answer) = await Answering(caller, p =>
        {
            p.Opened += () => opened.TrySetResult();
            p.Uplink += (source, time, data, arrival) => received.TrySetResult((source, time, data, arrival));
        });
        using (peer)
        {
            var sdp = await answer.WaitAsync(Soon);
            Assert.Contains(PhonePeer.OpusProfile(Environment.GetEnvironmentVariable("SKYREACH_PHONE_UPLINK_KBPS")), sdp);
            caller.Connection.SetRemoteDescription(new() { Sdp = sdp, Type = RtcDescriptionType.Answer });
            await Task.WhenAll(opened.Task, caller.Open.Task).WaitAsync(Soon);
            Assert.DoesNotContain("relay", peer.Path);
            for (byte i = 0; i < 50 && !received.Task.IsCompleted; i++)
            {
                byte[] packet = [0x80, 111, 0, i, 0x11, 0x22, 0x33, i, 0, 0, 0, 7, 0xf8, 0xff, 0xfe];
                caller.Track.Write(packet);
                await Task.Delay(20);
            }
            var frame = await received.Task.WaitAsync(Soon);
            Assert.InRange(frame.Arrival, 1, System.Diagnostics.Stopwatch.GetElapsedTime(0).Ticks);
            Assert.Equal(7u, frame.Source);
            Assert.Equal(0x112233u, frame.Timestamp >> 8);
            Assert.Equal(new byte[] { 0xf8, 0xff, 0xfe }, frame.Payload);
            Assert.True(peer.AudioCounts is { Received: > 0, Decoded: 0, Sent: 0 });
            Assert.Equal(0, Volatile.Read(ref caller.Packets));
        }
    }

    [Fact]
    public async Task TextAndSoundGoBothWaysDirectly()
    {
        using var caller = new Caller();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var text = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loudest = 0f;
        var (peer, answer) = await Answering(caller, p =>
        {
            p.Opened += () => opened.TrySetResult();
            p.Received += message => text.TrySetResult(message);
            p.Audio += block => { loudest = Math.Max(loudest, block.Samples.Max()); if (loudest > 0.2f) heard.TrySetResult(); };
        });
        using (peer)
        {
            caller.Connection.SetRemoteDescription(new() { Sdp = await answer.WaitAsync(Soon), Type = RtcDescriptionType.Answer });
            await Task.WhenAll(opened.Task, caller.Open.Task).WaitAsync(Soon);
            Assert.DoesNotContain("relay", peer.Path);
            caller.Channel.Send("up");
            peer.Send("down");
            Assert.Equal(("up", "down"), (await text.Task.WaitAsync(Soon), await caller.Text.Task.WaitAsync(Soon)));

            var encoder = OpusCodecFactory.CreateEncoder(48_000, 1, OpusApplication.OPUS_APPLICATION_VOIP);
            var opus = new byte[1500];
            for (var i = 0; i < 100 && !(heard.Task.IsCompleted && Volatile.Read(ref caller.Packets) > 5); i++)
            {
                var tone = Enumerable.Range(i * 960, 960).Select(n => 0.5f * MathF.Sin(n * 2 * MathF.PI * 440 / 48_000)).ToArray();
                var size = encoder.Encode(tone, 960, opus, opus.Length);
                byte[] packet = [0x80, 111, (byte)(i >> 8), (byte)i, .. BitConverter.GetBytes((uint)i * 960).Reverse(), 0, 0, 0, 7, .. opus.AsSpan(0, size)];
                caller.Track.Write(packet);
                peer.SendAudio(opus.AsSpan(0, size), (uint)i * 960, i == 0);
                await Task.Delay(20);
            }
            await heard.Task.WaitAsync(Soon);
            Assert.True(peer.AudioCounts is { Received: > 0, Decoded: > 0, Sent: > 0, Dropped: 0 });
            Assert.True(Volatile.Read(ref caller.Packets) > 5);
        }
    }

    /// <summary>A phone says hello as soon as the channel is open, which is before the busy UI thread takes the connection over.</summary>
    [Fact]
    public async Task NothingIsLostBeforeSomebodyListens()
    {
        using var caller = new Caller();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (peer, answer) = await Answering(caller, p => p.Opened += () => opened.TrySetResult());
        using (peer)
        {
            caller.Connection.SetRemoteDescription(new() { Sdp = await answer.WaitAsync(Soon), Type = RtcDescriptionType.Answer });
            await Task.WhenAll(opened.Task, caller.Open.Task).WaitAsync(Soon);
            caller.Channel.Send("first");
            caller.Channel.Send("second");
            await Task.Delay(500);
            var heard = System.Threading.Channels.Channel.CreateUnbounded<string>();
            peer.Received += text => heard.Writer.TryWrite(text);
            caller.Channel.Send("third");
            foreach (var text in new[] { "first", "second", "third" }) Assert.Equal(text, await heard.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

            caller.Connection.Dispose();
            await Task.Delay(500);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            peer.Closed += () => closed.TrySetResult();
            await closed.Task.WaitAsync(Soon);
        }
    }

    /// <summary>Whoever sits between both ends has another certificate than the signed one.</summary>
    [Fact]
    public async Task AnotherCertificateThanTheSignedOneIsRefused()
    {
        using var caller = new Caller();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = false;
        var real = await caller.Description.Task.WaitAsync(Soon);
        var line = real.Split('\n').First(l => l.StartsWith("a=fingerprint:", StringComparison.Ordinal)).Trim();
        var peer = new PhonePeer([], real.Replace(line, "a=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("AB", 32))));
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Answered += sdp => answer.TrySetResult(sdp);
        peer.CandidateFound += (candidate, mid) => { if (candidate != null) _ = answer.Task.ContinueWith(_ => caller.Connection.AddRemoteCandidate(new() { Content = candidate, Mid = mid ?? "" }), TaskScheduler.Default); };
        peer.Opened += () => opened = true;
        peer.Closed += () => closed.TrySetResult();
        peer.Start();
        using (peer)
        {
            caller.Connection.SetRemoteDescription(new() { Sdp = await answer.Task.WaitAsync(Soon), Type = RtcDescriptionType.Answer });
            await closed.Task.WaitAsync(Soon);
            Assert.False(opened);
        }
    }
}

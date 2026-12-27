using System.Text.Json.Nodes;
using Concentus;
using Concentus.Enums;
using DataChannelDotnet.Bindings;
using DataChannelDotnet.Data;
using DataChannelDotnet.Impl;
using Skyreach.Core.Phone;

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
    private PhoneGate Gate(PhoneDevices devices) => new(Host.Id, devices, () => _now);

    [Fact]
    public void KeysAndProofsAreWhatTheAppForPhonesComputes()
    {
        Assert.Equal("A6EHv_POEL4dcN0Y50vAmWfk1jCbpQ1fHdyGZBJVMbg", Host.PublicKey);
        var pairing = new PhonePairing(Host.Id, "PC", Host.PublicKey, "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8", new("wss://signal.example/v1/signal"), _now.AddMinutes(5));
        var example = string.Join('\n', Host.Id, Phone.Id, PhoneKeys.Short(Phone.Id), pairing.Proof(Phone.Id, Phone.PublicKey),
            new PhoneSignal("offer", "c1", Phone.Id, Host.Id, "2026-12-27T03:00:00.000Z", "{\"sdp\":\"v=0\"}", "") is var signal ? Phone.Sign(signal.SignedBytes) : "");
        Assert.Equal(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "phone-example.txt")).ReplaceLineEndings("\n").Trim(), example);
    }

    [Fact]
    public void OnlyAPairedPhoneConnectsAndNothingWorksTwice()
    {
        var devices = Devices();
        var gate = Gate(devices);
        Assert.Equal("unauthorized", Assert.IsType<GateDecision.Refuse>(gate.Decide(Offer())).Code);
        // The same sender is not answered all the time.
        Assert.IsType<GateDecision.Ignore>(gate.Decide(Offer()));

        devices.Add(Paired);
        Assert.Equal(Phone.Id, Assert.IsType<GateDecision.Connect>(gate.Decide(Offer())).Phone.Id);
        Assert.Equal("used before", Assert.IsType<GateDecision.Ignore>(gate.Decide(Offer())).Reason);
        Assert.IsType<GateDecision.Connect>(gate.Decide(Offer(connection: "c2")));
        var old = Offer(connection: "c3");
        _now += PhoneSignal.LongestSkew + TimeSpan.FromSeconds(1);
        Assert.Equal("clock_skew", Assert.IsType<GateDecision.Refuse>(gate.Decide(old)).Code);

        // After a restart it is known who was taken away.
        devices.Revoke(Phone.Id);
        _now += TimeSpan.FromSeconds(5);
        Assert.Equal("revoked", Assert.IsType<GateDecision.Refuse>(Gate(Devices()).Decide(Offer(connection: "c4"))).Code);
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
        }) Assert.Equal("wrong signature", Assert.IsType<GateDecision.Ignore>(gate.Decide(changed)).Reason);
        Assert.IsType<GateDecision.Ignore>(gate.Decide(offer with { To = stranger.Id }));

        var relay = "candidate:1 1 UDP 1 203.0.113.1 5000 typ relay raddr 0.0.0.0 rport 0";
        Assert.Equal("bad_message", Assert.IsType<GateDecision.Refuse>(gate.Decide(Offer(Sdp + "a=" + relay + "\r\n", "c5"))).Code);
        _now += TimeSpan.FromSeconds(2);
        Assert.Equal("bad_message", Assert.IsType<GateDecision.Refuse>(gate.Decide(Offer(Sdp + "a=fingerprint:sha-256 CC:DD\r\n", "c6"))).Code);
        Assert.IsType<GateDecision.Ignore>(gate.Decide(PhoneSignal.Create(Phone, Host.Id, "c1", PhoneSignal.Candidate, new() { ["candidate"] = relay }, _now)));
        Assert.IsType<GateDecision.AddCandidate>(gate.Decide(PhoneSignal.Create(Phone, Host.Id, "c1", PhoneSignal.Candidate, new() { ["candidate"] = relay.Replace("relay", "host") }, _now)));
    }

    [Fact]
    public void ACodeOnTheScreenWorksOnceAndOnlyForWhoReadIt()
    {
        var gate = Gate(Devices());
        PhoneSignal Ask(PhonePairing code, PhoneKeys from, string connection, string? proof = null) => PhoneSignal.Create(from, Host.Id, connection, PhoneSignal.PairRequest,
            new() { ["deviceName"] = "My\nphone", ["deviceKey"] = from.PublicKey, ["proof"] = proof ?? code.Proof(from.Id, from.PublicKey) }, _now);
        string Refused(PhoneSignal signal) { _now += TimeSpan.FromSeconds(2); return Assert.IsType<GateDecision.Refuse>(gate.Decide(signal)).Code; }
        PhonePairing Show() => (gate.Pairing = PhonePairing.Create(Host, "PC", new("wss://signal.example/v1/signal"), _now))!;

        var code = Show();
        var other = PhoneKeys.Create();
        // A proof that was seen on the way is worth nothing with another key.
        Assert.Equal("pair_expired", Refused(Ask(code, other, "p1", code.Proof(Phone.Id, Phone.PublicKey))));
        var request = Assert.IsType<GateDecision.AskUser>(gate.Decide(Ask(code, Phone, "p2"))).Request;
        Assert.Equal((Phone.Id, "Myphone", PhoneKeys.Short(Phone.Id)), (request.Id, request.Name, request.Code));
        Assert.Equal("pair_expired", Refused(Ask(code, Phone, "p3")));
        code = Show();
        _now = code.Expires;
        Assert.Equal("pair_expired", Refused(Ask(code, Phone, "p4")));
        var foreign = Ask(Show(), other, "p5") with { From = Phone.Id };
        Assert.IsType<GateDecision.Ignore>(gate.Decide(foreign));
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
        public PhoneView Look() => new([.. Messages], false, [], new() { ["agents"] = new JsonArray() }, (JsonObject)TurnNow.DeepClone(), []);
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
        public void ClearTasks(IReadOnlyList<string> ids) { }
        public string? Select(string agent, string model, string? effort) => null;
        public IPhoneSpeech CreateSpeech(string device) => this;
        public bool CanListen => true;
        public bool CanRead => true;
        public bool ReadAloud { get; set; }
        public IPhonePeer? Peer { get; set; }
        public string? Start(string turn) => null;
        public string? Stop(string turn, bool commit) => null;
        public void StopReading() { }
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
        public void SendAudio(ReadOnlySpan<byte> opus, uint timestamp, bool first) { }
        public event Action<float[]>? Audio { add { } remove { } }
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
        desk.Messages[1] = Message("2", "This works.");

        // Only what it missed.
        peer = Connect(session, stream, seen);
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
            p.Audio += samples => { loudest = Math.Max(loudest, samples.Max()); if (loudest > 0.2f) heard.TrySetResult(); };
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
            Assert.True(Volatile.Read(ref caller.Packets) > 5);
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

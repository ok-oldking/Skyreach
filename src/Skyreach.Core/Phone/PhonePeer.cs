using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using DataChannelDotnet;
using DataChannelDotnet.Bindings;
using DataChannelDotnet.Data;
using DataChannelDotnet.Impl;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using Skyreach.Core.Voice;

namespace Skyreach.Core.Phone;

/// <summary>The direct connection to one phone.</summary>
internal interface IPhonePeer : IDisposable
{
    void Send(string frame);
    /// <summary>One Opus packet with 20 ms of sound, and how many samples at 48 kHz have passed before it.</summary>
    void SendAudio(ReadOnlySpan<byte> opus, uint timestamp, bool first, int queuedMs = 0);
    /// <summary>Mono, 16 kHz. All events come one after the other from one worker.</summary>
    event Action<DecodedAudio>? Audio;
    // A subscribed virtual mic owns the decoder for this connection.
    event PhoneMicPacket? Uplink { add { } remove { } }
    event Action<string>? Received;
    event Action? Closed;
}

/// <summary>
/// One WebRTC connection that a phone asked for: a data channel, and Opus sound both ways. libdatachannel encrypts all of it with DTLS and
/// DTLS-SRTP, and refuses a phone whose certificate does not have the fingerprint of the signed offer. It has no address of a relay,
/// so there is either a direct path or none.
/// </summary>
internal sealed partial class PhonePeer : IPhonePeer
{
    public const string ChannelName = "skyreach.v1";
    private readonly RtcPeerConnection _connection;
    private readonly IRtcTrack? _track;
    private readonly int _payloadType;
    private readonly uint _source = (uint)Random.Shared.Next(1, int.MaxValue);
    private ushort _sequence = (ushort)Random.Shared.Next(0x8000);
    private readonly OpusReceiver _decoder = new(16_000);
    private readonly PhoneAudioStats _incoming = new("up"), _outgoing = new("down");
    private long _lastIndex = -1;
    private long _receivedAudio, _decodedSamples, _sentAudio, _notSent;
    internal (long Received, long Decoded, long Sent, long Dropped) AudioCounts =>
        (Interlocked.Read(ref _receivedAudio), Interlocked.Read(ref _decodedSamples), Interlocked.Read(ref _sentAudio), Interlocked.Read(ref _notSent));
    private IRtcDataChannel? _channel;
    private bool _opened, _closed;
    private readonly CancellationTokenSource _ended = new();
    // Its callbacks run on threads of the library, which wait for them when the connection is closed. So they only leave a note here.
    private readonly Channel<Action> _events = Channel.CreateUnbounded<Action>(new() { SingleReader = true });

    public event Action<string>? Answered;
    /// <summary>Null when no more will come.</summary>
    public event Action<string?, string?>? CandidateFound;
    public event Action? Opened;
    public event Action<DecodedAudio>? Audio;
    private event PhoneMicPacket? _uplink;
    public event PhoneMicPacket? Uplink
    {
        add => _uplink += value;
        remove
        {
            _uplink -= value;
            // A stall may leave the connection open without another packet to trigger a report.
            _incoming.Report(Stopwatch.GetElapsedTime(0).Ticks);
        }
    }

    // The phone talks as soon as the channel is open, but the one who listens comes a moment later, from the UI thread. Until then its first messages wait here.
    private const int MostWaiting = 256;
    private readonly Queue<string> _waiting = [];
    private Action<string>? _received;
    private Action? _lost;
    private bool _isLost;

    public event Action<string>? Received
    {
        add { lock (_waiting) _received += value; Post(Deliver); }
        remove { lock (_waiting) _received -= value; }
    }

    /// <summary>Also tells those who come after it was closed.</summary>
    public event Action? Closed
    {
        add
        {
            lock (_waiting)
            {
                _lost += value;
                if (!_isLost) return;
            }
            if (value != null) _ = Task.Run(value);
        }
        remove { lock (_waiting) _lost -= value; }
    }

    private void Take(string text)
    {
        if (_waiting.Count >= MostWaiting) { End("the phone sent too much at once"); return; }
        _waiting.Enqueue(text);
        Deliver();
    }

    private void Deliver()
    {
        Action<string>? received;
        lock (_waiting) received = _received;
        while (received != null && _waiting.TryDequeue(out var text)) received(text);
    }

    static PhonePeer() => RtcTools.OnUnhandledException = error => Log.Error("Phone access: a callback failed", error);

    // Receiver preference in the answer. The actual encoder and bitrate remain under WebRTC control.
    internal static string OpusProfile(string? kbps)
    {
        int rate = int.TryParse(kbps, out var requested) && requested is >= 24 and <= 32 ? requested : 32;
        return $"stereo=0;sprop-stereo=0;maxaveragebitrate={rate * 1000};useinbandfec=1";
    }

    /// <exception cref="InvalidDataException">The offer has no Opus sound.</exception>
    public PhonePeer(IReadOnlyList<string> stunServers, string offer)
    {
        if (AudioIn(offer) is not { } audio) throw new InvalidDataException("The offer has no Opus audio.");
        _payloadType = audio.PayloadType;
        _connection = new(new RtcPeerConfiguration { IceServers = stunServers.ToList(), DisableAutoNegotiation = true, TransportPolicy = rtcTransportPolicy.RTC_TRANSPORT_POLICY_ALL });
        _connection.OnLocalDescriptionSafe += (_, description) => Post(() => Answered?.Invoke(description.Sdp));
        _connection.OnCandidateSafe += (_, candidate) => Post(() => { if (PhoneGate.IsDirect(candidate.Content)) CandidateFound?.Invoke(candidate.Content, candidate.Mid); });
        _connection.OnGatheringStateChange += (_, state) => { if (state == rtcGatheringState.RTC_GATHERING_COMPLETE) Post(() => CandidateFound?.Invoke(null, null)); };
        _connection.OnConnectionStateChange += (_, state) => Post(() => StateChanged(state));
        _connection.OnDataChannel += (_, channel) =>
        {
            channel.OnTextReceivedSafe += (_, message) => { var text = message.Text; Post(() => { if (channel == _channel) Take(text); }); };
            channel.OnOpen += _ => Post(() => Accept(channel));
            channel.OnClose += _ => Post(() => { if (channel == _channel) End("the data channel closed"); });
            if (channel.IsOpen) Post(() => Accept(channel));
        };
        try
        {
            _track = _connection.CreateTrack(new()
            {
                Direction = rtcDirection.RTC_DIRECTION_SENDRECV, Codec = rtcCodec.RTC_CODEC_OPUS, PayloadType = _payloadType, Ssrc = _source, Mid = audio.Mid,
                Name = "skyreach", Msid = "skyreach", TrackId = "voice",
                Profile = OpusProfile(Environment.GetEnvironmentVariable("SKYREACH_PHONE_UPLINK_KBPS"))
            });
            _track.OnBinaryReceivedSafe += (_, packet) =>
            {
                var arrival = Stopwatch.GetElapsedTime(0).Ticks;
                _incoming.Arrived(arrival);
                var data = packet.Data.ToArray();
                Post(() => Hear(data, arrival));
            };
            _connection.SetRemoteDescription(new() { Sdp = offer, Type = RtcDescriptionType.Offer });
            _connection.SetLocalDescription(RtcDescriptionType.Answer);
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    /// <summary>Set the events first.</summary>
    public void Start()
    {
        _ = Task.Run(async () =>
        {
            await foreach (var action in _events.Reader.ReadAllAsync())
                try { action(); }
                catch (Exception error) { Log.Error("Phone access: an event could not be handled", error); }
        });
        // A phone that never finds a path must not keep the ports open.
        _ = Task.Delay(TimeSpan.FromSeconds(30), _ended.Token).ContinueWith(_ => Post(() => { if (!_opened) End("no direct path was found in time"); }), TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    private void Post(Action action) => _events.Writer.TryWrite(action);

    public void AddCandidate(string? candidate, string? mid)
    {
        if (candidate is not { Length: > 0 } || !PhoneGate.IsDirect(candidate)) return;
        try { _connection.AddRemoteCandidate(new() { Content = candidate, Mid = mid ?? "" }); }
        catch (Exception error) { Log.Debug($"Phone access: a candidate was not accepted ({error.GetType().Name})"); }
    }

    private void Accept(IRtcDataChannel channel)
    {
        if (_closed || _channel == channel) return;
        if (_channel != null || channel.Label != ChannelName) { channel.Dispose(); return; }
        _channel = channel;
        if (!CheckPath()) return;
        _opened = true;
        Opened?.Invoke();
    }

    /// <summary>The path in use, without its addresses, such as "host/srflx udp".</summary>
    public string Path { get; private set; } = "";

    private bool CheckPath()
    {
        if (!_connection.TryGetSelectedCandidatePair(out var pair) || pair == null) { End("the path is not known"); return false; }
        Path = $"{Kind(pair.LocalCandidate)}/{Kind(pair.RemoteCandidate)}";
        if (PhoneGate.IsDirect(pair.LocalCandidate ?? "") && PhoneGate.IsDirect(pair.RemoteCandidate ?? "")) return true;
        End("the path uses a relay");
        return false;
        static string Kind(string? candidate) => TypePattern().Match(candidate ?? "") is { Success: true } match ? match.Groups[1].Value : "?";
    }

    private void StateChanged(rtcState state)
    {
        if (state is rtcState.RTC_FAILED or rtcState.RTC_CLOSED) End("the connection ended");
        // libdatachannel already waited for answers of the phone. It cannot restart ICE, so the phone connects anew.
        else if (state == rtcState.RTC_DISCONNECTED) End("the connection was lost");
    }

    private void Hear(byte[] data, long arrival)
    {
        if (_closed || Unpack(data, _payloadType, ref _lastIndex) is not { } packet) return;
        if (Interlocked.Increment(ref _receivedAudio) == 1) Log.Info("Phone audio: first incoming Opus RTP packet");
        var timestamp = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4));
        _incoming.Add(packet.Source, timestamp, packet.Payload, arrival, Stopwatch.GetElapsedTime(0).Ticks - arrival);
        if (_uplink is { } uplink)
        {
            uplink(packet.Source, timestamp, packet.Payload, arrival);
            return;
        }
        foreach (var block in _decoder.Add(packet, timestamp, arrival))
        {
            Interlocked.Add(ref _decodedSamples, block.Samples.Length);
            Audio?.Invoke(block);
        }
    }

    /// <summary>Reads an RTP packet (RFC 3550). Null for RTCP, for another payload and for damaged ones.</summary>
    internal static RtpPacket? Unpack(byte[] data, int payloadType, ref long lastIndex)
    {
        if (data.Length < 12 || data[0] >> 6 != 2 || (data[1] & 127) != payloadType) return null;
        var start = 12 + (data[0] & 15) * 4;
        if ((data[0] & 16) != 0)
        {
            if (data.Length < start + 4) return null;
            start += 4 + BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(start + 2)) * 4;
        }
        var end = data.Length - ((data[0] & 32) != 0 ? data[^1] : 0);
        if (end < start) return null;
        var sequence = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2));
        // The 16 bits start over after 22 minutes of sound.
        var index = lastIndex < 0 ? 0x10000 + sequence : lastIndex + (short)(ushort)(sequence - (ushort)lastIndex);
        lastIndex = Math.Max(index, lastIndex);
        return new(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8)), index, payloadType, data[start..end]);
    }

    public void Send(string frame)
    {
        if (_closed || _channel is not { } channel) return;
        try { channel.Send(frame); }
        catch (Exception error) when (error is not OutOfMemoryException) { Post(() => End($"sending failed ({error.GetType().Name})")); }
    }

    public void SendAudio(ReadOnlySpan<byte> opus, uint timestamp, bool first, int queuedMs = 0)
    {
        if (_closed || !_opened || _track is not { IsOpen: true } track)
        {
            if (Interlocked.Increment(ref _notSent) == 1) Log.Warning("Phone audio: output track not open");
            return;
        }
        Span<byte> packet = stackalloc byte[12 + opus.Length];
        packet[0] = 0x80;
        packet[1] = (byte)(_payloadType | (first ? 128 : 0));
        BinaryPrimitives.WriteUInt16BigEndian(packet[2..], _sequence++);
        BinaryPrimitives.WriteUInt32BigEndian(packet[4..], timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(packet[8..], _source);
        opus.CopyTo(packet[12..]);
        try
        {
            track.Write(packet);
            _outgoing.Add(_source, timestamp, opus, Stopwatch.GetElapsedTime(0).Ticks, queuedMs: queuedMs, first: first);
            if (Interlocked.Increment(ref _sentAudio) == 1) Log.Info("Phone audio: first outgoing Opus RTP packet written");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (Interlocked.Increment(ref _notSent) == 1) Log.Warning($"Phone audio: write failed ({error.GetType().Name})");
        }
    }

    private void End(string reason)
    {
        if (_closed) return;
        Log.Info($"Phone access: {reason}");
        Close();
        Action? lost;
        lock (_waiting) (_isLost, lost) = (true, _lost);
        lost?.Invoke();
    }

    private void Close()
    {
        lock (_ended)
        {
            if (_closed) return;
            _closed = true;
        }
        _incoming.Report();
        _outgoing.Report();
        var counts = AudioCounts;
        Log.Info($"Phone audio: end incoming={counts.Received} decodedSamples={counts.Decoded} written={counts.Sent} dropped={counts.Dropped}");
        _ended.Cancel();
        _events.Writer.TryComplete();
        // The last message, such as why the PC hangs up, still has to leave.
        _ = Task.Run(async () =>
        {
            await Task.Delay(300);
            try
            {
                _track?.Dispose();
                _channel?.Dispose();
                _connection.Dispose();
            }
            catch (Exception error) { Log.Warning($"Phone access: a connection could not be closed ({error.GetType().Name})."); }
        });
    }

    /// <summary>Hang up. <see cref="Closed"/> does not come.</summary>
    public void Dispose() => Close();

    internal static (string Mid, int PayloadType)? AudioIn(string sdp)
    {
        var section = Regex.Split(sdp, "^m=", RegexOptions.Multiline).FirstOrDefault(s => s.StartsWith("audio ", StringComparison.Ordinal));
        if (section == null || !MidPattern().Match(section).Success || OpusPattern().Match(section) is not { Success: true } opus) return null;
        return (MidPattern().Match(section).Groups[1].Value, int.Parse(opus.Groups[1].Value));
    }

    [GeneratedRegex(@"^a=mid:(\S+)", RegexOptions.Multiline)] private static partial Regex MidPattern();
    [GeneratedRegex(@"^a=rtpmap:(\d{1,3}) opus/48000/2", RegexOptions.Multiline | RegexOptions.IgnoreCase)] private static partial Regex OpusPattern();
    [GeneratedRegex(@"\btyp (\w+)")] private static partial Regex TypePattern();
}

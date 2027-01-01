using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Concentus;
using Skyreach.Core.Diagnostics;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

namespace Skyreach.Core.Voice;

/// <summary>An audio call that Skyreach only listens to.</summary>
internal interface IAudioCall : IDisposable
{
    string Offer { get; }
    Task ConnectAsync(string answer, CancellationToken cancel);
    /// <summary>Decoded mono audio in playback order, 48 kHz.</summary>
    event Action<float[]>? Audio;
    /// <summary>The network path was lost or the other side hung up.</summary>
    event Action? Closed;
}

/// <summary>
/// The part of WebRTC needed to hear Codex: one UDP path to a public server, a DTLS handshake
/// checked against the fingerprint in the signed-in SDP answer, and one Opus stream each way.
/// It has no TCP or relay path. When UDP is blocked, connecting fails and the caller falls back.
/// </summary>
internal sealed class RtcAudioCall : IAudioCall
{
    public const int SampleRate = 48000;
    private const int Frame = 960, PayloadType = 111;
    // A valid 20 ms Opus frame of silence. The service only speaks while it receives audio.
    private static readonly byte[] Silence = [0xF8, 0xFF, 0xFE];

    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly CancellationTokenSource _stop = new();
    private readonly BlockingCollection<byte[]> _handshake = new();
    private readonly TaskCompletionSource _path = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _selected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly byte[] _probe = RandomNumberGenerator.GetBytes(12);
    private readonly byte[] _selection = RandomNumberGenerator.GetBytes(12);
    private readonly ulong _tieBreaker = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
    private readonly string _user = Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
    private readonly string _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _certificate;
    private readonly OpusReceiver _audio = new();
    private SdpAnswer? _answer;
    private volatile IPEndPoint? _remote;
    private Srtp? _send;
    private volatile Srtp? _receive;
    private long _lastConsent;
    private int _closed;

    public event Action<float[]>? Audio;
    public event Action? Closed;
    public string Offer { get; }

    public RtcAudioCall()
    {
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Skyreach", _key, HashAlgorithmName.SHA256);
        using (var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30)))
            _certificate = certificate.RawData;
        _socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        var fingerprint = string.Join(':', SHA256.HashData(_certificate).Select(b => b.ToString("X2")));
        // No local addresses are listed: the server learns the path from the first check.
        Offer = string.Join("\r\n",
            "v=0", $"o=- {RandomNumberGenerator.GetInt32(1, int.MaxValue)} 2 IN IP4 127.0.0.1", "s=-", "t=0 0",
            "a=group:BUNDLE 0", "a=msid-semantic: WMS *",
            $"m=audio 9 UDP/TLS/RTP/SAVPF {PayloadType}", "c=IN IP4 0.0.0.0", "a=rtcp:9 IN IP4 0.0.0.0",
            $"a=ice-ufrag:{_user}", $"a=ice-pwd:{_password}", $"a=fingerprint:sha-256 {fingerprint}", "a=setup:active",
            "a=mid:0", "a=sendrecv", "a=msid:skyreach audio", "a=rtcp-mux", $"a=rtpmap:{PayloadType} opus/48000/2",
            $"a=fmtp:{PayloadType} minptime=10;useinbandfec=1", "a=ssrc:1 cname:skyreach", "a=end-of-candidates", "");
    }

    public async Task ConnectAsync(string answer, CancellationToken cancel)
    {
        _answer = SdpAnswer.Parse(answer);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, _stop.Token);
        var token = linked.Token;
        _ = Task.Run(ReceiveAsync);
        // Try every address, then select the first that answers.
        var probe = Check(_probe, select: false);
        while (!_path.Task.IsCompleted)
        {
            foreach (var candidate in _answer.Candidates) Send(probe, candidate);
            await Task.WhenAny(_path.Task, Task.Delay(150, token));
            token.ThrowIfCancellationRequested();
        }
        var selection = Check(_selection, select: true);
        while (!_selected.Task.IsCompleted)
        {
            Send(selection, _remote!);
            await Task.WhenAny(_selected.Task, Task.Delay(150, token));
            token.ThrowIfCancellationRequested();
        }
        // The BouncyCastle handshake blocks, so cancellation closes its packet queue.
        using (token.Register(_handshake.CompleteAdding))
        {
            var client = new Handshake(this, _answer.Fingerprint);
            await Task.Factory.StartNew(() => new DtlsClientProtocol().Connect(client, new Transport(this)),
                token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            token.ThrowIfCancellationRequested();
            var keys = client.Keys ?? throw new InvalidOperationException("The call has no media keys.");
            const int key = Srtp.KeyLength, salt = Srtp.SaltLength;
            _send = new Srtp(keys[..key], keys[(2 * key)..(2 * key + salt)]);
            _receive = new Srtp(keys[key..(2 * key)], keys[(2 * key + salt)..]);
        }
        Volatile.Write(ref _lastConsent, Environment.TickCount64);
        _ = Task.Run(KeepAliveAsync);
    }

    private byte[] Check(byte[] transaction, bool select) =>
        Stun.Request(transaction, $"{_answer!.User}:{_user}", _answer.Password, _tieBreaker, select);

    private void Send(byte[] data, IPEndPoint to)
    {
        try { _socket.SendTo(data, to); }
        catch (Exception error) when (error is SocketException or ObjectDisposedException) { }
    }

    private async Task ReceiveAsync()
    {
        var buffer = new byte[2048];
        while (!_stop.IsCancellationRequested)
        {
            SocketReceiveFromResult packet;
            try { packet = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token); }
            // Windows reports an unreachable candidate here, while others may still answer.
            catch (SocketException error) when (error.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize) { continue; }
            catch (Exception error) when (error is SocketException or ObjectDisposedException or OperationCanceledException) { break; }
            try { Handle(buffer.AsSpan(0, packet.ReceivedBytes), (IPEndPoint)packet.RemoteEndPoint); }
            catch (Exception error) { Log.Warning($"Skipped a voice packet ({error.GetType().Name})."); }
        }
        Close();
    }

    private void Handle(ReadOnlySpan<byte> data, IPEndPoint from)
    {
        if (data.Length == 0 || _answer is not { } answer) return;
        if (Stun.IsStun(data))
        {
            if (Stun.Type(data) == Stun.BindingResponse)
            {
                if (!answer.Candidates.Contains(from) || !Stun.Verify(data, answer.Password)) return;
                if (Stun.Transaction(data).SequenceEqual(_probe))
                {
                    _remote ??= from;
                    _path.TrySetResult();
                }
                else if (Stun.Transaction(data).SequenceEqual(_selection) && from.Equals(_remote))
                {
                    Volatile.Write(ref _lastConsent, Environment.TickCount64);
                    _selected.TrySetResult();
                }
            }
            else if (Stun.Type(data) == Stun.BindingRequest && answer.Candidates.Contains(from) && Stun.Verify(data, _password))
                Send(Stun.Response(Stun.Transaction(data), from, _password), from);
            return;
        }
        if (!from.Equals(_remote)) return;
        if (data[0] is >= 20 and <= 63)
        {
            if (_receive == null)
            {
                if (!_handshake.IsAddingCompleted) _handshake.Add(data.ToArray());
            }
            else if (data[0] == ContentType.alert) Close();
        }
        // RTCP shares the port, and its packet types fall in 192..223.
        else if (data.Length > 12 && data[0] >> 6 == 2 && data[1] is < 192 or > 223
                 && _receive?.Unprotect(data) is { PayloadType: PayloadType } packet)
            foreach (var samples in _audio.Add(packet))
                Audio?.Invoke(samples);
    }

    /// <summary>Sends silence like an open but quiet microphone, and renews the path.</summary>
    private async Task KeepAliveAsync()
    {
        var packet = new byte[12 + Silence.Length];
        packet[0] = 0x80;
        packet[1] = PayloadType;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), 1);
        Silence.CopyTo(packet, 12);
        var check = Check(_selection, select: true);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            for (uint count = 0; await timer.WaitForNextTickAsync(_stop.Token);)
                // Windows timers often tick late, so send every frame that is due.
                for (; count * 20 <= clock.ElapsedMilliseconds; count++)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)count);
                    BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), count * Frame);
                    Send(_send!.Protect(packet), _remote!);
                    if (count % 200 != 0) continue;
                    if (Environment.TickCount64 - Volatile.Read(ref _lastConsent) > 20_000) { Close(); return; }
                    Send(check, _remote!);
                }
        }
        catch (OperationCanceledException) { }
    }

    private void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _stop.Cancel();
        _handshake.CompleteAdding();
        _socket.Dispose();
        Closed?.Invoke();
    }

    public void Dispose()
    {
        Close();
        _key.Dispose();
    }

    /// <summary>Carries DTLS records over the selected path.</summary>
    private sealed class Transport(RtcAudioCall call) : DatagramTransport
    {
        public int GetReceiveLimit() => 1500;
        public int GetSendLimit() => 1200;
        public int Receive(byte[] buf, int off, int len, int waitMillis) => Receive(buf.AsSpan(off, len), waitMillis);
        public int Receive(Span<byte> buffer, int waitMillis)
        {
            if (!call._handshake.TryTake(out var data, waitMillis))
                return call._handshake.IsCompleted ? throw new IOException("The call was closed.") : -1;
            if (data.Length > buffer.Length) return -1;
            data.CopyTo(buffer);
            return data.Length;
        }
        public void Send(byte[] buf, int off, int len) => call.Send(buf[off..(off + len)], call._remote!);
        public void Send(ReadOnlySpan<byte> buffer) => call.Send(buffer.ToArray(), call._remote!);
        public void Close() { }
    }

    private sealed class Handshake(RtcAudioCall call, byte[] fingerprint) : DefaultTlsClient(new BcTlsCrypto(new SecureRandom()))
    {
        public byte[]? Keys { get; private set; }
        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.DTLSv12.Only();
        protected override int[] GetSupportedCipherSuites() =>
        [
            CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256
        ];
        public override int GetHandshakeTimeoutMillis() => 10_000;

        public override IDictionary<int, byte[]> GetClientExtensions()
        {
            var extensions = base.GetClientExtensions();
            TlsSrtpUtilities.AddUseSrtpExtension(extensions,
                new UseSrtpData([SrtpProtectionProfile.SRTP_AES128_CM_HMAC_SHA1_80], []));
            return extensions;
        }

        public override void ProcessServerExtensions(IDictionary<int, byte[]> serverExtensions)
        {
            base.ProcessServerExtensions(serverExtensions);
            if (TlsSrtpUtilities.GetUseSrtpExtension(serverExtensions)?.ProtectionProfiles
                is not [SrtpProtectionProfile.SRTP_AES128_CM_HMAC_SHA1_80])
                throw new TlsFatalAlert(AlertDescription.handshake_failure);
        }

        public override void NotifyHandshakeComplete()
        {
            base.NotifyHandshakeComplete();
            Keys = m_context.ExportKeyingMaterial(ExporterLabel.dtls_srtp, null, 2 * (Srtp.KeyLength + Srtp.SaltLength));
        }

        public override TlsAuthentication GetAuthentication() => new Authentication(this);

        private sealed class Authentication(Handshake owner) : TlsAuthentication
        {
            // WebRTC certificates are self-signed. The fingerprint came over the signed-in HTTPS connection.
            public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
            {
                if (serverCertificate.Certificate is not { IsEmpty: false } chain
                    || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(chain.GetCertificateAt(0).GetEncoded()), owner.Expected))
                    throw new TlsFatalAlert(AlertDescription.bad_certificate);
            }

            public TlsCredentials? GetClientCredentials(Org.BouncyCastle.Tls.CertificateRequest certificateRequest) => owner.Credentials();
        }

        private byte[] Expected => fingerprint;

        private TlsCredentials Credentials()
        {
            var crypto = (BcTlsCrypto)Crypto;
            var key = (ECPrivateKeyParameters)PrivateKeyFactory.CreateKey(call._key.ExportPkcs8PrivateKey());
            return new BcDefaultTlsCredentialedSigner(new TlsCryptoParameters(m_context), crypto, key,
                new Certificate([crypto.CreateCertificate(call._certificate)]),
                new SignatureAndHashAlgorithm(Org.BouncyCastle.Tls.HashAlgorithm.sha256, SignatureAlgorithm.ecdsa));
        }
    }
}

/// <summary>What the call needs from the SDP answer.</summary>
internal sealed record SdpAnswer(string User, string Password, byte[] Fingerprint, IReadOnlyList<IPEndPoint> Candidates)
{
    public static SdpAnswer Parse(string sdp)
    {
        string user = "", password = "";
        byte[] fingerprint = [];
        var candidates = new List<IPEndPoint>();
        foreach (var line in sdp.Split('\n').Select(l => l.Trim()))
        {
            string? After(string prefix) => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? line[prefix.Length..].Trim() : null;
            if (After("a=ice-ufrag:") is { } u) user = u;
            else if (After("a=ice-pwd:") is { } p) password = p;
            else if (After("a=fingerprint:sha-256 ") is { } f) fingerprint = Convert.FromHexString(f.Replace(":", ""));
            // foundation component protocol priority address port typ …
            else if (After("a=candidate:")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: >= 6 } parts
                     && parts[1] == "1" && parts[2].Equals("udp", StringComparison.OrdinalIgnoreCase)
                     && IPAddress.TryParse(parts[4], out var address) && address.AddressFamily == AddressFamily.InterNetwork
                     && ushort.TryParse(parts[5], out var port) && !candidates.Contains(new(address, port)))
                candidates.Add(new(address, port));
        }
        if (user.Length == 0 || password.Length == 0 || fingerprint.Length != 32 || candidates.Count == 0)
            throw new InvalidDataException("The voice service sent an unsupported answer.");
        return new(user, password, fingerprint, candidates);
    }
}

/// <summary>RTP timestamp of the first sample (48 kHz), arrival in local 100 ns monotonic ticks.</summary>
internal readonly record struct DecodedAudio(uint Source, uint Timestamp, long Arrival, float[] Samples);

/// <summary>Puts packets in order and decodes them, concealing the ones that never arrive.</summary>
internal sealed class OpusReceiver(int sampleRate = RtcAudioCall.SampleRate)
{
    // An Opus packet has 120 ms at most, and usually 20 ms.
    private readonly int _maxFrame = sampleRate * 120 / 1000, _frame = sampleRate / 50;
    private const int Patience = 5; // Packets to wait for a missing one: 100 ms.
    private const int LongestGap = 25;
    private readonly IOpusDecoder _decoder = OpusCodecFactory.CreateDecoder(sampleRate, 1);
    private readonly SortedDictionary<long, (byte[] Payload, uint Timestamp, long Arrival)> _waiting = [];
    private readonly float[] _buffer = new float[sampleRate * 120 / 1000];
    private uint _source;
    private long _next = -1;

    public IEnumerable<float[]> Add(RtpPacket packet) => Add(packet, 0, 0).Select(block => block.Samples);

    public List<DecodedAudio> Add(RtpPacket packet, uint timestamp, long arrival)
    {
        var output = new List<DecodedAudio>();
        if (_next >= 0 && packet.Source != _source)
        {
            _waiting.Clear();
            _next = -1;
        }
        _source = packet.Source;
        if (_next < 0) _next = packet.Index;
        if (packet.Index < _next || packet.Payload.Length == 0) return output;
        _waiting[packet.Index] = (packet.Payload, timestamp, arrival);
        while (_waiting.Count > 0)
        {
            var (index, (payload, time, received)) = _waiting.First();
            if (index > _next)
            {
                if (_waiting.Count < Patience) break;
                if (index - _next > LongestGap) _next = index;
                // The packet after a gap can carry a low-quality copy of the lost one.
                for (; _next < index; _next++)
                    Decode(_next == index - 1 ? payload : [], recover: true,
                        unchecked(time - (uint)(index - _next) * 960), received, output);
            }
            _waiting.Remove(index);
            Decode(payload, recover: false, time, received, output);
            _next = index + 1;
        }
        return output;
    }

    private void Decode(byte[] payload, bool recover, uint timestamp, long arrival, List<DecodedAudio> output)
    {
        try
        {
            var count = _decoder.Decode(payload, _buffer, recover ? _frame : _maxFrame, recover && payload.Length > 0);
            if (count > 0) output.Add(new(_source, timestamp, arrival, _buffer[..count]));
        }
        catch (OpusException) { output.Add(new(_source, timestamp, arrival, new float[_frame])); }
    }
}

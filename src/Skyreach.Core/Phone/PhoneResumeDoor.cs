using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Phone;

/// <summary>IPv6-only TLS for a paired phone to negotiate WebRTC again. No HTTP, pairing or discovery.</summary>
internal sealed class PhoneResumeDoor(PhoneKeys host, bool loopback = false) : IPhoneEntrance
{
    private readonly CancellationTokenSource _stop = new();
    private int _visitors;
    public string Kind => "ipv6";
    public int Port { get; private set; }
    public bool IsOpen => Port != 0;
    public event Action? Changed;

    internal static bool Global(IPAddress ip) => ip.AddressFamily == AddressFamily.InterNetworkV6
        && ip.ScopeId == 0 && (ip.GetAddressBytes()[0] & 0xe0) == 0x20;

    public IReadOnlyList<string> Addresses()
    {
        if (!IsOpen || loopback) return [];
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => Global(a.Address) && (!OperatingSystem.IsWindows() || a.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred))
                .OrderBy(a => OperatingSystem.IsWindows() && a.SuffixOrigin == SuffixOrigin.Random)
                .Select(a => new IPEndPoint(a.Address, Port).ToString()).Distinct().Take(4).ToList();
        }
        catch (NetworkInformationException) { return []; }
    }

    public void Start(Func<string, Action<string>, Action, PhoneVisitor> welcome) => _ = Task.Run(async () =>
    {
        if (!Socket.OSSupportsIPv6) return;
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=Skyreach", key, HashAlgorithmName.SHA256);
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            // Schannel needs a named key. Import without PersistKeySet so disposal removes the temporary key.
            using var cert = OperatingSystem.IsWindows()
                ? X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null)
                : generated;
            var proof = host.Sign(Encoding.UTF8.GetBytes("skyreach-resume-tls-v1\n" + Base64Url.EncodeToString(SHA256.HashData(cert.RawData))));
            for (var port = 47841; port < 47851 && !_stop.IsCancellationRequested; port++)
            {
                using var listener = new TcpListener(loopback ? IPAddress.IPv6Loopback : IPAddress.IPv6Any, port);
                listener.Server.DualMode = false;
                listener.ExclusiveAddressUse = true;
                try { listener.Start(16); }
                catch (SocketException) { continue; }
                Port = port;
                Changed?.Invoke();
                while (!_stop.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(_stop.Token);
                    if (_visitors >= 12 || !loopback && (client.Client.LocalEndPoint is not IPEndPoint local || !Global(local.Address)
                        || client.Client.RemoteEndPoint is not IPEndPoint remote || !Global(remote.Address)))
                    {
                        client.Dispose();
                        continue;
                    }
                    Interlocked.Increment(ref _visitors);
                    _ = ServeAsync(client, cert, proof, welcome);
                }
                return;
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error) { Log.Warning($"Phone access: IPv6 resume unavailable ({error.GetType().Name})"); }
        finally { Port = 0; }
    });

    private async Task ServeAsync(TcpClient client, X509Certificate2 cert, string proof, Func<string, Action<string>, Action, PhoneVisitor> welcome)
    {
        try
        {
            using var end = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            end.CancelAfter(TimeSpan.FromSeconds(8));
            using var tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, end.Token);
            var queue = Channel.CreateBounded<string>(64);
            void Stop() { try { end.CancelAfter(200); } catch (ObjectDisposedException) { } }
            var visitor = welcome("resume:" + client.Client.LocalEndPoint, text => { if (!queue.Writer.TryWrite(text)) Stop(); }, Stop);
            var writer = WriteAsync(tls, queue.Reader, end.Token);
            try
            {
                visitor.Greet(proof);
                var header = new byte[4];
                var signedIn = false;
                while (!end.IsCancellationRequested)
                {
                    await tls.ReadExactlyAsync(header, end.Token);
                    var length = BinaryPrimitives.ReadInt32BigEndian(header);
                    if (length is <= 0 or > PhoneVisitor.LongestMessage) break;
                    var body = new byte[length];
                    await tls.ReadExactlyAsync(body, end.Token);
                    visitor.Hear(Encoding.UTF8.GetString(body));
                    if (!signedIn && visitor.Id != null)
                    {
                        signedIn = true;
                        end.CancelAfter(TimeSpan.FromSeconds(35));
                    }
                }
            }
            finally
            {
                visitor.Leave();
                queue.Writer.TryComplete();
                end.Cancel();
                await writer;
            }
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or AuthenticationException or ObjectDisposedException) { }
        finally { client.Dispose(); Interlocked.Decrement(ref _visitors); }
    }

    private static async Task WriteAsync(SslStream tls, ChannelReader<string> queue, CancellationToken token)
    {
        await foreach (var message in queue.ReadAllAsync(token))
        {
            var bytes = Encoding.UTF8.GetBytes(message);
            var header = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
            await tls.WriteAsync(header, token);
            await tls.WriteAsync(bytes, token);
        }
    }

    public void Dispose() => _stop.Cancel();
}

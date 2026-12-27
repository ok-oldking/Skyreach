using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Phone;

/// <summary>
/// Phones in the same network reach this PC here, also when no signaling service is online. It takes the signed signals of <see cref="PhoneSignal"/> and nothing
/// else: the conversation and the sound go over WebRTC. The signals hold no secret, so they need no TLS; nobody can change or make one up.
/// </summary>
internal sealed class PhoneLanDoor(IPAddress? only = null) : IPhoneEntrance
{
    /// <summary>The same port after each start, so that a paired phone finds this PC again. A second Skyreach on this PC takes the next one.</summary>
    public const int FirstPort = 47831, Ports = 10;
    public const string Path = "/v1/signal";
    private const int MostVisitors = 16;
    private static readonly TimeSpan SignInTime = TimeSpan.FromSeconds(5), LongestVisit = TimeSpan.FromMinutes(6);
    private readonly CancellationTokenSource _stop = new();
    private WebApplication? _app;
    private int _visitors;

    public string Kind => "lan";
    public int Port { get; private set; }
    public bool IsOpen => Port != 0;
    public event Action? Changed;

    /// <summary>"address:port" of this PC, the most likely one first.</summary>
    public IReadOnlyList<string> Addresses => Port == 0 ? [] : (only != null ? [only] : LocalAddresses()).Select(a => new IPEndPoint(a, Port).ToString()).ToList();

    public void Start(Func<string, Action<string>, Action, PhoneVisitor> welcome) => _ = Task.Run(async () =>
    {
        for (var port = FirstPort; port < FirstPort + Ports && !_stop.IsCancellationRequested; port++)
        {
            var app = Build(port, welcome);
            try { await app.StartAsync(_stop.Token); }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
            {
                await app.DisposeAsync();
                continue;
            }
            (_app, Port) = (app, port);
            if (_stop.IsCancellationRequested) { await app.DisposeAsync(); return; }
            Log.Info($"Phone access: phones in this network can connect (port {port})");
            Changed?.Invoke();
            return;
        }
        if (!_stop.IsCancellationRequested) Log.Warning("Phone access: no port is free for phones in this network.");
    });

    private WebApplication Build(int port, Func<string, Action<string>, Action, PhoneVisitor> welcome)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        // Windows lets two programs listen on one port unless one of them asks to be alone. Phones would then reach either.
        builder.WebHost.UseSockets(options => options.CreateBoundListenSocket = endpoint =>
        {
            var ip = (IPEndPoint)endpoint;
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                if (OperatingSystem.IsWindows()) socket.ExclusiveAddressUse = true;
                if (ip.Address.Equals(IPAddress.IPv6Any)) socket.DualMode = true;
                socket.Bind(ip);
                return socket;
            }
            catch { socket.Dispose(); throw; }
        });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            if (only != null) options.Listen(only, port);
            else options.ListenAnyIP(port);
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = options.Limits.MaxConcurrentUpgradedConnections = 2 * MostVisitors;
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.RequestHeadersTimeout = SignInTime;
        });
        var app = builder.Build();
        app.UseWebSockets(new() { KeepAliveInterval = TimeSpan.FromSeconds(10), KeepAliveTimeout = TimeSpan.FromSeconds(10) });
        app.Run(context => HandleAsync(context, welcome));
        return app;
    }

    private async Task HandleAsync(HttpContext context, Func<string, Action<string>, Action, PhoneVisitor> welcome)
    {
        var (request, connection) = (context.Request, context.Connection);
        // A web page is no phone, and a name that leads here may belong to anyone. The phone signs in at the address that it really reached.
        if (request.Path != Path || !context.WebSockets.IsWebSocketRequest || request.Headers.Origin.Count > 0 || !IsNearby(connection.RemoteIpAddress)
            || !IPEndPoint.TryParse(request.Host.Value ?? "", out var asked) || asked.Port != connection.LocalPort || !asked.Address.Equals(Plain(connection.LocalIpAddress)))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (Interlocked.Increment(ref _visitors) > MostVisitors)
        {
            Interlocked.Decrement(ref _visitors);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stop.Token);
            await ServeAsync(socket, request.Host.Value!, welcome, ended);
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException) { }
        finally { Interlocked.Decrement(ref _visitors); }
    }

    private static async Task ServeAsync(WebSocket socket, string place, Func<string, Action<string>, Action, PhoneVisitor> welcome, CancellationTokenSource ended)
    {
        var waiting = Channel.CreateBounded<string>(128);
        void HangUp() { try { ended.CancelAfter(TimeSpan.FromMilliseconds(200)); } catch (ObjectDisposedException) { } }
        var visitor = welcome(place, text => { if (!waiting.Writer.TryWrite(text)) HangUp(); }, HangUp);
        var sending = Task.Run(async () =>
        {
            try { await foreach (var text in waiting.Reader.ReadAllAsync(ended.Token)) await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ended.Token); }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException) { }
        });
        try
        {
            visitor.Greet();
            ended.CancelAfter(SignInTime);
            var signedIn = false;
            while (await ReceiveAsync(socket, ended.Token) is { } text)
            {
                visitor.Hear(text);
                if (signedIn || visitor.Id == null) continue;
                signedIn = true;
                ended.CancelAfter(LongestVisit);
            }
        }
        finally
        {
            visitor.Leave();
            waiting.Writer.TryComplete();
            await sending;
            if (socket.State == WebSocketState.CloseReceived) await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        }
    }

    private static async Task<string?> ReceiveAsync(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), token);
            if (part.MessageType != WebSocketMessageType.Text) return null;
            message.Write(buffer, 0, part.Count);
            if (message.Length > PhoneVisitor.LongestMessage) return null;
            if (part.EndOfMessage) return Encoding.UTF8.GetString(message.ToArray());
        }
    }

    private static IPAddress? Plain(IPAddress? address) => address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;

    /// <summary>Only addresses that no router passes on to the internet, so that an open port never becomes public.</summary>
    internal static bool IsNearby(IPAddress? address)
    {
        if (Plain(address) is not { } plain) return false;
        if (IPAddress.IsLoopback(plain) || plain.IsIPv6LinkLocal || plain.IsIPv6UniqueLocal) return true;
        return plain.AddressFamily == AddressFamily.InterNetwork && plain.GetAddressBytes() is var b && (b[0] == 10 || b[0] == 172 && b[1] is >= 16 and < 32 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254);
    }

    private static IEnumerable<IPAddress> LocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .Select(n => n.GetIPProperties())
                // A network with a router comes before one that only connects virtual machines or a hotspot.
                .OrderByDescending(p => p.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any)))
                .SelectMany(p => p.UnicastAddresses.Select(u => u.Address)).Where(a => IsNearby(a) && !a.IsIPv6LinkLocal && !a.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                .OrderBy(a => a.AddressFamily == AddressFamily.InterNetworkV6).Distinct().Take(6).ToList();
        }
        catch (NetworkInformationException) { return []; }
    }

    public void Dispose()
    {
        _stop.Cancel();
        Port = 0;
        if (_app is { } app) _ = Task.Run(async () => await app.DisposeAsync());
    }
}

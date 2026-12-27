using Avalonia.Threading;
using Skyreach.App.ViewModels;
using Skyreach.Core;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Phone;

namespace Skyreach.App.Services;

/// <summary>Phones that the user paired with this PC. Nothing here runs until the user turns it on. All members belong to the thread of the app.</summary>
internal sealed class PhoneAccess
{
    private static readonly TimeSpan Look = TimeSpan.FromMilliseconds(120);
    private readonly AppHost _host;
    private readonly OverlayViewModel.PhoneDesk _desk;
    private readonly PhoneDevices _devices = new(Path.Combine(AppPaths.ConfigDirectory, "phones.json"));
    private readonly Dictionary<string, PhoneSession> _sessions = [];
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _pairingTimer;
    private PhoneLink? _link;
    private (bool On, string Url) _applied;

    /// <summary>Anything that the settings show.</summary>
    public event Action? Changed;

    public PhoneAccess(AppHost host, OverlayViewModel vm)
    {
        _host = host;
        _desk = vm.CreateDesk();
        _timer = new DispatcherTimer { Interval = Look };
        _timer.Tick += (_, _) => Tick();
        _pairingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _pairingTimer.Tick += (_, _) => { if (Pairing is { } pairing && DateTime.UtcNow >= pairing.Expires) StopPairing(); };
        _devices.Changed += () => Dispatcher.UIThread.Post(() => Changed?.Invoke());
        vm.PhoneMessageLost += (origin, code) =>
        {
            if (origin.ClientId is { } id) _sessions.GetValueOrDefault(origin.Device)?.TellFailed(id, code);
        };
        host.Closing += Stop;
    }

    public bool IsOn => _link != null;
    /// <summary>Phones can find this PC now.</summary>
    public bool IsReached { get; private set; }
    /// <summary>Why it does not work, in English.</summary>
    public string Problem { get; private set; } = "";
    public PhonePairing? Pairing { get; private set; }
    public PairingRequest? Request { get; private set; }
    public IReadOnlyList<(PairedPhone Phone, bool Connected)> Phones => _devices.All.Select(p => (p, _sessions.GetValueOrDefault(p.Id)?.IsConnected == true)).ToList();

    /// <summary>Follow the settings.</summary>
    public void Apply()
    {
        var wanted = (_host.Settings.PhoneAccess, _host.Settings.PhoneSignalUrl);
        if (wanted == _applied) return;
        Stop();
        _applied = wanted;
        if (wanted.PhoneAccess) Start(wanted.PhoneSignalUrl);
        Changed?.Invoke();
    }

    private void Start(string url)
    {
        if (PhoneSignal.ServiceAddress(url) is not { } service)
        {
            Problem = url.Length == 0 ? "Enter the address of your signaling service." : "The address has to start with wss://. Only a service on this PC can use ws://.";
            return;
        }
        PhoneKeys? keys = null;
        try { keys = PhoneKeys.Load(Path.Combine(AppPaths.ConfigDirectory, "phone-identity.json")); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { Log.Error("The identity for phone access could not be read", error); }
        if (keys == null)
        {
            Problem = "The key of this PC could not be read or protected. Phones cannot connect.";
            return;
        }
        var link = _link = new PhoneLink(service, keys, _devices, HostName);
        void Post(Action action) => Dispatcher.UIThread.Post(() => { if (_link == link) action(); });
        link.StateChanged += (reached, problem) => Post(() =>
        {
            (IsReached, Problem) = (reached, reached ? "" : problem.Length > 0 ? problem : "The signaling service cannot be reached. Skyreach keeps trying.");
            Changed?.Invoke();
        });
        link.PairingRequested += request => Post(() =>
        {
            (Pairing, Request) = (null, request);
            Changed?.Invoke();
        });
        link.Connected += (phone, peer, _) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_link != link || _devices.Find(phone.Id) == null) { peer.Dispose(); return; }
                if (!_sessions.TryGetValue(phone.Id, out var session))
                {
                    _sessions[phone.Id] = session = new PhoneSession(phone.Id, HostName, _desk, action => Dispatcher.UIThread.Post(action));
                    session.ConnectionChanged += () => Changed?.Invoke();
                }
                _desk.Refresh();
                session.Attach(peer);
                _timer.Start();
            });
        };
        link.Start();
    }

    private static string HostName => Environment.MachineName;

    private void Tick()
    {
        foreach (var session in _sessions.Values) session.Tick();
        // What a phone missed for longer than this, it gets as a whole again.
        foreach (var (id, session) in _sessions.Where(s => !s.Value.IsConnected && DateTime.UtcNow - s.Value.Left > PhoneSession.Remembers).ToList())
        {
            _sessions.Remove(id);
            session.Dispose();
        }
        if (_sessions.Count == 0) _timer.Stop();
    }

    public void StartPairing()
    {
        if (_link == null) return;
        Request = null;
        Pairing = _link.StartPairing();
        _pairingTimer.Start();
        Changed?.Invoke();
    }

    public void StopPairing()
    {
        _link?.StopPairing();
        _pairingTimer.Stop();
        Pairing = null;
        Changed?.Invoke();
    }

    public void Answer(bool accept)
    {
        if (Request is not { } request) return;
        Request = null;
        _link?.Answer(request, accept);
        Changed?.Invoke();
    }

    public void Revoke(string id)
    {
        if (_link != null) _link.Revoke(id);
        else _devices.Revoke(id);
        if (_sessions.Remove(id, out var session))
        {
            session.Detach("revoked");
            session.Dispose();
        }
        Changed?.Invoke();
    }

    private void Stop()
    {
        _timer.Stop();
        _pairingTimer.Stop();
        foreach (var session in _sessions.Values) session.Dispose();
        _sessions.Clear();
        _link?.Dispose();
        (_link, IsReached, Problem, Pairing, Request, _applied) = (null, false, "", null, null, default);
    }
}

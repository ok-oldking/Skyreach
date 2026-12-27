using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Channels;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Phone;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Radios;

namespace Skyreach.Platform.Windows;

/// <summary>
/// Phones a few metres away exchange the signed signals over Bluetooth LE when they do not find this PC in the network. Only the handshake goes here:
/// the conversation and the sound still need a direct path over IP. Windows pairs nothing, because the signals prove themselves.
/// </summary>
internal sealed class WindowsPhoneRadio : IPhoneEntrance
{
    private static readonly Guid ServiceId = new(PhoneRadio.Service), UpId = new(PhoneRadio.Up), DownId = new(PhoneRadio.Down);
    private const int MostVisitors = 4;
    private static readonly TimeSpan SignInTime = TimeSpan.FromSeconds(15), LongestVisit = TimeSpan.FromMinutes(6);
    private readonly ConcurrentDictionary<string, Guest> _guests = new();
    private readonly CancellationTokenSource _stop = new();
    private GattServiceProvider? _provider;
    private GattLocalCharacteristic? _down;
    private Radio? _radio;
    private Func<string, Action<string>, Action, PhoneVisitor> _welcome = null!;

    public string Kind => "ble";
    public bool IsOpen { get; private set; }
    public event Action? Changed;

    public void Start(Func<string, Action<string>, Action, PhoneVisitor> welcome)
    {
        _welcome = welcome;
        _ = Task.Run(async () =>
        {
            try { await OpenAsync(); }
            // A PC without Bluetooth, or a driver that cannot be found by others. The other ways do not need it.
            catch (Exception error) { Log.Info($"Phone access: Bluetooth is not available ({error.GetType().Name})"); }
        });
    }

    private async Task OpenAsync()
    {
        if (await BluetoothAdapter.GetDefaultAsync() is not { IsLowEnergySupported: true, IsPeripheralRoleSupported: true } adapter)
        {
            Log.Info("Phone access: this PC has no Bluetooth that phones can find");
            return;
        }
        var created = await GattServiceProvider.CreateAsync(ServiceId);
        if (created.Error != BluetoothError.Success) { Log.Info($"Phone access: Bluetooth is not available ({created.Error})"); return; }
        var service = created.ServiceProvider.Service;
        var up = await service.CreateCharacteristicAsync(UpId, new() { CharacteristicProperties = GattCharacteristicProperties.Write, WriteProtectionLevel = GattProtectionLevel.Plain });
        var down = await service.CreateCharacteristicAsync(DownId, new() { CharacteristicProperties = GattCharacteristicProperties.Notify, ReadProtectionLevel = GattProtectionLevel.Plain });
        if (up.Error != BluetoothError.Success || down.Error != BluetoothError.Success || _stop.IsCancellationRequested) return;
        (_provider, _down) = (created.ServiceProvider, down.Characteristic);
        up.Characteristic.WriteRequested += OnWrite;
        _down.SubscribedClientsChanged += (_, _) => FollowClients();
        _provider.AdvertisementStatusChanged += (_, e) =>
        {
            var open = e.Status is GattServiceProviderAdvertisementStatus.Started or GattServiceProviderAdvertisementStatus.StartedWithoutAllAdvertisementData;
            if (open == IsOpen || _stop.IsCancellationRequested) return;
            IsOpen = open;
            Log.Info($"Phone access: {(open ? "phones nearby can connect with Bluetooth" : "Bluetooth is off")}");
            Changed?.Invoke();
        };
        Advertise();
        _radio = await adapter.GetRadioAsync();
        // Windows does not begin again by itself after the user turned Bluetooth off and on.
        if (_radio != null) _radio.StateChanged += (radio, _) => { if (radio.State == RadioState.On) Advertise(); };
    }

    private void Advertise()
    {
        try { if (!_stop.IsCancellationRequested) _provider?.StartAdvertising(new() { IsConnectable = true, IsDiscoverable = true }); }
        catch (Exception error) { Log.Info($"Phone access: Bluetooth could not be started ({error.GetType().Name})"); }
    }

    /// <summary>A phone that listens is a guest, until it stops listening or goes away.</summary>
    private void FollowClients()
    {
        var clients = _down!.SubscribedClients.ToDictionary(c => c.Session.DeviceId.Id);
        foreach (var id in _guests.Keys.Where(id => !clients.ContainsKey(id)).ToList())
            if (_guests.TryRemove(id, out var gone)) gone.End();
        foreach (var (id, client) in clients)
        {
            if (_guests.ContainsKey(id) || _guests.Count >= MostVisitors) continue;
            var guest = new Guest(_down, client, _stop.Token);
            if (!_guests.TryAdd(id, guest)) continue;
            guest.Begin(_welcome);
        }
    }

    private async void OnWrite(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        var pause = args.GetDeferral();
        try
        {
            var request = await args.GetRequestAsync();
            if (request == null) return;
            var known = _guests.TryGetValue(args.Session.DeviceId.Id, out var guest) && request.Offset == 0;
            if (known) guest!.Hear(request.Value.ToArray());
            if (request.Option == GattWriteOption.WriteWithResponse)
                if (known) request.Respond(); else request.RespondWithProtocolError(GattProtocolError.UnlikelyError);
        }
        catch (Exception error) { Log.Debug($"Phone access: a Bluetooth message was lost ({error.GetType().Name})"); }
        finally { pause.Complete(); }
    }

    private sealed class Guest
    {
        private readonly GattLocalCharacteristic _down;
        private readonly GattSubscribedClient _client;
        private readonly CancellationTokenSource _ended;
        private readonly Channel<string> _out = Channel.CreateBounded<string>(128);
        private readonly Channel<byte[]> _in = Channel.CreateBounded<byte[]>(512);
        private PhoneVisitor? _visitor;

        public Guest(GattLocalCharacteristic down, GattSubscribedClient client, CancellationToken stop)
        {
            (_down, _client) = (down, client);
            _ended = CancellationTokenSource.CreateLinkedTokenSource(stop);
        }

        public void Begin(Func<string, Action<string>, Action, PhoneVisitor> welcome)
        {
            var visitor = _visitor = welcome(PhoneRadio.Place, text => { if (!_out.Writer.TryWrite(text)) End(); }, End);
            _ended.CancelAfter(SignInTime);
            _ = Task.Run(async () =>
            {
                var parts = new PhoneParts();
                var signedIn = false;
                try
                {
                    await foreach (var part in _in.Reader.ReadAllAsync(_ended.Token))
                    {
                        if (parts.Add(part) is not { } text) continue;
                        visitor.Hear(text);
                        if (signedIn || visitor.Id == null) continue;
                        signedIn = true;
                        _ended.CancelAfter(LongestVisit);
                    }
                }
                catch (Exception error) when (error is OperationCanceledException or InvalidDataException) { }
                finally { visitor.Leave(); }
            });
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (var text in _out.Reader.ReadAllAsync(_ended.Token))
                        foreach (var part in PhoneParts.Split(text, Math.Clamp(_client.Session.MaxPduSize - 3, 20, 509)))
                            await _down.NotifyValueAsync(part.AsBuffer(), _client);
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { Log.Debug($"Phone access: a phone could not be told over Bluetooth ({error.GetType().Name})"); End(); }
            });
            visitor.Greet();
        }

        public void Hear(byte[] part) { if (!_in.Writer.TryWrite(part)) End(); }

        public void End()
        {
            _ended.Cancel();
            _visitor?.Leave();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        IsOpen = false;
        try { _provider?.StopAdvertising(); }
        catch (Exception error) { Log.Debug($"Phone access: Bluetooth could not be stopped ({error.GetType().Name})"); }
        _provider = null;
    }
}

using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using Skyreach.Platform.Windows;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>One desktop session, shared by the composer and Recording settings. Never saved.</summary>
public sealed partial class VirtualMicPanel : ObservableObject
{
    private readonly AppHost _host;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly List<PhoneSpeech> _phones = [];
    private PhoneSpeech? _invited;
    private PhoneMicBuffer? _input;
    private DateTime _deadline;
    private string? _notice;
    private bool _phone, _started;
    internal Func<bool>? Busy;
    internal event Action? Ending;
    internal event Action? RoutingChanged;
    internal bool Invited(PhoneSpeech phone) => _invited == phone;
    internal string? Epoch { get; private set; }
    internal bool UsingPhone => _invited != null;
    public bool Active => _started || UsingPhone;
    public bool Idle => !Active;
    public bool Ready => _host.VirtualMic?.Ready == true;
    public bool Pending => Active && !Ready;
    public bool UseIPhone
    {
        get => _phone;
        set
        {
            if (Active || !SetProperty(ref _phone, value)) return;
            _notice = null;
            Refresh();
        }
    }

    internal VirtualMicPanel(AppHost host)
    {
        _host = host;
        _timer.Tick += (_, _) =>
        {
            if (_started && _host.VirtualMic?.Active != true) Stop(_host.VirtualMic?.Error ?? T("Stopped"));
            else if (!_started && DateTime.UtcNow > _deadline) Stop(T("iPhone request expired"));
            else Refresh();
        };
    }

    internal void Presence(PhoneSpeech phone, bool connected)
    {
        if (connected && phone.SupportsVirtualMic) _phones.Add(phone);
        if (!connected)
        {
            _phones.Remove(phone);
            if (Invited(phone)) Stop(T("iPhone disconnected"));
        }
        Refresh();
    }

    private bool Available => _host.CanStartVirtualMic && Busy?.Invoke() != true;
    public string Source => UseIPhone ? _invited?.DeviceName ?? "iPhone" : "Razer Seiren V3 Mini";
    public string ActionText => Active ? T("Stop") : T("Start virtual mic");
    public string Tip => T("Virtual microphone") + " · " + Source + "\n" + Status;
    public string Status => _notice ??
        (Ready ? T("Virtual mic is on") :
        _started ? T("Starting the microphone…") :
        UsingPhone ? T("Tap Allow on {0}", Source) :
        !Available ? T("Switch to computer audio and stop recording and free mic before starting.") :
        UseIPhone && _phones.Count != 1 ? T("Connect one updated iPhone") : T("Stopped"));

    [RelayCommand]
    internal void Toggle()
    {
        if (Active) { Stop(); return; }
        _notice = null;
        if (_host.VirtualMic is not { } mic || !Available || !CableReady()) { Refresh(); return; }
        if (UseIPhone)
        {
            if (_phones.Count != 1) { Refresh(); return; }
            _deadline = DateTime.UtcNow.AddSeconds(60);
            Epoch = Guid.NewGuid().ToString("N");
            _invited = _phones[0];
            _invited.NotifyAudio();
        }
        else
        {
            _started = true;
            mic.Start();
        }
        _timer.Start();
        RoutingChanged?.Invoke();
        Refresh();
    }

    internal string? Respond(PhoneSpeech phone, string action)
    {
        if (!Invited(phone) || !_host.PcAudio) return "conflict";
        if (action == "mic.stop") { Stop(); return null; }
        if (!Available || _started || phone.Connection == null || _host.VirtualMic is not { } mic) return "busy";
        _input = new();
        phone.Connection.Uplink += _input.Receive;
        _started = true;
        mic.Start(_input);
        Refresh();
        return null;
    }

    internal void Stop(string? notice = null)
    {
        _timer.Stop();
        var phone = _invited;
        if (_input != null && phone?.Connection is { } connection) connection.Uplink -= _input.Receive;
        if (_started) Ending?.Invoke();
        _host.VirtualMic?.Stop();
        _input = null;
        _started = false;
        _invited = null;
        Epoch = null;
        _notice = notice;
        phone?.NotifyAudio();
        RoutingChanged?.Invoke();
        Refresh();
    }

    internal void Refresh()
    {
        OnPropertyChanged(nameof(Active));
        OnPropertyChanged(nameof(Idle));
        OnPropertyChanged(nameof(Ready));
        OnPropertyChanged(nameof(Pending));
        OnPropertyChanged(nameof(Source));
        OnPropertyChanged(nameof(Tip));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(ActionText));
    }
}

using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using Skyreach.Core.Platform;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>Only user selections are saved. The transport and its grant live for one session.</summary>
public sealed partial class VirtualMicPanel : ObservableObject
{
    private readonly AppHost _host;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly List<PhoneSpeech> _phones = [];
    private PhoneSpeech? _source, _previous;
    private Action<uint, uint, byte[]>? _input;
    private string? _notice;
    private bool _phone, _started, _prepared, _resumeFree, _running;
    private DateTime _deadline;
    internal OverlayViewModel View { get; set; } = null!;
    internal event Action? Ending;
    internal event Action? RoutingChanged;
    internal string? Epoch { get; private set; }
    internal bool Started => _started;
    internal bool UsingPhone => _source != null;
    internal bool BlocksSwitch => UsingPhone || Pending;
    internal bool Opening(PhoneSpeech phone) => _source == phone && Epoch != null;
    internal bool Preparing(PhoneSpeech phone) => Active && Epoch == null && !Ready && (_source == phone || _previous == phone);
    public bool Active { get; private set; }
    public bool Idle => !Active;
    public bool Ready => _host.VirtualMic?.Ready == true;
    public bool Pending => Active && !Ready;
    public bool UseIPhone
    {
        get => _phone;
        set
        {
            if (Active || !SetProperty(ref _phone, value)) return;
            _host.Store.Update(s =>
            {
                s.AudioChoices.IPhone = value;
                if (Requested && value && _phones.Count == 1) s.AudioChoices.Device = _phones[0].Device;
            });
            _notice = null;
            Refresh();
        }
    }

    internal VirtualMicPanel(AppHost host)
    {
        _host = host;
        _phone = host.Settings.AudioChoices.IPhone;
        Probe = () => host.VirtualMic?.ProbeCable() ?? CableState.Unavailable;
        Install = cancel => host.VirtualMic?.InstallCableAsync(cancel) ?? Task.FromResult(CableState.Unavailable);
        _timer.Tick += (_, _) => Advance();
    }

    internal void Presence(PhoneSpeech phone, bool connected)
    {
        if (connected && !phone.IsAndroid) _phones.Add(phone);
        if (!connected)
        {
            _phones.Remove(phone);
            if (_previous == phone) { _previous = null; _resumeFree = false; }
            if (_source == phone) Stop(T("iPhone disconnected"));
        }
        Refresh();
    }

    public string Source => UseIPhone ? _source?.DeviceName ?? "iPhone" : "Razer Seiren V3 Mini";
    public bool Requested => _host.Settings.AudioChoices.Virtual == true;
    public string ActionText => Active || Requested ? T("Stop") : T("Start virtual mic");
    public string Tip => T("Virtual microphone") + " · " + Source + "\n" + Status;
    public string Status => _notice ??
        (Ready ? T("Virtual mic is on") :
        Active && !_prepared ? T("Waiting for the current recording to finish…") :
        Active && !_host.PcAudio ? T("Switching…") :
        Active ? T("Starting the microphone…") :
        UseIPhone && _phones.Count != 1 ? T("Connect one updated iPhone") : T("Stopped"));

    [RelayCommand]
    internal void Toggle()
    {
        if (Active || Requested) { StopByUser(); return; }
        StartByUser();
    }

    internal void StartByUser()
    {
        var source = UseIPhone && _phones.Count == 1 ? _phones[0] : null;
        if (!UseIPhone || source is { SupportsVirtualMic: true }) Remember(source);
        Start(source);
    }

    private void Remember(PhoneSpeech? source)
    {
        _host.Store.Update(s =>
        {
            var saved = s.AudioChoices;
            saved.Virtual = true;
            saved.IPhone = source != null;
            saved.Device = source?.Device;
            saved.FreeOnVirtual = true;
        });
    }

    internal void StopByUser()
    {
        _retryAt = null;
        _host.Store.Update(s => s.AudioChoices.Virtual = false);
        Stop();
        _notice = null;
        Refresh();
        RoutingChanged?.Invoke();
    }

    internal void Restore()
    {
        var saved = _host.Settings.AudioChoices;
        if (Active || !Requested || _host.IsClosing || Installing || View.SwitchingAudio) return;
        var source = saved.IPhone ? _phones.FirstOrDefault(p => p.Device == saved.Device &&
            p.SyncChoices && p.SupportsVirtualMic && p.Connection != null) : null;
        if (saved.IPhone && source == null) return;
        SetProperty(ref _phone, saved.IPhone, nameof(UseIPhone));
        Start(source);
    }

    private DateTime? _retryAt;
    internal void Recover()
    {
        if (_retryAt is not { } at || DateTime.UtcNow < at) return;
        _retryAt = null;
        Restore();
    }

    private void Start(PhoneSpeech? source)
    {
        _retryAt = null;
        _notice = null;
        if (source != null) source.VirtualError = null;
        if (_host.VirtualMic == null || Installing) _notice = T("Check VB-CABLE in Recording settings.");
        else if (UseIPhone && source == null) _notice = T("Connect one updated iPhone");
        else if (source is { SupportsVirtualMic: false } || View.AudioOwner is { SupportsRelease: false })
            _notice = T("Update Skyreach Client on the phone.");
        else if (View.SwitchingAudio || (!View.PcAudio && View.AudioOwner == null)) _notice = T("Switching…");
        else if (!CableReady())
        {
            _notice = CableStatus;
            _retryAt = DateTime.UtcNow.AddSeconds(10);
        }
        if (_notice != null)
        {
            if (source != null) { source.VirtualError = _notice; source.NotifyAudio(); }
            Refresh();
            return;
        }
        _source = source;
        _previous = View.AudioOwner;
        Active = true;
        _timer.Start();
        Advance();
        RoutingChanged?.Invoke();
    }

    // Do not tear down capture, pending transcription or an unsent utterance.
    // Wait for the ordinary end event, then hand over the route exactly once.
    internal void Advance()
    {
        if (!Active) return;
        if (_started)
        {
            if (_host.VirtualMic?.Active != true)
            {
                Stop(_host.VirtualMic?.Error ?? T("Stopped"));
                _retryAt = DateTime.UtcNow.AddSeconds(5);
                return;
            }
            if (Ready && !_running)
            {
                _running = true;
                if (_host.Settings.AudioChoices.Free ?? _resumeFree) View.ResumeFreeMic();
                RoutingChanged?.Invoke();
            }
            Refresh();
            return;
        }
        if (!_prepared)
        {
            if (View.HasPendingCapture || _previous?.HasPendingCapture == true) { Refresh(); return; }
            _resumeFree = View.FreeMicOn || _previous?.FreeMicOn == true;
            _prepared = true;
            _deadline = DateTime.UtcNow.AddSeconds(15);
            View.StopFreeMic();
            if (_previous != null) View.ReleaseForMic(_previous);
        }
        if (DateTime.UtcNow > _deadline) { Stop(T("Phone did not respond. Open Skyreach Client in the foreground.")); return; }
        if (!_host.PcAudio || !_host.CanStartVirtualMic) { Refresh(); return; }
        if (_source == null)
        {
            _started = true;
            _host.VirtualMic!.Start();
        }
        else if (Epoch == null)
        {
            Epoch = Guid.NewGuid().ToString("N");
            _source.NotifyAudio();
        }
        Refresh();
    }

    internal string? Control(PhoneSpeech phone, string action)
    {
        if (!phone.SupportsVirtualMic || !_phones.Contains(phone) || phone.Connection == null) return "unavailable";
        if (action == "mic.start")
        {
            if (Active) return "busy";
            UseIPhone = true;
            Remember(phone);
            Start(phone);
            return null;
        }
        if (_source != phone) return "conflict";
        if (action == "mic.open")
        {
            if (Epoch == null || !_host.PcAudio || _started) return "conflict";
            _started = true;
            _input = _host.VirtualMic!.StartPhone();
            phone.Connection.Uplink += _input;
            Refresh();
            return null;
        }
        if (action is not ("mic.stop" or "mic.denied" or "mic.failed" or "mic.background")) return "conflict";
        if (action == "mic.stop") { StopByUser(); return null; }
        Stop(action switch
        {
            "mic.denied" => T("Allow microphone access in iPhone Settings."),
            "mic.background" => T("Open Skyreach Client in the foreground."),
            "mic.failed" => T("Could not start iPhone audio. Check the microphone and other calls."),
            _ => null
        });
        return null;
    }

    internal void Stop(string? notice = null)
    {
        if (!Active) return;
        _timer.Stop();
        var phone = _source;
        var previous = _previous;
        var rollback = _prepared && !_running && !Ready;
        if (_input != null && phone?.Connection is { } connection) connection.Uplink -= _input;
        if (_running || Ready) Ending?.Invoke();
        _host.VirtualMic?.Stop();
        _input = null;
        Active = _started = _prepared = _running = false;
        _source = _previous = null;
        Epoch = null;
        _notice = notice;
        if (phone != null) phone.VirtualError = notice ?? (rollback ? T("Stopped") : null);
        if (rollback && !_host.IsClosing && phone?.SyncChoices != true)
        {
            if (previous != null) previous.VirtualError = notice ?? T("Stopped");
            View.RestoreBeforeMic(previous, _resumeFree);
        }
        _resumeFree = false;
        phone?.NotifyAudio();
        RoutingChanged?.Invoke();
        Refresh();
    }

    internal void Refresh()
    {
        OnPropertyChanged(nameof(Requested));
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

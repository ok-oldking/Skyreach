using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Skyreach.App.Services;
using Skyreach.Core.Diagnostics;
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
    private PhoneMicPacket? _input;
    private string? _notice;
    private bool _started, _prepared, _resumeFree, _running, _manual, _reopen;
    private DateTime _deadline;
    internal OverlayViewModel View { get; set; } = null!;
    internal event Action? Ending;
    internal event Action? RoutingChanged;
    internal string? Epoch { get; private set; }
    internal bool Started => _started;
    internal bool UsingPhone => _source != null;
    internal bool Opening(PhoneSpeech phone) => _source == phone && Epoch != null;
    internal bool Preparing(PhoneSpeech phone) => Active && Epoch == null && !Ready && (_source == phone || _previous == phone);
    public bool Active { get; private set; }
    public bool Idle => !Active;
    public bool Ready => _host.VirtualMic?.Ready == true;
    public bool Pending => Active && !Ready;
    internal VirtualMicPanel(AppHost host)
    {
        _host = host;
        Probe = () => host.VirtualMic?.ProbeCable() ?? CableState.Unavailable;
        Install = cancel => host.VirtualMic?.InstallCableAsync(cancel) ?? Task.FromResult(CableState.Unavailable);
        _timer.Tick += (_, _) => Advance();
    }

    internal void Presence(PhoneSpeech phone, bool connected)
    {
        if (connected && phone.IsIos) _phones.Add(phone);
        if (!connected)
        {
            _phones.Remove(phone);
            if (_previous == phone) { _previous = null; _resumeFree = false; }
            if (_source == phone) Stop(T("iPhone disconnected"));
            if (_host.Settings.AudioChoices.Device == phone.Device) _outputBlocked = false;
        }
        Refresh();
    }

    internal PhoneSpeech? SourcePhone => _source;
    public string Source => _source is { } phone ? IPhoneLabel(phone) : T("iPhone mic");
    public bool Requested => _host.Settings.AudioChoices is { Virtual: true, IPhone: true };
    public bool Waiting => (Active || Requested) && !Ready;
    public string Status => _notice ??
        (Ready ? T("Virtual mic is on") :
        Active && !_prepared ? T("Waiting for the current recording to finish…") :
        Active && !_host.PcAudio ? T("Switching…") :
        Active ? T("Starting the microphone…") :
        Requested ? T("Waiting for the selected iPhone") : T("Stopped"));

    private static string IPhoneLabel(PhoneSpeech phone) =>
        phone.DeviceName == "iPhone" ? T("iPhone mic") : T("iPhone mic · {0}", phone.DeviceName);

    private bool Available(PhoneSpeech phone) =>
        phone is { SupportsVirtualMic: true, Connection: not null } && _phones.Contains(phone);

    private void Remember(PhoneSpeech source)
    {
        // The replies stay where they are read now.
        var onPhone = View.ReadingOnPhone;
        _host.Store.Update(s =>
        {
            var saved = s.AudioChoices;
            saved.PhoneOutputOnVirtual = onPhone;
            saved.Virtual = saved.IPhone = true;
            saved.ResumeVirtual = false;
            saved.Device = source.Device;
            saved.FreeOnVirtual = true;
        });
    }

    internal void StopByUser(bool keepPhone = false)
    {
        _retryAt = null;
        var free = View.FreeMicSelected;
        _host.Store.Update(s =>
        {
            s.AudioChoices.Virtual = false;
            s.AudioChoices.ResumeVirtual = false;
            s.AudioChoices.Owner = keepPhone || View.AudioOwner != null && !View.SwitchingAudio ? "phone" : "pc";
            if (keepPhone)
            {
                s.AudioChoices.FreeOnVirtual = false;
                s.AudioChoices.KeepOutput();
                // It can be on since before there was a saved choice. Only the user turns it off.
                if (free) s.AudioChoices.Free ??= true;
            }
        });
        Stop(restore: false);
        _notice = null;
        RoutingChanged?.Invoke();
    }

    internal void Restore()
    {
        var saved = _host.Settings.AudioChoices;
        if (Active || !Requested || _host.IsClosing || Installing || View.SwitchingAudio) return;
        var source = _phones.FirstOrDefault(p => p.Device == saved.Device && p.SyncChoices && Available(p));
        if (source == null) return;
        if (CableKnown && !_cableReady) _ = RecheckCableAsync();
        else Start(source);
    }

    internal bool EnableSharing(PhoneSpeech phone)
    {
        if (Active || !Available(phone)) return false;
        Start(phone, manual: true);
        return Active;
    }

    internal void RetrySharing() => _retryAt = DateTime.UtcNow.AddSeconds(10);

    private DateTime? _retryAt;
    internal void Recover()
    {
        if (_retryAt is not { } at || DateTime.UtcNow < at) return;
        _retryAt = null;
        if (CableKnown && !_cableReady) _ = RecheckCableAsync();
        else Resume();
    }

    private void Resume()
    {
        if (_host.Settings.AudioChoices.ResumeVirtual && View.AudioOwner is { IsIos: true, Selected: true } phone)
            EnableSharing(phone);
        else Restore();
    }

    /// <summary>A cable that was missing or busy is looked for again without holding back the view.</summary>
    private async Task RecheckCableAsync()
    {
        await ProbeCableAsync();
        if (_host.IsClosing || Active) return;
        if (_cableReady) { Resume(); return; }
        if (Requested) _notice = CableStatus;
        _retryAt = DateTime.UtcNow.AddSeconds(10);
        Refresh();
    }

    private void Start(PhoneSpeech source, bool manual = false)
    {
        _retryAt = null;
        _notice = null;
        source.VirtualError = null;
        if (_host.VirtualMic == null || Installing) _notice = T("Check VB-CABLE in Recording settings.");
        else if (!Available(source) || View.AudioOwner is { SupportsRelease: false })
            _notice = T("Update Skyreach Client on the phone.");
        else if (View.SwitchingAudio || (!View.PcAudio && View.AudioOwner == null)) _notice = T("Switching…");
        else if (!CableReady())
        {
            _notice = CableStatus;
            _retryAt = DateTime.UtcNow.AddSeconds(10);
        }
        if (_notice != null)
        {
            source.VirtualError = _notice;
            source.NotifyAudio();
            Refresh();
            return;
        }
        if (manual)
        {
            Remember(source);
            _outputBlocked = false;
        }
        _manual = manual;
        _source = source;
        _previous = View.AudioOwner;
        Active = true;
        _timer.Start();
        Advance();
        RoutingChanged?.Invoke();
        _ = VerifyCableAsync(source, ++_attempt);
    }

    private int _attempt;

    /// <summary>
    /// The cable was there the last time. To open both of its ends again takes half a second, and seconds during a call of another app. The
    /// virtual microphone restarts often then, so that must not happen on the thread of the view.
    /// </summary>
    private async Task VerifyCableAsync(PhoneSpeech source, int attempt)
    {
        if (!_verifyLater) return;
        _verifyLater = false;
        CableState? state = null;
        Exception? problem = null;
        try { state = await Task.Run(Probe); }
        catch (Exception ex) { problem = ex; }
        // Once the cable is open, only the microphone itself can tell.
        if (_host.IsClosing || !Active || _started || attempt != _attempt) return;
        if (problem != null) SetupError(problem);
        else ShowCable(state!.Value);
        if (_cableReady) return;
        Log.Info($"Virtual mic not started: cable {state?.ToString() ?? problem!.GetType().Name}");
        if (_manual)
        {
            // The phone can still serve as a normal mic if the cable went away.
            ClearVirtual();
            View.KeepPhoneWithoutCable(source);
            source.VirtualError = CableStatus;
            source.NotifyAudio();
            RetrySharing();
            return;
        }
        Stop(CableStatus);
        _retryAt = DateTime.UtcNow.AddSeconds(10);
    }

    /// <summary>
    /// A press on the phone replaced the virtual microphone with an ordinary one, which the phone has closed again. It goes on sending
    /// silence, and only opens the virtual microphone for a new invitation. One comes as soon as nothing said is pending.
    /// </summary>
    internal void PhoneMicClosed(PhoneSpeech phone)
    {
        if (_source != phone || !_running) return;
        _reopen = true;
        Advance();
    }

    private void Reopen(PhoneSpeech phone) => View.ChangeRoute(() =>
    {
        End("The phone closed its microphone after a press. It is asked to open it again.", restore: false);
        Start(phone);
    });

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
            if (_reopen && !View.HasPendingCapture && _source is { } phone) { Reopen(phone); return; }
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
        if (_source != null && Epoch == null)
        {
            Epoch = Guid.NewGuid().ToString("N");
            _source.NotifyAudio();
        }
        Refresh();
    }

    internal string? Control(PhoneSpeech phone, string action)
    {
        if (!Available(phone) || phone.Connection == null) return "unavailable";
        if (action == "mic.start")
        {
            if (Active) return "busy";
            Start(phone, manual: true);
            return null;
        }
        if (_source != phone) return "conflict";
        if (action == "mic.open")
        {
            if (Epoch == null || !_host.PcAudio || _started) return "conflict";
            try
            {
                _input = _host.VirtualMic!.StartPhone();
                phone.Connection.Uplink += _input;
                _started = true;
            }
            catch (Exception error)
            {
                Log.Error("Could not start the iPhone microphone", error);
                Stop(T("Could not start iPhone audio. Check the microphone and other calls."));
                return "unavailable";
            }
            Refresh();
            return null;
        }
        if (action is not ("mic.stop" or "mic.denied" or "mic.failed" or "mic.background")) return "conflict";
        if (action == "mic.stop") { View.ChangeRoute(() => StopByUser()); return null; }
        if (action == "mic.failed" && PlayingBrokeTheMic(phone))
        {
            Stop(T("Starting the microphone…"));
            _retryAt = DateTime.UtcNow.AddSeconds(1);
            return null;
        }
        Stop(action switch
        {
            "mic.denied" => T("Allow microphone access in iPhone Settings."),
            "mic.background" => T("Open Skyreach Client in the foreground."),
            "mic.failed" => T("Could not start iPhone audio. Check the microphone and other calls."),
            _ => null
        });
        return null;
    }

    internal void Stop(string? notice = null, bool restore = true)
    {
        if (Active) View.ChangeRoute(() => End(notice, restore));
    }

    private void End(string? notice, bool restore)
    {
        // Free mic goes off and on again with it, which looks like a click in the log.
        Log.Info($"Virtual mic stopped started={_started} ready={_running || Ready} reason={notice ?? "route changed"}");
        _timer.Stop();
        var phone = _source;
        var previous = _previous;
        var rollback = _prepared && !_running && !Ready;
        if (_input != null && phone?.Connection is { } connection) connection.Uplink -= _input;
        if (_running || Ready) Ending?.Invoke();
        _host.VirtualMic?.Stop();
        _input = null;
        Active = _started = _prepared = _running = _reopen = false;
        _source = _previous = null;
        Epoch = null;
        _notice = notice;
        if (phone != null) phone.VirtualError = notice;
        if (restore && rollback && !_host.IsClosing && !View.SwitchingAudio && previous != null)
        {
            previous.VirtualError = notice ?? T("Stopped");
            View.RestoreBeforeMic(previous, _resumeFree);
        }
        _resumeFree = false;
        phone?.NotifyAudio();
        RoutingChanged?.Invoke();
        Refresh();
    }

    internal void Refresh()
    {
        RouteReading();
        OnPropertyChanged(nameof(Requested));
        OnPropertyChanged(nameof(Active));
        OnPropertyChanged(nameof(Idle));
        OnPropertyChanged(nameof(Ready));
        OnPropertyChanged(nameof(Pending));
        OnPropertyChanged(nameof(Source));
        OnPropertyChanged(nameof(Tip));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(Waiting));
        OnPropertyChanged(nameof(InputLabel));
        View?.RefreshScene();
    }
}

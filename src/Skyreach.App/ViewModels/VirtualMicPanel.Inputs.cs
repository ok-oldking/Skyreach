using Skyreach.App.Services;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

internal sealed record MicInput(string Label, string? Device, PhoneSpeech? Phone, bool Enabled, bool Selected);

public sealed partial class VirtualMicPanel
{
    private string? _missingDevice;
    private DateTime _nextCheck;
    private bool _checking;
    private string PcName => _host.Settings.SttInputDevice is not { Length: > 0 } name ? T("System default") :
        _missingDevice == name ? T("{0} (not connected)", name) : name;

    // Refresh a named input without opening it or changing its saved selection.
    internal async Task CheckInputAsync()
    {
        var name = _host.Settings.SttInputDevice;
        if (_checking || name.Length == 0 || !_host.PcAudio || Requested || DateTime.UtcNow < _nextCheck) return;
        _checking = true;
        try
        {
            var names = await Task.Run(_host.Dictation.InputDevices);
            if (_host.IsClosing || name != _host.Settings.SttInputDevice) return;
            _nextCheck = DateTime.UtcNow.AddSeconds(3);
            var missing = names.Contains(name) ? null : name;
            if (missing == _missingDevice) return;
            _missingDevice = missing;
            Refresh();
        }
        finally { _checking = false; }
    }

    public string InputLabel => View?.AudioOwner is { } owner ? T("Phone · {0}", owner.DeviceName) :
        Waiting ? T("iPhone waiting") : Ready ? Source : PcName;
    public string Tip => T("Microphone") + " · " + InputLabel + "\n" +
        (View?.PlaybackLabel ?? T("PC playback")) + "\n" + T("Selecting a microphone switches playback to the PC.") +
        (Requested ? "\n" + Status : "");

    internal bool Busy => View.HasPendingCapture || View.AudioOwner?.HasPendingCapture == true;
    internal IReadOnlyList<MicInput> Inputs()
    {
        var choices = new List<MicInput>();
        var canPick = !View.SwitchingAudio && View.AudioOwner is not { SupportsRelease: false } && !Busy;
        if (_phones.Count == 0) choices.Add(new(T("iPhone not connected"), null, null, false, false));
        foreach (var phone in _phones)
        {
            var label = IPhoneLabel(phone);
            if (!Available(phone)) label += " · " + T("Update Skyreach Client on the phone.");
            choices.Add(new(label, null, phone, canPick && Available(phone) && !Installing &&
                (!Active || phone == _source), phone == _source || Requested && phone.Selected));
        }

        var names = _host.Dictation.InputDevices();
        var current = _host.Settings.SttInputDevice;
        bool Selected(string name) => View.PcAudio && !Requested && current == name;
        choices.Add(new(T("System default"), "", null, canPick, Selected("")));
        foreach (var name in names) choices.Add(new(name, name, null, canPick, Selected(name)));
        if (current.Length > 0 && !names.Contains(current))
            choices.Add(new(T("{0} (not connected)", current), current, null, false, Selected(current)));
        return choices;
    }

    // Only the click commits a preference. Losing a device or receiving a hello is never a PC choice.
    internal void Select(MicInput input)
    {
        if (!input.Enabled || View.SwitchingAudio || Busy || View.AudioOwner is { SupportsRelease: false }) return;
        if (input.Phone is { } phone)
        {
            if (!Active && Available(phone) && !Installing) Start(phone, manual: true);
            return;
        }
        if (input.Device is not { } name || name.Length > 0 && !_host.Dictation.InputDevices().Contains(name)) return;
        var resume = View.FreeMicSelected;
        _missingDevice = null;
        _host.Store.Update(s =>
        {
            s.SttInputDevice = name;
            var saved = s.AudioChoices;
            saved.Owner = "pc";
            saved.Virtual = saved.FreeOnVirtual = false;
        });
        ClearVirtual();
        View.SelectAudio(null);
        if (View.PcAudio && resume) View.ResumeFreeMic();
        RoutingChanged?.Invoke();
    }

    internal void ClearVirtual()
    {
        _retryAt = null;
        _notice = null;
        Stop(restore: false);
    }
}

using Skyreach.App.Services;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>One audio route. Full means that the phone records and plays. Every other choice plays on the PC.
/// Confirm means that choosing it cancels a recording, which the user has to agree to.</summary>
internal sealed record MicInput(string Label, string? Device, PhoneSpeech? Phone, bool Enabled, bool Selected,
    bool Full = false, bool Confirm = false);

public sealed partial class VirtualMicPanel
{
    private string? _missingDevice;
    private DateTime _nextCheck;
    private bool _checking;
    internal bool InputMissing => _missingDevice != null && _missingDevice == _host.Settings.SttInputDevice;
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
            UpdateInputStatus(names);
        }
        finally { _checking = false; }
    }

    internal void UpdateInputStatus(IReadOnlyList<string> names)
    {
        var name = _host.Settings.SttInputDevice;
        var missing = name.Length == 0 || names.Contains(name) ? null : name;
        if (missing == _missingDevice) return;
        _missingDevice = missing;
        Refresh();
    }

    public string InputLabel => View?.SwitchingAudio == true ? T("Switching…") :
        View?.AudioOwner is { } owner ? View.PhoneOnPc ? T("{0} → PC", owner.DeviceName) : T("Phone audio · {0}", owner.DeviceName) :
        Waiting ? T("iPhone waiting") : Ready ? Source : PcName;
    /// <summary>The full name of the input, which the picker can cut off, and where the sound plays.</summary>
    public string Tip => (View?.SwitchingAudio == true ? InputLabel :
        T("Microphone") + " · " + (View?.AudioOwner?.DeviceName ?? InputLabel) + "\n" +
        T("Playback") + " · " + (View?.Muted == true ? T("No playback") : View?.ReadingOnPhone == true ? View.RecordingPhone?.DeviceName ?? "iPhone" : T("Computer"))) + (Requested ? "\n" + Status : "");

    internal bool Busy => View.HasPendingCapture || View.AudioOwner?.HasPendingCapture == true;
    /// <param name="names">The microphones that the overlay already knows. Without them Windows is asked, which can take long during a call.</param>
    internal IReadOnlyList<MicInput> Inputs(IReadOnlyList<string>? names = null)
    {
        var choices = new List<MicInput>();
        var owner = View.AudioOwner;
        var canPick = !View.SwitchingAudio && owner is not { SupportsRelease: false } && !Busy;
        var saved = _host.Settings.AudioChoices.Device;
        if (Requested && _source == null && _phones.All(p => p.Device != saved))
            choices.Add(new(T("iPhone waiting"), null, null, false, owner == null));
        else if (_phones.Count == 0) choices.Add(new(T("iPhone not connected"), null, null, false, false));
        foreach (var phone in _phones)
        {
            var label = IPhoneLabel(phone);
            if (!Available(phone)) label += " · " + T("Update Skyreach Client on the phone.");
            choices.Add(new(label, null, phone, canPick && Available(phone) && !Installing &&
                (!Active || phone == _source),
                (owner == null || View.SwitchingAudio) && (phone == _source || Requested && phone.Selected)));
        }

        names ??= _host.Dictation.InputDevices();
        var current = _host.Settings.SttInputDevice;
        bool Selected(string name) => View.PcAudio && !Requested && current == name;
        var confirm = CancelsPhoneRecording;
        // Leaving a virtual microphone also has to work while the phone still releases its audio.
        var canUsePc = canPick || confirm || View.SwitchingAudio && (Active || Requested) && !Busy;
        choices.Add(new(T("System default"), "", null, canUsePc, Selected(""), Confirm: confirm));
        foreach (var name in names) choices.Add(new(name, name, null, canUsePc, Selected(name), Confirm: confirm));
        if (current.Length > 0 && !names.Contains(current))
            choices.Add(new(T("{0} (not connected)", current), current, null,
                canUsePc && !Selected(current), Selected(current), Confirm: confirm));
        return choices;
    }

    private bool CancelsPhoneRecording =>
        !View.SwitchingAudio && View.AudioOwner is { SupportsRelease: true, Recording: true };

    /// <summary>The connected phones that can record and play in place of the PC.</summary>
    internal IReadOnlyList<MicInput> PhoneInputs()
    {
        var owner = View.AudioOwner;
        var canSwitch = !View.SwitchingAudio && owner is not { SupportsRelease: false } && (!Busy || View.RecordingNow);
        var choices = new List<MicInput>();
        foreach (var phone in View.ConnectedPhones)
        {
            var current = phone == owner && !View.SwitchingAudio;
            var label = phone.DeviceName;
            if (!phone.SupportsRelease) label += " · " + T("Update Skyreach Client on the phone.");
            choices.Add(new(label, null, phone, current || canSwitch && phone.SupportsRelease, current,
                Full: true, Confirm: !current && View.RecordingNow));
        }
        if (choices.Count == 0) choices.Add(new(T("Phone (disconnected)"), null, null, false, false, Full: true));
        return choices;
    }

    // Only the click commits a preference. Losing a device or receiving a hello is never a PC choice.
    internal void Select(MicInput input, IReadOnlyList<string>? names = null)
    {
        if (!input.Enabled) return;
        if (input.Full)
        {
            if (input.Confirm || !View.RecordingNow || input.Phone == View.AudioOwner) View.SelectAudio(input.Phone);
            return;
        }
        var leaving = View.SwitchingAudio;
        if (leaving && (input.Phone != null || !Active && !Requested) ||
            Busy && !(input.Confirm && input.Phone == null && CancelsPhoneRecording) ||
            View.AudioOwner is { SupportsRelease: false }) return;
        if (input.Phone is { } phone)
        {
            if (!Active && Available(phone) && !Installing) Start(phone, manual: true);
            return;
        }
        if (input.Device is not { } name || name.Length > 0 && name != _host.Settings.SttInputDevice && !(names ?? _host.Dictation.InputDevices()).Contains(name)) return;
        UsePc(name);
    }

    internal void UsePc(string name)
    {
        var leaving = View.SwitchingAudio;
        var resume = View.FreeMicSelected;
        if (name != _host.Settings.SttInputDevice) _missingDevice = null;
        _host.Store.Update(s =>
        {
            s.SttInputDevice = name;
            var saved = s.AudioChoices;
            saved.Owner = "pc";
            saved.SuspendVirtual();
        });
        ClearVirtual();
        if (leaving) View.ReleaseToPc();
        else View.SelectAudio(null);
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

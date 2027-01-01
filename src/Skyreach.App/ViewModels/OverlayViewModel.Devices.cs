using Skyreach.App.Services;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary><see cref="Microphone"/> alone is the mode hold to talk. A device always shows what it is a part of.</summary>
public enum AudioIconKind { Microphone, PcMic, PhoneMic, Cable, Speaker, Headphones, PhoneSpeaker, Muted }

public sealed record AudioDevice(string Name, AudioIconKind Icon, bool Disconnected = false)
{
    public string Description => Disconnected ? T("{0} (not connected)", Name) : Name;
    public string ShortName
    {
        get
        {
            var split = Name.IndexOf(" (", StringComparison.Ordinal);
            if (split <= 0 || !Name.EndsWith(')')) return Name;
            var prefix = Name[..split];
            return prefix is "Microphone" or "Speakers" or "麦克风" or "扬声器" ? Name[(split + 2)..^1] : prefix;
        }
    }

    internal static AudioDevice Input(string name, bool missing = false) =>
        new(name.Length == 0 ? T("System default") : name,
            name.Contains("cable", StringComparison.OrdinalIgnoreCase) ? AudioIconKind.Cable : AudioIconKind.PcMic, missing);

    internal static AudioDevice Output(string name, bool missing = false)
    {
        var headphones = name.Contains("headphone", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("headset", StringComparison.OrdinalIgnoreCase) || name.Contains("耳机") ||
            name.Contains("耳麦") || name.Contains("AirPods", StringComparison.OrdinalIgnoreCase);
        return new(name, headphones ? AudioIconKind.Headphones : AudioIconKind.Speaker, missing);
    }

    /// <param name="named">With the name that the phone gives itself. It is in the language of the phone.</param>
    internal static AudioDevice Phone(PhoneSpeech phone, bool input, bool named) =>
        new(!named || phone.Kind == phone.DeviceName ? phone.Kind : $"{phone.Kind} · {phone.DeviceName}",
            input ? AudioIconKind.PhoneMic : AudioIconKind.PhoneSpeaker);
}

public sealed partial class OverlayViewModel
{
    internal PhoneSpeech? RecordingPhone => MicPanel.Requested
        ? MicPanel.SourcePhone ?? ConnectedPhones.FirstOrDefault(p => p.Selected && p.IsIos)
        : SwitchingAudio ? _nextPhone : AudioOwner;
    internal bool OfflinePhone => RecordingPhone == null && WaitingForInput && !SwitchingAudio;
    internal bool OfflineIPhone => OfflinePhone && Settings.AudioChoices.IPhone;
    internal bool ReadingOnPhone => !PhoneOnPc && (RecordingPhone != null || OfflinePhone);
    /// <summary>An iPhone is only "iPhone", unless there is another one to tell it from.</summary>
    internal AudioDevice PhoneDevice(PhoneSpeech phone, bool input) =>
        AudioDevice.Phone(phone, input, !phone.IsIos || ConnectedPhones.Count(p => p.IsIos) > 1);
    /// <summary>An output of the phone, or the phone alone for its own loudspeaker. The phone names them in its language.</summary>
    internal AudioDevice PhoneOutput(PhoneSpeech phone, string id, string output)
    {
        var device = PhoneDevice(phone, false);
        var itself = phone.IsIos && (id == "speaker" || output == phone.DeviceName || output is "iPhone" or "手机");
        return itself ? device : device with { Name = device.Name + " · " + (phone.IsIos && id == "earpiece" ? T("Earpiece") : output) };
    }
    public AudioDevice RecordingDevice => RecordingPhone is { } phone ? PhoneDevice(phone, true) :
        OfflinePhone ? new(OfflineIPhone ? "iPhone" : T("Phone"), AudioIconKind.PhoneMic, true) :
        AudioDevice.Input(PcInput, MicPanel.InputMissing);
    internal AudioDevice PcSpeaker => PcOutput.Length == 0 ? AudioDevice.Output(T("System default")) :
        Outputs.TryGetValue(PcOutput, out var label) ? AudioDevice.Output(label) :
        AudioDevice.Output(Settings.AudioChoices.PcOutputName is { Length: > 0 } saved ? saved : T("Reading device"), true);
    public AudioDevice ReadingDevice
    {
        get
        {
            if (Muted) return new(T("Off"), AudioIconKind.Muted);
            if (!ReadingOnPhone) return PcSpeaker;
            return RecordingPhone is { SelectedOutput: { } id } phone && phone.Outputs.TryGetValue(id, out var name)
                ? PhoneOutput(phone, id, name) : RecordingDevice with { Icon = AudioIconKind.PhoneSpeaker };
        }
    }
    public string DeviceTip => T("Recording: {0}\nReading aloud: {1}", RecordingDevice.Description +
        (MicPanel.Requested ? " · " + T("Virtual microphone") : ""), ReadingDevice.Description);

    internal event Action? DevicesChanged;
    internal void RefreshDevices()
    {
        OnPropertyChanged(nameof(RecordingDevice));
        OnPropertyChanged(nameof(ReadingDevice));
        OnPropertyChanged(nameof(DeviceTip));
        DevicesChanged?.Invoke();
    }

    internal bool PickInput(PhoneSpeech? phone, string input, bool confirmed) => ChangeRoute(() => MoveInput(phone, input, confirmed));

    private bool MoveInput(PhoneSpeech? phone, string input, bool confirmed)
    {
        if (SwitchingAudio) return false;
        if (confirmed) CancelPendingSpeech();
        if (RecordingNow && !confirmed || MicPanel.Busy && !RecordingNow) return false;
        if (phone == null)
        {
            if (input.Length != 0 && !(KnownInputs ?? _host.Dictation.InputDevices()).Contains(input)) return false;
            if (IsDictating && confirmed && AudioOwner == null)
            {
                if (!IsListening && Dictation != DictationPhase.Starting) return false;
                CancelTalking();
                MicPanel.UsePc(input);
                return true;
            }
            return ChooseScene(null, "pc", input, null, confirmed) == null;
        }

        if (!ConnectedPhones.Contains(phone) || !phone.SupportsRelease) return false;
        var share = phone.IsIos && (Settings.AudioChoices.ResumeVirtual || MicPanel.Requested);
        if (share && phone.SupportsVirtualMic)
        {
            if (confirmed && IsDictating) CancelTalking();
            if (confirmed) AudioOwner?.CancelManualCapture();
            if (MicPanel.Active) MicPanel.ClearVirtual();
            if (MicPanel.EnableSharing(phone)) return true;
        }
        // Selecting a microphone keeps local reading local, including a muted device.
        if (ChooseScene(phone, ReadingOnPhone ? "phone" : "hybrid", null, null, confirmed) != null) return false;
        if (share && !MicPanel.Requested) MicPanel.RetrySharing();
        return true;
    }

    internal bool PickReading(PhoneSpeech? phone, string? output, bool confirmed)
    {
        if (SwitchingAudio || phone != null && phone != RecordingPhone) return false;
        if (phone != null && output != null && !phone.Outputs.ContainsKey(output)) return false;
        if (phone != null && output != null && PhoneOutputProblem(output) != null) return false;
        if (phone == null && (output == null || output.Length > 0 && !KnownOutputs.ContainsKey(output)))
            return false;
        if (confirmed) CancelPendingSpeech();

        // Moving the reading route leaves the input grant and the read-aloud switch intact.
        var readOnPhone = phone != null;
        if (MicPanel.Requested)
        {
            _host.Store.Update(s => s.AudioChoices.PhoneOutputOnVirtual = readOnPhone);
            MicPanel.ChooseOutput();
        }
        else if (ReadingOnPhone != readOnPhone)
        {
            if (AudioOwner is { } owner)
            {
                if (owner.HasPendingCapture && !(owner.Recording && confirmed)) return false;
                if (owner.Recording) owner.CancelManualCapture();
                owner.MovePlayback(!readOnPhone);
                SaveRoute(owner, "phone");
            }
            _host.Store.Update(s => s.AudioChoices.PhoneInputPcOutput = !readOnPhone);
        }
        if (phone == null) SetPcOutput(output!);
        else if (output != null) phone.RequestOutput(output);
        RefreshScene();
        return true;
    }

    /// <summary>
    /// Why an output of the phone cannot be chosen now. iOS moves the microphone along to a headset, and the virtual microphone only takes
    /// the one in the iPhone.
    /// </summary>
    internal string? PhoneOutputProblem(string output) =>
        MicPanel.Requested && output is not ("speaker" or "earpiece") ? T("Turn off virtual microphone first") : null;

    /// <summary>The cable went away while the phone was to become a virtual microphone.</summary>
    internal void KeepPhoneWithoutCable(PhoneSpeech phone) => ChangeRoute(() =>
    {
        _host.Store.Update(s =>
        {
            s.AudioChoices.SuspendVirtual();
            s.AudioChoices.Owner = "phone";
            s.AudioChoices.KeepOutput();
        });
        if (SwitchingAudio) _nextPhone = phone;
        else SelectAudio(phone);
        ShowAudio();
    });

    internal bool ToggleSharing(PhoneSpeech? phone, bool confirmed) => ChangeRoute(() => SwitchSharing(phone, confirmed));

    private bool SwitchSharing(PhoneSpeech? phone, bool confirmed)
    {
        if (confirmed) CancelPendingSpeech();
        if (RecordingNow && !confirmed || MicPanel.Busy && !RecordingNow) return false;
        if (confirmed && IsDictating) CancelTalking();
        if (confirmed) AudioOwner?.CancelManualCapture();
        if (!MicPanel.Requested) return phone != null && phone == AudioOwner && MicPanel.EnableSharing(phone);

        // A manual stop keeps the same input, even while it is offline.
        MicPanel.StopByUser(keepPhone: true);
        if (phone != null)
        {
            if (SwitchingAudio) _nextPhone = phone;
            else SelectAudio(phone);
        }
        ShowAudio();
        return true;
    }

    private void SetPcOutput(string output)
    {
        if (output != PcOutput) { StopPlayback(announce: false); AudioOwner?.StopReading(); }
        // Windows endpoint IDs do not describe the device once it has been unplugged.
        _host.Store.Update(s =>
        {
            s.AudioChoices.PcOutput = output;
            s.AudioChoices.PcOutputName = Outputs.GetValueOrDefault(output, "");
        });
        _host.Platform.Audio.SelectedDevice = output;
    }
}

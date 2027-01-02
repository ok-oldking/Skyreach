using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using Skyreach.Core.Localization;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

public sealed partial class OverlayViewModel
{
    internal bool PhoneOnPc => MicPanel.Requested ? !Settings.AudioChoices.PhoneOutputOnVirtual : Settings.AudioChoices.PhoneInputPcOutput;
    internal bool Narrating => AudioOwner?.ReadAloud ?? ReadAloud;
    public bool StopVisible => FreeMicSelected;
    public bool TalkActive => RecordingNow;
    public bool Muted => !Narrating;
    internal string ListeningState => !StopVisible ? "off" : SwitchingAudio || WaitingForInput || AudioOwner is { InputProblem.Length: > 0 } ? "waiting" :
        AudioOwner?.State ?? (FreeMicWaiting ? "waiting" : FreeMicHearing ? "hearing" :
        _freeMicStarting ? "starting" : "listening");
    public string RecordingLabel => Instance.Language == "zh" ? T("Recording now") : T("Recording");
    /// <summary>
    /// The one microphone button switches between free mic and hold to talk, and never records. Its label is the mode. Only the
    /// microphone of a phone takes up to a second and a half to open, and words before that are lost.
    /// </summary>
    public string MicLabel => OfflineIPhone ? T("iPhone not connected")
        : StopVisible ? T("Free mic")
        : AudioOwner?.State == "starting" ? T("Starting…")
        : Settings.HotkeyTalk.Length > 0 ? HotkeyLabel.Sentence(T("Hold {0} to talk", HotkeyLabel.Of(Settings.HotkeyTalk)), Settings.HotkeyTalk) : T("Hold to talk");
    /// <summary>What free mic does right now, and what a click does.</summary>
    public string MicTip
    {
        get
        {
            if (!StopVisible)
            {
                var click = TipWithKey(T("Click to switch to free mic"), Settings.HotkeyFreeMic);
                if (OfflineIPhone) return FreeMicTip + "\n" + click;
                return Settings.HotkeyTalk.Length > 0 ? click : T("Choose a key to hold in Settings, Shortcuts") + "\n" + click;
            }
            // The button itself shows that free mic is on and that it records.
            var status = FreeMicOn && !WaitingForInput ? FreeMicLive && MicNote.Length == 0 && FreeMicNotice.Length == 0 ? "" : FreeMicStatus : ListeningState switch
            {
                "hearing" or "listening" => "",
                "transcribing" => T("Transcribing…"),
                "starting" => T("Starting…"),
                _ => WaitingForInput ? FreeMicTip : PhoneMicProblem is { Length: > 0 } problem ? problem : T("Free mic · waiting")
            };
            return (status.Length > 0 ? status + "\n" : "") + TipWithKey(T("Click to switch to hold to talk"), Settings.HotkeyFreeMic);
        }
    }
    /// <summary>For a screen reader: the mode, and that the button changes it.</summary>
    public string MicName => MicLabel + ". " + (IsTakingSpeech ? RecordingLabel + ". " : "") + (StopVisible ? T("Click to switch to hold to talk") : T("Click to switch to free mic"));
    /// <summary>A recording with the talk key goes on in its mode until the key is released and the words are sent.</summary>
    internal bool CanSwitchMicMode => !SwitchingAudio && (StopVisible || !RecordingNow);

    [RelayCommand]
    private void SwitchMicMode()
    {
        if (CanSwitchMicMode) ToggleFreeMic();
        else RefuseMicMode();
    }

    /// <summary>A click that cannot change the mode says why, so that it does not look lost. The next one tries again.</summary>
    private void RefuseMicMode(string? problem = null)
    {
        var (reason, message) = SwitchingAudio ? ("switching_audio", "The audio device is still switching. Try again in a moment.")
            : RecordingNow || problem == "busy" ? ("recording", "Finish or cancel the recording first, then switch the microphone mode.")
            : (problem ?? "phone", "Free mic could not be switched on the phone. Check Skyreach Client there and try again.");
        Skyreach.Core.Diagnostics.Log.Info($"Microphone mode not switched reason={reason}");
        ShowError(message);
    }

    private void ShowMicMode()
    {
        OnPropertyChanged(nameof(MicLabel));
        OnPropertyChanged(nameof(MicTip));
        OnPropertyChanged(nameof(MicName));
        OnPropertyChanged(nameof(SmallMicLabel));
        OnPropertyChanged(nameof(MicWaits));
        OnPropertyChanged(nameof(ShowFreeMicStatus));
        OnPropertyChanged(nameof(FreeMicLive));
    }

    internal void RefreshScene()
    {
        SyncRecording();
        RefreshDevices();
        OnPropertyChanged(nameof(Muted));
        OnPropertyChanged(nameof(StopVisible));
        OnPropertyChanged(nameof(RecordingLabel));
        OnPropertyChanged(nameof(TalkActive));
        ShowMicMode();
        foreach (var phone in _connectedPhones) phone.NotifyAudio();
    }

    internal IReadOnlyDictionary<string, string> Outputs { get; private set; } = new Dictionary<string, string>();
    internal IReadOnlyList<string> Inputs { get; private set; } = [];
    internal string PcOutput => Settings.AudioChoices.PcOutput;
    internal string PcInput => Settings.SttInputDevice;
    private DateTime _nextDevices;
    private bool _checkingDevices, _devicesRead;
    /// <summary>What the device menu shows. A choice from it must not ask Windows again on the thread of the view.</summary>
    private IReadOnlyList<string>? KnownInputs => _devicesRead ? Inputs : null;
    private IReadOnlyDictionary<string, string> KnownOutputs => _devicesRead ? Outputs : _host.Platform.Audio.Devices();

    private void PollDevices()
    {
        if (DateTime.UtcNow < _nextDevices) return;
        // Known before the phone connects, which then need not wait for it.
        if (!_devicesRead && !MicPanel.CableKnown && Settings.AudioChoices is { Virtual: true } or { ResumeVirtual: true }) _ = MicPanel.ProbeCableAsync();
        // Once in any case, so that the device menu has them when it opens for the first time.
        if (_devicesRead && !HasPhoneAudioControl && DevicesChanged == null && (!IsExpanded || PcOutput.Length == 0)) return;
        _ = ReadDevicesAsync();
    }

    /// <summary>Windows takes a quarter of a second to list them, so never on the thread of the view.</summary>
    internal async Task ReadDevicesAsync()
    {
        if (_checkingDevices) return;
        _checkingDevices = true;
        try
        {
            var devices = await Task.Run(() => (_host.Dictation.InputDevices(), _host.Platform.Audio.Devices()));
            if (_host.IsClosing) return;
            _devicesRead = true;
            MicPanel.UpdateInputStatus(devices.Item1);
            if (Inputs.SequenceEqual(devices.Item1) && Outputs.SequenceEqual(devices.Item2)) return;
            (Inputs, Outputs) = devices;
            RefreshScene();
        }
        catch (Exception e) { Skyreach.Core.Diagnostics.Log.Warning(e.Message); }
        finally { _checkingDevices = false; _nextDevices = DateTime.UtcNow.AddSeconds(3); }
    }

    private bool _settingNarration;
    internal void SetNarration(bool enabled)
    {
        // A phone that plays as the virtual microphone passes its switch on to the PC.
        if (_settingNarration) return;
        _settingNarration = true;
        try { ApplyNarration(enabled); }
        finally { _settingNarration = false; }
    }

    private void ApplyNarration(bool enabled)
    {
        if (!enabled) StopPlayback(announce: false);
        _host.Store.Update(s =>
        {
            s.AutomaticReading = s.PhoneReadAloud = enabled;
        });
        _host.ApplyReader();
        foreach (var phone in _connectedPhones) phone.ReadAloud = enabled;
        ShowReadAloud();
        RefreshScene();
    }

    internal string? ChooseScene(PhoneSpeech? phone, string scene, string? input, string? output, bool confirmed = false) =>
        ChangeRoute(() => TakeScene(phone, scene, input, output, confirmed));

    private string? TakeScene(PhoneSpeech? phone, string scene, string? input, string? output, bool confirmed)
    {
        if (SwitchingAudio) return "busy";
        if (confirmed) CancelPendingSpeech();
        if ((RecordingNow || MicPanel.Busy) && !(confirmed && RecordingNow)) return "busy";
        if (scene == "pc")
        {
            var choice = MicPanel.Inputs(KnownInputs).FirstOrDefault(i => i.Device == (input ?? PcInput));
            if (choice is not { Enabled: true } || choice.Confirm && !confirmed) return "unavailable";
            if (output is { Length: > 0 } && !KnownOutputs.ContainsKey(output)) return "unavailable";
            MicPanel.Select(choice, KnownInputs);
        }
        else
        {
            if (scene is not ("phone" or "hybrid") || phone == null || !_connectedPhones.Contains(phone) ||
                !phone.SupportsRelease || AudioOwner is { SupportsRelease: false }) return "unavailable";
            if (output is { Length: > 0 } && !(scene == "phone" ? phone.Outputs : KnownOutputs).ContainsKey(output))
                return "unavailable";
            var local = scene == "hybrid";
            var free = StopVisible;
            if (AudioOwner == phone && phone.Recording && confirmed) phone.CancelManualCapture();
            if (AudioOwner == phone && PhoneOnPc != local) phone.MovePlayback(local);
            _host.Store.Update(s => s.AudioChoices.PhoneInputPcOutput = local);
            if (AudioOwner == phone && !MicPanel.Requested) SaveRoute(phone, "phone");
            SelectAudio(phone);
            if (AudioOwner == phone && free && !phone.FreeMicOn) phone.SetFreeMic(true);
        }
        if (output != null)
        {
            if (scene == "phone") phone!.RequestOutput(output);
            else SetPcOutput(output);
            if (!Narrating) SetNarration(true);
        }
        RefreshScene();
        return null;
    }

    internal void StorePhoneDraft(string text, byte[]? audio)
    {
        if (audio != null) PendingAudio = audio;
        else SetDictatedText(text, false);
    }

    private bool _holding;
    private PhoneSpeech? _remoteTalk;
    internal void EndRemoteTalk(PhoneSpeech phone, string action)
    {
        if (_remoteTalk == phone) EndTalk(action);
    }
    /// <param name="down">When the key went down, as a timestamp of <see cref="System.Diagnostics.Stopwatch"/>.</param>
    internal void BeginTalk(PhoneSpeech? remote = null, long? down = null)
    {
        if (StopVisible || SwitchingAudio || !CanUseMic || RecordingNow || _holding || HasRecording)
        {
            if (AudioOwner is { } owner && !_holding)
                owner.LogRefusedPress(StopVisible ? "free_mic" : SwitchingAudio ? "switching_audio" : !CanUseMic ? "virtual_microphone" : RecordingNow ? "recording" : "unsent_recording");
            return;
        }
        if (remote != null && !PcAudio) return;
        EndPressProblem();
        _remoteTalk = remote;
        if (AudioOwner is { } phone)
        {
            if (phone.StartDesktopTurn(down) != null) return;
        }
        else StartDictation();
        _holding = RecordingNow;
    }

    internal void EndTalk(string action)
    {
        if (!_holding && !RecordingNow) return;
        _holding = false;
        if (AudioOwner is { } phone) { phone.EndDesktopTurn(action); return; }
        if (action == "cancel") { _remoteTalk = null; CancelTalking(); return; }
        _sendOnFinish = action == "send";
        // A phone tells a tap from a press itself.
        FinishDictation(keepShortRecording: !_sendOnFinish || _remoteTalk != null);
    }
}

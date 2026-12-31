using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

public sealed partial class OverlayViewModel
{
    internal bool PhoneOnPc => Settings.AudioChoices.PhoneInputPcOutput;
    internal bool Narrating => AudioOwner?.ReadAloud ?? ReadAloud;
    public bool StopVisible => FreeMicSelected;
    public bool TalkActive => RecordingNow;
    public bool Muted => !Narrating;
    internal string ListeningState => !StopVisible ? "off" : SwitchingAudio || WaitingForInput ? "waiting" :
        AudioOwner?.State ?? (FreeMicWaiting ? "waiting" : FreeMicHearing ? "hearing" :
        _freeMicStarting ? "starting" : "listening");
    public string RecordingLabel => Instance.Language == "zh" ? T("Recording now") : T("Recording");
    /// <summary>
    /// The one microphone button switches between free mic and hold to talk, and never records. Its label is the mode. Only the
    /// microphone of a phone takes up to a second and a half to open, and words before that are lost.
    /// </summary>
    public string MicLabel => StopVisible ? T("Free mic")
        : AudioOwner?.State == "starting" ? T("Starting…")
        : Settings.HotkeyTalk.Length > 0 ? T("Hold {0} to talk", Settings.HotkeyTalk) : T("Hold to talk");
    /// <summary>What free mic does right now, and what a click does.</summary>
    public string MicTip
    {
        get
        {
            if (!StopVisible)
            {
                var click = TipWithKey(T("Click to switch to free mic"), Settings.HotkeyFreeMic);
                return Settings.HotkeyTalk.Length > 0 ? click : T("Choose a key to hold in Settings, Shortcuts") + "\n" + click;
            }
            var status = FreeMicOn && !WaitingForInput ? FreeMicStatus : ListeningState switch
            {
                "hearing" => T("Free mic · hearing you…"),
                "listening" => T("Free mic · listening"),
                "transcribing" => T("Transcribing…"),
                "starting" => T("Starting…"),
                _ => WaitingForInput ? FreeMicTip : T("Free mic · waiting")
            };
            return status + "\n" + TipWithKey(T("Click to switch to hold to talk"), Settings.HotkeyFreeMic);
        }
    }
    /// <summary>For a screen reader: the mode, and that the button changes it.</summary>
    public string MicName => MicLabel + ". " + (StopVisible ? T("Click to switch to hold to talk") : T("Click to switch to free mic"));
    /// <summary>A recording with the talk key goes on in its mode until the key is released and the words are sent.</summary>
    internal bool CanSwitchMicMode => !SwitchingAudio && (StopVisible || !RecordingNow);

    [RelayCommand]
    private void SwitchMicMode()
    {
        if (CanSwitchMicMode) ToggleFreeMic();
    }

    private void ShowMicMode()
    {
        OnPropertyChanged(nameof(MicLabel));
        OnPropertyChanged(nameof(MicTip));
        OnPropertyChanged(nameof(MicName));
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

    private void PollDevices()
    {
        if (DateTime.UtcNow < _nextDevices) return;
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

    internal void SetNarration(bool enabled)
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

    internal string? ChooseScene(PhoneSpeech? phone, string scene, string? input, string? output, bool confirmed = false)
    {
        if (SwitchingAudio || (RecordingNow || MicPanel.Busy) && !(confirmed && RecordingNow)) return "busy";
        if (scene == "pc")
        {
            var choice = MicPanel.Inputs().FirstOrDefault(i => i.Device == (input ?? PcInput));
            if (choice is not { Enabled: true } || choice.Confirm && !confirmed) return "unavailable";
            if (output is { Length: > 0 } && !_host.Platform.Audio.Devices().ContainsKey(output)) return "unavailable";
            MicPanel.Select(choice);
        }
        else
        {
            if (scene is not ("phone" or "hybrid") || phone == null || !_connectedPhones.Contains(phone) ||
                !phone.SupportsRelease || AudioOwner is { SupportsRelease: false }) return "unavailable";
            if (output is { Length: > 0 } && !(scene == "phone" ? phone.Outputs : _host.Platform.Audio.Devices()).ContainsKey(output))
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
        FinishDictation(keepShortRecording: !_sendOnFinish);
    }
}

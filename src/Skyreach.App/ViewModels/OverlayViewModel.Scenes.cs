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
    /// <summary>The microphone of a phone takes up to a second and a half to open. Words before that are lost.</summary>
    public string TalkLabel => AudioOwner?.State == "starting" ? T("Starting…") + " ■" : "■";
    public string StopLabel => ListeningState switch
    {
        "hearing" => T("Recording now"),
        "listening" => T("Free mic ■"),
        "transcribing" => T("Transcribing…") + " ■",
        "starting" => T("Starting…") + " ■",
        _ => T("Waiting…") + " ■"
    };

    internal void RefreshScene()
    {
        SyncRecording();
        RefreshDevices();
        OnPropertyChanged(nameof(Muted));
        OnPropertyChanged(nameof(StopVisible));
        OnPropertyChanged(nameof(StopLabel));
        OnPropertyChanged(nameof(RecordingLabel));
        OnPropertyChanged(nameof(TalkActive));
        OnPropertyChanged(nameof(TalkLabel));
        foreach (var phone in _connectedPhones) phone.NotifyAudio();
    }

    internal IReadOnlyDictionary<string, string> Outputs { get; private set; } = new Dictionary<string, string>();
    internal IReadOnlyList<string> Inputs { get; private set; } = [];
    internal string PcOutput => Settings.AudioChoices.PcOutput;
    internal string PcInput => Settings.SttInputDevice;
    private DateTime _nextDevices;
    private bool _checkingDevices;
    internal void ReadDevices()
    {
        Inputs = _host.Dictation.InputDevices();
        MicPanel.UpdateInputStatus(Inputs);
        try { Outputs = _host.Platform.Audio.Devices(); }
        catch (Exception e)
        {
            Outputs = new Dictionary<string, string>();
            Skyreach.Core.Diagnostics.Log.Warning(e.Message);
        }
        RefreshDevices();
    }

    private async void PollDevices()
    {
        if (_checkingDevices || DateTime.UtcNow < _nextDevices) return;
        if (!HasPhoneAudioControl && DevicesChanged == null && (!IsExpanded || PcOutput.Length == 0)) return;
        _checkingDevices = true;
        try
        {
            var devices = await Task.Run(() => (_host.Dictation.InputDevices(), _host.Platform.Audio.Devices()));
            if (_host.IsClosing || Inputs.SequenceEqual(devices.Item1) && Outputs.SequenceEqual(devices.Item2)) return;
            (Inputs, Outputs) = devices;
            MicPanel.UpdateInputStatus(Inputs);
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
    internal void BeginTalk(bool draft = false, PhoneSpeech? remote = null)
    {
        if (StopVisible || SwitchingAudio || !CanUseMic || RecordingNow || _holding || HasRecording) return;
        if (remote != null && !PcAudio) return;
        _remoteTalk = remote;
        if (AudioOwner is { } phone)
        {
            if (phone.StartDesktopTurn() != null) return;
        }
        else StartDictation(!draft, draft ? TimeSpan.FromSeconds(1) : default);
        _holding = !draft && RecordingNow;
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

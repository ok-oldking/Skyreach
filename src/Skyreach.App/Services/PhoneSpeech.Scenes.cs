using System.Text.Json.Nodes;
using Skyreach.App.ViewModels;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Phone;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Services;

internal sealed partial class PhoneSpeech
{
    internal string Kind => IsIos ? "iPhone" : IsAndroid ? "Android" : T("Phone");
    internal string State => _state;
    internal bool LocalPlayback => _output.Local != null;
    internal Dictionary<string, string> Outputs { get; private set; } = [];
    internal string? CurrentOutput { get; private set; }
    internal string? SelectedOutput => _requestedOutput ?? CurrentOutput;
    private string? _requestedOutput, _desktopTurn;
    private bool _draft, _mobileDraft;
    private (string Text, byte[]? Audio)? _pendingDraft;

    internal void KeepDraft(string text, byte[]? audio)
    {
        _pendingDraft = (text, audio);
        NotifyAudio();
    }

    internal void RequestOutput(string id)
    {
        _requestedOutput = id;
        NotifyAudio();
    }

    internal void CancelManualCapture()
    {
        if (Recording) Cancel("interrupted");
        _desktopTurn = null;
    }

    internal void MovePlayback(bool local)
    {
        StopReading();
        var free = FreeMicOn;
        if (free) SetFreeMic(false);
        _output.Local = local ? _host.Platform.Audio : null;
        if (free) SetFreeMic(true);
    }

    private string? PcTalkProblem => _vm.StopVisible ? "free_mic" : _vm.RecordingNow ? "recording" : _vm.HasRecording ? "unsent_recording" :
        !_vm.PcAudio ? "phone_audio" : !_vm.CanUseMic ? "virtual_microphone" : null;

    /// <summary>
    /// As the virtual microphone this phone has no recording of its own, also while it plays the replies. Then it takes the audio for its
    /// own and sends a press as one, which the PC records through the cable.
    /// </summary>
    private bool RecordsOnPc => _feed == null && VirtualMicRequested;
    private string? _pcTurn;

    private string? StartOnPc(string turn)
    {
        var problem = PcTalkProblem;
        if (problem == null)
        {
            _draft = _mobileDraft = false;
            _turn = _pcTurn = turn;
            _vm.BeginTalk(remote: this);
            if (_vm.RecordingNow)
            {
                Log.Info($"Phone press recorded by the PC route=virtual {StateText}");
                return null;
            }
            _pcTurn = null;
            problem = "pc_not_ready";
        }
        LogRefusedPress(problem);
        return "busy";
    }

    /// <summary>The phone shows the recording of the PC as the turn that it asked for.</summary>
    internal void FollowPc(DictationPhase phase)
    {
        if (_pcTurn == null) return;
        var state = phase switch
        {
            DictationPhase.Starting => "starting",
            DictationPhase.Listening => "listening",
            DictationPhase.Finishing => "transcribing",
            _ => "idle"
        };
        if (state == "idle") _pcTurn = null;
        Show(state);
    }

    internal string? StartDesktopTurn(long? down = null)
    {
        var id = Guid.NewGuid().ToString("N");
        (_desktopTurn, _keyDown) = (id, down);
        var error = Start(id);
        if (error != null) _desktopTurn = null;
        return error;
    }

    internal void EndDesktopTurn(string action)
    {
        if (_desktopTurn == null || _turn != _desktopTurn) return;
        _draft = action == "draft";
        Stop(_desktopTurn, action != "cancel");
        _desktopTurn = null;
    }

    public JsonObject Scenes => new()
    {
        ["active"] = AudioOwner == "phone" && LocalPlayback ? "hybrid" : AudioOwner,
        ["input"] = _vm.PcInput, ["output"] = _vm.PcOutput,
        ["inputs"] = new JsonArray(_vm.Inputs.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()),
        ["outputs"] = new JsonObject(_vm.Outputs.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value)))),
        // The two halves of the device menu. Only the phone that records can read aloud.
        ["recordOn"] = Side(_vm.RecordingPhone), ["readOn"] = _vm.ReadingOnPhone ? Side(_vm.RecordingPhone) : "pc",
        ["inputMissing"] = _vm.RecordingPhone == null && _vm.RecordingDevice.Disconnected,
        ["missingOutput"] = _vm.PcSpeaker is { Disconnected: true } gone ? gone.Name : null,
        ["requested"] = _requestedOutput, ["read"] = _vm.Narrating,
        ["free"] = _vm.ListeningState,
        ["capture"] = _desktopTurn != null && _turn == _desktopTurn && Recording,
        ["recording"] = _vm.RecordingNow,
        ["hasDraft"] = _pendingDraft != null,
        ["draftText"] = _pendingDraft?.Text,
    };

    private string Side(PhoneSpeech? phone) => phone == null ? "pc" : phone == this ? "phone" : "other";

    /// <summary>One device of the menu, with the rules of the menu on this PC: the other half and the read-aloud switch stay as they are where that is possible.</summary>
    private string? Pick(JsonObject data)
    {
        if (data.Text("side") is not ("phone" or "pc") || data.Text("part") is not ("input" or "output") || data["id"] != null && data.Text("id") == null) return "bad_message";
        var phone = data.Text("side") == "phone" ? this : null;
        var (id, confirmed) = (data.Text("id"), data.Flag("confirmed") == true);
        // The menu here offers this again after asking, and so does the phone. Another speaker of this PC ends no recording.
        var cancels = phone != null || data.Text("part") == "input" || _vm.ReadingOnPhone;
        if (!confirmed && cancels && (_vm.RecordingNow || _host.MicPanel.Busy)) return "busy";
        var done = data.Text("part") == "input" ? _vm.PickInput(phone, phone == null ? id ?? "" : "", confirmed) : _vm.PickReading(phone, phone == null ? id ?? "" : id, confirmed);
        return done ? null : _vm.SwitchingAudio || _vm.RecordingNow || _host.MicPanel.Busy ? "busy" : "unavailable";
    }

    public string? SceneAction(JsonObject data)
    {
        if (data["outputs"] is JsonObject list)
        {
            if (list.Count > 64) return "bad_message";
            var names = new Dictionary<string, string>();
            foreach (var (id, value) in list)
            {
                if (id.Length is 0 or > 512 || value is not JsonValue v || !v.TryGetValue<string>(out var name) ||
                    name.Length is 0 or > 128 || name.Any(char.IsControl)) return "bad_message";
                names[id] = name;
            }
            Outputs = names;
            CurrentOutput = data.Text("current");
            if (data.Text("applied") == _requestedOutput) _requestedOutput = null;
            _vm.RefreshDevices();
            NotifyAudio();
            return null;
        }
        if (AudioOwner == "other") return "conflict";
        if (data["pick"] is JsonObject pick) return Pick(pick);
        if (data.Flag("share") == true)
        {
            if (!SupportsVirtualMic || _vm.SwitchingAudio || _host.MicPanel.Active) return "unavailable";
            if (!_host.MicPanel.CheckSharing(this)) return "unavailable";
            return SwitchAudio("mic.start");
        }
        if (data.Flag("read") is bool read) { _vm.SetNarration(read); return null; }
        if (data.Flag("free") is bool free)
        {
            if (free && !CanFreeMic) return "unavailable";
            _vm.SetFreeMic(free);
            return null;
        }
        if (data.Text("draftTurn") is { } turn)
        {
            if (turn != _turn || !Recording || _desktopTurn == turn) return "conflict";
            _draft = _mobileDraft = true;
            return null;
        }
        if (data.Text("talk") is { } action)
        {
            if (action == "start")
            {
                if (PcTalkProblem != null) return "busy";
                _vm.BeginTalk(remote: this);
            }
            else if (action is "draft" or "cancel" or "send") _vm.EndRemoteTalk(this, action);
            else return "bad_message";
            return null;
        }
        if (data.Flag("sendDraft") is bool send)
        {
            if (_pendingDraft is not { } draft) return "conflict";
            if (send && _vm.SendFromPhone(new PhoneOrigin(_device, null, "voice"), draft.Text, draft.Audio) is { } error)
                return error;
            _pendingDraft = null;
            NotifyAudio();
            return null;
        }
        var failure = _vm.ChooseScene(this, data.Text("target") ?? "", data.Text("input"), data.Text("output"));
        if (failure == null && data.Flag("mute") == true) _vm.SetNarration(false);
        return failure;
    }
}

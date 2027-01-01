using System.Text.Json.Nodes;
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
        ["requested"] = _requestedOutput, ["read"] = _vm.Narrating,
        ["free"] = _vm.ListeningState,
        ["capture"] = _desktopTurn != null && _turn == _desktopTurn && Recording,
        ["recording"] = _vm.RecordingNow,
        ["hasDraft"] = _pendingDraft != null,
        ["draftText"] = _pendingDraft?.Text,
    };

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
                if (_vm.StopVisible || _vm.RecordingNow || _vm.HasRecording || !_vm.PcAudio) return "busy";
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

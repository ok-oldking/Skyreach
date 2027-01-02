using System.Text.Json.Nodes;
using Avalonia.Threading;
using Skyreach.App.ViewModels;
using Skyreach.Core.Phone;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Voice;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Services;

/// <summary>Only the phone holding the audio grant may feed the recognizer or receive speech.</summary>
internal sealed partial class PhoneSpeech : IPhoneSpeech
{
    /// <summary>Above this level somebody probably speaks, in dB.</summary>
    private const double Hearing = -45;
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(5);
    private readonly string _device;
    private readonly AppHost _host;
    private readonly OverlayViewModel _vm;
    private readonly OverlayViewModel.PhoneDesk _desk;
    private readonly PhoneMicrophone _microphone;
    private readonly PhoneAudioOutput _output = new();
    private readonly LocalDictation _dictation;
    private readonly LocalVoice _voice;
    private readonly DispatcherTimer _timer;
    private IPhonePeer? _peer;
    private string _state = "idle", _error = "";
    private string? _turn, _readMessage;
    private bool _commit;
    private OverlayViewModel.ApprovalSpeech _approval;
    private long _since;
    private DateTime _lastSound, _progressTold;
    private double _progress;
    private bool _readsThis, _readAloud;

    public event Action? Changed;

    public PhoneSpeech(string device, AppHost host, OverlayViewModel vm, OverlayViewModel.PhoneDesk desk)
    {
        (_device, _host, _vm, _desk) = (device, host, vm, desk);
        _readAloud = host.Settings.PhoneReadAloud;
        _microphone = new(host.Platform.PhoneVoice is { } create ? deliver => create(_output, deliver) : null);
        _microphone.Recorded += (samples, sound) =>
        {
            _recordedLive = _inputLive;
            _press?.Recorded(samples, sound);
        };
        _dictation = host.CreateDictation(_microphone);
        _dictation.Started += (success, _) => Dispatcher.UIThread.Post(() => OnStarted(success));
        _dictation.Finished += result => Dispatcher.UIThread.Post(() => OnFinished(result));
        _voice = new LocalVoice(null, _output);
        _voice.Started += _ => Dispatcher.UIThread.Post(() => Read(0));
        _voice.Progress += (_, fraction) => Dispatcher.UIThread.Post(() => { if (_voice.IsPlaying) Read(fraction); });
        _voice.Completed += (_, _) => Dispatcher.UIThread.Post(() => { if (!_voice.IsPlaying) EndReading(); });
        host.ReaderChanged += OnReaderChanged;
        vm.PhoneNextReply += OnNextReply;
        vm.PhoneCodexReply += OnCodexReply;
        vm.PhoneReply += OnReply;
        vm.PhoneReplyDropped += OnReplyDropped;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => Listen();
    }

    public bool CanListen => _host.UsesDirectAudio || SpeechModels.IsInstalled(SpeechModels.Get(_host.Settings.SttModel));
    public bool CanRead => _host.PhoneReader != null || _host.PhoneCodex;
    public void ReportProcessing(bool active)
    {
        Log.Info($"Phone native voice processing reported={active} platform={Kind}");
        // The phone reports this when its microphone is open. A late report about the end of an earlier turn says false.
        // One that also reports its state says there which press it means: the one after "opening".
        if (active && _phone == null) ConfirmInput("processing");
    }

    private volatile PhoneState? _phone;
    /// <summary>
    /// The phone keeps its microphone open between two turns, for hours while it charges, and only sends silence. Removing echo
    /// from that would run all the time, and on the PC speakers it would also keep capturing them.
    /// </summary>
    private bool RestsOpen => _phone?.Mic == "held" && _state == "idle" && _free == null && _preparing == null;
    /// <summary>What the phone last said about itself, for the log. Any thread may read it.</summary>
    internal string StateText => _phone?.Short ?? PhoneState.Unreported;

    public void ReportState(PhoneState state)
    {
        var before = _phone;
        _phone = state;
        // The time that is left changes with every report. "opening" only lasts a moment.
        Log.Write(state.Mic == "opening" || before?.Short == state.Short && before.Reason == state.Reason ? LogLevel.Debug : LogLevel.Info,
            $"Phone state {state.Full}");
        // Also ends the processing of the last sounds of a turn.
        if (RestsOpen) _microphone.Forget();
        NoteMicrophone(state.IsClosed);
        if (before?.IsOpen == true && state is { Mic: "closed", Reason: "input_changed" }) _host.MicPanel.PhoneMicClosed(this);
        if (!state.IsOpen) _confirmed = false;
        else if (before?.IsOpen != true) ConfirmInput("state", state.OpenMs);
        if (state.CannotOpen && _press is { } press && _state is "starting" or "listening" or "hearing") Refused(press, state);
        if (state.Foreground == true) _vm.EndPressProblem(opened: true);
    }

    private void Refused(PhonePressLog press, PhoneState state)
    {
        // The refusal of the press before can come after the first words of this one.
        if (_inputLive && !press.Waiting) return;
        press.Problem($"phone cannot open its microphone reason={state.Reason}");
        // The phone ends a turn of its own, and says there what is wrong.
        if (!_fromPc) return;
        _timer.Stop();
        _dictation.Stop(cancel: true);
        EndUnheard();
    }

    private void ConfirmInput(string by, long? openMs = null)
    {
        // Only the audio that follows shows that the phone hears the user. It can be too quiet to tell it from silence.
        _confirmed = true;
        _press?.Confirmed(by, openMs);
    }

    // A microphone that the phone kept open is ready at once, so do not wait for the next tick.
    private void ShowOpenInput()
    {
        if (_state == "starting" && !FreeMicOn && _timer.IsEnabled) Listen();
    }

    private volatile PhonePressLog? _press;
    private long? _keyDown;

    internal void LogRefusedPress(string reason) => Log.Info($"Phone press refused reason={reason} {StateText}");
    private CodexReadAloud? _codex;
    private bool _readsCodex;
    private Action<DecodedAudio>? _feed;
    private readonly Lock _audioGate = new();
    private volatile bool _receivedSamples;
    // The microphone of the phone was heard during this press, also when it was quiet. No time that passes can stand in for that.
    private volatile bool _inputLive, _recordedLive;
    // The phone says that its microphone is open.
    private volatile bool _confirmed;
    // The turn starts at the PC. For one of its own the phone opens the microphone first.
    private volatile bool _fromPc;
    // The last words of the press before were still on their way when this one began.
    private bool _tail;
    private long _lastSamples, _lastHeard;
    private const float Silence = 1e-4f;
    private static readonly TimeSpan TailLasts = TimeSpan.FromMilliseconds(300), ShortPress = TimeSpan.FromSeconds(0.5);

    private bool JustBefore(long then) => then != 0 && _vm.RecordingClock.GetElapsedTime(then) < TailLasts;

    /// <summary>
    /// Whether a block that arrives now comes from a microphone that is open for this press. Silence alone does not show it, because a
    /// phone can send that while its microphone is closed.
    /// </summary>
    private bool Proves(bool sound) => !_fromPc || _confirmed ||
        sound && !(_tail && _vm.RecordingClock.GetElapsedTime(_since) < TailLasts);
    public bool SupportsRelease { get; set; } = true;
    public bool IsAndroid { get; private set; }
    public string DeviceName { get; private set; } = "";
    internal double RecordingLevel => _free?.Level ?? _dictation.Level;
    internal bool TakingSpeech => _state == "hearing" || !FreeMicOn && _state == "listening";
    public bool Recording => !FreeMicOn && _state is "starting" or "listening" or "hearing";
    public void Identify(string? platform, string? name, bool resumed)
    {
        IsAndroid = platform == "android";
        IsIos = platform == "iOS";
        // Without a name of its own an iPhone only says what it is, in its language.
        DeviceName = name is { Length: > 0 and <= 64 } && !name.Any(char.IsControl) && !(IsIos && name is "手机" or "Phone")
            ? name : IsAndroid ? "Android" : IsIos ? "iPhone" : T("Phone");
        if (!resumed) ChosePc = false;
        _readerOptions = null;
    }

    public bool ChosePc { get; set; }
    public string AudioOwner => _vm.Owner(this);
    internal bool IsIos { get; private set; }
    private bool _virtualMic;
    public bool SupportsVirtualMic
    {
        get => IsIos && SupportsRelease && _virtualMic;
        set => _virtualMic = value;
    }
    internal IPhonePeer? Connection => _peer;
    private int _pendingTurns;
    internal bool HasPendingCapture => FreeMicOn ? _pendingTurns != 0 : _preparing != null || _state != "idle";
    public string? VirtualError { get; set; }
    public bool VirtualPending => _host.MicPanel.Preparing(this);
    public bool VirtualMicRequested => _host.MicPanel.Opening(this);
    public string AudioEpoch => VirtualMicRequested ? _host.MicPanel.Epoch! : _vm.AudioEpoch;
    public string? SwitchAudio(string action) => _vm.ChooseAudio(this, action);
    internal void NotifyAudio() { if (!_vm.RouteChanging) Changed?.Invoke(); }

    public IPhonePeer? Peer
    {
        set
        {
            if (_peer == value) return;
            if (_peer != null)
            {
                _vm.EndRemoteTalk(this, "cancel");
                _vm.PhonePresence(this, false);
            }
            _peer = value;
            _phone = null;
            _closedSince = null;
            if (value != null) _vm.PhonePresence(this, true);
        }
    }

    internal Skyreach.Core.Platform.IAudioOutput Output => _output;
    private bool _playsForPc;
    /// <summary>The phone is the virtual microphone and plays what the PC reads. It records nothing for this class then.</summary>
    internal void PlayForPc(bool on)
    {
        lock (_audioGate)
        {
            if (_feed != null) return;
            _playsForPc = on;
            _output.Peer = on ? _peer : null;
        }
    }

    internal void EnableAudio(bool enabled)
    {
        lock (_audioGate)
        {
            _playsForPc = false;
            if (_peer != null && _feed != null) _peer.Audio -= _feed;
            _feed = null;
            _output.Peer = null;
            _output.Local = null;
            _microphone.Forget();
            if (enabled && _peer != null)
            {
                var epoch = AudioEpoch;
                Action<DecodedAudio>? receive = null;
                receive = block =>
                {
                    lock (_audioGate)
                    {
                        if (_feed != receive || epoch != AudioEpoch || block.Samples.Length == 0) return;
                        if (!RestsOpen) _microphone.Feed(block);
                        var press = _press;
                        var sound = block.Samples.AsSpan().ContainsAnyExceptInRange(-Silence, Silence);
                        Volatile.Write(ref _lastSamples, _vm.RecordingClock.GetTimestamp());
                        if (sound) _lastHeard = _lastSamples;
                        _receivedSamples = true;
                        press?.Packet(sound);
                        if (press == null || _inputLive || !Proves(sound)) return;
                        _inputLive = true;
                        if (_fromPc) Dispatcher.UIThread.Post(ShowOpenInput);
                    }
                };
                _output.Local = Saved.PhoneInputPcOutput ? _host.Platform.Audio : null;
                _output.Peer = _peer;
                _peer.Audio += _feed = receive;
                return;
            }
        }
        ClearPreparation();
        SetFreeMic(false);
        Cancel("interrupted");
        StopReading();
    }

    private FreeMic? _free;
    public bool FreeMicOn => _free != null;
    public bool CanFreeMic => CanListen && _host.HasSpeechDetector;

    public string? SetFreeMic(bool on)
    {
        if (on == FreeMicOn) return null;
        if (!on)
        {
            _timer.Stop();
            var previous = _free;
            _free = null;
            previous?.Dispose();
            StopWatchingInput();
            _pendingTurns = 0;
            _microphone.Forget();
            _output.Paused = false;
            Log.Info("Phone free mic off");
            Show("idle");
            return null;
        }
        if (!CanFreeMic || _feed == null) return "unavailable";
        if (_preparing != null || _state != "idle") return "busy";
        _turn = null;
        _microphone.Forget();
        _receivedSamples = false;
        var mic = _free = _host.CreatePhoneListener(_microphone, _output);
        mic.PhoneState = () => StateText;
        Log.Info($"Phone free mic on route=phone-{(LocalPlayback ? "pc" : "phone")} reading={_voice.IsPlaying} {StateText}");
        // A new connection or a manual recording must never inherit pending turns.
        void Post(Action action) => Dispatcher.UIThread.Post(() => { if (_free == mic) action(); });
        var turns = new Dictionary<int, (string? Heard, OverlayViewModel.ApprovalSpeech Approval)>();
        int? speaking = null;
        if (_voice.IsPlaying)
        {
            _output.Paused = true;
            DispatcherTimer.RunOnce(() =>
            {
                if (_free == mic && speaking == null) _output.Paused = false;
            }, TimeSpan.FromSeconds(2.5));
        }
        void Finish(int id, string? error = null)
        {
            turns.Remove(id);
            _pendingTurns = turns.Count;
            if (id == speaking) speaking = null;
            _output.Paused = speaking != null;
            Show(speaking != null ? "hearing" : turns.Count > 0 ? "transcribing" : "listening", error ?? "");
        }
        mic.OwnSpeech = () => _voice.Heard is { } heard && DateTime.UtcNow - heard.Time < TimeSpan.FromSeconds(15)
            ? heard.Text[..Math.Min(heard.Characters, heard.Text.Length)] : "";
        mic.Listening += _ => Post(() =>
        {
            if (_state != "starting") { Show("listening"); return; }
            _since = _vm.RecordingClock.GetTimestamp();
            _timer.Start();
            Listen();
        });
        mic.Possible += id => Post(() =>
        {
            turns[id] = (_voice.Heard?.Describe(DateTime.UtcNow), _vm.BeginApprovalSpeech(_voice.IsPlaying));
            _pendingTurns = turns.Count;
            speaking = id;
            _output.Paused = true;
            Show("hearing");
        });
        mic.Ended += id => Post(() =>
        {
            if (speaking == id) { speaking = null; _output.Paused = false; Show("transcribing"); }
        });
        mic.Rejected += (id, _) => Post(() => Finish(id));
        mic.Accepted += said => Post(() =>
        {
            if (!turns.TryGetValue(said.Id, out var turn)) return;
            // What became of a turn that free mic accepted. The other reasons are in its own lines.
            void Outcome(string result) => Log.Info($"Phone free mic turn id={said.Id} result={result}");
            if (said.CutOff || said.Unchecked)
            {
                Outcome(said.CutOff ? "too_long" : "unchecked");
                Finish(said.Id, said.CutOff ? "too_large" : "no_speech");
                return;
            }
            if (_vm.TrySpokenDecision(turn.Approval, said.OggOpus == null ? said.Text : said.Transcript, _voice.IsPlaying, _voice.Heard))
            {
                Outcome("decision");
                Finish(said.Id);
                return;
            }
            var problem = _vm.SendFromPhone(new PhoneOrigin(_device, null, "voice"), said.Text, said.OggOpus, turn.Heard, freeMic: true, said.Transcript);
            Outcome(problem ?? "sent");
            Finish(said.Id, problem);
        });
        mic.Failed += _ => Post(() => { SetFreeMic(false); Show("idle", "unavailable"); });
        WatchInput();
        Show("starting");
        // The phone has no draft for speech, so nothing may wait in one.
        mic.Start(_host.FreeMicOptions() with { Device = "Phone", Headphones = false, Drafts = false });
        return null;
    }

    // ---- Listening

    internal bool Playing => _voice.IsPlaying;
    internal bool MayEcho(string words) => Playing || _voice.Heard is { } heard &&
        DateTime.UtcNow - heard.Time < TimeSpan.FromSeconds(15) && heard.Text.Contains(words, StringComparison.OrdinalIgnoreCase);

    public JsonObject Voice
    {
        get
        {
            // scenes.free already describes startup, listening and waiting. Only the
            // recording button knows when to replace those with the live wave.
            var json = new JsonObject { ["state"] = _state, ["takingSpeech"] = _vm.IsTakingSpeech };
            if (_vm.IsTakingSpeech) json["level"] = Math.Round(_vm.RecordingLevels[^1], 3);
            if (_turn != null) json["turnId"] = _turn;
            if (_error.Length > 0) json["error"] = _error;
            return json;
        }
    }

    private void Show(string state, string error = "")
    {
        (_state, _error) = (state, error);
        _vm.RefreshScene();
        NotifyAudio();
    }

    private string? _preparing;
    private IDisposable? _preparationTimeout;

    // The phone may spend seconds opening the input. Reserve the turn and hold
    // pending speech without opening a capture or advancing the output queue.
    public string? Prepare(string turn)
    {
        // The PC records this one and holds its own voice.
        if (CanListen && RecordsOnPc) return null;
        if (!CanListen || _feed == null) return "unavailable";
        if (FreeMicOn || _state != "idle" || _preparing != null) return "busy";
        _preparing = turn;
        _output.Paused = true;
        _preparationTimeout = DispatcherTimer.RunOnce(() =>
        {
            if (_preparing == turn) ClearPreparation();
        }, TimeSpan.FromSeconds(30));
        return null;
    }

    private void ClearPreparation(bool recording = false)
    {
        if (_preparing == null) return;
        _preparationTimeout?.Dispose();
        _preparationTimeout = null;
        _preparing = null;
        if (!recording) _output.Paused = false;
    }

    public string? Start(string turn)
    {
        if (!CanListen)
        {
            LogRefusedPress("speech_unavailable");
            return "unavailable";
        }
        if (RecordsOnPc) return StartOnPc(turn);
        if (_feed == null)
        {
            LogRefusedPress("audio_not_attached");
            return "unavailable";
        }
        if (FreeMicOn || _state != "idle" || (_preparing != null && _preparing != turn))
        {
            LogRefusedPress(FreeMicOn ? "free_mic" : _state != "idle" ? _state : "preparing");
            return "busy";
        }
        ClearPreparation(recording: true);
        _approval = _vm.BeginApprovalSpeech(_voice.IsPlaying);
        _output.Paused = true;
        lock (_audioGate)
        {
            _fromPc = turn == _desktopTurn;
            _tail = JustBefore(_lastHeard);
            _receivedSamples = _inputLive = _recordedLive = _confirmed = false;
            // What came before the key belongs to the press before.
            if (_fromPc) _microphone.Forget();
            _since = _vm.RecordingClock.GetTimestamp();
            _press = new(_fromPc ? "pc" : "phone", $"route=phone-{(LocalPlayback ? "pc" : "phone")} silent_stream={_fromPc && JustBefore(_lastSamples)} {StateText}", _fromPc ? _keyDown : null);
        }
        _draft = _mobileDraft = false;
        (_turn, _commit, _lastSound) = (turn, false, default);
        Show("starting");
        // Showing it told the phone, which opens its microphone for a key at the PC.
        if (_fromPc) _press?.Requested();
        _dictation.Start(_host.UsesDirectAudio ? null : _host.Settings.SttModel, "");
        return null;
    }

    private void OnStarted(bool success)
    {
        if (_state != "starting" || FreeMicOn) return;
        if (!success) { End("unavailable"); return; }
        _timer.Start();
        Listen();
    }

    private void Listen()
    {
        // An open recording on the PC says nothing about whether the remote sender is running.
        // For free mic, even a silent PCM frame proves that the selected phone's audio path is live.
        if (_state == "starting")
        {
            if (FreeMicOn ? !_receivedSamples : !_inputLive)
            {
                // Free mic may still be waiting for the user's first iOS permission prompt.
                if (_vm.RecordingClock.GetElapsedTime(_since) < TimeSpan.FromSeconds(FreeMicOn ? 30 : 5)) return;
                // A phone that says what its microphone does continues as soon as the user opens the app there.
                if (FreeMicOn && _phone != null) return;
                if (FreeMicOn) Log.Warning($"Phone audio: timed out waiting for the first decoded samples {StateText}");
                else _press?.Problem("timeout, no audio from the phone");
                _timer.Stop();
                if (FreeMicOn) SetFreeMic(false);
                else _dictation.Stop(cancel: true);
                if (_fromPc && _press != null) EndUnheard();
                else End("no_audio");
                return;
            }
            if (!FreeMicOn) _press?.Shown(_confirmed ? "microphone_open" : _fromPc ? "sound" : "stream_started");
            Show("listening");
        }
        if (FreeMicOn || _state is not ("listening" or "hearing")) { _timer.Stop(); return; }
        if (_vm.RecordingClock.GetElapsedTime(_since) > Longest) { _press?.Problem("longest recording reached"); Stop(_turn!, commit: true); return; }
        if (_dictation.Level > Hearing) _lastSound = DateTime.UtcNow;
        var state = DateTime.UtcNow - _lastSound < TimeSpan.FromMilliseconds(600) ? "hearing" : "listening";
        if (state != _state) Show(state);
    }

    public string? Stop(string turn, bool commit)
    {
        if (turn == _preparing && !commit) { ClearPreparation(); return null; }
        if (turn == _pcTurn) { _vm.EndRemoteTalk(this, !commit ? "cancel" : _draft ? "draft" : "send"); return null; }
        if (turn != _turn) return "conflict";
        if (_state is not ("starting" or "listening" or "hearing")) return "conflict";
        _timer.Stop();
        _press?.Released(!commit ? "cancel" : _draft ? "draft" : "send");
        _short = _vm.RecordingClock.GetElapsedTime(_since) < ShortPress;
        // What a short press recorded still counts, although nothing has shown yet that the microphone is open. Its sound may also
        // just be on its way, for which the recording waits a moment.
        if (!commit || _state == "starting" && !(_fromPc && _receivedSamples && _dictation.IsRecording))
        {
            Cancel(commit ? "released_before_open" : "cancelled");
            if (commit && _fromPc && !_short) _vm.ShowPressProblem(this, WhyUnheard);
            return commit ? "busy" : null;
        }
        _commit = true;
        Show("transcribing");
        _dictation.Stop(cancel: false);
        return null;
    }

    /// <param name="why">For the log.</param>
    private void Cancel(string why)
    {
        if (_state == "idle") return;
        _commit = false;
        _timer.Stop();
        _dictation.Stop(cancel: true);
        End(result: why);
    }

    /// <summary>The phone still sees the turn that has ended.</summary>
    private void End(string error = "", string result = "sent")
    {
        _press?.Ended(error.Length > 0 ? error : result);
        _press = null;
        _output.Paused = false;
        _microphone.Forget();
        Show("idle", error);
    }

    // Released so soon that no phone could have opened its microphone. Nothing is wrong with it then.
    private bool _short;
    private string WhyUnheard => _phone is not { CannotOpen: true } phone ? NoAudio
        : phone.Reason == "background" ? Closed
        : phone.Reason!.Contains("denied", StringComparison.Ordinal) ? Denied : Failed;

    /// <summary>A press at the PC for which the phone never opened its microphone. Nothing is sent, and the PC says what to do.</summary>
    private void EndUnheard(bool quietly = false)
    {
        var problem = WhyUnheard;
        End("no_audio");
        if (!quietly) _vm.ShowPressProblem(this, problem);
    }

    private async void OnFinished(DictationResult result)
    {
        // The end of a recording that was cancelled can come while the next one is already being read.
        if (_state != "transcribing" || !_commit || result.Message == LocalDictation.Cancelled) return;
        _commit = false;
        // Without this, a model could find words in the silence.
        if (_fromPc && !_recordedLive) { EndUnheard(quietly: _short); return; }
        var text = result.Text.Trim();
        // As with speech at this PC, a single character is most likely noise.
        if (!result.Success || result.OggOpus == null && text.Count(char.IsLetterOrDigit) < 2)
        {
            var reason = result.Message switch
            {
                "The microphone captured no audio" => "no_audio",
                "The microphone was silent" => "silent_audio",
                _ when !result.Success => "internal",
                _ => "no_speech"
            };
            if (_fromPc && reason is "no_audio" or "silent_audio") EndUnheard(quietly: _short);
            else End(reason);
            return;
        }
        if (_draft)
        {
            if (_mobileDraft) KeepDraft(text, result.OggOpus);
            else _vm.StorePhoneDraft(text, result.OggOpus);
            End(result: "draft");
            return;
        }
        var turn = _turn;
        var approval = _approval;
        var final = result.OggOpus == null ? text : await _vm.InputTranscriptAsync(result.OggOpus);
        if (_turn != turn || _state != "transcribing") return;
        if (_vm.TrySpokenDecision(approval, final, _voice.IsPlaying, _voice.Heard))
        {
            End(result: "decision");
            return;
        }
        End(_vm.SendFromPhone(new PhoneOrigin(_device, null, "voice"), text, result.OggOpus, _voice.Heard?.Describe(DateTime.UtcNow), transcript: final) ?? "");
    }

    // ---- Reading

    private JsonObject? _readerOptions;
    private bool _preview;
    public JsonObject Reader
    {
        get
        {
            var options = (JsonObject)(_readerOptions ??= ReaderOptions()).DeepClone();
            options["preview"] = _preview;
            return options;
        }
    }

    // Send display labels and opaque choices only. Never accept paths, credentials or server URLs.
    private JsonObject ReaderOptions()
    {
        var choices = new JsonObject();
        var settings = _host.Settings;
        var selected = settings.ReadingMethod is "" ? "codex" : settings.ReadingMethod;
        if (_host.Platform.CodexReader != null && _host.Chat is Skyreach.Core.Chat.ICodexVoiceChat)
            choices["codex"] = "Codex";
        foreach (var (voice, index) in _host.Platform.SystemVoices.Select((v, i) => (v, i)))
        {
            var key = $"windows:{index}";
            choices[key] = $"Windows · {voice.Device} ({voice.Language})";
            if (selected == "windows" && voice == _host.WindowsVoice) selected = key;
        }
        if (SpeechModels.IsInstalled(KokoroSpeech.Model))
        {
            foreach (var (speaker, index) in KokoroSpeaker.All.Select((v, i) => (v, i)))
                choices[$"sherpa:{index}"] = $"Kokoro · {speaker.ChineseName ?? speaker.Name}";
            if (selected == "sherpa") selected += $":{settings.KokoroSpeaker}";
        }
        if (AppHost.CreateAudioSettings(settings) is { Build: not null, Voice: { } voiceModel } && SpeechModels.IsInstalled(voiceModel.Download))
            choices["audiocpp"] = $"audio.cpp · {voiceModel.Download.Label}";
        if (AppHost.GptSovitsStatus(settings).Ok) choices["gsv"] = "GPT-SoVITS";
        if (AppHost.RemoteStatus(settings).Ok) choices["remote"] = "远程语音服务";
        return new() { ["selected"] = selected, ["choices"] = choices, ["available"] = CanRead };
    }

    public string? SelectReader(string id)
    {
        if (AudioOwner is not ("phone" or "pc") || _state != "idle") return "busy";
        if (ReaderOptions()["choices"] is not JsonObject choices || !choices.ContainsKey(id)) return "unavailable";
        var parts = id.Split(':');
        _host.Store.Update(s =>
        {
            s.ReadingMethod = parts[0];
            if (parts[0] == "windows") s.WindowsVoiceId = _host.Platform.SystemVoices[int.Parse(parts[1])].Id;
            if (parts[0] == "sherpa") s.KokoroSpeaker = int.Parse(parts[1]);
        });
        _host.ApplyVoiceSettings();
        return null;
    }

    // Settings must check before applying the reader, which stops any current phone speech.
    internal string? PreviewProblem => _feed == null ? "Wait for the audio device to finish switching."
        : _voice.IsPlaying ? "Wait for playback to finish before testing the voice."
        : _state != "idle" || _preparing != null || _output.Paused ? "Wait for recording to finish before testing the voice."
        : null;

    private void BeginPreview(ISpeechSynthesizer? reader, ICodexReadAloud? codex = null)
    {
        _voice.SetSynthesizer(reader, codex);
        _preview = true;
        NotifyAudio();
    }

    internal async Task<(bool Success, string Message)> PreviewAsync(string sample, CancellationToken cancel)
    {
        if (PreviewProblem is { } problem) return (false, problem);
        if (_host.PhoneReader is not { } reader) return (false, "This voice is unavailable on the current audio device.");
        BeginPreview(reader);
        try { return await _voice.PreviewAsync(sample, cancel); }
        finally { if (!_voice.IsPlaying) EndReading(); }
    }

    public string? PreviewReader()
    {
        if (_feed == null || !CanRead) return "unavailable";
        if (_state != "idle" || _voice.IsPlaying) return "busy";
        var sample = $"你好，{Core.Localization.ProductName.Current}！This is a voice preview.";
        BeginPreview(_host.PhoneReader, _host.PhoneCodex ? _codex ??= new CodexReadAloud(_output) : null);
        if (_host.PhoneCodex) _voice.ReadCodexHint(sample);
        else _voice.Announce(sample);
        return null;
    }

    private void OnReaderChanged()
    {
        StopReading();
        _readerOptions = null;
        NotifyAudio();
    }

    public bool ReadAloud
    {
        get => _playsForPc ? _vm.ReadAloud : _readAloud;
        set
        {
            if (_playsForPc && _vm.ReadAloud != value) _vm.SetNarration(value);
            if (_readAloud == value) return;
            _readAloud = value;
            _vm.RefreshDevices();
            _host.Store.Update(s => s.PhoneReadAloud = value);
            if (!value) StopReading();
            else if (_host.PhoneReader is { } reader)
            {
                _voice.SetSynthesizer(reader);
                _voice.Preload();
            }
        }
    }

    public JsonObject Speech => _readMessage == null ? [] : new() { ["messageId"] = _readMessage, ["progress"] = Math.Round(_progress, 3) };

    private void OnNextReply()
    {
        _readsThis = _readAloud && _feed != null && CanRead;
        if (_peer != null) Log.Info($"Phone audio: reply readAloud={_readAloud} enabled={_readsThis} synthesizer={CanRead}");
        if (!_readsThis) return;
        // The voice may have been changed in the settings.
        _readsCodex = _host.PhoneCodex;
        _voice.SetSynthesizer(_host.PhoneReader, _readsCodex ? _codex ??= new CodexReadAloud(_output) : null);
        _voice.NextReply();
        if (_readsCodex) _voice.PrepareCodexReply();
    }

    private void OnReply(string text, bool final)
    {
        if (_readsThis && !_readsCodex) _voice.Update(text, final);
    }

    private void OnCodexReply(string reply)
    {
        if (!_readsThis || !_readsCodex) return;
        _readsThis = false;
        _voice.ReadCodexReply(reply);
    }

    private void OnReplyDropped()
    {
        if (_readsThis) _voice.DropReply();
        _readsThis = false;
        if (!_voice.IsPlaying) EndReading();
    }

    private void Read(double progress)
    {
        if (_preview || _feed == null || !_voice.IsPlaying) return;
        var started = _readMessage == null;
        if (started) _readMessage = _desk.ReplyId;
        if (_readMessage == null) return;
        _progress = progress;
        if (!started && DateTime.UtcNow - _progressTold < TimeSpan.FromMilliseconds(400)) return;
        _progressTold = DateTime.UtcNow;
        NotifyAudio();
    }

    private void EndReading()
    {
        if (_readMessage == null && !_preview) return;
        _preview = false;
        (_readMessage, _progress) = (null, 0);
        NotifyAudio();
    }

    public void StopReading()
    {
        _readsThis = false;
        _voice.Stop();
        EndReading();
    }

    public void Dispose()
    {
        _host.ReaderChanged -= OnReaderChanged;
        _vm.PhoneNextReply -= OnNextReply;
        _vm.PhoneCodexReply -= OnCodexReply;
        _vm.PhoneReply -= OnReply;
        _vm.PhoneReplyDropped -= OnReplyDropped;
        Peer = null;
        _voice.Dispose();
        _codex?.Dispose();
        _output.Dispose();
    }
}

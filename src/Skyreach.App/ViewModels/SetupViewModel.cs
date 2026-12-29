using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;
using Skyreach.Core.Voice;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

public enum SetupStep { Agent, Permissions, Voice, Test }

/// <summary>
/// The setup wizard: the agent, what it may do, and a spoken question that goes the way of every other one. On the first run nothing starts
/// before the user agreed: no agent, no shortcut, no microphone and no screenshot. The question is sent as it was spoken, without a hint
/// about the answer, so the agent has to find out from Skyreach's tools what it can do.
/// </summary>
public sealed partial class SetupViewModel : ObservableObject
{
    private readonly AppHost _host;
    private readonly OverlayViewModel _chat;
    private readonly MicrophoneMeter _meter;
    private readonly DispatcherTimer _levelTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly CancellationTokenSource _closed = new();
    private bool _detached;

    /// <param name="providers">The agents to choose from, or null for all of them.</param>
    public SetupViewModel(AppHost host, OverlayViewModel chat, IReadOnlyList<ChatProvider>? providers = null)
    {
        _host = host;
        _chat = chat;
        _chat.InSetup = true;
        _meter = new(host.Platform.Microphone);
        Agents = (providers ?? ChatProviders.All).Select(p => new SetupAgent(p) { IsSelected = p == host.Provider }).ToList();
        foreach (var agent in Agents) agent.PropertyChanged += OnAgentChanged;
        (Screenshots, FreeMic, PcControl, LearnPreferences) = (S.AutoScreenshots, S.FreeMic, S.PcControl, S.LearnPreferences);
        _levelTimer.Tick += (_, _) => ShowLevel();
        MicrophoneWatch = new(host);
        MicrophoneWatch.DeviceChanged += OnMicrophoneMoved;
        _chat.PropertyChanged += OnChatPropertyChanged;
        _chat.MessageAccepted += OnMessageAccepted;
        _host.SpeechDownload.Changed += OnDownloadChanged;
        Instance.LanguageChanged += Translate;
    }

    private AppSettings S => _host.Settings;

    /// <summary>The wizard is done. The window closes, and the overlay goes on with the conversation.</summary>
    public event Action? Finished;

    /// <summary>The user agreed, now or in an earlier setup.</summary>
    public bool HasAgreed => _chat.HasStarted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OnAgent), nameof(OnPermissions), nameof(OnVoice), nameof(OnTest), nameof(AfterPermissions), nameof(StepNumber), nameof(CanGoBack), nameof(NextLabel), nameof(ShowQuitHint), nameof(VoiceHint))]
    private SetupStep _step;
    public bool OnAgent => Step == SetupStep.Agent;
    public bool OnPermissions => Step == SetupStep.Permissions;
    public bool OnVoice => Step == SetupStep.Voice;
    public bool OnTest => Step == SetupStep.Test;
    public bool AfterPermissions => Step > SetupStep.Permissions;
    public int StepNumber => (int)Step + 1;
    public bool CanGoBack => Step != SetupStep.Agent;
    public bool ShowQuitHint => !HasAgreed && !AfterPermissions;
    public string NextLabel => Step switch
    {
        SetupStep.Agent => T("Next"),
        SetupStep.Permissions => T("Agree and continue"),
        SetupStep.Voice => VoiceTested || Reading is null or { NoAutomaticReading: true } ? T("Next") : T("Continue without the test"),
        _ => T("Finish without the test")
    };

    [RelayCommand]
    private void Next()
    {
        switch (Step)
        {
            case SetupStep.Agent: ChooseAgent(); break;
            case SetupStep.Permissions: Agree(); break;
            case SetupStep.Voice:
                LeaveVoice();
                Step = SetupStep.Test;
                EnterTest();
                break;
            default: Finished?.Invoke(); break;
        }
    }

    [RelayCommand]
    private void Back()
    {
        if (Step == SetupStep.Test)
        {
            LeaveTest();
            _chat.EndSetupTest();
        }
        if (Step == SetupStep.Voice) LeaveVoice();
        if (Step != SetupStep.Agent) Step--;
        if (Step == SetupStep.Voice) EnterVoice();
    }

    // ------------------------------------------------------------------
    // The agent

    public IReadOnlyList<SetupAgent> Agents { get; }
    private SetupAgent Selected => Agents.FirstOrDefault(a => a.IsSelected) ?? Agents[0];
    /// <summary>The chosen agent, for the texts that name it.</summary>
    public string AgentName => Selected.Name;
    private bool _userChose;
    private bool _choosing;
    /// <summary>Why the choice was not taken.</summary>
    [ObservableProperty] private string _agentError = "";

    private void OnAgentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SetupAgent.IsSelected) || sender is not SetupAgent { IsSelected: true } chosen) return;
        foreach (var agent in Agents.Where(a => a != chosen)) agent.IsSelected = false;
        if (!_choosing) _userChose = true;
        AgentError = "";
        OnPropertyChanged(nameof(AgentName));
    }

    /// <summary>Look which agents are ready. On the first run the first ready one is suggested, until the user chooses.</summary>
    [RelayCommand]
    internal async Task CheckAgentsAsync()
    {
        try { await Task.WhenAll(Agents.Select(a => a.CheckAsync(_closed.Token))); }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { return; }
        if (_detached || HasAgreed || _userChose || Step != SetupStep.Agent || Selected.IsReady || Agents.FirstOrDefault(a => a.IsReady) is not { } ready) return;
        _choosing = true;
        ready.IsSelected = true;
        _choosing = false;
    }

    [RelayCommand]
    private void OpenGuide(SetupAgent agent)
    {
        if (agent.Provider.Setup is { } setup) _host.Platform.Desktop.OpenUrl(setup.Guide);
    }

    private void ChooseAgent()
    {
        AgentError = "";
        if (_host.SwitchProvider(Selected.Provider)) Step = SetupStep.Permissions;
        else AgentError = T("Wait until the reply and your message are finished, then change the agent.");
    }

    // ------------------------------------------------------------------
    // What it may do. Nothing is saved before the user agrees.

    [ObservableProperty] private bool _screenshots;
    [ObservableProperty] private bool _freeMic;
    [ObservableProperty] private bool _pcControl;
    /// <summary>There is no choice about it here. Someone who had turned it off keeps it off, and is not told that it is on.</summary>
    public bool AgentTasks => S.AgentTasks;
    [ObservableProperty] private bool _learnPreferences;
    public string FreeMicHelp => T("The microphone stays open, so you can just speak. Each time you pause, your words are sent to {0}. It opens once you agree. If you turn this off, hold {1} to talk.",
        AgentName, S.HotkeyTalk);

    private void Agree()
    {
        _chat.AutoScreenshots = Screenshots;
        _host.Store.Update(s => (s.FreeMic, s.PcControl, s.LearnPreferences) = (FreeMic, PcControl, LearnPreferences));
        _host.RefreshChatSettings();
        Log.Info($"Setup: permissions agreed screenshots={Screenshots} free_mic={FreeMic} pc_control={PcControl} agent_tasks={AgentTasks} learn_preferences={LearnPreferences}");
        if (!_chat.HasStarted) _chat.Start();
        Step = SetupStep.Voice;
        EnterVoice();
    }

    // ------------------------------------------------------------------
    // Reading aloud. The choices are those of the settings and saved like there.

    [ObservableProperty] private SettingsViewModel? _reading;

    private void LoadReading()
    {
        if (Reading != null) return;
        Reading = new SettingsViewModel(_host, forSetup: true);
        Reading.PropertyChanged += OnReadingChanged;
        Reading.CodexVoices.PropertyChanged += OnReadingChanged;
    }

    private void EnterVoice()
    {
        LoadReading();
        Reading!.SetReadingPageOpen(true);
        ShowVoice();
    }

    /// <summary>The voice must be quiet before the microphone opens.</summary>
    private void LeaveVoice()
    {
        Reading!.StopVoiceTest();
        Reading.SetReadingPageOpen(false);
        // A choice made just now takes effect at once.
        _host.ApplySettings();
        Log.Info($"Setup: reading aloud with {_host.PlayingBackend} tested={VoiceTested}");
    }

    private void OnReadingChanged(object? sender, PropertyChangedEventArgs e) => ShowVoice();

    private void ShowVoice()
    {
        OnPropertyChanged(nameof(VoiceHint));
        OnPropertyChanged(nameof(NextLabel));
    }

    private bool VoiceTested => Reading is { } reading && (reading.UseCodexVoice ? reading.CodexVoices.Played : reading.VoicePlayed);

    /// <summary>What to do on this page now.</summary>
    public string VoiceHint => !OnVoice || Reading is not { } reading ? ""
        : reading.NoAutomaticReading ? T("Replies stay silent. You read them in the overlay.")
        : VoiceTested ? T("Did you hear the voice? If not, check the volume and the speakers in Windows, or choose another voice.")
        : reading.ShowLocalVoiceOptions && !reading.VoiceStatusOk ? T("This voice is not ready yet. Set it up above, or choose another one.")
        : T("Press “Test the voice” and listen.");

    // ------------------------------------------------------------------
    // The microphone and the question

    public MicrophoneWatcher MicrophoneWatch { get; }
    public ObservableCollection<Choice> Microphones { get; } = [];
    [ObservableProperty] private Choice? _microphone;
    private bool _loadingMicrophones;

    /// <summary>On the scale of <see cref="LevelGate"/>.</summary>
    [ObservableProperty] private double _micLevel = LevelGate.Off;
    /// <summary>The last moments of the level, from 0 to 1, the newest at the end.</summary>
    [ObservableProperty] private IReadOnlyList<double> _levels = new double[LevelCount];
    private const int LevelCount = 56;
    [ObservableProperty] private bool _micHeard;
    private DateTime _heardUntil;
    [ObservableProperty] private string _micError = "";
    private DateTime _nextTry;
    private bool _measuring;
    // The user has spoken here, so the next message that the agent takes is theirs.
    private bool _spoke;
    private bool _byButton;
    // A recording that waited in the overlay before. It is not part of the test, and no other can be made as long as it is there.
    private byte[]? _otherRecording;

    private void EnterTest()
    {
        _spoke = _byButton = false;
        (_otherRecording, _chat.PendingAudio) = (_chat.PendingAudio, null);
        LoadMicrophones();
        _chat.BeginSetupTest();
        Measure();
        _levelTimer.Start();
        MicrophoneWatch.SetActive(true);
        ShowTest();
    }

    private void LeaveTest()
    {
        _levelTimer.Stop();
        MicrophoneWatch.SetActive(false);
        _chat.CancelTalking();
        StopMeasuring();
        _chat.PendingAudio ??= _otherRecording;
        _otherRecording = null;
    }

    private void LoadMicrophones()
    {
        _loadingMicrophones = true;
        Microphones.Clear();
        Microphones.Add(new("", T("Windows default")));
        foreach (var name in _host.Dictation.InputDevices()) Microphones.Add(new(name, name));
        if (S.SttInputDevice.Length > 0 && Microphones.All(m => m.Value != S.SttInputDevice)) Microphones.Add(new(S.SttInputDevice, T("{0} (not connected)", S.SttInputDevice)));
        Microphone = Microphones.First(m => m.Value == S.SttInputDevice);
        _loadingMicrophones = false;
    }

    partial void OnMicrophoneChanged(Choice? value)
    {
        if (_loadingMicrophones || value == null) return;
        _host.Store.Update(s => s.SttInputDevice = value.Value);
        MicError = "";
        _chat.ListenInSetup();
        StopMeasuring();
        Measure();
        MicrophoneWatch.Refresh();
    }

    /// <summary>Free mic keeps the microphone it has. Only the level is measured at the new one.</summary>
    private void OnMicrophoneMoved()
    {
        LoadMicrophones();
        StopMeasuring();
        Measure();
    }

    /// <summary>Only while nothing else has the microphone. A recording and free mic tell the level themselves.</summary>
    private void Measure()
    {
        if (!_host.PcAudio || _chat.IsDictating || _chat.FreeMicOpen) { StopMeasuring(); return; }
        if (_measuring) return;
        _measuring = true;
        _nextTry = DateTime.UtcNow.AddSeconds(3);
        _meter.Start(S.SttInputDevice);
    }

    private void StopMeasuring()
    {
        if (!_measuring) return;
        _measuring = false;
        _meter.Stop();
    }

    private void ShowLevel()
    {
        Measure();
        var level = _chat.IsDictating ? _host.Dictation.Level : _chat.FreeMicOpen ? _host.FreeMic.Level : _meter.Level;
        MicLevel = double.IsNaN(level) ? LevelGate.Off : Math.Clamp(level, LevelGate.Off, LevelGate.Highest);
        Levels = [.. Levels.Skip(1), (MicLevel - LevelGate.Off) / (LevelGate.Highest - LevelGate.Off)];
        // Free mic ignores what is quieter than the user's choice. Between two words the sign stays.
        if (level >= Math.Max(LevelGate.Default, FreeMic ? S.FreeMicMinLevel : LevelGate.Off)) _heardUntil = DateTime.UtcNow.AddMilliseconds(600);
        MicHeard = DateTime.UtcNow < _heardUntil;
        if (!double.IsNaN(level))
        {
            if (MicError.Length == 0) return;
            MicError = "";
            // The microphone is back, so free mic can go on.
            _chat.ListenInSetup();
            return;
        }
        if (!_measuring || _meter.Error is not { Length: > 0 } error) return;
        MicError = UserErrors.Explain(error);
        // It may be plugged in or allowed meanwhile.
        if (DateTime.UtcNow < _nextTry) return;
        if (_host.Dictation.InputDevices().Except(Microphones.Select(m => m.Value)).Any()) LoadMicrophones();
        StopMeasuring();
        Measure();
    }

    /// <summary>This agent takes text, and the model that writes it is not on this PC yet.</summary>
    public bool NeedsSpeechModel => OnTest && _chat.MissingSpeechModel;
    private SpeechModel SpeechModel => SpeechModels.Get(S.SttModel);
    public string SpeechModelHelp => T("{0} takes no recordings, so Skyreach turns your speech into text on this PC. Download the speech model once ({1}).", AgentName, SpeechModel.SizeLabel);
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private double _downloadPercent;
    [ObservableProperty] private string _downloadStatus = "";

    [RelayCommand] private void DownloadSpeechModel() => _host.SpeechModelFiles.Download(SpeechModel);
    [RelayCommand] private void CancelDownload() => _host.SpeechDownload.Cancel();

    private void OnDownloadChanged() => Dispatcher.UIThread.Post(ShowDownload);

    private void ShowDownload()
    {
        if (_detached) return;
        var download = _host.SpeechDownload;
        IsDownloading = download.IsRunning;
        if (download is { IsRunning: true, Progress: { } progress })
        {
            DownloadPercent = progress.Fraction * 100;
            DownloadStatus = SettingsViewModel.DownloadText(SpeechModels.Get(download.ModelKey!).Label, progress);
        }
        else DownloadStatus = !download.IsRunning && download.Error.Length > 0 ? UserErrors.Explain(download.Error) : "";
        if (!download.IsRunning) _chat.ListenInSetup();
        ShowTest();
    }

    /// <summary>What to say. Only the user's own recording of it is sent.</summary>
    public string Question => T("“What can you do?”");
    /// <summary>Free mic is on, so the page listens by itself. Otherwise the user holds the key.</summary>
    public bool ListensFreely => FreeMic;
    public bool HoldsToTalk => !FreeMic;
    public string TalkKey => S.HotkeyTalk;
    public bool HasTalkKey => HoldsToTalk && TalkKey.Length > 0;
    public string Instruction => ListensFreely ? T("Free mic is on. Just say, without pressing anything:")
        : HasTalkKey ? T("Hold this key, say the question, then release the key to send it:")
        : T("Press the button and say:");
    public string TalkHelp => ListensFreely ? T("When you pause, Skyreach sends what you said to {0}.", AgentName)
        : HasTalkKey ? T("Nothing is sent before you hold the key or use the button.")
        : T("Nothing is sent before you press the button.");
    public bool IsRecording => _chat.Dictation == DictationPhase.Listening;
    /// <summary>The key or the button has the microphone.</summary>
    public bool IsHolding => _chat.Dictation is DictationPhase.Starting or DictationPhase.Listening;
    private bool IsSending => _spoke && _chat.IsReplyPending;
    public bool CanTalk => OnTest && !NeedsSpeechModel && _chat.Session != null && !IsSending && _chat.Dictation is DictationPhase.Idle or DictationPhase.Listening;
    public string TalkLabel => IsRecording ? T("Stop and send") : T("Start speaking");
    /// <summary>Free mic stopped because of an error.</summary>
    public bool CanListenAgain => OnTest && ListensFreely && _chat.HasStarted && !_chat.FreeMicOn && !NeedsSpeechModel;
    public bool CanReconnect => OnTest && _chat.Session == null && _chat.StatusIsError;
    public bool TestFailed => OnTest && _chat.StatusIsError && !_chat.FreeMicHearing;
    /// <summary>One line about the connection, the microphone and the message, whichever matters now.</summary>
    public string TestStatus => !OnTest ? "" : _chat.Dictation switch
    {
        DictationPhase.Starting => T("Starting the microphone…"),
        DictationPhase.Listening => _byButton ? T("Listening… say it, then press the button again.") : T("Listening… say it, then release {0}.", TalkKey),
        DictationPhase.Finishing => _host.UsesDirectAudio ? T("Preparing audio…") : T("Transcribing…"),
        DictationPhase.Cancelling => T("Cancelling…"),
        _ when IsSending => T("Sending your question to {0}…", AgentName),
        _ when _chat.FreeMicHearing => _chat.FreeMicStatus,
        _ when _chat.StatusIsError => _chat.Status,
        _ when NeedsSpeechModel => T("Download the speech model first."),
        _ when _chat.Session == null => T("Connecting to {0}…", AgentName),
        _ when _chat.FreeMicOn => _chat.FreeMicStatus,
        _ when _spoke && _chat.Status.Length > 0 => _chat.Status,
        _ => T("{0} is ready. Its answer appears in the Skyreach overlay.", AgentName)
    };

    private void ShowTest()
    {
        foreach (var name in new[] { nameof(NeedsSpeechModel), nameof(SpeechModelHelp), nameof(ListensFreely), nameof(HoldsToTalk), nameof(TalkKey), nameof(HasTalkKey),
            nameof(Instruction), nameof(TalkHelp), nameof(IsRecording), nameof(IsHolding), nameof(CanTalk), nameof(TalkLabel), nameof(CanListenAgain), nameof(CanReconnect),
            nameof(TestFailed), nameof(TestStatus) }) OnPropertyChanged(name);
    }

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!OnTest || _detached) return;
        switch (e.PropertyName)
        {
            case nameof(OverlayViewModel.Dictation):
                if (_chat.Dictation == DictationPhase.Starting) _spoke = true;
                if (_chat.Dictation == DictationPhase.Idle) _byButton = false;
                Measure();
                break;
            case nameof(OverlayViewModel.FreeMicHearing):
                if (_chat.FreeMicHearing) _spoke = true;
                break;
            case nameof(OverlayViewModel.FreeMicStatus) or nameof(OverlayViewModel.FreeMicOn): break;
            case nameof(OverlayViewModel.Status) or nameof(OverlayViewModel.StatusIsError) or nameof(OverlayViewModel.Session) or nameof(OverlayViewModel.IsReplyPending): break;
            default: return;
        }
        ShowTest();
    }

    [RelayCommand]
    private void Talk()
    {
        if (!CanTalk) return;
        if (IsRecording) { _chat.FinishTalking(); return; }
        _byButton = true;
        _chat.StartTalking();
    }

    [RelayCommand]
    private void ListenAgain()
    {
        _chat.ListenInSetup();
        ShowTest();
    }

    [RelayCommand]
    private void Reconnect() => _host.Chat.RequestReconnect();

    private void OnMessageAccepted(ChatRequest request)
    {
        if (!OnTest || !_spoke || _detached || request.Report || request.Continues) return;
        Log.Info("Setup: the agent took the spoken question");
        Finished?.Invoke();
    }

    // ------------------------------------------------------------------

    private void Translate() => Dispatcher.UIThread.Post(() =>
    {
        if (_detached) return;
        foreach (var agent in Agents) agent.Translate();
        foreach (var name in new[] { nameof(NextLabel), nameof(FreeMicHelp), nameof(Question), nameof(VoiceHint) }) OnPropertyChanged(name);
        if (OnTest) LoadMicrophones();
        ShowTest();
    });

    /// <summary>The window closed. Free mic may listen again, if the user wants it to.</summary>
    public void Detach()
    {
        if (_detached) return;
        _detached = true;
        _closed.Cancel();
        if (OnTest) LeaveTest();
        if (Reading != null)
        {
            if (OnVoice && HasAgreed) LeaveVoice();
            Reading.PropertyChanged -= OnReadingChanged;
            Reading.CodexVoices.PropertyChanged -= OnReadingChanged;
            Reading.Detach();
        }
        _meter.Dispose();
        _chat.PropertyChanged -= OnChatPropertyChanged;
        _chat.MessageAccepted -= OnMessageAccepted;
        _host.SpeechDownload.Changed -= OnDownloadChanged;
        Instance.LanguageChanged -= Translate;
        _chat.InSetup = false;
    }

    /// <summary>Show a page without doing anything, for the snapshots.</summary>
    internal void Preview(SetupStep step, params AgentReadiness[] readiness)
    {
        for (var i = 0; i < readiness.Length; i++) Agents[i].Readiness = readiness[i];
        if (step == SetupStep.Voice) LoadReading();
        Step = step;
        if (step != SetupStep.Test) return;
        PreviewTest(FreeMic);
    }

    internal void PreviewTest(bool freeMic)
    {
        FreeMic = freeMic;
        LoadMicrophones();
        MicHeard = true;
        // Two words and the pause between them.
        Levels = Enumerable.Range(0, LevelCount).Select(i => 0.08 + 0.75 * Math.Abs(Math.Sin(i * 0.13) * Math.Sin(i * 1.7))).ToArray();
        ShowTest();
    }
}

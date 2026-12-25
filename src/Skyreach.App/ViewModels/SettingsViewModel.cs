using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.App.Services;
using Skyreach.Core;
using Skyreach.Core.Chat;
using Skyreach.Core.Configuration;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;
using Skyreach.Core.Pets;
using Skyreach.Core.Voice;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

public sealed record Choice(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed class PetChoice(PetInfo pet)
{
    public PetInfo Pet { get; } = pet;
    public string Name => Pet.DisplayName;
    public Bitmap? Preview { get; } = LoadPreview(pet);

    private static Bitmap? LoadPreview(PetInfo pet)
    {
        try
        {
            using var sheet = new Bitmap(pet.SpritesheetPath);
            // The first idle frame, scaled to the preview size.
            var cropped = new CroppedBitmap(sheet, new Avalonia.PixelRect(0, 0, PetInfo.FrameWidth, PetInfo.FrameHeight));
            var target = new RenderTargetBitmap(new Avalonia.PixelSize(PetInfo.FrameWidth, PetInfo.FrameHeight));
            using (var context = target.CreateDrawingContext())
                context.DrawImage(cropped, new Avalonia.Rect(0, 0, PetInfo.FrameWidth, PetInfo.FrameHeight));
            return target;
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException)
        {
            Log.Warning($"No preview for pet {pet.Directory}: {error.Message}");
            return null;
        }
    }
}

/// <summary>Every setting is saved as soon as it changes; services pick changes up shortly after.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppHost _host;
    private readonly bool _forSetup;
    private readonly DispatcherTimer _applyTimer;
    private bool _loading;

    /// <param name="forSetup">The setup wizard shows a part of it, and does not look for updates.</param>
    public SettingsViewModel(AppHost host, bool forSetup = false)
    {
        _host = host;
        _forSetup = forSetup;
        CodexVoices = new(new CodexAccountVoices().LoadAsync,
            host.Platform.Audio.PlayPreviewAsync);
        _chatModel = OwnModel();
        host.ChatModelChanged += ShowChatModel;
        host.ChatChanged += OnChatChanged;
        TaskModels =
        [
            new("codex", "Codex", host.Agents, () => new(S.CodexTaskModel, S.CodexTaskEffort), c => SaveModel(s => (s.CodexTaskModel, s.CodexTaskEffort) = (c.Model, c.Effort))),
            new("claude", "Claude Code", host.Agents, () => new(S.ClaudeTaskModel, S.ClaudeTaskEffort), c => SaveModel(s => (s.ClaudeTaskModel, s.ClaudeTaskEffort) = (c.Model, c.Effort))),
            new("antigravity", "Antigravity", host.Agents, () => new(S.AntigravityTaskModel, S.AntigravityTaskEffort), c => SaveModel(s => (s.AntigravityTaskModel, s.AntigravityTaskEffort) = (c.Model, c.Effort))),
            new("codex", "Codex", host.Agents, () => new(S.SideChatModel, S.SideChatEffort), c => SaveModel(s => (s.SideChatModel, s.SideChatEffort) = (c.Model, c.Effort)), side: true)
        ];
        WindowsVoices = host.Platform.SystemVoices.Select(v => new Choice(v.Id, $"{v.Device} · {v.Language}")).ToList();
        _applyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _applyTimer.Tick += (_, _) =>
        {
            _applyTimer.Stop();
            _host.ApplySettings();
            RefreshVoiceStatus();
        };
        _levelTimer.Tick += (_, _) => ShowMicLevel();
        Load();
    }

    private AppSettings S => _host.Settings;

    /// <summary>The model and thinking level of Skyreach's own chat. The overlay's model menu changes the same choice.</summary>
    [ObservableProperty] private AgentModelPicker _chatModel;
    private AgentModelPicker OwnModel() => new(_host.Provider.App, _host.Provider.Name, _host.Agents, () => _host.ChatModel, _host.ChooseChatModel, own: true);
    private void ShowChatModel() => ChatModel.Show();
    private bool _chatPageOpen;
    /// <summary>The model and thinking level of tasks in each app.</summary>
    public IReadOnlyList<AgentModelPicker> TaskModels { get; }
    public void SetChatPageOpen(bool open)
    {
        _chatPageOpen = open;
        ChatModel.SetActive(open);
    }
    public void SetTasksPageOpen(bool open)
    {
        foreach (var picker in TaskModels) picker.SetActive(open);
        if (open) ShowSchedules();
    }
    private void SaveModel(Action<AppSettings> change)
    {
        Save(change);
        _host.RefreshChatSettings();
    }

    public IReadOnlyList<Choice> Languages { get; } =
        [new("", T("Follow Windows")), new("en", "English"), new("zh", "简体中文")];
    public IReadOnlyList<Choice> CloseActions { get; } =
        [new("ask", T("Ask every time")), new("hide", T("Hide to tray")), new("quit", T("Quit Skyreach"))];
    public IReadOnlyList<Choice> PetIdleModes { get; } =
        [new("always", T("Always animate")), new("timed", T("Animate for a while, then rest")), new("never", T("Stay still"))];
    [ObservableProperty] private IReadOnlyList<Choice> _taskConfirmations = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(TaskConfirmationHelp))] private Choice? _taskConfirmation;
    public string TaskConfirmationHelp => (TaskConfirmation?.Value ?? S.TaskConfirmation) switch
    {
        Core.Chat.TaskConfirmation.Immediate => T("All tasks are dispatched right away without a confirmation card or countdown."),
        Core.Chat.TaskConfirmation.Always => T("Every project task pauses on a confirmation card until you click Send or confirm in chat."),
        _ => T("Simple fixes and lookups start immediately; medium tasks wait 15 seconds; larger or ambiguous tasks wait for your confirmation.")
    };

    public ObservableCollection<PetChoice> Pets { get; } = [];
    public ObservableCollection<AudioCppModel> VoiceModels { get; } = [];
    public ObservableCollection<Choice> Gpus { get; } = [];
    public ObservableCollection<Choice> SpeechModelChoices { get; } = [];
    [ObservableProperty] private IReadOnlyList<Choice> _speechSources = [];
    public ObservableCollection<Choice> Microphones { get; } = [];

    public string Version => typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "";
    public string VersionLabel => T("Version {0}", Version);
    public bool IsPetIdleTimed => PetIdleMode?.Value == "timed";
    public string ConfigFolder => AppPaths.ConfigDirectory;
    public string LogFolder => AppPaths.LogDirectory;

    [ObservableProperty] private Choice? _language;
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _autoHide;

    [ObservableProperty] private string _hotkeyTalk = "";
    [ObservableProperty] private bool _isElevated;


    [ObservableProperty] private bool _captureCursor;

    public bool UseDirectAudio { get => S.SttBackend == "codex"; set { if (value) SelectInput("codex"); } }
    public bool UseSherpaInput { get => S.SttBackend == "sherpa"; set { if (value) SelectInput("sherpa"); } }
    [ObservableProperty] private Choice? _speechModel;
    [ObservableProperty] private Choice? _microphone;
    [ObservableProperty] private Choice? _speechSource;
    [ObservableProperty] private bool _speechModelInstalled;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(DownloadSpeechModelCommand), nameof(DeleteSpeechModelCommand))]
    private bool _isDownloadingSpeech;
    [ObservableProperty] private double _speechDownloadPercent;
    [ObservableProperty] private string _speechModelStatus = "";
    [ObservableProperty] private bool _speechModelStatusError;

    public bool HasWindowsVoices => _host.Platform.SystemVoices.Count > 0;
    public bool UseCodexVoice { get => _host.PlayingBackend == "codex"; set { if (value) SelectReader("codex"); } }
    public CodexVoicePicker CodexVoices { get; }
    private bool _readingPageOpen;
    public void SetReadingPageOpen(bool open) => CodexVoices.SetActive((_readingPageOpen = open) && UseCodexVoice);
    public bool ShowLocalVoiceOptions => !NoAutomaticReading && !UseCodexVoice;
    public bool UseWindowsVoice { get => _host.PlayingBackend == "windows"; set { if (value) SelectReader("windows"); } }
    public bool UseSherpaVoice { get => _host.PlayingBackend == "sherpa"; set { if (value) SelectReader("sherpa"); } }
    public bool UseAudioCpp { get => _host.PlayingBackend == "audiocpp"; set { if (value) SelectReader("audiocpp"); } }
    public bool NoAutomaticReading { get => _host.PlayingBackend == "none"; set { if (value) SelectReader("none"); } }
    public IReadOnlyList<Choice> WindowsVoices { get; }
    [ObservableProperty] private Choice? _windowsVoice;
    public string KokoroDescription => T("Chinese and English on CPU · {0} download", KokoroSpeech.Model.SizeLabel);
    [ObservableProperty] private IReadOnlyList<string> _kokoroSpeakers = [];
    [ObservableProperty] private int _kokoroSpeakerIndex;
    [ObservableProperty] private bool _kokoroInstalled;
    [ObservableProperty] private bool _isDownloadingKokoro;
    [ObservableProperty] private double _kokoroDownloadPercent;
    private bool _testingVoice;
    /// <summary>The test of the voice in use was played to its end.</summary>
    [ObservableProperty] private bool _voicePlayed;
    /// <summary>End a test that is still playing.</summary>
    public void StopVoiceTest()
    {
        if (!_testingVoice) return;
        _testingVoice = false;
        _host.Voice.Reset();
        RefreshVoiceStatus();
    }
    [ObservableProperty] private string _audioCppFolder = "";
    [ObservableProperty] private AudioCppModel? _voiceModel;
    [ObservableProperty] private Choice? _gpu;
    [ObservableProperty] private string _referenceAudio = "";
    [ObservableProperty] private string _referenceText = "";
    [ObservableProperty] private decimal _seed;
    [ObservableProperty] private string _voiceStatus = "";
    [ObservableProperty] private bool _voiceStatusOk;

    [ObservableProperty] private Choice? _closeAction;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ExportLogsCommand))] private bool _isExportingLogs;
    [ObservableProperty] private string _logExportStatus = "";
    [ObservableProperty] private bool _logExportFailed;
    [ObservableProperty] private PetChoice? _selectedPet;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsPetIdleTimed))] private Choice? _petIdleMode;
    [ObservableProperty] private int _petIdleSeconds;

    private void Load()
    {
        _loading = true;
        Language = Languages.FirstOrDefault(l => l.Value == S.Language) ?? Languages[0];
        PcControl = S.PcControl;
        AgentTasks = S.AgentTasks;
        LoadTaskConfirmations();
        StartWithWindows = _host.Platform.Desktop.StartWithSystem;
        AutoHide = S.AutoHide;
        CloseAction = CloseActions.FirstOrDefault(c => c.Value == S.CloseAction) ?? CloseActions[0];
        HotkeyTalk = S.HotkeyTalk;
        HotkeyFreeMic = S.HotkeyFreeMic;
        if (_host.Platform.Hotkeys.Conflict(HotkeyTalk, HotkeyFreeMic))
            HotkeyError = T("“{0}” and “{1}” use the same key. Change one of them.", T("Hold to talk"), T("Free mic"));
        FreeMicHeadphones = S.FreeMicHeadphones;
        FreeMicMinLevel = S.FreeMicMinLevel;
        CompactAt = S.CompactChatAt / 1000d;
        IsElevated = _host.Platform.Desktop.IsElevated;
        ChatAgent = ChatAgents.FirstOrDefault(a => a.Value == _host.Provider.Id);
        LoadGuide();
        CaptureCursor = S.CaptureCursor;
        LoadSpeechModels();
        LoadSpeechSource();
        _host.SpeechDownload.Changed += OnSpeechDownloadChanged;
        Microphones.Clear();
        Microphones.Add(new Choice("", T("Windows default")));
        foreach (var name in _host.Dictation.InputDevices()) Microphones.Add(new Choice(name, name));
        if (S.SttInputDevice.Length > 0 && Microphones.All(m => m.Value != S.SttInputDevice))
            Microphones.Add(new Choice(S.SttInputDevice, T("{0} (not connected)", S.SttInputDevice)));
        Microphone = Microphones.FirstOrDefault(m => m.Value == S.SttInputDevice) ?? Microphones[0];
        WindowsVoice = WindowsVoices.FirstOrDefault(v => v.Value == _host.WindowsVoice?.Id);
        LoadKokoroSpeakers();
        _host.KokoroDownload.Changed += OnKokoroDownloadChanged;
        _host.Voice.Completed += OnVoiceCompleted;
        _host.Guide.Changed += OnGuideChanged;
        _host.Agents.Schedules.Changed += OnSchedulesChanged;
        ShowSchedules();
        _host.ConnectionChanged += OnConnectionChanged;
        AudioCppFolder = S.AudiocppInstallation;
        LoadVoiceModels();
        Gpus.Clear();
        foreach (var (index, name) in AudioCppInstallation.NvidiaGpus()) Gpus.Add(new Choice(index.ToString(), $"{index}: {name}"));
        if (Gpus.Count == 0) Gpus.Add(new Choice("0", T("Default device")));
        Gpu = Gpus.FirstOrDefault(g => g.Value == S.AudiocppGpuIndex.ToString()) ?? Gpus[0];
        ReferenceAudio = S.AudiocppRefAudioPath;
        ReferenceText = S.AudiocppPromptText;
        Seed = S.AudiocppSeed;
        Pets.Clear();
        foreach (var pet in PetCatalog.Available()) Pets.Add(new PetChoice(pet));
        SelectedPet = Pets.FirstOrDefault(p => SameFolder(p.Pet.Directory, PetFolder)) ?? Pets.FirstOrDefault();
        PetIdleMode = PetIdleModes.FirstOrDefault(m => m.Value == S.PetIdleMode) ?? PetIdleModes[0];
        PetIdleSeconds = S.PetIdleSeconds;
        LoadUpdates();
        (_shownReader, _shownInput, _shownTaskModels, _shownAudioCpp) = (_host.PlayingBackend, S.SttBackend, SavedTaskModels, SavedAudioCpp);
        _host.Store.Changed += OnStoreChanged;
        _loading = false;
        RefreshVoiceStatus();
    }

    private void LoadVoiceModels()
    {
        VoiceModels.Clear();
        try { foreach (var model in AudioCppInstallation.ListModels(AudioCppFolder)) VoiceModels.Add(model); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log.Warning($"Could not list voice models: {error.Message}"); }
        VoiceModel = VoiceModels.FirstOrDefault(m => string.Equals(m.Path, S.AudiocppModelPath, StringComparison.OrdinalIgnoreCase))
            ?? VoiceModels.FirstOrDefault();
    }

    // ------------------------------------------------------------------
    // Speech models

    private void LoadSpeechModels()
    {
        var wasLoading = _loading;
        _loading = true;
        var selected = SpeechModel?.Value ?? S.SttModel;
        SpeechModelChoices.Clear();
        foreach (var model in SpeechModels.Choices(selected))
        {
            var installed = SpeechModels.IsInstalled(model) ? "✓ " : "";
            SpeechModelChoices.Add(new Choice(model.Key, $"{installed}{T(model.Languages)} · {model.Label} · {model.SizeLabel}"));
        }
        SpeechModel = SpeechModelChoices.FirstOrDefault(c => c.Value == selected) ?? SpeechModelChoices[0];
        _loading = wasLoading;
        RefreshSpeechModel();
    }

    private void OnSpeechDownloadChanged() => Dispatcher.UIThread.Post(() =>
    {
        var download = _host.SpeechDownload;
        // A finished download changes the "downloaded" marks in the list.
        if (!download.IsRunning && IsDownloadingSpeech) LoadSpeechModels();
        else RefreshSpeechModel();
    });

    private void LoadSpeechSource()
    {
        SpeechSources = SpeechModelSource.All.Select(s => new Choice(s.Key, T(s.Label))).ToList();
        SpeechSource = SpeechSources.First(c => c.Value == _host.SpeechDownloadSource);
    }

    internal static string DownloadText(string model, SpeechDownloadProgress progress)
    {
        var source = SpeechModelSource.All.First(s => s.Key == progress.Source);
        return T("Downloading {0} from {1}: {2:F0} of {3:F0} MiB", model, T(source.Label),
            progress.Downloaded / 1048576d, progress.Total / 1048576d);
    }

    private void RefreshSpeechModel()
    {
        if (SpeechModel is not { } choice) return;
        var model = SpeechModels.Get(choice.Value);
        var download = _host.SpeechDownload;
        IsDownloadingSpeech = download.IsRunning;
        SpeechModelInstalled = SpeechModels.IsInstalled(model);
        SpeechModelStatusError = false;
        if (download.IsRunning && download.Progress is { } progress)
        {
            SpeechDownloadPercent = progress.Fraction * 100;
            SpeechModelStatus = DownloadText(SpeechModels.Get(download.ModelKey!).Label, progress);
        }
        else if (download.ModelKey == model.Key && download.Error.Length > 0)
        {
            SpeechModelStatus = UserErrors.Explain(download.Error);
            SpeechModelStatusError = download.Error != "Download cancelled";
        }
        else SpeechModelStatus = SpeechModelInstalled
            ? T("Ready. Stored in {0}", SpeechModels.Directory(model))
            : T("Not downloaded yet ({0}). Hold-to-talk needs it.", model.SizeLabel);
    }

    private bool CanChangeSpeechModel() => !IsDownloadingSpeech;

    [RelayCommand(CanExecute = nameof(CanChangeSpeechModel))]
    private void DownloadSpeechModel()
    {
        if (SpeechModel is not { } choice) return;
        _host.SpeechModelFiles.Download(SpeechModels.Get(choice.Value));
    }

    [RelayCommand]
    private void CancelSpeechDownload() => _host.SpeechDownload.Cancel();

    [RelayCommand(CanExecute = nameof(CanChangeSpeechModel))]
    private void DeleteSpeechModel()
    {
        if (SpeechModel is not { } choice) return;
        _host.SpeechModelFiles.Delete(SpeechModels.Get(choice.Value));
        LoadSpeechModels();
    }

    /// <summary>Stop listening to the download when the window closes.</summary>
    public void Detach()
    {
        _detached = true;
        _host.Store.Changed -= OnStoreChanged;
        Updates.Changed -= ShowUpdates;
        CodexVoices.SetActive(false);
        SetChatPageOpen(false);
        SetTasksPageOpen(false);
        _host.ChatModelChanged -= ShowChatModel;
        _host.ChatChanged -= OnChatChanged;
        SetRecordingPageOpen(false);
        _host.SpeechDownload.Changed -= OnSpeechDownloadChanged;
        _host.KokoroDownload.Changed -= OnKokoroDownloadChanged;
        _host.Voice.Completed -= OnVoiceCompleted;
        _host.Guide.Changed -= OnGuideChanged;
        _host.Agents.Schedules.Changed -= OnSchedulesChanged;
        // The window has no question to ask when it closes, so what was written there is not lost.
        if (GuideEdited) SaveGuide();
        _host.ConnectionChanged -= OnConnectionChanged;
        _applyTimer.Stop();
    }

    private void RefreshVoiceStatus()
    {
        if (!ShowLocalVoiceOptions) return;
        if (UseWindowsVoice)
        {
            VoiceStatusOk = HasWindowsVoices;
            VoiceStatus = T("Add more voices in Windows Settings → Time & language → Speech.");
            return;
        }
        if (UseSherpaVoice)
        {
            var download = _host.KokoroDownload;
            IsDownloadingKokoro = download.IsRunning;
            KokoroInstalled = SpeechModels.IsInstalled(KokoroSpeech.Model);
            VoiceStatusOk = KokoroInstalled && !IsDownloadingKokoro;
            if (IsDownloadingKokoro && download.Progress is { } progress)
            {
                KokoroDownloadPercent = progress.Fraction * 100;
                VoiceStatus = DownloadText(KokoroSpeech.Model.Label, progress);
            }
            else VoiceStatus = KokoroInstalled ? T("Ready · {0} backend", "CPU")
                : download.Error.Length > 0 ? UserErrors.Explain(download.Error) : T("Download Kokoro once to read replies offline.");
            return;
        }
        var server = AudioCppInstallation.FindServer(AudioCppFolder);
        if (server is null)
        {
            VoiceStatusOk = false;
            VoiceStatus = AudioCppFolder.Length == 0 ? T("Choose the folder where audio.cpp is installed.")
                : T("audiocpp_server was not found in this folder.");
            return;
        }
        var missing = AudioCppInstallation.MissingCudaRuntime(Path.GetDirectoryName(server)!);
        if (missing is not null) { VoiceStatusOk = false; VoiceStatus = T("The CUDA runtime {0} is missing.", missing); return; }
        if (VoiceModels.Count == 0) { VoiceStatusOk = false; VoiceStatus = T("No voice models (.gguf) were found in this folder."); return; }
        if (!_host.UsesLocalVoice) { VoiceStatusOk = false; VoiceStatus = T("Set up audio.cpp and a voice model first."); return; }
        VoiceStatusOk = true;
        VoiceStatus = T("Ready · {0} backend", AudioCppInstallation.Backend(Path.GetDirectoryName(server)!));
    }

    private void Save(Action<AppSettings> change)
    {
        if (_loading) return;
        _host.Store.Update(change);
        _applyTimer.Stop();
        _applyTimer.Start();
    }

    partial void OnLanguageChanged(Choice? value)
    {
        if (_loading || value is null) return;
        Save(s => s.Language = value.Value);
        Instance.SetLanguage(value.Value);
        ShowLanguage();
    }

    private void ShowLanguage()
    {
        var loading = _loading;
        // Replacing translated items can temporarily reselect the previous ComboBox entry.
        _loading = true;
        try
        {
            LoadSpeechSource();
            LoadKokoroSpeakers();
            LoadTaskConfirmations();
            ShowSchedules();
        }
        finally { _loading = loading; }
        ChatModel.Show();
        foreach (var picker in TaskModels) picker.Show();
        OnPropertyChanged(nameof(TaskConfirmationHelp));
        OnPropertyChanged(nameof(KokoroDescription));
        if (UseCodexVoice) _ = CodexVoices.RefreshAsync();
        OnPropertyChanged(nameof(ConnectionText));
        OnPropertyChanged(nameof(ConnectionHelp));
        OnPropertyChanged(nameof(ChatModelHelp));
        ChatAgentStatus = Retranslate(ChatAgentStatus);
        LoadGuide();
    }
    [ObservableProperty] private bool _pcControl;
    partial void OnPcControlChanged(bool value)
    {
        if (_loading) return;
        Save(s => s.PcControl = value);
        _host.RefreshChatSettings();
    }

    [ObservableProperty] private bool _agentTasks;
    partial void OnAgentTasksChanged(bool value)
    {
        if (_loading) return;
        Save(s => s.AgentTasks = value);
        _host.RefreshChatSettings();
        ShowSchedules();
    }

    private void LoadTaskConfirmations()
    {
        TaskConfirmations =
        [
            new(Core.Chat.TaskConfirmation.Smart, T("Smart · Confirm larger tasks (default)")),
            new(Core.Chat.TaskConfirmation.Immediate, T("Always send immediately")),
            new(Core.Chat.TaskConfirmation.Always, T("Always confirm"))
        ];
        TaskConfirmation = TaskConfirmations.FirstOrDefault(c => c.Value == S.TaskConfirmation) ?? TaskConfirmations[0];
    }

    partial void OnTaskConfirmationChanged(Choice? value)
    {
        if (_loading || value is null) return;
        Save(s => s.TaskConfirmation = value.Value);
        _host.RefreshChatSettings();
    }

    partial void OnStartWithWindowsChanged(bool value) { if (!_loading) _host.Platform.Desktop.StartWithSystem = value; }
    partial void OnAutoHideChanged(bool value) => Save(s => s.AutoHide = value);
    partial void OnCloseActionChanged(Choice? value) { if (value is not null) Save(s => s.CloseAction = value.Value); }
    partial void OnHotkeyTalkChanged(string value) => SaveHotkey(value, S.HotkeyFreeMic, "Free mic", s => s.HotkeyTalk = value, () => HotkeyTalk = S.HotkeyTalk);
    /// <summary>Why the last shortcut was not taken, or that two of them collide already.</summary>
    [ObservableProperty] private string _hotkeyError = "";

    private void SaveHotkey(string value, string other, string otherName, Action<AppSettings> change, Action undo)
    {
        if (_loading) return;
        if (_host.Platform.Hotkeys.Conflict(value, other))
        {
            var error = T("{0} is already used for “{1}”. One key cannot do both, so the shortcut was not changed.", value, T(otherName));
            // The box has to take the new text before it can go back to the old one.
            Dispatcher.UIThread.Post(() =>
            {
                _loading = true;
                try { undo(); }
                finally { _loading = false; }
                HotkeyError = error;
            });
            return;
        }
        HotkeyError = "";
        Save(change);
    }
    /// <summary>Both keys at once, so one default never meets the old key of the other.</summary>
    [RelayCommand]
    private void ResetHotkeys()
    {
        Save(s => s.ResetHotkeys());
        _loading = true;
        try { (HotkeyTalk, HotkeyFreeMic) = (S.HotkeyTalk, S.HotkeyFreeMic); }
        finally { _loading = false; }
        HotkeyError = "";
    }
    [ObservableProperty] private string _hotkeyFreeMic = "";
    [ObservableProperty] private bool _freeMicHeadphones;
    partial void OnHotkeyFreeMicChanged(string value) => SaveHotkey(value, S.HotkeyTalk, "Hold to talk", s => s.HotkeyFreeMic = value, () => HotkeyFreeMic = S.HotkeyFreeMic);
    partial void OnFreeMicHeadphonesChanged(bool value) => Save(s => s.FreeMicHeadphones = value);

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FreeMicMinLevelText))] private double _freeMicMinLevel = LevelGate.Off;
    public string FreeMicMinLevelText => FreeMicMinLevel <= LevelGate.Off ? T("Off") : $"{FreeMicMinLevel:F0} dB";
    partial void OnFreeMicMinLevelChanged(double value)
    {
        Save(s => s.FreeMicMinLevel = (int)Math.Round(value));
        ShowMicLevel();
    }

    private readonly DispatcherTimer _levelTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    /// <summary>How loud the microphone is now, on the scale of <see cref="FreeMicMinLevel"/>.</summary>
    [ObservableProperty] private double _micLevel = LevelGate.Off;
    [ObservableProperty] private bool _micLevelPasses;
    [ObservableProperty] private bool _micLevelUnknown = true;

    public void SetRecordingPageOpen(bool open)
    {
        _levelTimer.IsEnabled = open;
        if (open) ShowMicLevel();
    }

    private void ShowMicLevel()
    {
        var level = _host.FreeMic.Level;
        MicLevelUnknown = double.IsNaN(level);
        MicLevel = MicLevelUnknown ? LevelGate.Off : Math.Clamp(level, LevelGate.Off, LevelGate.Highest);
        MicLevelPasses = !MicLevelUnknown && level >= FreeMicMinLevel;
    }

    partial void OnCaptureCursorChanged(bool value) => Save(s => s.CaptureCursor = value);
    partial void OnSpeechModelChanged(Choice? value)
    {
        if (value is null) return;
        Save(s => s.SttModel = value.Value);
        RefreshSpeechModel();
    }
    // Saved only when changed here, so the default keeps following the app's language until then.
    partial void OnSpeechSourceChanged(Choice? value)
    {
        if (value is not null && value.Value != _host.SpeechDownloadSource) Save(s => s.SttDownloadSource = value.Value);
    }
    partial void OnMicrophoneChanged(Choice? value) { if (value is not null) Save(s => s.SttInputDevice = value.Value); }
    private void SelectInput(string backend)
    {
        if (_loading || backend == S.SttBackend) return;
        Save(s => s.SttBackend = backend);
        ShowInput();
    }

    private void ShowInput()
    {
        _shownInput = S.SttBackend;
        OnPropertyChanged(nameof(UseDirectAudio));
        OnPropertyChanged(nameof(UseSherpaInput));
        OnPropertyChanged(nameof(TranscribesHere));
    }

    private void SelectReader(string backend)
    {
        if (_loading || backend == _host.PlayingBackend) return;
        _testingVoice = VoicePlayed = false;
        Save(s => s.PlayingBackend = backend);
        _host.ApplyVoiceSettings();
        ShowReader();
    }

    private void ShowReader()
    {
        _shownReader = _host.PlayingBackend;
        OnPropertyChanged(nameof(UseCodexVoice));
        OnPropertyChanged(nameof(ShowLocalVoiceOptions));
        OnPropertyChanged(nameof(UseWindowsVoice));
        OnPropertyChanged(nameof(UseSherpaVoice));
        OnPropertyChanged(nameof(UseAudioCpp));
        OnPropertyChanged(nameof(NoAutomaticReading));
        CodexVoices.SetActive(_readingPageOpen && UseCodexVoice);
        RefreshVoiceStatus();
    }

    partial void OnWindowsVoiceChanged(Choice? value)
    {
        if (value is null) return;
        VoicePlayed = false;
        Save(s => s.WindowsVoiceId = value.Value);
    }
    private void LoadKokoroSpeakers()
    {
        KokoroSpeakers = KokoroSpeaker.All.Select(speaker =>
        {
            var name = Instance.Language == "zh" ? speaker.ChineseName ?? speaker.Name : speaker.Name;
            var sex = speaker.IsFemale ? T("Female") : T("Male");
            return $"{name} · {sex} · {T(speaker.Language)}";
        }).ToArray();
        KokoroSpeakerIndex = S.KokoroSpeaker;
    }

    partial void OnKokoroSpeakerIndexChanged(int value)
    {
        // Replacing the translated labels briefly clears the ComboBox selection.
        if (value < 0 || value == S.KokoroSpeaker) return;
        VoicePlayed = false;
        Save(s => s.KokoroSpeaker = value);
    }

    private void OnKokoroDownloadChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (UseSherpaVoice) RefreshVoiceStatus();
    });

    [RelayCommand]
    private void DownloadKokoro() => _host.SpeechModelFiles.Download(KokoroSpeech.Model);

    [RelayCommand]
    private void CancelKokoroDownload() => _host.KokoroDownload.Cancel();
    partial void OnAudioCppFolderChanged(string value)
    {
        Save(s => s.AudiocppInstallation = value);
        if (_loading) return;
        LoadVoiceModels();
        RefreshVoiceStatus();
    }
    partial void OnVoiceModelChanged(AudioCppModel? value)
    {
        if (value is null) return;
        VoicePlayed = false;
        Save(s => s.AudiocppModelPath = value.Path);
    }
    partial void OnGpuChanged(Choice? value) { if (value is not null && int.TryParse(value.Value, out var index)) Save(s => s.AudiocppGpuIndex = index); }
    partial void OnReferenceAudioChanged(string value) => Save(s => s.AudiocppRefAudioPath = value);
    partial void OnReferenceTextChanged(string value) => Save(s => s.AudiocppPromptText = value);
    partial void OnSeedChanged(decimal value) => Save(s => s.AudiocppSeed = (long)value);
    partial void OnSelectedPetChanged(PetChoice? value) { if (value is not null) Save(s => s.PetPath = value.Pet.Directory); }
    partial void OnPetIdleModeChanged(Choice? value) { if (value is not null) Save(s => s.PetIdleMode = value.Value); }
    partial void OnPetIdleSecondsChanged(int value) => Save(s => s.PetIdleSeconds = value);

    /// <summary>Global shortcuts pause while a new one is being recorded.</summary>
    public void SetRecordingShortcut(bool recording)
    {
        if (recording) _host.Platform.Hotkeys.Stop();
        else
        {
            _host.Platform.Hotkeys.SetBindings(_host.HotkeyBindings());
            _host.Platform.Hotkeys.Start();
        }
    }

    public bool IsConnected => _host.IsConnected;
    public string ConnectionText => IsConnected ? T("Connected") : T("Not connected");

    private void OnConnectionChanged() => Dispatcher.UIThread.Post(() =>
    {
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(ConnectionText));
    });

    [RelayCommand] private void Reconnect() { _host.ApplySettings(); _host.Chat.RequestReconnect(); }
    /// <summary>The user wants to go through the setup wizard again.</summary>
    public event Action? SetupRequested;
    [RelayCommand] private void OpenSetup() => SetupRequested?.Invoke();
    [RelayCommand] private void OpenConfigFolder() => _host.Platform.Desktop.OpenFolder(AppPaths.ConfigDirectory);
    [RelayCommand] private void OpenLogFolder() => _host.Platform.Desktop.OpenFolder(AppPaths.LogDirectory);

    /// <summary>Pack the latest day's logs into Downloads and show the archive in Explorer.</summary>
    [RelayCommand(CanExecute = nameof(CanExportLogs))]
    private async Task ExportLogsAsync()
    {
        IsExportingLogs = true;
        LogExportFailed = false;
        LogExportStatus = T("Packing the latest day's logs…");
        try
        {
            var result = await Task.Run(() => LogExport.Export(AppPaths.LogDirectory, Version));
            LogExportStatus = T("Exported {0} ({1:F2} MB)", Path.GetFileName(result.ArchivePath), result.SizeBytes / (1024.0 * 1024.0));
            Log.Info($"Exported the logs to {result.ArchivePath}");
            _host.Platform.Desktop.RevealFile(result.ArchivePath);
        }
        catch (Exception error)
        {
            LogExportFailed = true;
            LogExportStatus = T("Could not export the logs: {0}", UserErrors.Explain(error.Message));
            Log.Error("Exporting the logs failed", error);
        }
        finally
        {
            IsExportingLogs = false;
        }
    }

    private bool CanExportLogs() => !IsExportingLogs;
    [RelayCommand] private void OpenPetsFolder() => _host.Platform.Desktop.OpenFolder(AppPaths.DownloadedPetsDirectory);

    [RelayCommand]
    private void ReloadPets()
    {
        var current = SelectedPet?.Pet.Directory;
        Pets.Clear();
        foreach (var pet in PetCatalog.Available()) Pets.Add(new PetChoice(pet));
        _loading = true;
        SelectedPet = Pets.FirstOrDefault(p => p.Pet.Directory == current) ?? Pets.FirstOrDefault();
        _loading = false;
    }

    [RelayCommand]
    private void TestVoice()
    {
        _applyTimer.Stop();
        _host.ApplySettings();
        if (!_host.UsesLocalVoice) { RefreshVoiceStatus(); return; }
        VoiceStatus = UseAudioCpp ? T("Loading the voice model… the first time can take a minute.") : "";
        _host.Voice.Reset();
        VoicePlayed = false;
        _testingVoice = true;
        const string sample = "Hello! This is how Skyreach will read replies to you.";
        var preview = UseWindowsVoice ? _host.WindowsVoice?.Language.Split('-')[0] switch
        {
            "en" => sample,
            "zh" => "你好！Skyreach 会用这个声音为你朗读回复。",
            _ => T(sample),
        } : UseSherpaVoice ? "你好！现在可以用中文和 English 朗读回复。" : T(sample);
        _host.Voice.Announce(preview);
    }

    private void OnVoiceCompleted(bool success, string message) => Dispatcher.UIThread.Post(() =>
    {
        if (!_testingVoice) return;
        _testingVoice = false;
        VoicePlayed = success;
        if (success) RefreshVoiceStatus();
        else VoiceStatus = UserErrors.Explain(message);
    });
}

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

/// <param name="Detail">A second line, for a list that shows one.</param>
public sealed record Choice(string Value, string Label, string Detail = "")
{
    public override string ToString() => Detail.Length > 0 ? $"{Label} · {Detail}" : Label;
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
            var source = Controls.PetSprite.FrameSource(pet, sheet, 0, 0);
            var target = new RenderTargetBitmap(new Avalonia.PixelSize(PetInfo.FrameWidth, PetInfo.FrameHeight));
            using (var context = target.CreateDrawingContext())
                context.DrawImage(sheet, source, new Avalonia.Rect(0, 0, PetInfo.FrameWidth, PetInfo.FrameHeight));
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
        _meter = new(host.Platform.Microphone);
        MicrophoneWatch = new(host);
        MicrophoneWatch.DeviceChanged += OnMicrophoneMoved;
        CodexVoices = new(new CodexAccountVoices().LoadAsync,
            host.PlayPreviewAsync);
        host.ChatChanged += OnChatChanged;
        host.Agents.AccountsChanged += OnAccountsChanged;
        Agents = ChatProviders.All.Select(p => new AgentCard(p,
            new(p.App, p.Name, host.Agents, () => p.SavedModel!(S) ?? new(), c => host.ChooseModel(p, c)),
            new(p.App, p.Name, host.Agents, () => S.SideChatChoice(p.App), c =>
            {
                Save(s => s.SideChatModels[p.App] = c);
                host.ApplySideModels();
            }, side: true))).ToList();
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
        _loading = true;
        LoadPhones();
        _loading = false;
    }

    private AppSettings S => _host.Settings;

    public void SetChatPageOpen(bool open)
    {
        foreach (var picker in Pickers) picker.SetActive(open);
    }
    public void SetTasksPageOpen(bool open)
    {
        if (open) ShowSchedules();
        _mergesShown = open;
        if (open) ShowMerges();
    }

    public IReadOnlyList<Choice> Languages { get; } =
        [new("", T("Follow Windows")), new("en", "English"), new("zh", "简体中文")];
    public IReadOnlyList<Choice> CloseActions { get; private set; } = CloseOptions();
    private static Choice[] CloseOptions() =>
        [new("ask", T("Ask every time")), new("hide", T("Hide to tray")), new("quit", T("Quit Skyreach"))];
    public IReadOnlyList<Choice> PetIdleModes { get; } =
        [new("always", T("Always animate")), new("timed", T("Animate for a while, then rest")), new("never", T("Stay still"))];
    [ObservableProperty] private bool _preferQuota;
    partial void OnPreferQuotaChanged(bool value)
    {
        if (_loading) return;
        Save(s => s.PreferQuota = value);
        _host.RefreshChatSettings();
    }

    [ObservableProperty] private bool _approveSafeCommands;
    partial void OnApproveSafeCommandsChanged(bool value)
    {
        if (_loading) return;
        Save(s => s.ApproveSafeCommands = value);
        _host.RefreshChatSettings();
    }

    [ObservableProperty] private IReadOnlyList<Choice> _taskConfirmations = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(TaskConfirmationHelp), nameof(HasTaskCountdown))] private Choice? _taskConfirmation;
    /// <summary>Only the smart choice sends anything after a countdown.</summary>
    public bool HasTaskCountdown => TaskConfirmation?.Value == Core.Chat.TaskConfirmation.Smart;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(TaskConfirmationHelp))] private int _taskCountdownSeconds = Core.Chat.TaskConfirmation.DefaultCountdown;
    public string TaskConfirmationHelp => (TaskConfirmation?.Value ?? S.TaskConfirmation) switch
    {
        Core.Chat.TaskConfirmation.Immediate => T("All tasks are dispatched right away without a confirmation card or countdown."),
        Core.Chat.TaskConfirmation.Always => T("Every project task pauses on a confirmation card until you click Send or confirm in chat."),
        _ => T("Risky, unclear or incomplete tasks wait for you. Tasks that more details would help wait {1} seconds, and clear, safe ones {0} seconds, whatever their size. Only a very clear task whose agent or chat you named starts at once.", TaskCountdownSeconds, Math.Max(TaskCountdownSeconds, Core.Chat.TaskConfirmation.ExtendedCountdown))
    };

    public ObservableCollection<PetChoice> Pets { get; } = [];
    public ObservableCollection<Choice> SpeechModelChoices { get; } = [];
    [ObservableProperty] private IReadOnlyList<Choice> _speechSources = [];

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
    [ObservableProperty] private Choice? _speechSource;
    [ObservableProperty] private bool _speechModelInstalled;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(DownloadSpeechModelCommand), nameof(DeleteSpeechModelCommand))]
    private bool _isDownloadingSpeech;
    [ObservableProperty] private double _speechDownloadPercent;
    [ObservableProperty] private string _speechModelStatus = "";
    [ObservableProperty] private bool _speechModelStatusError;

    public bool HasWindowsVoices => _host.Platform.SystemVoices.Count > 0;
    public bool UseCodexVoice { get => _host.SelectedReader == "codex"; set { if (value) SelectReader("codex"); } }
    public CodexVoicePicker CodexVoices { get; }
    private bool _readingPageOpen;
    public void SetReadingPageOpen(bool open) => CodexVoices.SetActive((_readingPageOpen = open) && UseCodexVoice);
    public bool ShowLocalVoiceOptions => !UseCodexVoice;
    public bool UseWindowsVoice { get => _host.SelectedReader == "windows"; set { if (value) SelectReader("windows"); } }
    public bool UseSherpaVoice { get => _host.SelectedReader == "sherpa"; set { if (value) SelectReader("sherpa"); } }
    public bool UseAudioCpp { get => _host.SelectedReader == "audiocpp"; set { if (value) SelectReader("audiocpp"); } }
    public bool NoAutomaticReading => !AutomaticReading;
    public bool AutomaticReading
    {
        get => S.AutomaticReading;
        set
        {
            if (_loading || value == S.AutomaticReading) return;
            if (!value) _host.Voice.Stop();
            Save(s => s.AutomaticReading = value);
            _host.ApplyVoiceSettings();
            ShowReader();
        }
    }
    public IReadOnlyList<Choice> WindowsVoices { get; }
    [ObservableProperty] private Choice? _windowsVoice;
    public string KokoroDescription => T("Chinese and English on CPU · {0} download", KokoroSpeech.Model.SizeLabel);
    [ObservableProperty] private IReadOnlyList<string> _kokoroSpeakers = [];
    [ObservableProperty] private int _kokoroSpeakerIndex;
    [ObservableProperty] private bool _kokoroInstalled;
    [ObservableProperty] private bool _isDownloadingKokoro;
    [ObservableProperty] private double _kokoroDownloadPercent;
    private CancellationTokenSource? _voiceTest;
    private bool _testingVoice => _voiceTest != null;
    /// <summary>The test of the voice in use was played to its end.</summary>
    [ObservableProperty] private bool _voicePlayed;
    /// <summary>End a test that is still playing.</summary>
    public void StopVoiceTest()
    {
        if (_voiceTest is not { } test) return;
        _voiceTest = null;
        test.Cancel();
        RefreshVoiceStatus();
    }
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
        AllowSideChats = S.AllowSideChats;
        CompactAt = S.CompactChatAt / 1000d;
        IsElevated = _host.Platform.Desktop.IsElevated;
        ShowChatAgent();
        LoadGuide();
        CaptureCursor = S.CaptureCursor;
        LoadSpeechModels();
        LoadSpeechSource();
        _host.SpeechDownload.Changed += OnSpeechDownloadChanged;
        WindowsVoice = WindowsVoices.FirstOrDefault(v => v.Value == _host.WindowsVoice?.Id);
        LoadKokoroSpeakers();
        _host.KokoroDownload.Changed += OnKokoroDownloadChanged;
        _host.AudioCppDownload.Changed += OnAudioCppDownloadChanged;
        _host.AudioCppVoiceDownload.Changed += OnAudioCppDownloadChanged;
        _host.AudioCppAlignerDownload.Changed += OnAudioCppDownloadChanged;
        _host.Guide.Changed += OnGuideChanged;
        Instance.LanguageChanged += RefreshProductLabels;
        _host.Agents.Schedules.Changed += OnSchedulesChanged;
        _host.Agents.Changed += OnMergesChanged;
        ShowSchedules();
        _host.ConnectionChanged += OnConnectionChanged;
        ShowAudioCpp();
        ShowGptSovits();
        ShowRemote();
        Pets.Clear();
        foreach (var pet in PetCatalog.Available()) Pets.Add(new PetChoice(pet));
        SelectedPet = Pets.FirstOrDefault(p => SameFolder(p.Pet.Directory, PetFolder)) ?? Pets.FirstOrDefault();
        PetIdleMode = PetIdleModes.FirstOrDefault(m => m.Value == S.PetIdleMode) ?? PetIdleModes[0];
        PetIdleSeconds = S.PetIdleSeconds;
        TaskCountdownSeconds = S.TaskCountdownSeconds;
        LoadUpdates();
        (_shownReader, _shownInput, _shownModels, _shownAudioCpp) = (_host.SelectedReader, S.SttBackend, SavedModels, SavedAudioCpp);
        _host.Store.Changed += OnStoreChanged;
        _loading = false;
        RefreshVoiceStatus();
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

    internal static string DownloadText(string model, SpeechDownloadProgress progress) =>
        T("Downloading {0} from {1}: {2:F0} of {3:F0} MiB", model, T(SpeechModelSource.LabelOf(progress.Source)), progress.Downloaded / 1048576d, progress.Total / 1048576d);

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
    private async Task DeleteSpeechModelAsync()
    {
        if (SpeechModel is not { } choice) return;
        await _host.SpeechModelFiles.DeleteAsync(SpeechModels.Get(choice.Value));
        if (!_detached) LoadSpeechModels();
    }

    /// <summary>Stop listening to the download when the window closes.</summary>
    public void Detach()
    {
        _detached = true;
        LeavePhones();
        _host.Store.Changed -= OnStoreChanged;
        Updates.Changed -= ShowUpdates;
        CodexVoices.SetActive(false);
        SetChatPageOpen(false);
        _host.ChatChanged -= OnChatChanged;
        _host.Agents.AccountsChanged -= OnAccountsChanged;
        SetRecordingPageOpen(false);
        _meter.Dispose();
        _host.SpeechDownload.Changed -= OnSpeechDownloadChanged;
        _host.KokoroDownload.Changed -= OnKokoroDownloadChanged;
        _host.AudioCppDownload.Changed -= OnAudioCppDownloadChanged;
        _host.AudioCppVoiceDownload.Changed -= OnAudioCppDownloadChanged;
        _host.AudioCppAlignerDownload.Changed -= OnAudioCppDownloadChanged;
        StopVoiceTest();
        _host.Guide.Changed -= OnGuideChanged;
        Instance.LanguageChanged -= RefreshProductLabels;
        _host.Agents.Schedules.Changed -= OnSchedulesChanged;
        _host.Agents.Changed -= OnMergesChanged;
        if (GuideEdited) _host.PreferenceDraft = Draft();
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
        if (UseRemoteVoice)
        {
            RefreshRemote();
            return;
        }
        if (UseGptSovits)
        {
            RefreshGptSovits();
            return;
        }
        RefreshAudioCpp();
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

    private void RefreshProductLabels()
    {
        var loading = _loading;
        _loading = true;
        try
        {
            CloseActions = CloseOptions();
            OnPropertyChanged(nameof(CloseActions));
            CloseAction = CloseActions.FirstOrDefault(c => c.Value == S.CloseAction) ?? CloseActions[0];
            OnPropertyChanged(nameof(ConnectionHelp));
            ShowSchedules();
            foreach (var item in Schedules) item.Editor?.RefreshKinds();
            ShowFolder();
            ShowPhones();
            ShowGuide();
            UpdateStatus = Retranslate(Updates.Status);
            DriverHint = Retranslate(DriverHint);
        }
        finally { _loading = loading; }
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
            if (_mergesShown) ShowMerges();
        }
        finally { _loading = loading; }
        foreach (var agent in Agents) agent.Translate();
        OnPropertyChanged(nameof(TaskConfirmationHelp));
        OnPropertyChanged(nameof(KokoroDescription));
        if (UseCodexVoice) _ = CodexVoices.RefreshAsync();
        OnPropertyChanged(nameof(ConnectionText));
        OnPropertyChanged(nameof(ConnectionHelp));
        ChatAgentStatus = Retranslate(ChatAgentStatus);
        LoadGuide();
        ShowGptSovits();
        ShowAudioCpp();
    }
    [ObservableProperty] private bool _pcControl;
    partial void OnPcControlChanged(bool value)
    {
        if (_loading) return;
        Save(s => s.PcControl = value);
        _host.RefreshChatSettings();
    }

    /// <summary>Work in other chats is there without a switch. Someone who had turned it off, or asks for that in the chat, can turn it on again here.</summary>
    [ObservableProperty] private bool _agentTasks;
    [RelayCommand]
    private void TurnOnAgentTasks()
    {
        AgentTasks = true;
        Save(s => s.AgentTasks = true);
        _host.RefreshChatSettings();
        ShowSchedules();
    }

    private void LoadTaskConfirmations()
    {
        PreferQuota = S.PreferQuota;
        ApproveSafeCommands = S.ApproveSafeCommands;
        TaskConfirmations =
        [
            new(Core.Chat.TaskConfirmation.Smart, T("Smart · Decide by risk and clarity (default)")),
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

    partial void OnTaskCountdownSecondsChanged(int value)
    {
        if (_loading) return;
        Save(s => s.TaskCountdownSeconds = value);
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
            var error = T("{0} is already used for “{1}”. One key cannot do both, so the shortcut was not changed.", HotkeyLabel.Of(value), T(otherName));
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

    private readonly DispatcherTimer _levelTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    /// <summary>How loud the microphone is now, on the scale of <see cref="FreeMicMinLevel"/>.</summary>
    [ObservableProperty] private double _micLevel = LevelGate.Off;
    [ObservableProperty] private bool _micLevelPasses;
    /// <summary>Why the microphone cannot be measured, or "".</summary>
    [ObservableProperty] private string _micError = "";
    /// <summary>Free mic has the microphone, but does not listen now.</summary>
    [ObservableProperty] private bool _micLevelWaits;
    private DateTime _lastLevel;
    // Only shows the level. It works without free mic, and what it hears is dropped at once.
    private readonly MicrophoneMeter _meter;
    private bool _measuring;
    private string? _measuredDevice;
    private DateTime _nextTry;
    public MicrophoneWatcher MicrophoneWatch { get; }

    /// <summary>The microphone is measured only while the user can see its level.</summary>
    public void SetRecordingPageOpen(bool open)
    {
        if (_levelTimer.IsEnabled == open) return;
        _levelTimer.IsEnabled = open;
        MicrophoneWatch.SetActive(open);
        if (open && HasVirtualMic) MicPanel.CheckCableCommand.Execute(null);
        _lastLevel = DateTime.UtcNow;
        if (!open)
        {
            StopMeasuring();
            MicError = "";
        }
        ShowMicLevel();
    }

    private void Measure()
    {
        // Free mic and a recording tell the level themselves.
        if (!_host.PcAudio || !_levelTimer.IsEnabled || _host.FreeMic.IsRunning || _host.Dictation.IsRecording) { StopMeasuring(); return; }
        if (MicPanel.Waiting) { StopMeasuring(); return; }
        if (_measuring && _measuredDevice != _host.RecordingInput) StopMeasuring();
        if (_measuring) return;
        _measuring = true;
        _nextTry = DateTime.UtcNow.AddSeconds(3);
        _measuredDevice = _host.RecordingInput;
        _meter.Start(_measuredDevice);
    }

    private void StopMeasuring()
    {
        if (!_measuring) return;
        _measuring = false;
        _meter.Stop();
    }

    public VirtualMicPanel MicPanel => _host.MicPanel;
    public bool HasVirtualMic => _host.VirtualMic != null;
    [ObservableProperty] private string _virtualMicStatus = "";
    [ObservableProperty] private bool _canToggleVirtualMic;
    [ObservableProperty] private bool _canCompareVirtualMic;

    [RelayCommand]
    private void CompareVirtualMic()
    {
        _host.VirtualMic?.Measure();
        ShowVirtualMic();
    }

    private void ShowVirtualMic()
    {
        if (_host.VirtualMic is not { } mic) return;
        CanToggleVirtualMic = MicPanel.Idle && !MicPanel.Installing;
        CanCompareVirtualMic = mic.Ready && !mic.Measuring;
        VirtualMicStatus = MicPanel.Source + " · " + (mic.Measuring ? T("Measuring locally… No audio is saved.")
            : mic.Ready && mic.Result is { } levels ? T("Input {0:F1} · Speaker mix {1:F1} · CABLE Output {2:F1} dBFS", levels.InputDb, levels.SpeakerDb, levels.CableDb)
            : MicPanel.Status);
    }

    private void ShowMicLevel()
    {
        ShowVirtualMic();
        Measure();
        var level = _host.Dictation.IsRecording ? _host.Dictation.Level : _measuring ? _meter.Level : _host.FreeMic.Level;
        var known = !double.IsNaN(level);
        MicLevel = known ? Math.Clamp(level, LevelGate.Off, LevelGate.Highest) : LevelGate.Off;
        MicLevelPasses = known && level >= FreeMicMinLevel;
        if (known) _lastLevel = DateTime.UtcNow;
        // Opening the microphone takes a moment too.
        MicLevelWaits = !known && _host.FreeMic.IsRunning && DateTime.UtcNow - _lastLevel > TimeSpan.FromSeconds(1.5);
        if (known || !_measuring) { MicError = ""; return; }
        if (_meter.Error is not { Length: > 0 } error) return;
        MicError = UserErrors.Explain(error);
        // It may be plugged in or allowed meanwhile.
        if (DateTime.UtcNow < _nextTry) return;
        StopMeasuring();
        Measure();
    }

    private void OnMicrophoneMoved()
    {
        StopMeasuring();
        ShowMicLevel();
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
        if (_loading || backend == S.ReadingMethod) return;
        StopVoiceTest();
        VoicePlayed = false;
        Save(s => s.ReadingMethod = backend);
        _host.ApplyVoiceSettings();
        ShowReader();
    }

    private void ShowReader()
    {
        _shownReader = _host.SelectedReader;
        OnPropertyChanged(nameof(UseCodexVoice));
        OnPropertyChanged(nameof(ShowLocalVoiceOptions));
        OnPropertyChanged(nameof(UseWindowsVoice));
        OnPropertyChanged(nameof(UseSherpaVoice));
        OnPropertyChanged(nameof(UseAudioCpp));
        OnPropertyChanged(nameof(UseGptSovits));
        OnPropertyChanged(nameof(UseRemoteVoice));
        OnPropertyChanged(nameof(NoAutomaticReading));
        OnPropertyChanged(nameof(AutomaticReading));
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

    [RelayCommand] private void Reconnect() { _host.ApplySettings(); _ = _host.RefreshAccountsAsync(); _host.Chat.RequestReconnect(); }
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
            var result = await Task.Run(() => LogExport.Export(AppPaths.LogDirectory, Version, _host.Platform.Desktop.DownloadsFolder));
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

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task TestVoice()
    {
        StopVoiceTest();
        VoicePlayed = false;
        var phone = _host.PhoneAudio;
        var problem = phone != null ? phone.PreviewProblem
            : _host.Voice.IsPlaying ? "Wait for playback to finish before testing the voice."
            : _host.Dictation.IsRecording || _host.Platform.Audio.Paused ? "Wait for recording to finish before testing the voice."
            : null;
        if (problem != null) { VoiceStatus = T(problem); return; }

        if (UseAudioCpp) ChooseShownVoice();
        _applyTimer.Stop();
        _host.ApplySettings();
        if (!_host.HasLocalReader) { RefreshVoiceStatus(); return; }
        const string sample = "Hello! This is how Skyreach will read replies to you.";
        var preview = UseWindowsVoice ? _host.WindowsVoice?.Language.Split('-')[0] switch
        {
            "en" => Core.Localization.ProductName.Label(sample),
            "zh" => Core.Localization.ProductName.Label("你好！Skyreach 会用这个声音为你朗读回复。"),
            _ => T(sample),
        } : UseSherpaVoice ? "你好！现在可以用中文和 English 朗读回复。" : T(sample);
        // Allow audio.cpp's ten-minute cold start, but also bound a stalled output or server.
        using var test = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        _voiceTest = test;
        VoiceStatus = UseAudioCpp || UseGptSovits ? T("Loading the voice model… the first time can take a minute.") : "";
        var (success, message) = await (phone != null ? phone.PreviewAsync(preview, test.Token)
            : _host.Voice.PreviewAsync(preview, test.Token));
        if (_voiceTest != test) return;
        _voiceTest = null;
        if (test.IsCancellationRequested) { VoiceStatus = T("The voice test timed out. Try again."); return; }
        VoicePlayed = success;
        if (success) RefreshVoiceStatus();
        else VoiceStatus = UserErrors.Explain(message);
    }
}

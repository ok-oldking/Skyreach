using LiveAI.Core;
using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Localization;
using LiveAI.Core.Platform;
using LiveAI.Core.Voice;

namespace LiveAI.App.Services;

/// <summary>
/// The app's long-lived services. Everything platform-specific comes in through
/// <see cref="PlatformServices"/>, so a macOS or Linux head only needs its own implementation.
/// </summary>
public sealed class AppHost : IAsyncDisposable
{
    public AppHost(PlatformServices platform, SettingsStore store)
        : this(platform, store, ChatProviders.Find(store.Settings.DefaultProvider) ?? ChatProviders.Default) { }

    internal AppHost(PlatformServices platform, SettingsStore store, ChatProvider provider)
    {
        Platform = platform;
        Store = store;
        _provider = provider;
        Workspace = provider.CreateWorkspace(store, platform.Desktop);
        Preferences = new PreferenceLearner(store);
        Preferences.Changed += () => RefreshChatSettings();
        Localizer.Instance.SetLanguage(Settings.Language);
        Agents = new AgentTasks(platform.Desktop);
        Chat = CreateChat();
        RefreshChatSettings();
        Voice = new LocalVoice(null, platform.Audio);
        if (platform.CodexReader is { } desktop)
            _codexReader = new CodexReadAloud(platform.Desktop.FindBundledCodex, platform.Audio, desktop);
        ApplyVoiceSettings();
        Dictation = new LocalDictation(platform.Microphone, _speechRecognizer);
        FreeMic = new FreeMic(platform.Microphone, platform.Audio, _speechRecognizer.Transcribe, platform.SpeechDetector) { MinLevel = () => Settings.FreeMicMinLevel };
    }

    private readonly ChatProvider _provider;
    private readonly LocalSpeechRecognizer _speechRecognizer = new();

    /// <summary>Recordings go to the agent as they are. Otherwise LiveAI transcribes them and sends text.</summary>
    public bool UsesDirectAudio => Settings.SttBackend == "codex" && Chat is IAudioChat;

    /// <summary>Hold-to-talk microphone capture.</summary>
    public LocalDictation Dictation { get; }

    public FreeMic FreeMic { get; }
    public SpeechModelDownload DetectorDownload { get; } = new();
    public bool HasSpeechDetector => Platform.SpeechDetector != null || SpeechModels.IsInstalled(SpeechModels.Silero);
    public void DownloadSpeechDetector() => DetectorDownload.Start(SpeechModels.Silero, SpeechModelSource.GitHub);

    public FreeMicOptions FreeMicOptions()
    {
        var local = !UsesDirectAudio;
        var check = !local && SpeechModels.IsInstalled(SpeechModels.Get(Settings.SttModel));
        return new(Settings.SttInputDevice, local ? Settings.SttModel : null, check ? Settings.SttModel : null, Settings.FreeMicHeadphones);
    }

    internal Task<string?> CaptionAsync(VoiceCaption caption, CancellationToken cancel)
    {
        var model = Settings.SttModel;
        return Task.Run(() => caption.Transcribe(_speechRecognizer, model, cancel));
    }

    /// <summary>The download source: the chosen one, or ModelScope for Chinese and Hugging Face otherwise.</summary>
    public string SpeechDownloadSource => Settings.SttDownloadSource.Length > 0
        ? Settings.SttDownloadSource
        : SpeechModelSource.Default(Localizer.Instance.Language);

    /// <summary>The model download in progress, kept here so it continues when Settings closes.</summary>
    public SpeechModelDownload SpeechDownload { get; } = new();
    public SpeechModelDownload KokoroDownload { get; } = new();

    /// <summary>Load the speech model in the background so the first dictation is quick.</summary>
    public void PreloadSpeech()
    {
        if (!UsesDirectAudio) Dictation.Preload(Settings.SttModel);
    }

    public PlatformServices Platform { get; }
    public SettingsStore Store { get; }
    public IChatWorkspace Workspace { get; }
    public PreferenceLearner Preferences { get; }
    public bool PromptSyncFailed { get; private set; }
    public AppSettings Settings => Store.Settings;
    /// <summary>LiveAI's main chat. What it can do beyond that is told by the interfaces in ChatFeatures.cs.</summary>
    public ILocalChatBackend Chat { get; }
    public string ChatName => Chat.DisplayName(Chat.ProviderId);
    /// <summary>The main chat that is open now, or was last.</summary>
    public string SavedChat => _provider.SavedChat(Settings);
    /// <summary>Tasks that LiveAI's chat gave to other chats. They go on when the setting is turned off.</summary>
    public AgentTasks Agents { get; internal set; }
    /// <summary>The main chat reached its provider. Settings show it as well.</summary>
    public bool IsConnected { get; private set; }
    /// <summary>Comes from any thread.</summary>
    public event Action? ConnectionChanged;
    /// <summary>Closing LiveAI now would cut off work that an agent does in a process of LiveAI.</summary>
    public bool OwnsRunningTask => Agents.OwnsRunningTask || Chat.OwnsRunningTask;
    /// <summary>Started with --dev, or turned on in Settings.</summary>
    public bool DeveloperMode => Settings.DeveloperMode || Environment.GetCommandLineArgs().Contains("--dev");
    private bool _closing;

    /// <summary>The next start reopens the chat that is open when LiveAI closes.</summary>
    private ILocalChatBackend CreateChat()
    {
        var chat = _provider.CreateChat(Store, Platform.Desktop);
        chat.ConnectionChanged += connected =>
        {
            IsConnected = connected;
            ConnectionChanged?.Invoke();
        };
        chat.ChatOpened += id => { if (SavedChat != id) Store.Update(s => _provider.SaveChat(s, id)); };
        return chat;
    }

    /// <summary>The model for the main chat was changed, in the overlay or in the settings.</summary>
    public event Action? ChatModelChanged;
    /// <summary>What the user chose for the main chat. Tasks in other chats have their own choice.</summary>
    public ModelChoice ChatModel => _provider.SavedModel?.Invoke(Settings) ?? new();
    public void ChooseChatModel(ModelChoice choice)
    {
        if (_provider.SaveModel is not { } save || Chat is not IModelChoiceChat chat) return;
        Store.Update(s => save(s, choice));
        chat.Choose(ChatModel);
        ChatModelChanged?.Invoke();
    }

    public void RefreshChatSettings()
    {
        if (Chat is IModelChoiceChat models) models.Choose(_provider.SavedModel?.Invoke(Settings));
        Chat.OpeningPrompt = Settings.Instructions;
        if (Chat is IApprovalChat approvals) approvals.Approvals = Settings.Approvals;
        if (Chat is IToolChat tools)
        {
            tools.Desktop = Settings.PcControl ? Platform.Control : null;
            tools.Agents = Settings.AgentTasks ? Agents : null;
            Agents.Allow(Settings.AgentTasks);
            Agents.AllowAllInClaude(Settings.ClaudeApprovals == "all");
            Agents.Choose("codex", new(Settings.CodexTaskModel, Settings.CodexTaskEffort));
            Agents.Choose("claude", new(Settings.ClaudeTaskModel, Settings.ClaudeTaskEffort));
            Agents.Choose("antigravity", new(Settings.AntigravityTaskModel, Settings.AntigravityTaskEffort));
        }
        try
        {
            Workspace.SyncPrompt();
            PromptSyncFailed = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            PromptSyncFailed = true;
            Log.Warning($"Could not sync the {ChatName} project prompt ({error.Message}).");
        }
    }

    public CodexMcpHost? Tools { get; private set; }
    public event Action? Closing;

    public CodexMcpHost CreateTools(Func<string, System.Text.Json.JsonElement, CancellationToken, Task<ToolResult>> callback)
    {
        if (_closing || Tools != null) throw new InvalidOperationException();
        return Tools = new CodexMcpHost(callback, presentation: true);
    }

    public async Task ReleaseToolsAsync()
    {
        var tools = Tools;
        Tools = null;
        if (tools != null) await tools.DisposeAsync();
    }

    public LocalVoice Voice { get; }

    private ISpeechSynthesizer? _reader;
    private readonly CodexReadAloud? _codexReader;
    // Looking up installed packages is slow, and only the default needs it.
    private bool? _hasCodexDesktop;
    public string PlayingBackend => Settings.EffectivePlayingBackend(Platform.SystemVoices.Count > 0,
        Settings.PlayingBackend.Length == 0 && (_hasCodexDesktop ??= Platform.Desktop.HasCodexDesktop));
    public ISystemVoice? WindowsVoice => Platform.SystemVoices.FirstOrDefault(v => v.Id == Settings.WindowsVoiceId)
        ?? Platform.SystemVoices.FirstOrDefault();

    public bool UsesLocalVoice => PlayingBackend switch
    {
        "windows" => WindowsVoice != null,
        "sherpa" => SpeechModels.IsInstalled(KokoroSpeech.Model),
        "audiocpp" => AudioCppInstallation.FindServer(Settings.AudiocppInstallation) is not null && File.Exists(Settings.AudiocppModelPath),
        _ => false,
    };

    public void ApplyVoiceSettings()
    {
        var previous = _reader;
        _reader = PlayingBackend switch
        {
            "windows" => WindowsVoice,
            "sherpa" => previous as KokoroSpeech ?? new KokoroSpeech(),
            "audiocpp" => previous as AudioCppSpeechServer ?? new AudioCppSpeechServer { ServerStarted = Platform.Desktop.EndWithApp },
            _ => null,
        };
        if (_reader is KokoroSpeech kokoro) kokoro.Speaker = Settings.KokoroSpeaker;
        if (_reader is AudioCppSpeechServer server) server.Configure(CreateAudioSettings());
        Voice.SetSynthesizer(_reader, PlayingBackend == "codex" ? _codexReader : null);
        // Releasing a GPU server or an in-flight native model can take a few seconds.
        if (previous != _reader && previous is IDisposable retired) _ = Task.Run(retired.Dispose);
    }

    public AudioCppSettings CreateAudioSettings() => new(Settings.AudiocppInstallation, Settings.AudiocppModelPath,
        Settings.AudiocppGpuIndex, Settings.AudiocppRefAudioPath, Settings.AudiocppPromptText, Settings.AudiocppSeed);

    /// <summary>Apply settings that services read once: agent, voice and shortcuts.</summary>
    public void ApplySettings()
    {
        Localizer.Instance.SetLanguage(Settings.Language);
        RefreshChatSettings();
        ApplyVoiceSettings();
        Platform.Hotkeys.SetBindings(HotkeyBindings());
        if (UsesLocalVoice) Voice.Preload();
        PreloadSpeech();
    }

    public IReadOnlyDictionary<HotkeyAction, string> HotkeyBindings() => new Dictionary<HotkeyAction, string>
    {
        [HotkeyAction.HoldToTalk] = Settings.HotkeyTalk,
        [HotkeyAction.ToggleFreeMic] = Settings.HotkeyFreeMic,
    };

    public async ValueTask DisposeAsync()
    {
        _closing = true;
        Closing?.Invoke();
        await ReleaseToolsAsync();
        Platform.Hotkeys.Stop();
        Voice.Dispose();
        _codexReader?.Dispose();
        KokoroDownload.Cancel();
        (_reader as IDisposable)?.Dispose();
        DetectorDownload.Cancel();
        FreeMic.Dispose();
        Dictation.Stop(cancel: true);
        _speechRecognizer.Dispose();
        Store.SaveNow();
        await Agents.DisposeAsync();
        await Chat.DisposeAsync();
    }
}

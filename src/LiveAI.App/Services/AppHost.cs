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
    {
        Platform = platform;
        Store = store;
        Workspace = new CodexWorkspace(store, platform.Desktop.OpenUrl);
        Preferences = new PreferenceLearner(store);
        Preferences.Changed += () => RefreshChatSettings();
        Localizer.Instance.SetLanguage(Settings.Language);
        Chat = CreateBackend(Settings.DefaultProvider);
        RefreshChatSettings();
        Voice = new LocalVoice(null, platform.Audio);
        ApplyVoiceSettings();
        Dictation = new LocalDictation(platform.Microphone, _speechRecognizer);
    }

    private readonly LocalSpeechRecognizer _speechRecognizer = new();

    /// <summary>Hold-to-talk recognized on this PC.</summary>
    public LocalDictation Dictation { get; }

    /// <summary>Whether speech is recognized on this PC rather than by the chat site.</summary>
    public bool UsesLocalRecording => Chat is ILocalChatBackend || Settings.RecordingBackend == "sherpa";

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
        if (UsesLocalRecording) Dictation.Preload(Settings.SttModel);
    }

    public PlatformServices Platform { get; }
    public SettingsStore Store { get; }
    public CodexWorkspace Workspace { get; }
    public PreferenceLearner Preferences { get; }
    public bool PromptSyncFailed { get; private set; }
    public AppSettings Settings => Store.Settings;
    public IChatBackend Chat { get; private set; }
    public event Action<IChatBackend>? ChatChanged;
    private readonly SemaphoreSlim _switch = new(1);
    private bool _closing;

    private IChatBackend CreateBackend(string providerId) => providerId switch
    {
        CodexAppServerBackend.Id => CreateCodex(),
        ChatProviders.DefaultId => CreateBrowser(),
        _ => throw new ArgumentOutOfRangeException(nameof(providerId))
    };

    /// <summary>Codex reopens the chat that was open when LiveAI last closed.</summary>
    private CodexAppServerBackend CreateCodex()
    {
        var codex = new CodexAppServerBackend(Platform.Desktop.FindBundledCodex) { RestoreChat = Settings.CodexChat };
        codex.ChatOpened += threadId => { if (Settings.CodexChat != threadId) Store.Update(s => s.CodexChat = threadId); };
        return codex;
    }

    private ChatBrowser CreateBrowser()
    {
        var browser = new ChatBrowser(CreateBrowserOptions()) { UsesLocalVoice = _ => UsesLocalVoice };
        browser.ProjectSyncChanged += () => WebPromptStatusChanged?.Invoke();
        return browser;
    }

    public event Action? WebPromptStatusChanged;

    public void RefreshChatSettings(bool syncNow = false)
    {
        if (Chat is ChatBrowser browser) browser.Reconfigure(CreateBrowserOptions(), syncNow);
        if (Chat is CodexAppServerBackend codex) codex.OpeningPrompt = Settings.Instructions;
        if (Chat is CodexAppServerBackend || Directory.Exists(Workspace.Folder))
        {
            try
            {
                Workspace.SyncPrompt();
                PromptSyncFailed = false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                PromptSyncFailed = true;
                Log.Warning($"Could not sync the Codex project prompt ({error.Message}).");
            }
        }
    }

    public CodexMcpHost? Tools { get; private set; }
    public event Action? Closing;

    public CodexMcpHost CreateTools(Func<string, System.Text.Json.JsonElement, CancellationToken, Task<ToolResult>> callback)
    {
        if (_closing || Tools != null) throw new InvalidOperationException();
        return Tools = new CodexMcpHost(callback);
    }

    public async Task ReleaseToolsAsync()
    {
        var tools = Tools;
        Tools = null;
        if (tools != null) await tools.DisposeAsync();
    }

    public LocalVoice Voice { get; }

    private ISpeechSynthesizer? _reader;
    public string PlayingBackend => Settings.EffectivePlayingBackend(Platform.SystemVoices.Count > 0);
    public ISystemVoice? WindowsVoice => Platform.SystemVoices.FirstOrDefault(v => v.Id == Settings.WindowsVoiceId)
        ?? Platform.SystemVoices.FirstOrDefault();

    public bool UsesLocalVoice => PlayingBackend switch
    {
        "windows" => true,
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
        Voice.SetSynthesizer(_reader);
        // Releasing a GPU server or an in-flight native model can take a few seconds.
        if (previous != _reader && previous is IDisposable retired) _ = Task.Run(retired.Dispose);
    }

    private BrowserOptions CreateBrowserOptions()
    {
        var browsers = Platform.Desktop.FindBrowsers();
        var channels = browsers.Count > 0 ? browsers.Select(b => b.Channel).ToList() : ["chrome", "msedge"];
        return new BrowserOptions(Settings.BrowserHeadless, ChatProviders.DefaultId, channels,
            Settings.Instructions, new Dictionary<string, ModelChoice>(Settings.ChatModels),
            // Only the real settings folder inherits Live GPT's sign-ins, not a --config-dir test folder.
            ImportLegacyProfile: AppPaths.ConfigDirectory == AppPaths.DefaultConfigDirectory(AppPaths.AppFolderName));
    }

    public async Task OpenChatAsync(string providerId, bool switchOnly = false)
    {
        await _switch.WaitAsync();
        try
        {
            if (_closing) return;
            if (providerId != (Chat is ILocalChatBackend local ? local.ProviderId : ChatProviders.DefaultId))
            {
                var previous = Chat;
                Chat = CreateBackend(providerId);
                RefreshChatSettings();
                ChatChanged?.Invoke(Chat);
                await previous.DisposeAsync();
                if (_closing) return;
                Chat.Start();
                PreloadSpeech();
                return;
            }
            RefreshChatSettings();
            if (!switchOnly) Chat.OpenChat(providerId);
        }
        finally { _switch.Release(); }
    }

    public AudioCppSettings CreateAudioSettings() => new(Settings.AudiocppInstallation, Settings.AudiocppModelPath,
        Settings.AudiocppGpuIndex, Settings.AudiocppRefAudioPath, Settings.AudiocppPromptText, Settings.AudiocppSeed);

    /// <summary>Apply settings that services read once: browser, voice and shortcuts.</summary>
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
        [HotkeyAction.HoldWithScreenshot] = Settings.HotkeyHold,
        [HotkeyAction.HoldWithoutScreenshot] = Settings.HotkeyHoldWithoutScreenshot,
        [HotkeyAction.AddScreenshot] = Settings.HotkeyAddScreenshot,
    };

    public async ValueTask DisposeAsync()
    {
        _closing = true;
        Closing?.Invoke();
        await ReleaseToolsAsync();
        await _switch.WaitAsync();
        Platform.Hotkeys.Stop();
        Voice.Dispose();
        KokoroDownload.Cancel();
        (_reader as IDisposable)?.Dispose();
        _speechRecognizer.Dispose();
        Store.SaveNow();
        try { await Chat.DisposeAsync(); }
        finally { _switch.Release(); }
    }
}

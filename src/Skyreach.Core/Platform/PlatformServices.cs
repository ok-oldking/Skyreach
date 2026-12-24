namespace Skyreach.Core.Platform;

/// <summary>
/// The OS-specific services an app head supplies. The Windows head builds this from
/// Skyreach.Platform.Windows; a future macOS or Linux head supplies its own.
/// </summary>
public sealed record PlatformServices(
    IHotkeyService Hotkeys,
    IScreenCapture Capture,
    IAudioOutput Audio,
    IDesktopIntegration Desktop,
    IMicrophone Microphone,
    IReadOnlyList<Voice.ISystemVoice> SystemVoices,
    Voice.ICodexReadAloud? CodexReader = null,
    Func<Voice.ISpeechDetector>? SpeechDetector = null,
    IDesktopControl? Control = null);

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
    IDesktopControl? Control = null)
{
    /// <summary>Lets phones nearby exchange the handshake over Bluetooth. Null when the system has no way for it.</summary>
    internal Func<Phone.IPhoneEntrance>? PhoneRadio { get; init; }
    /// <summary>Shows this PC to phones in the same network.</summary>
    internal Func<Phone.IPhoneBeacon>? PhoneBeacon { get; init; }
    internal Func<Phone.PhoneAudioOutput, Action<float[]>, Phone.IPhoneVoice>? PhoneVoice { get; init; }
    internal Chat.BuildOutputCleanup? CleanBuildOutputs { get; init; }
    internal Func<string, bool, string>? InspectBuild { get; init; }
    internal Func<Chat.ILandingFiles>? LandingFiles { get; init; }
    /// <summary>Verify the PID, start time and loopback port before using a project's MCP bearer.</summary>
    internal Func<int, double, int, bool> OwnsMcpListener { get; init; } = (_, _, _) => false;
}

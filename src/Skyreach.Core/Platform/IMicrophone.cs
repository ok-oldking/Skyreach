namespace Skyreach.Core.Platform;

/// <summary>Records from a microphone for voice messages or local recognition.</summary>
public interface IMicrophone
{
    /// <summary>Names of the active input devices. Names, not indexes: indexes change when devices come and go.</summary>
    IReadOnlyList<string> InputDevices();

    /// <summary>Null when the system has no way for it.</summary>
    IVirtualMicrophone? VirtualMic => null;

    /// <summary>The current default input, if the platform reports changes to it.</summary>
    MicrophoneDevice? DefaultInput => null;

    /// <summary>Record from the named device. Only an empty name selects the default.</summary>
    IMicrophoneRecording Start(string deviceName);

    /// <summary>
    /// Listen until disposed. <paramref name="samples"/> gets 16 kHz mono audio as it arrives, on the capture
    /// thread. <paramref name="lost"/> reports that the device stopped by itself: true when it was disconnected, false for another reason.
    /// </summary>
    IMicrophoneStream Listen(string deviceName, Action<float[]> samples, Action<bool> lost) => throw new NotSupportedException();

    /// <summary>Listen to exactly this device. Fails when it is not there, and never takes another one.</summary>
    IMicrophoneStream Listen(MicrophoneDevice device, Action<float[]> samples, Action<bool> lost) => throw new NotSupportedException();

    /// <summary>Whether this device can be used now.</summary>
    bool IsConnected(MicrophoneDevice device) => InputDevices().Contains(device.Name);

    /// <summary>
    /// Whether the system's Voice Clarity effect is chosen for the named device, or for the default one when the name is empty.
    /// Never throws, and never answers for another device. It opens no microphone, but takes a moment.
    /// </summary>
    VoiceClarityInfo VoiceClarity(string deviceName) => VoiceClarityInfo.Unknown;
}

/// <summary>
/// What the user chose in Windows for a microphone. This is not the echo removal that a program requests for its own stream,
/// and not the Voice Focus effect of some PCs. <see cref="On"/> does not prove that echo is gone.
/// </summary>
public enum VoiceClarityStatus
{
    /// <summary>Not known: an older Windows, no such microphone, or an error. It says nothing about the choice of the user.</summary>
    Unknown,
    /// <summary>This microphone cannot use it.</summary>
    NotSupported,
    /// <summary>It is available for this microphone, but not chosen.</summary>
    Off,
    On
}

/// <param name="Device">The microphone this is about, or null when it is not there.</param>
public sealed record VoiceClarityInfo(VoiceClarityStatus Status, MicrophoneDevice? Device = null)
{
    public static readonly VoiceClarityInfo Unknown = new(VoiceClarityStatus.Unknown);
}

/// <param name="Id">The system's ID of the device. It can change when a device is plugged in elsewhere; the name then finds it.</param>
public sealed record MicrophoneDevice(string Id, string Name);

/// <summary>The same seconds, both as 16 kHz mono.</summary>
/// <param name="Voice">The microphone without the sound of the speakers.</param>
/// <param name="Played">What the speakers played.</param>
public sealed record SpeakerCheck(float[] Voice, float[] Played);

public interface IMicrophoneStream : IDisposable
{
    /// <summary>The device actually listening.</summary>
    MicrophoneDevice Device { get; }

    /// <summary>The system says that it removes the sound of the speakers from this stream. Some devices report this and remove nothing.</summary>
    bool CancelsEcho { get; }

    /// <summary>For the log, which way the sound takes: "pc", "virtual", "phone-pc" (phone microphone, PC speakers) or "phone-phone". Null when not known.</summary>
    string? Route => null;

    /// <summary>Recent capture processing statistics only, without speech or samples.</summary>
    string? EchoDiagnostics => null;

    /// <summary>
    /// The last moments were no louder than the speakers alone usually are in this microphone. False when somebody talks and
    /// when it is not known, such as while nothing plays or without the sound of the speakers to compare. Costs nothing.
    /// </summary>
    bool SpeakersOnly => false;

    /// <summary>
    /// For the log, how long so far the microphone had nothing of the speakers to compare with, in ms. That is also the case
    /// while they are silent. Null when this is not measured, and it can start again at zero.
    /// </summary>
    long? ReferenceGapMs => null;

    /// <summary>
    /// The last seconds once more, with the sound of the speakers removed by a filter that has heard all of them before. It
    /// takes a moment, so it runs later. Null when the speakers were silent, or it is too long ago.
    /// </summary>
    Func<SpeakerCheck>? Recheck(double seconds) => null;
}

public interface IMicrophoneRecording : IDisposable
{
    /// <summary>The device actually recording.</summary>
    string DeviceName { get; }

    /// <summary>The loudest sample so far, 0 to 1; near 0 means silence.</summary>
    float Peak { get; }

    /// <summary>How loud it is right now, in dB below the loudest possible sound, or NaN when that is not known.</summary>
    double Level => double.NaN;

    /// <summary>Stop and return everything recorded, as 16 kHz mono samples.</summary>
    float[] Stop();
}

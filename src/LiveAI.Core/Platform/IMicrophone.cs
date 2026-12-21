namespace LiveAI.Core.Platform;

/// <summary>Records from a microphone for voice messages or local recognition.</summary>
public interface IMicrophone
{
    /// <summary>Names of the active input devices. Names, not indexes: indexes change when devices come and go.</summary>
    IReadOnlyList<string> InputDevices();

    /// <summary>Start recording from the named device, or the default one when the name is empty or not found.</summary>
    IMicrophoneRecording Start(string deviceName);

    /// <summary>
    /// Listen until disposed. <paramref name="samples"/> gets 16 kHz mono audio as it arrives, on the capture
    /// thread. <paramref name="lost"/> reports that the device stopped by itself.
    /// </summary>
    IMicrophoneStream Listen(string deviceName, Action<float[]> samples, Action lost) => throw new NotSupportedException();
}

public interface IMicrophoneStream : IDisposable
{
    /// <summary>The device actually listening.</summary>
    string DeviceName { get; }

    /// <summary>The system removes the sound of the speakers from this stream.</summary>
    bool CancelsEcho { get; }
}

public interface IMicrophoneRecording : IDisposable
{
    /// <summary>The device actually recording.</summary>
    string DeviceName { get; }

    /// <summary>The loudest sample so far, 0 to 1; near 0 means silence.</summary>
    float Peak { get; }

    /// <summary>Stop and return everything recorded, as 16 kHz mono samples.</summary>
    float[] Stop();
}

namespace Skyreach.Core.Platform;

/// <summary>What is known of the virtual audio cable that other programs record from.</summary>
public enum CableState { Missing, Ready, Unavailable, Cancelled, Restart, Incomplete }

/// <summary>The levels of one comparison in dBFS, and how many frames it is based on.</summary>
public sealed record CableLevels(double InputDb, double SpeakerDb, double CableDb, long MicFrames, long CableFrames);

/// <summary>Sends a processed microphone to a virtual cable, so that other programs can record it. All calls belong to the UI thread.</summary>
public interface IVirtualMicrophone
{
    bool Active { get; }
    /// <summary>The cable gets sound.</summary>
    bool Ready { get; }
    /// <summary>Why it ended by itself, or null.</summary>
    string? Error { get; }
    bool Measuring { get; }
    CableLevels? Result { get; }

    /// <summary>Uses the microphone of this PC.</summary>
    void Start();
    /// <summary>Uses a phone instead. The result takes each of its packets: the source, the timestamp and the Opus data.</summary>
    Action<uint, uint, byte[]> StartPhone();
    void Stop();
    /// <summary>Compares the levels for a few seconds. No sound is saved.</summary>
    void Measure();

    CableState ProbeCable();
    /// <summary>Downloads and opens the setup of the cable. Only after the user asked for that.</summary>
    Task<CableState> InstallCableAsync(CancellationToken cancel);
}

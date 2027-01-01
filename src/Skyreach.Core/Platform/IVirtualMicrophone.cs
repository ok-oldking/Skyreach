namespace Skyreach.Core.Platform;

/// <summary>What is known of the virtual audio cable that other programs record from.</summary>
public enum CableState { Missing, Ready, Unavailable, Cancelled, Restart, Incomplete }

/// <summary>The levels of one comparison in dBFS, and how many frames it is based on.</summary>
public sealed record CableLevels(double InputDb, double SpeakerDb, double CableDb, long MicFrames, long CableFrames);

/// <summary>Arrival is the monotonic time in 100 ns ticks at the network callback, before dispatch.</summary>
public delegate void PhoneMicPacket(uint source, uint timestamp, byte[] payload, long arrival);

/// <summary>Sends a processed microphone to a virtual cable, so that other programs can record it. All calls belong to the UI thread.</summary>
public interface IVirtualMicrophone
{
    bool Active { get; }
    /// <summary>The cable gets sound.</summary>
    bool Ready { get; }
    /// <summary>Phone frames stopped reaching the cable. Also read from the capture thread.</summary>
    bool AudioStalled => false;
    /// <summary>Why it ended by itself, or null.</summary>
    string? Error { get; }
    bool Measuring { get; }
    CableLevels? Result { get; }

    /// <summary>Uses the paired phone. The result takes each of its packets: the source, the timestamp and the Opus data.</summary>
    PhoneMicPacket StartPhone();
    void Stop();
    /// <summary>Compares the levels for a few seconds. No sound is saved.</summary>
    void Measure();

    CableState ProbeCable();
    /// <summary>Opens only the verified bundled installer, on explicit request.</summary>
    Task<CableState> InstallCableAsync(CancellationToken cancel);
}

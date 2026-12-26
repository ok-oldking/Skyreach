namespace Skyreach.Core.Platform;

/// <summary>A stream of mono 32-bit float samples played as they arrive.</summary>
public interface IAudioStream : IDisposable
{
    int SampleRate { get; }
    void Write(ReadOnlySpan<float> samples);
    /// <summary>Seconds of audio written but not played yet.</summary>
    double BufferedSeconds { get; }
    /// <summary>Seconds of audio played so far.</summary>
    double PlayedSeconds { get; }
    /// <summary>Wait until everything written has been played, or the token is cancelled.</summary>
    Task DrainAsync(CancellationToken cancellationToken);
    /// <summary>Stop at once and drop what is still buffered.</summary>
    void Abort();
}

public interface IOutputMonitor : IDisposable
{
    /// <summary>It follows the current default output. False for example while that output changes.</summary>
    bool Ready { get; }
}

public interface IAudioOutput
{
    IAudioStream Open(int sampleRate);

    /// <summary>
    /// Keep every stream opened here silent, also later ones, without losing what they hold.
    /// They continue from the same place afterwards.
    /// </summary>
    bool Paused { get => false; set { } }

    /// <summary>Any app is playing sound on the default output right now.</summary>
    bool IsAudible => false;

    /// <summary>Get what all apps play on the default output, as 16 kHz mono audio, until disposed. Null when that is not possible.</summary>
    IOutputMonitor? Monitor(Action<float[]> played) => null;

    /// <summary>Play a short encoded voice sample supplied by the account voice list.</summary>
    Task PlayPreviewAsync(Uri source, CancellationToken cancel) => throw new NotSupportedException();
}

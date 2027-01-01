namespace Skyreach.Core.Platform;

/// <summary>A stream of mono 32-bit float samples played as they arrive.</summary>
public interface IAudioStream : IDisposable
{
    int SampleRate { get; }
    void Write(ReadOnlySpan<float> samples);
    /// <summary>Mark the first audio after waiting for another sentence, for underrun accounting.</summary>
    void Write(ReadOnlySpan<float> samples, bool startsSentence) => Write(samples);
    /// <summary>Seconds of audio written but not played yet.</summary>
    double BufferedSeconds { get; }
    /// <summary>Seconds of audio played so far.</summary>
    double PlayedSeconds { get; }
    /// <summary>Wait until everything written has been played, or the token is cancelled.</summary>
    Task DrainAsync(CancellationToken cancellationToken);
    /// <summary>Stop at once and drop what is still buffered.</summary>
    void Abort();
}

public interface IAudioOutput
{
    IReadOnlyDictionary<string, string> Devices() => new Dictionary<string, string>();
    string SelectedDevice { get => ""; set { } }

    /// <summary>Another device that plays everything opened from now on instead of this PC, such as a phone. Pauses apply there too.</summary>
    IAudioOutput? Remote { get => null; set { } }

    IAudioStream Open(int sampleRate);

    /// <summary>
    /// Keep every stream opened here silent, also later ones, without losing what they hold.
    /// They continue from the same place afterwards.
    /// </summary>
    bool Paused { get => false; set { } }

    /// <summary>Get what all apps play on the default output, as 16 kHz mono audio, until disposed. Null when that is not possible.</summary>
    IDisposable? Monitor(Action<float[]> played) => null;

    /// <summary>Play a short encoded voice sample supplied by the account voice list.</summary>
    Task PlayPreviewAsync(Uri source, CancellationToken cancel) => throw new NotSupportedException();
}

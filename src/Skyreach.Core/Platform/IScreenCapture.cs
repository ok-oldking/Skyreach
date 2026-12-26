namespace Skyreach.Core.Platform;

public enum CaptureKind { Display, Window }

/// <summary>A display or a window that can be captured.</summary>
/// <param name="Key">Stable across restarts, used to remember the choice.</param>
/// <param name="Handle">The native window or monitor handle (0 when not applicable).</param>
public sealed record CaptureSource(string Key, CaptureKind Kind, string Title, nint Handle, string Detail = "")
{
    public uint ProcessId { get; init; }
    public override string ToString() => Title;
}

/// <summary>Only the chosen window's own pixels, never a crop of the desktop.</summary>
public sealed record WindowFrame(byte[] Png, byte[] Sample);
public interface IWindowCapture
{
    WindowFrame CaptureIsolated(CaptureSource source);
    bool Available(CaptureSource source);
}

public interface IScreenCapture
{
    /// <summary>Displays first, then visible top-level windows other than <paramref name="excluded"/>.</summary>
    IReadOnlyList<CaptureSource> ListSources(IReadOnlySet<nint> excluded);

    /// <summary>
    /// Pictures of all <paramref name="sources"/>, in their order, without the windows in <paramref name="hidden"/>. A failed one is null.
    /// Lossy WebP, scaled so the long edge is at most 1920 px. Small, because many are kept while the user speaks.
    /// </summary>
    Task<byte[]?[]> CaptureSnapshotsAsync(IReadOnlyList<CaptureSource> sources, bool includeCursor, IReadOnlySet<nint> hidden, CancellationToken token);

    /// <summary>The window in front right now, as a capture source, if it is capturable.</summary>
    CaptureSource? ForegroundSource(IReadOnlySet<nint> excluded);
}

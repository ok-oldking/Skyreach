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
    /// <summary>
    /// The open window that an agent chose by its id from list_windows, part of its title or its program. It can be behind other windows.
    /// Without a source, the problem says why, in words for the agent.
    /// </summary>
    (CaptureSource? Source, string Problem) FindWindow(string window);
    /// <summary>Browsers stop drawing a page that is completely covered, so its picture stays as it was.</summary>
    bool MayBeOutdated(CaptureSource source);
}

public interface IScreenCapture
{
    /// <summary>Displays first, then visible top-level windows other than <paramref name="excluded"/>.</summary>
    IReadOnlyList<CaptureSource> ListSources(IReadOnlySet<nint> excluded);

    /// <summary>
    /// Pictures of all <paramref name="sources"/>, in their order, without the windows in <paramref name="hidden"/>. A failed one is null.
    /// JPEG, scaled so the long edge is at most 2560 px. Small, because many are kept while the user speaks.
    /// </summary>
    Task<byte[]?[]> CaptureSnapshotsAsync(IReadOnlyList<CaptureSource> sources, bool includeCursor, IReadOnlySet<nint> hidden, CancellationToken token);

    /// <summary>The window in front right now, as a capture source, if it is capturable.</summary>
    CaptureSource? ForegroundSource(IReadOnlySet<nint> excluded);
}

namespace Skyreach.Core.Chat;

/// <summary>
/// The links in a reply that may be opened: web pages, and files on a drive of this PC. Never a file on a server, because Windows would sign in there.
/// </summary>
public static class LinkTarget
{
    // These only play or show something. Anything else could run, so the user sees where it is instead.
    private static readonly HashSet<string> Viewable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".ogg", ".opus", ".flac", ".m4a", ".aac", ".wma", ".mp4", ".mkv", ".webm", ".mov", ".avi",
        ".txt", ".md", ".log", ".csv", ".pdf"
    };

    /// <summary>The full address, or null for a link that does nothing.</summary>
    public static string? Address(string? link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri)) return null;
        return uri.Scheme is "http" or "https" || PathOf(uri) != null ? uri.AbsoluteUri : null;
    }

    /// <summary>Resolve a Markdown destination only when its source has a known local folder.</summary>
    internal static string? Resolve(string? link, string? folder)
    {
        if (Uri.TryCreate(link, UriKind.Absolute, out _)) return Address(link);
        if (string.IsNullOrWhiteSpace(link) || LocalPath(folder) is not { } root) return null;
        var path = Uri.UnescapeDataString(link.Split('?', '#')[0]);
        if (path.Length == 0 || Path.IsPathRooted(path) || path.Contains(':') || path.Any(char.IsControl)) return null;
        try { return Address(Path.GetFullPath(path, root)); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    /// <summary>The file or folder on this PC that a link points to.</summary>
    public static string? LocalPath(string? link) => Uri.TryCreate(link, UriKind.Absolute, out var uri) ? PathOf(uri) : null;

    internal static bool IsMarkdown(string path) => Path.GetExtension(path).ToLowerInvariant() is ".md" or ".markdown";

    internal static bool IsImage(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp";

    public static bool IsViewable(string path) => IsImage(path) || Viewable.Contains(Path.GetExtension(path));

    private static string? PathOf(Uri uri)
    {
        if (!uri.IsFile || uri.IsUnc || uri.Host.Length > 0) return null;
        var path = uri.LocalPath.Replace('/', '\\');
        // Another colon would name a hidden stream of the file.
        return path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
            && path.IndexOf(':', 2) < 0 && !path.Any(c => char.IsControl(c) || c == '"') ? path : null;
    }
}

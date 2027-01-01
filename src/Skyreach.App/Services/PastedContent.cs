using Skyreach.Core;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using SkiaSharp;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Services;

/// <summary>Why something could not be attached, in the user's language.</summary>
internal sealed class PasteError(string message) : Exception(message);

/// <summary>Turns what the user pasted into attachments. Everything here can take a moment, so it does not run on the UI thread.</summary>
internal static class PastedContent
{
    /// <summary>A longer text becomes an attachment instead of filling the message box.</summary>
    internal const int LongText = 1500, LongTextLines = 12;
    /// <summary>A longer text is saved, and the agent reads as much of it as it needs.</summary>
    internal const int TextInMessage = 50_000;
    // Claude Code and Codex both take this size as it is. At 2000 px, small text of a 5K screenshot was lost.
    private const int LongEdge = 2560, LosslessBytes = 2_500_000;
    private const long MaxPixels = 120_000_000;
    private static readonly TimeSpan Kept = TimeSpan.FromDays(30);
    private static readonly HashSet<string> Pictures = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico" };
    private static readonly HashSet<string> Media = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".wav", ".ogg", ".m4a", ".flac", ".aac", ".wma", ".mp4", ".mov", ".mkv", ".avi", ".webm", ".wmv" };
    /// <summary>Pictures that neither agent takes as a picture.</summary>
    private static readonly HashSet<string> OtherPictures = new(StringComparer.OrdinalIgnoreCase) { ".heic", ".heif", ".avif", ".tif", ".tiff", ".psd", ".svg", ".raw", ".dng" };

    public static bool IsLong(string text) => text.Length > LongText || text.AsSpan().Count('\n') >= LongTextLines;

    public static Attachment FromPath(string path)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        if (Directory.Exists(path)) return new(AttachmentKind.Folder, name.Length > 0 ? name : path, path);
        try { using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { throw new PasteError(T("“{0}” is no longer there, so it was not attached.", name)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Log.Warning($"Could not read a pasted file ({error.GetType().Name}).");
            throw new PasteError(T("Skyreach cannot read “{0}”, so it was not attached. Another app may have it open, or you may lack permission.", name));
        }
        if (Pictures.Contains(Path.GetExtension(path)) && Encode(() => SKCodec.Create(path), out var oversized) is { } picture)
            return Image(name, path, picture, oversized);
        return new(AttachmentKind.File, name, path);
    }

    /// <summary>What the user should know about a file that is attached, but that the agent cannot simply look at.</summary>
    public static string? Limit(Attachment attachment, string agent) => attachment.Kind != AttachmentKind.File ? null
        : Media.Contains(Path.GetExtension(attachment.Path)) ? T("{0} gets “{1}” as a file. It cannot listen to or watch it directly, only work on it with tools.", agent, attachment.Name)
        : Pictures.Contains(Path.GetExtension(attachment.Path)) || OtherPictures.Contains(Path.GetExtension(attachment.Path))
            ? T("{0} gets “{1}” as a file, because this picture format cannot be shown to it. Paste a PNG or JPEG if it has to see the picture.", agent, attachment.Name)
        : null;

    /// <param name="png">A copied picture that is no file, such as a screenshot. It is saved, so that the agent can also use it as a file.</param>
    public static Attachment FromPicture(byte[] png, string name)
    {
        using var data = SKData.CreateCopy(png);
        var picture = Encode(() => SKCodec.Create(data), out var oversized) ?? throw new PasteError(T("The copied picture could not be read. Save it as a PNG or JPEG file and paste that."));
        return Image(name, Save(png, ".png"), picture, oversized);
    }

    // Ordinary files already have a path. Reuse the one scaled WebP prepared for the live
    // request for larger files. Never read paths supplied by a restored conversation here.
    private static Attachment Image(string name, string path, byte[] picture, bool oversized)
    {
        var live = new Attachment(AttachmentKind.Image, name, path) { Picture = picture };
        return oversized ? live with { HistoryPath = new(() => StoreScaled(picture, path)) } : live;
    }

    private static string StoreScaled(byte[] picture, string fallback)
    {
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(picture));
        var stored = Path.Combine(AppPaths.PastedDirectory, $"pasted-history-{key}.webp");
        try
        {
            Directory.CreateDirectory(AppPaths.PastedDirectory);
            lock (HistoryGate)
            {
                if (File.Exists(stored)) File.SetLastWriteTimeUtc(stored, DateTime.UtcNow);
                else
                {
                    using var file = new FileStream(stored, FileMode.CreateNew, FileAccess.Write);
                    file.Write(picture);
                }
            }
            return stored;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Could not keep a scaled history picture.");
            return fallback;
        }
    }

    private static readonly Lock HistoryGate = new();

    public static Attachment FromText(string text, string name) => text.Length <= TextInMessage ? new(AttachmentKind.Text, name, Text: text)
        : new(AttachmentKind.File, name + ".txt", Save(System.Text.Encoding.UTF8.GetBytes(text), ".txt"));

    private static string Save(byte[] content, string extension)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.PastedDirectory);
            var path = Path.Combine(AppPaths.PastedDirectory, $"pasted-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}{extension}");
            File.WriteAllBytes(path, content);
            return path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not save pasted content ({error.GetType().Name}).");
            throw new PasteError(T("Skyreach could not save what you pasted. Check that the disk is not full."));
        }
    }

    /// <summary>Chats can go on for a while, but copies of what was pasted should not pile up.</summary>
    public static void DeleteOld()
    {
        try
        {
            if (!Directory.Exists(AppPaths.PastedDirectory)) return;
            foreach (var file in Directory.EnumerateFiles(AppPaths.PastedDirectory, "pasted-*"))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > Kept) File.Delete(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log.Warning($"Could not delete old pasted content ({error.GetType().Name})."); }
    }

    /// <summary>WebP of a size that both agents take. Null when this is no picture that can be read.</summary>
    private static byte[]? Encode(Func<SKCodec?> open, out bool oversized)
    {
        oversized = false;
        try
        {
            using var codec = open();
            if (codec == null || (long)codec.Info.Width * codec.Info.Height > MaxPixels) return null;
            using var source = SKBitmap.Decode(codec);
            if (source == null) return null;
            // Photos from a phone are often stored lying on their side.
            var turn = codec.EncodedOrigin switch { SKEncodedOrigin.RightTop => 90, SKEncodedOrigin.BottomRight => 180, SKEncodedOrigin.LeftBottom => 270, _ => 0 };
            oversized = Math.Max(source.Width, source.Height) > LongEdge;
            var scale = Math.Min(1f, (float)LongEdge / Math.Max(source.Width, source.Height));
            var (width, height) = (Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)));
            using var picture = turn % 180 == 0 ? new SKBitmap(width, height) : new SKBitmap(height, width);
            using (var canvas = new SKCanvas(picture))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.Translate(picture.Width / 2f, picture.Height / 2f);
                canvas.RotateDegrees(turn);
                using var image = SKImage.FromBitmap(source);
                canvas.DrawImage(image, SKRect.Create(-width / 2f, -height / 2f, width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            }
            using var pixels = picture.PeekPixels();
            using var lossless = pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 50));
            if (lossless is { Size: <= LosslessBytes }) return lossless.ToArray();
            using var smaller = pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, 88));
            return smaller?.ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Log.Warning($"Could not read a pasted picture ({error.GetType().Name}).");
            return null;
        }
    }
}

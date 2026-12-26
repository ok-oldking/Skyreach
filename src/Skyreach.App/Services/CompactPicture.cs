using SkiaSharp;
using Skyreach.Core.Chat;

namespace Skyreach.App.Services;

/// <summary>A small copy of a screenshot, enough to see what is there, or a part of it with all details. A model pays for the size of a picture with every later message of the chat.</summary>
internal static class CompactPicture
{
    internal const int MaxEdge = 1024;
    private const int Quality = 70, PartQuality = 90;

    /// <summary>The picture itself when it is small already or cannot be read.</summary>
    public static byte[] Of(byte[] picture)
    {
        using var bitmap = Read(picture);
        if (bitmap == null || Math.Max(bitmap.Width, bitmap.Height) <= MaxEdge) return picture;
        var (width, height) = Compact(bitmap.Width, bitmap.Height);
        using var small = bitmap.Resize(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        using var data = small?.Encode(SKEncodedImageFormat.Webp, Quality);
        return data?.ToArray() ?? picture;
    }

    /// <summary>The size of the small copy, in which an agent says which part it wants. Null when this is no picture.</summary>
    public static (int Width, int Height)? Size(byte[] picture)
    {
        using var stream = new MemoryStream(picture);
        using var codec = SKCodec.Create(stream);
        return codec == null ? null : Compact(codec.Info.Width, codec.Info.Height);
    }

    /// <summary>A part of the picture in its full size. The area is in pixels of the small copy. Null when it is outside or this is no picture.</summary>
    public static byte[]? Part(byte[] picture, PictureArea area)
    {
        using var bitmap = Read(picture);
        if (bitmap == null) return null;
        var scale = Math.Max(1, Math.Max(bitmap.Width, bitmap.Height) / (double)MaxEdge);
        var pixels = SKRectI.Intersect(new SKRectI(0, 0, bitmap.Width, bitmap.Height), new SKRectI((int)Math.Min(bitmap.Width, area.X * scale), (int)Math.Min(bitmap.Height, area.Y * scale),
            (int)Math.Min(bitmap.Width, Math.Ceiling(((double)area.X + area.Width) * scale)), (int)Math.Min(bitmap.Height, Math.Ceiling(((double)area.Y + area.Height) * scale))));
        if (pixels.Width < 1 || pixels.Height < 1) return null;
        using var part = new SKBitmap(new SKImageInfo(pixels.Width, pixels.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(part)) canvas.DrawBitmap(bitmap, -pixels.Left, -pixels.Top);
        using var data = part.Encode(SKEncodedImageFormat.Webp, PartQuality);
        return data?.ToArray();
    }

    private static SKBitmap? Read(byte[] picture)
    {
        using var stream = new MemoryStream(picture);
        using var codec = SKCodec.Create(stream);
        return codec == null ? null : SKBitmap.Decode(codec);
    }

    private static (int Width, int Height) Compact(int width, int height)
    {
        var factor = Math.Min(1, MaxEdge / (double)Math.Max(width, height));
        return (Math.Max(1, (int)Math.Round(width * factor)), Math.Max(1, (int)Math.Round(height * factor)));
    }
}

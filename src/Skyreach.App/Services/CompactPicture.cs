using SkiaSharp;

namespace Skyreach.App.Services;

/// <summary>A small copy of a screenshot, enough to see what is there. A model pays for the size of a picture with every later message of the chat.</summary>
internal static class CompactPicture
{
    internal const int MaxEdge = 1024;
    private const int Quality = 70;

    /// <summary>The picture itself when it is small already or cannot be read.</summary>
    public static byte[] Of(byte[] webp)
    {
        using var stream = new MemoryStream(webp);
        using var codec = SKCodec.Create(stream);
        using var bitmap = codec == null ? null : SKBitmap.Decode(codec);
        if (bitmap == null || Math.Max(bitmap.Width, bitmap.Height) is var longest && longest <= MaxEdge) return webp;
        var factor = MaxEdge / (double)longest;
        using var small = bitmap.Resize(new SKImageInfo(Math.Max(1, (int)Math.Round(bitmap.Width * factor)), Math.Max(1, (int)Math.Round(bitmap.Height * factor)), SKColorType.Bgra8888, SKAlphaType.Opaque),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        using var data = small?.Encode(SKEncodedImageFormat.Webp, Quality);
        return data?.ToArray() ?? webp;
    }
}

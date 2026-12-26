using SkiaSharp;
using Skyreach.App.Services;
using Skyreach.Core.Chat;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

public class CompactPictureTests
{
    private static byte[] Picture(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.DarkBlue };
            for (var i = 0; i < height; i += 12) canvas.DrawRect(i % 90, i, width / 2f, 5, paint);
        }
        using var data = bitmap.Encode(SKEncodedImageFormat.Webp, 85);
        return data.ToArray();
    }

    [Theory]
    [InlineData(2560, 1440, 1024, 576)]
    [InlineData(600, 2048, 300, 1024)]
    public void ALargePictureGetsSmallerAndKeepsItsShape(int width, int height, int smallWidth, int smallHeight)
    {
        var whole = Picture(width, height);
        var small = CompactPicture.Of(whole);
        using var bitmap = SKBitmap.Decode(small);
        Assert.Equal((smallWidth, smallHeight), (bitmap.Width, bitmap.Height));
        Assert.True(small.Length < whole.Length);
        Assert.Equal(SKEncodedImageFormat.Webp, SKCodec.Create(new MemoryStream(small)).EncodedFormat);
    }

    [Fact]
    public void APartKeepsAllDetailsOfTheSavedPicture()
    {
        // As on a 5K screen: saved at 2560 px, seen at 1024 px. A mark is where the compact copy shows it.
        using var screen = new SKBitmap(5120, 2160);
        using (var canvas = new SKCanvas(screen))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Red };
            canvas.DrawRect(2560, 1080, 1280, 540, paint);
        }
        var saved = WindowsScreenCapture.EncodeSnapshot(screen);
        Assert.Equal(SKEncodedImageFormat.Jpeg, SKCodec.Create(new MemoryStream(saved)).EncodedFormat);
        Assert.Equal((1024, 432), CompactPicture.Size(saved));
        using (var whole = SKBitmap.Decode(saved)) Assert.Equal((2560, 1080), (whole.Width, whole.Height));
        using var part = SKBitmap.Decode(CompactPicture.Part(saved, new PictureArea(512, 216, 256, 108)));
        Assert.Equal((640, 270), (part.Width, part.Height));
        foreach (var (x, y) in new[] { (8, 8), (630, 260) }) Assert.True(part.GetPixel(x, y) is { Red: > 200, Green: < 60 });
        // What reaches over the edge is cut, and nothing is left of what is outside.
        using var corner = SKBitmap.Decode(CompactPicture.Part(saved, new PictureArea(960, 400, int.MaxValue, 500)));
        Assert.Equal((160, 80), (corner.Width, corner.Height));
        Assert.Null(CompactPicture.Part(saved, new PictureArea(1024, 0, 10, 10)));
        Assert.Null(CompactPicture.Part([1, 2, 3], new PictureArea(0, 0, 10, 10)));
        Assert.Null(CompactPicture.Size([1, 2, 3]));
    }

    [Fact]
    public void ASmallOneAndWhatIsNoPictureStayAsTheyAre()
    {
        var small = Picture(1024, 700);
        Assert.Same(small, CompactPicture.Of(small));
        byte[] none = [1, 2, 3];
        Assert.Same(none, CompactPicture.Of(none));
    }
}

using SkiaSharp;
using Skyreach.App.Services;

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
    public void ASmallOneAndWhatIsNoPictureStayAsTheyAre()
    {
        var small = Picture(1024, 700);
        Assert.Same(small, CompactPicture.Of(small));
        byte[] none = [1, 2, 3];
        Assert.Same(none, CompactPicture.Of(none));
    }
}

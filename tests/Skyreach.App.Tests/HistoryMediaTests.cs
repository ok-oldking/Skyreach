using Skyreach.App.Services;
using Skyreach.Core;
using Skyreach.Core.Chat;
using Skyreach.Core.Voice;
using SkiaSharp;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [Fact]
    public Task OnlyFinalWordsAndOneBoundedScreenshotSurviveStorage() => Pasting((_, _, _, folder, _) =>
    {
        var small = Png(800, 400);
        var normal = PastedContent.FromPicture(small, "ordinary.png");
        var source = Path.Combine(folder, "screen.png");
        using var screen = new SKBitmap(5120, 2560);
        screen.Erase(SKColors.White);
        using (var canvas = new SKCanvas(screen))
        using (var ink = new SKPaint { Color = SKColors.Black })
        {
            // A block letter E at 24 px on a 5K screen. Check all strokes and gaps at 12 px.
            canvas.DrawRect(40, 40, 4, 24, ink);
            foreach (var y in new[] { 40, 50, 60 }) canvas.DrawRect(40, y, 16, 4, ink);
        }
        using var png = screen.Encode(SKEncodedImageFormat.Png, 100);
        var bytes = png.ToArray();
        File.WriteAllBytes(source, bytes);
        var large = PastedContent.FromPath(source);
        var livePixels = large.Picture!.ToArray();
        byte[] voice = "OggS-private-audio"u8.ToArray();
        var request = new ChatRequest("live", "Typed", [large.Picture!], voice) { Transcript = "misheard" };
        var message = new ChatMessage("user", request.Text).Spoken("corrected", request.Transcript) with
        {
            PendingCaption = new VoiceCaption(voice, request.Text), Attachments = [normal, large, large]
        };
        var saved = new SavedConversation("agent", "chat", [message]);
        saved.Save();
        saved.Save();
        var json = File.ReadAllText(Path.Combine(AppPaths.ConfigDirectory, "conversation.json"));
        Assert.DoesNotContain("misheard", json);
        Assert.DoesNotContain(Convert.ToBase64String(voice), json);
        Assert.DoesNotContain("PendingCaption", json);
        Assert.DoesNotContain(Convert.ToBase64String(livePixels), json);
        var restored = Assert.Single(SavedConversation.Read()!.Messages);
        Assert.Equal("corrected\nTyped", restored.Text);
        Assert.Null(restored.OriginalText);
        Assert.Null(restored.PendingCaption);
        Assert.True(restored.WasCorrected);
        Assert.All(restored.Attachments, item => Assert.Null(item.Picture));
        Assert.Equal(normal.Path, restored.Attachments[0].Path);
        Assert.Equal(small, File.ReadAllBytes(restored.Attachments[0].Path));
        var path = restored.Attachments[1].Path;
        Assert.Equal(path, restored.Attachments[2].Path);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(AppPaths.PastedDirectory, "pasted-history-*")));
        Assert.Equal(livePixels, File.ReadAllBytes(path));
        using var image = SKBitmap.Decode(path);
        Assert.Equal((2560, 1280), (image.Width, image.Height));
        Assert.Equal([true, false, true, false, true], new[] { 20, 23, 25, 28, 30 }.Select(y => image.GetPixel(25, y).Red < 64));
        Assert.True(image.GetPixel(20, 23).Red < 64);
        Assert.Equal(bytes, File.ReadAllBytes(source));
        Assert.Equal(source, large.Path);
        Assert.Equal(livePixels, request.Pictures[0]);
        Assert.Equal("misheard", request.Transcript);
        Assert.Equal("OggS-private-audio"u8.ToArray(), request.OggOpus);
        Assert.NotNull(message.PendingCaption);
        return Task.CompletedTask;
    });
}

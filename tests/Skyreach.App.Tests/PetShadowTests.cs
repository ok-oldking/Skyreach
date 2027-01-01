using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Skyreach.App.Tests;

/// <summary>What is drawn around the pet.</summary>
public partial class CompanionOverlayTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NothingIsDrawnBesideThePet(bool right) => OnStage(async s =>
    {
        // Everything but the pet, so what is left around the panel is its shadow.
        void NoShadow(string name)
        {
            var root = s.Window.FindControl<Grid>("Root")!;
            var size = PixelSize.FromSize(s.Window.Bounds.Size, 1);
            using var picture = new RenderTargetBitmap(size);
            s.Pet.Opacity = 0;
            picture.Render(root);
            s.Pet.Opacity = 1;
            var pixels = new byte[size.Width * size.Height * 4];
            var held = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try { picture.CopyPixels(new PixelRect(size), held.AddrOfPinnedObject(), pixels.Length, size.Width * 4); }
            finally { held.Free(); }
            var panel = s.Vm.IsContentVisible ? new Rect(s.Panel.TranslatePoint(default, root)!.Value, s.Panel.Bounds.Size).Inflate(1) : default;
            var (drawn, inside) = (0, 0);
            for (var y = 0; y < size.Height; y++)
                for (var x = 0; x < size.Width; x++)
                    if (pixels[(y * size.Width + x) * 4 + 3] > 0) { if (panel.Contains(new Point(x, y))) inside++; else drawn++; }
            Assert.True(drawn == 0, $"{name}: {drawn} pixels around the panel");
            Assert.Equal(s.Vm.IsContentVisible, inside > 1000);
        }
        void Light(string name)
        {
            if (Environment.GetEnvironmentVariable("SKYREACH_LOOK") is not { Length: > 0 } folder) return;
            var size = PixelSize.FromSize(s.Window.Bounds.Size, 1);
            using var picture = new RenderTargetBitmap(size);
            var root = s.Window.FindControl<Grid>("Root")!;
            using (var context = picture.CreateDrawingContext())
            {
                context.FillRectangle(Brushes.White, new Rect(s.Window.Bounds.Size));
                context.FillRectangle(new VisualBrush(root) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, new Rect(root.Bounds.Position, root.Bounds.Size));
            }
            picture.Save(Path.Combine(folder, $"shadow-{name}-{(right ? "right" : "left")}.png"), PngBitmapEncoderOptions.Default);
        }
        Light("pet");
        NoShadow("pet");
        await s.Point((s.PetAt.X + 40, s.PetAt.Y + 50));
        Assert.True(s.Vm.IsSmallView);
        Light("small");
        // One line of words is still in the middle of the panel.
        var (words, small) = (Part(s, "SmallView"), Part(s, "Panel"));
        Assert.InRange(words.Center.Y - small.Center.Y, -6, 6);
        NoShadow("small");
        await OpenLongView(s);
        Assert.Equal(right, s.Panel.PointToScreen(default).X < s.PetAt.X);
        Light("full");
        NoShadow("full");
        Assert.True(s.Panel.BorderThickness == new Thickness(1) && s.Panel.Background is LinearGradientBrush && s.Panel.BorderBrush != null);
        Assert.False(s.InRegion(new Point(s.Center(s.Pet).X, 40)));
    }, right);
}

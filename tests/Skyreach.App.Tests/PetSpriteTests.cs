using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.App.ViewModels;
using Skyreach.App.Views;
using Skyreach.Core.Pets;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [Fact]
    public Task SettingsPreviewCyclesActionsAndRestartsOnSelectionWithoutDrivingOverlay() => OnStage(async s =>
    {
        s.Host.Store.Update(settings => settings.CheckUpdates = false);
        var settings = new SettingsViewModel(s.Host);
        var window = new SettingsWindow(settings);
        try
        {
            settings.SelectedPet = settings.Pets.First(p => p.Pet.SpriteVersion == 2);
            s.Vm.IsReplyPending = true;
            window.Show();
            window.ShowPage("pet");
            await Drawn();
            var preview = Assert.Single(window.GetVisualDescendants().OfType<PetSprite>());
            var live = Assert.IsType<PetSprite>(s.Pet);
            Assert.True(preview.IsEffectivelyVisible);
            Assert.Equal(settings.SelectedPet.Pet.Directory, preview.PetPath);
            for (int row = 1; row <= 10; row++)
            {
                await Until(() => preview.CurrentFrame.Row == row);
                Assert.Equal(7, live.CurrentFrame.Row);
            }
            await Until(() => preview.CurrentFrame.Row == 0);
            await Until(() => preview.CurrentFrame.Row == 1);
            var other = settings.Pets.First(p => p.Pet.SpriteVersion == 1);
            var list = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.ItemsSource == settings.Pets);
            list.SelectedItem = other;
            await Until(() => preview.PetPath == other.Pet.Directory);
            Assert.Equal((0, 0), preview.CurrentFrame);
            Assert.Equal(7, live.CurrentFrame.Row);
            await Until(() => preview.CurrentFrame.Column > 0);
            for (int row = 1; row <= 8; row++) await Until(() => preview.CurrentFrame.Row == row);
            await Until(() => preview.CurrentFrame.Row != 8);
            Assert.Equal(0, preview.CurrentFrame.Row);
        }
        finally
        {
            s.Vm.IsReplyPending = false;
            window.Close();
            settings.Detach();
        }
    });
}

/// <summary>Pets that users add can have a sheet in other formats than the bundled ones.</summary>
[Collection("Avalonia")]
public sealed class PetSpriteTests(ChatTranscriptTests.Desktop desktop) : IClassFixture<ChatTranscriptTests.Desktop>
{
    private static readonly Color Behind = Color.FromRgb(20, 60, 40);

    private static byte[] Pixels(Bitmap picture)
    {
        var bytes = new byte[picture.PixelSize.Width * picture.PixelSize.Height * 4];
        var memory = System.Runtime.InteropServices.GCHandle.Alloc(bytes, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { picture.CopyPixels(new PixelRect(picture.PixelSize), memory.AddrOfPinnedObject(), bytes.Length, picture.PixelSize.Width * 4); }
        finally { memory.Free(); }
        return bytes;
    }

    private static Color Pixel(Bitmap picture, int x, int y)
    {
        var bytes = Pixels(picture);
        var at = (y * picture.PixelSize.Width + x) * 4;
        return picture.Format == PixelFormat.Rgba8888 ? Color.FromRgb(bytes[at], bytes[at + 1], bytes[at + 2]) : Color.FromRgb(bytes[at + 2], bytes[at + 1], bytes[at]);
    }

    private static void Near(Color expected, Color actual, int tolerance = 12) =>
        Assert.True(Math.Abs(expected.R - actual.R) <= tolerance && Math.Abs(expected.G - actual.G) <= tolerance && Math.Abs(expected.B - actual.B) <= tolerance,
            $"Expected {expected}, got {actual}");

    // Each frame of the sheets is a box in a color of its own, with nothing around it. The second picture of the animated files has other colors:
    // the frames of a pet come from the places on the sheet, so only the first picture counts.
    [Theory]
    [InlineData("sheet.png")]
    [InlineData("animated.png")]
    [InlineData("sheet.gif")]
    [InlineData("animated.gif")]
    [InlineData("lossless.webp")]
    [InlineData("lossy.webp")]
    [InlineData("animated.webp")]
    [InlineData("sheet.jpg", false)]
    public async Task APetCanHaveASheetInAnotherFormat(string file, bool transparent = true)
    {
        var folder = Directory.CreateTempSubdirectory("skyreach-pet-").FullName;
        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "pet-sheets", file), Path.Combine(folder, file));
            File.WriteAllText(Path.Combine(folder, "pet.json"), $$"""{ "displayName": "Test", "spritesheetPath": "{{file}}" }""");
            Assert.Equal(Path.Combine(folder, file), PetCatalog.Load(folder)?.SpritesheetPath);
            await desktop.Session.Dispatch(async () =>
            {
                var pet = new PetSprite { PetPath = folder, IdleMode = "never", Width = PetInfo.FrameWidth, Height = PetInfo.FrameHeight };
                var window = new Window { Width = PetInfo.FrameWidth, Height = PetInfo.FrameHeight, Background = new SolidColorBrush(Behind), Content = pet };
                window.Show();
                try
                {
                    Color[] Show()
                    {
                        Dispatcher.UIThread.RunJobs();
                        using var frame = window.CaptureRenderedFrame()!;
                        return [Pixel(frame, 96, 104), Pixel(frame, 5, 5)];
                    }
                    var idle = Show();
                    Near(Color.FromRgb(0, 0, 200), idle[0]);
                    Near(transparent ? Behind : Colors.White, idle[1]);
                    // The frames go on, in the row of the state.
                    pet.State = "failed";
                    var seen = new HashSet<int>();
                    for (var i = 0; i < 100 && seen.Count < 3; i++)
                    {
                        var shown = Show()[0];
                        Assert.InRange(shown.G, 5 * 28 - 12, 5 * 28 + 12);
                        Assert.InRange(shown.B, 188, 212);
                        seen.Add((int)Math.Round(shown.R / 32.0));
                        await Task.Delay(20);
                    }
                    Assert.True(seen.Count >= 3);
                }
                finally { window.Close(); }
                return true;
            }, CancellationToken.None);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public Task EveryBundledPetHasAllItsFramesOnATransparentSheet() => desktop.Session.Dispatch(() =>
    {
        var pets = PetCatalog.Available().Where(p => p.Directory.StartsWith(Skyreach.Core.AppPaths.BundledPetsDirectory, StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(10, pets.Count);
        foreach (var pet in pets)
        {
            using var sheet = new Bitmap(pet.SpritesheetPath);
            Assert.Equal(PetInfo.FrameWidth * 8, sheet.PixelSize.Width);
            Assert.True(sheet.PixelSize.Height >= PetInfo.FrameHeight * pet.Rows);
            var bytes = Pixels(sheet);
            foreach (var (name, (row, durations)) in PetAnimations.All)
                for (var column = 0; column < durations.Length; column++)
                {
                    int solid = 0, clear = 0;
                    for (var y = row * PetInfo.FrameHeight; y < (row + 1) * PetInfo.FrameHeight; y++)
                        for (var x = column * PetInfo.FrameWidth; x < (column + 1) * PetInfo.FrameWidth; x++)
                            if (bytes[(y * sheet.PixelSize.Width + x) * 4 + 3] is var alpha && alpha == 0) clear++;
                            else if (alpha == 255) solid++;
                    Assert.True(solid > 1000 && clear > 1000, $"{pet.DisplayName}: {name} {column} has {solid} solid and {clear} clear pixels");
                }
        }
        return true;
    }, CancellationToken.None);
}

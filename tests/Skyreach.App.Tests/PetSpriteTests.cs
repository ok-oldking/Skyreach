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
using Skyreach.Core;
using Skyreach.Core.Pets;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Tests;

public partial class CompanionOverlayTests
{
    [Fact]
    public Task NavigatorSettlesBackToIdleUnlessAnotherActionStarts() => OnStage(async s =>
    {
        var pet = Assert.IsType<PetSprite>(s.Pet);
        Assert.Equal(new Size(92, 100), pet.Bounds.Size);
        var center = pet.PointToScreen(new Point(46, 50));
        var now = DateTime.UtcNow;
        pet.Clock = () => now;
        pet.IdleMode = "never";
        (int X, int Y)? pointer = null;
        var ticks = 0;
        pet.CursorPosition = () => { ticks++; return pointer; };
        async Task Step(int milliseconds = 33)
        {
            var previous = ticks;
            now += TimeSpan.FromMilliseconds(milliseconds);
            await Until(() => ticks != previous);
        }

        // Clear any gaze already triggered by the stage's initial pointer position.
        pet.State = "waiting";
        pet.State = "idle";

        byte[] Render()
        {
            using var image = new RenderTargetBitmap(new PixelSize(92, 100));
            using (var context = image.CreateDrawingContext()) pet.Render(context);
            return PetSpriteTests.Pixels(image);
        }

        var idle = Render();
        pointer = (center.X + 60, center.Y);
        await Step();
        Assert.Equal((9, 4), pet.CurrentFrame);
        pointer = null;
        var previous = Render();
        for (int i = 0; i < 5; i++)
        {
            await Step();
            Assert.Equal((0, 0), pet.CurrentFrame);
            var current = Render();
            Assert.NotEqual(previous, current);
            Assert.NotEqual(idle, current);
            Assert.Equal(idle[(50 * 92 * 4)..], current[(50 * 92 * 4)..]);
            previous = current;
        }
        await Step();
        Assert.Equal(idle, Render());

        pointer = (center.X - 60, center.Y);
        await Step();
        Assert.Equal((10, 4), pet.CurrentFrame);
        await Step(5000);
        Assert.Equal((0, 0), pet.CurrentFrame);
        Assert.NotEqual(idle, Render());
        pet.State = "waiting";
        Assert.Equal((6, 0), pet.CurrentFrame);
        pet.DragAnimation = "running-left";
        Assert.Equal((2, 0), pet.CurrentFrame);
        pet.DragAnimation = null;
        pet.State = "idle";
        Assert.Equal(idle, Render());

        // An installed pet can share the folder name but use entirely different proportions.
        pet.PetPath = InstallNavigatorCopy();
        pointer = (center.X + 60, center.Y);
        await Step();
        Assert.Equal((9, 4), pet.CurrentFrame);
        pointer = null;
        await Step();
        Assert.Equal((0, 0), pet.CurrentFrame);
        Assert.Equal(idle, Render());
    });

    // Override with an unpacked v2 pet to exercise real high-resolution artwork without checking it in.
    [Fact]
    public Task PetCropsMatchTheSheetInSettingsAndAtMaximumZoom() => OnStage(async s =>
    {
        var folder = Environment.GetEnvironmentVariable("SKYREACH_TEST_PET_V2") ?? PetCatalog.DefaultPetDirectory;
        var info = PetCatalog.Load(folder)!;
        Assert.Equal(2, info.SpriteVersion);
        using var sheet = new Bitmap(info.SpritesheetPath);
        var w = sheet.Size.Width / 8;
        var h = sheet.Size.Height / 11;
        Assert.True(sheet.PixelSize is { Width: 1536, Height: 2288 } or { Width: 4608, Height: 6864 });

        void Check(Bitmap actual, int row, int column, bool sprite)
        {
            using var expected = new RenderTargetBitmap(actual.PixelSize);
            var size = actual.Size;
            var height = sprite ? size.Width * 208 / 192 : size.Height;
            using (var context = expected.CreateDrawingContext())
            {
                using var options = context.PushRenderOptions(new() { BitmapInterpolationMode = sprite ? BitmapInterpolationMode.HighQuality : default });
                context.DrawImage(sheet, new Rect(column * w, row * h, w, h),
                    new Rect(0, size.Height - height, size.Width, height));
            }
            Assert.True(PetSpriteTests.Pixels(expected).AsSpan().SequenceEqual(PetSpriteTests.Pixels(actual)),
                $"Wrong crop at row {row}, column {column} for {sheet.PixelSize} → {actual.PixelSize}");
        }

        void CheckSprite(PetSprite sprite)
        {
            using var image = new RenderTargetBitmap(new PixelSize((int)sprite.Bounds.Width, (int)sprite.Bounds.Height));
            using (var context = image.CreateDrawingContext()) sprite.Render(context);
            Check(image, sprite.CurrentFrame.Row, sprite.CurrentFrame.Column, true);
        }

        s.Host.Store.Update(settings => settings.CheckUpdates = false);
        var vm = new SettingsViewModel(s.Host);
        var window = new SettingsWindow(vm);
        try
        {
            var choice = new PetChoice(info);
            Assert.Equal(new PixelSize(192, 208), choice.Preview!.PixelSize);
            Check(choice.Preview, 0, 0, false);
            vm.Pets.Add(choice);
            vm.SelectedPet = choice;
            window.Show();
            window.ShowPage("pet");
            await Drawn();
            var preview = Assert.Single(window.GetVisualDescendants().OfType<PetSprite>());
            var live = Assert.IsType<PetSprite>(s.Pet);
            Hurry(preview);
            Assert.Equal(info.Directory, preview.PetPath);
            Assert.Equal(info.Directory, live.PetPath);
            Assert.Equal(new Size(294, 320), live.Bounds.Size);
            for (int row = 0; row < 11; row++)
            {
                await Until(() => preview.CurrentFrame.Row == row);
                CheckSprite(preview);
            }
            live.CursorPosition = null;
            foreach (var (name, action) in PetAnimations.All)
            {
                live.State = name;
                await Until(() => live.CurrentFrame.Row == action.Row && live.CurrentFrame.Column > 0);
                CheckSprite(live);
            }
            live.State = "idle";
            var center = live.PointToScreen(new Point(147, 160));
            for (var i = 0; i < 16; i++)
            {
                var angle = i * Math.PI / 8;
                live.CursorPosition = () => (center.X + (int)(80 * Math.Sin(angle)), center.Y - (int)(80 * Math.Cos(angle)));
                await Until(() => live.CurrentFrame == (9 + i / 8, i % 8));
                CheckSprite(live);
            }
        }
        finally
        {
            window.Close();
            vm.Detach();
        }
    }, petHeight: 320);

    /// <summary>Four times as fast. Every action still takes several ticks of the timer.</summary>
    private static void Hurry(PetSprite pet)
    {
        var start = DateTime.UtcNow;
        pet.Clock = () => start + (DateTime.UtcNow - start) * 4;
    }

    [Fact]
    public Task SettingsNamesTheAnimationInThePreview() => OnStage(async s =>
    {
        string[] english = ["Idle", "Running right", "Running left", "Waving", "Jumping", "Stuck", "Listening", "Thinking", "Reading aloud", "Looking around", "Looking around"];
        string[] chinese = ["空闲", "向右跑", "向左跑", "挥手", "跳跃", "出错", "聆听", "思考", "朗读", "环顾四周", "环顾四周"];
        var user = Directory.CreateDirectory(Path.Combine(AppPaths.DownloadedPetsDirectory, "v1")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "pet-sheets", "sheet.png"), Path.Combine(user, "sheet.png"));
        File.WriteAllText(Path.Combine(user, "pet.json"), """{"displayName":"User pet","spritesheetPath":"sheet.png"}""");
        var settings = new SettingsViewModel(s.Host);
        var window = new SettingsWindow(settings);
        try
        {
            window.Show();
            window.ShowPage("pet");
            var preview = window.PetPreview;
            var label = window.PetAnimationLabel;
            Hurry(preview);
            void Named(int row)
            {
                // The name follows a change of the language too.
                foreach (var (language, names) in new[] { ("zh", chinese), ("en", english) })
                {
                    Instance.SetLanguage(language);
                    window.UpdateLayout();
                    Assert.Equal(names[row], label.Text);
                    Assert.True(label.IsEffectivelyVisible);
                    Assert.InRange(label.Bounds.Width, 1, preview.Bounds.Width);
                }
            }
            // The page comes into the window with its first layout, which loads the pet.
            await Until(() => preview.IsAttachedToVisualTree());
            Assert.Equal(0, preview.CurrentFrame.Row);
            Named(0);
            Look(window, "pet-animation-en");
            Instance.SetLanguage("zh");
            Look(window, "pet-animation-zh");
            for (var row = 0; row < english.Length; row++)
            {
                await Until(() => preview.CurrentFrame.Row == row);
                Named(row);
            }
            await Until(() => preview.CurrentFrame.Row == 1);
            Named(1);

            // Another pet starts over. A version 1 pet has no gaze and goes back to idle after reading.
            settings.SelectedPet = settings.Pets.Single(p => p.Pet.Directory == user);
            await Until(() => preview.PetPath == user);
            Named(0);
            for (var row = 1; row <= 8; row++)
            {
                await Until(() => preview.CurrentFrame.Row == row);
                Named(row);
            }
            await Until(() => preview.CurrentFrame.Row != 8);
            Named(0);
        }
        finally
        {
            window.Close();
            settings.Detach();
            Instance.SetLanguage("en");
        }
    });

    private static string InstallNavigatorCopy()
    {
        var installed = Directory.CreateDirectory(Path.Combine(AppPaths.DownloadedPetsDirectory, "skyreach-navigator")).FullName;
        foreach (var file in new[] { "pet.json", "spritesheet.webp" })
            File.Copy(Path.Combine(PetCatalog.DefaultPetDirectory, file), Path.Combine(installed, file));
        return installed;
    }

    [Fact]
    public Task InstalledNavigatorKeepsItsOwnSelectionAlongsideTheDefault() => Run((host, _, _) =>
    {
        var installed = InstallNavigatorCopy();
        host.Store.Update(settings => settings.PetPath = installed);
        var settings = new SettingsViewModel(host);
        try
        {
            Assert.Equal(installed, settings.SelectedPet?.Pet.Directory);
            Assert.Equal(installed, PetCatalog.LoadSelected(host.Settings.PetPath)?.Directory);
            Assert.Equal(PetCatalog.DefaultPetDirectory, PetCatalog.LoadSelected("")?.Directory);
        }
        finally { settings.Detach(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task SettingsPreviewCyclesActionsAndRestartsOnSelectionWithoutDrivingOverlay() => OnStage(async s =>
    {
        // The user can install a v1 pet with the same name as a retired bundle.
        var old = Path.Combine(AppPaths.BundledPetsDirectory, "deepseek-whale");
        var user = Directory.CreateDirectory(Path.Combine(AppPaths.DownloadedPetsDirectory, "deepseek-whale")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "pet-sheets", "sheet.png"), Path.Combine(user, "sheet.png"));
        File.WriteAllText(Path.Combine(user, "pet.json"), """{"displayName":"User pet","spritesheetPath":"sheet.png"}""");
        s.Host.Store.Update(settings => settings.PetPath = old);
        Assert.Equal(PetCatalog.DefaultPetDirectory, PetCatalog.LoadSelected(old)?.Directory);
        Assert.Equal(user, PetCatalog.LoadSelected(user)?.Directory);
        var settings = new SettingsViewModel(s.Host);
        var window = new SettingsWindow(settings);
        try
        {
            Assert.Equal(PetCatalog.DefaultPetDirectory, settings.SelectedPet?.Pet.Directory);
            s.Vm.IsReplyPending = true;
            window.Show();
            window.ShowPage("pet");
            await Drawn();
            var preview = Assert.Single(window.GetVisualDescendants().OfType<PetSprite>());
            var live = Assert.IsType<PetSprite>(s.Pet);
            Hurry(preview);
            Assert.True(preview.IsEffectivelyVisible);
            Assert.Equal(PetCatalog.DefaultPetDirectory, preview.PetPath);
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
            Assert.Equal(user, s.Host.Settings.PetPath);
            s.Host.Store.Update(values => values.PetPath = old);
            await Until(() => preview.PetPath == PetCatalog.DefaultPetDirectory);
            Assert.True(File.Exists(Path.Combine(user, "sheet.png")));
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
public sealed class PetSpriteTests(ChatTranscriptTests.Desktop desktop)
{
    [Theory]
    [InlineData(1, 1536, 1872, 1)]
    [InlineData(2, 1536, 2288, 1)]
    [InlineData(1, 4608, 5616, 3)]
    [InlineData(2, 4608, 6864, 3)]
    [InlineData(1, 4608, 6864, 1)]
    [InlineData(2, 4608, 2288, 1)]
    public void OnlyMatchingGridsUseTripleResolution(int version, int width, int height, int scale)
    {
        var pet = new PetInfo("", "", "", version);
        Assert.Equal((192 * scale, 208 * scale), pet.FramePixels(width, height));
    }

    private static readonly Color Behind = Color.FromRgb(20, 60, 40);

    internal static byte[] Pixels(Bitmap picture)
    {
        var bytes = new byte[picture.PixelSize.Width * picture.PixelSize.Height * 4];
        var memory = System.Runtime.InteropServices.GCHandle.Alloc(bytes, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { picture.CopyPixels(new PixelRect(picture.PixelSize), memory.AddrOfPinnedObject(), bytes.Length, picture.PixelSize.Width * 4); }
        finally { memory.Free(); }
        return bytes;
    }

    internal static Color Pixel(Bitmap picture, int x, int y)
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
    public Task OnlyNavigatorRuntimeFilesAreBundledAndAllV2CellsMatchTheLayout() => desktop.Session.Dispatch(() =>
    {
        var folder = Path.Combine(AppPaths.BundledPetsDirectory, "skyreach-navigator");
        Assert.Equal(folder, PetCatalog.DefaultPetDirectory);
        var pet = Assert.Single(PetCatalog.Available(), p => Path.GetDirectoryName(p.Directory) == AppPaths.BundledPetsDirectory);
        Assert.Equal(folder, pet.Directory);
        Assert.Equal("Skyreach", pet.DisplayName);
        Assert.Equal(2, pet.SpriteVersion);
        Assert.Equal(pet, PetCatalog.LoadSelected(null));
        Assert.Equal(pet, PetCatalog.LoadSelected(""));
        Assert.Equal(pet, PetCatalog.LoadSelected(Path.Combine(AppPaths.DownloadedPetsDirectory, "missing-pet")));
        Assert.Equal([Path.Combine(folder, "pet.json"), Path.Combine(folder, "spritesheet.webp")],
            Directory.EnumerateFiles(AppPaths.BundledPetsDirectory, "*", SearchOption.AllDirectories).Order());
        CheckFrames();
        return true;

        void CheckFrames()
        {
            using var sheet = new Bitmap(pet.SpritesheetPath);
            Assert.Equal(PetInfo.FrameWidth * 8, sheet.PixelSize.Width);
            Assert.Equal(PetInfo.FrameHeight * pet.Rows, sheet.PixelSize.Height);
            var bytes = Pixels(sheet);
            for (var row = 0; row < pet.Rows; row++)
            {
                var count = row >= 9 ? 8 : PetAnimations.All.Values.Single(a => a.Row == row).Durations.Length;
                for (var column = 0; column < 8; column++)
                {
                    int solid = 0, clear = 0;
                    for (var y = row * PetInfo.FrameHeight; y < (row + 1) * PetInfo.FrameHeight; y++)
                        for (var x = column * PetInfo.FrameWidth; x < (column + 1) * PetInfo.FrameWidth; x++)
                            if (bytes[(y * sheet.PixelSize.Width + x) * 4 + 3] is var alpha && alpha == 0) clear++;
                            else if (alpha == 255) solid++;
                    if (column < count || (row == 0 && column == 6))
                        Assert.True(solid > 1000 && clear > 1000, $"{pet.DisplayName}: {row} {column} has {solid} solid and {clear} clear pixels");
                    else
                        Assert.Equal(PetInfo.FrameWidth * PetInfo.FrameHeight, clear);
                }
            }
        }
    }, CancellationToken.None);
}

#:package SkiaSharp@3.119.4
#:property PublishAot=false
// Draws the Skyreach app icon (02A, the folded S) and writes every desktop icon file from the same geometry.
// Run from the repository root: dotnet run docs/icon-prototype/final-02a/build-icons.cs
// It writes the three files in src/Skyreach.App/Assets, and the SVGs and check-sheet.png beside this script.
using System.Buffers.Binary;
using System.Globalization;
using SkiaSharp;

const string Assets = "src/Skyreach.App/Assets", Docs = "docs/icon-prototype/final-02a";
if (!Directory.Exists(Assets) || !Directory.Exists(Docs)) throw new("Run this from the repository root.");

// Corners in the 1024 px space of flow-02-variants/02a-lighter-fold.png, fitted to that picture.
// The dark band continues under its neighbours, so no light seam shows where they meet.
(string Color, bool Crease, float[] Points)[] faces =
[
    ("#1C3C74", false, [192, 430.25f, 260, 330, 322.5f, 335, 832, 593.75f, 764, 690, 691, 694.75f]),
    ("#1A3667", true, [192, 430.25f, 260, 330, 322.5f, 335, 356.25f, 352.5f]),
    ("#1A3667", true, [832, 593.75f, 764, 690, 691, 694.75f, 662.5f, 675]),
    ("#00D1FF", false, [426.5f, 102.25f, 819.25f, 283, 682.75f, 380, 426.5f, 261.5f, 192, 430.25f, 192, 267.25f]),
    ("#0088FF", false, [832, 593.75f, 832, 767.75f, 597.5f, 921.5f, 204.75f, 741.25f, 341, 644, 597.5f, 762.5f]),
];
const float CenterX = 512, CenterY = 511.9f, MarkWidth = 640, CornerShare = .22f;

// Width of the S in whole pixels, so that its two upright edges stay sharp. Small sizes get a larger S.
Dictionary<int, int> hinted = new()
{
    [16] = 10, [20] = 14, [24] = 16, [30] = 20, [32] = 20, [36] = 22, [40] = 24, [48] = 28, [60] = 34, [64] = 38, [72] = 42, [80] = 46, [96] = 56,
};

void DrawMark(SKCanvas canvas, float center, float width, bool creases)
{
    canvas.Save();
    canvas.Translate(center, center);
    canvas.Scale(width / MarkWidth);
    canvas.Translate(-CenterX, -CenterY);
    foreach (var (color, crease, p) in faces)
    {
        if (crease && !creases) continue;
        using var path = new SKPath();
        path.AddPoly([.. p.Chunk(2).Select(c => new SKPoint(c[0], c[1]))]);
        using var paint = new SKPaint { Color = SKColor.Parse(color), IsAntialias = true };
        canvas.DrawPath(path, paint);
    }
    canvas.Restore();
}

// The white tile keeps the dark band readable on dark taskbars. The thin edge keeps the tile visible on white.
SKBitmap Tile(int size, bool mac = false)
{
    var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
    using var canvas = new SKCanvas(bitmap);
    canvas.Clear(SKColors.Transparent);
    var margin = mac ? size * 100f / 1024 : 0;
    var side = size - 2 * margin;
    var rect = new SKRect(margin, margin, size - margin, size - margin);
    using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
    if (mac) white.ImageFilter = SKImageFilter.CreateDropShadow(0, size * .01f, size * .012f, size * .012f, new SKColor(0, 0, 0, 70));
    canvas.DrawRoundRect(rect, side * CornerShare, side * CornerShare, white);
    var line = Math.Max(1, side / 128);
    rect.Inflate(-line / 2, -line / 2);
    using var edge = new SKPaint { Color = new SKColor(0x1C, 0x3C, 0x74, 46), IsAntialias = true, IsStroke = true, StrokeWidth = line };
    canvas.DrawRoundRect(rect, side * CornerShare - line / 2, side * CornerShare - line / 2, edge);
    DrawMark(canvas, size / 2f, !mac && hinted.TryGetValue(size, out var w) ? w : side * .585f, size >= 48);
    canvas.Flush();
    return bitmap;
}

byte[] Png(SKBitmap b) { using var data = b.Encode(SKEncodedImageFormat.Png, 100); return data.ToArray(); }

byte[] Dib(SKBitmap b)
{
    int n = b.Width, maskRow = (n + 31) / 32 * 4;
    using var stream = new MemoryStream();
    using var w = new BinaryWriter(stream);
    w.Write(40); w.Write(n); w.Write(n * 2); w.Write((short)1); w.Write((short)32); w.Write(0); w.Write(n * n * 4 + maskRow * n);
    w.Write(0L); w.Write(0L);
    for (var y = n - 1; y >= 0; y--)
        for (var x = 0; x < n; x++) { var c = b.GetPixel(x, y); w.Write(c.Blue); w.Write(c.Green); w.Write(c.Red); w.Write(c.Alpha); }
    for (var y = n - 1; y >= 0; y--)
    {
        var row = new byte[maskRow];
        for (var x = 0; x < n; x++) if (b.GetPixel(x, y).Alpha == 0) row[x / 8] |= (byte)(0x80 >> (x % 8));
        w.Write(row);
    }
    return stream.ToArray();
}

int[] sizes = [16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 128, 256];
using (var file = File.Create($"{Assets}/skyreach.ico"))
using (var w = new BinaryWriter(file))
{
    var frames = sizes.Select(s => { using var b = Tile(s); return s == 256 ? Png(b) : Dib(b); }).ToArray();
    w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
    var offset = 6 + 16 * sizes.Length;
    for (var i = 0; i < sizes.Length; i++)
    {
        w.Write((byte)sizes[i]); w.Write((byte)sizes[i]); w.Write((short)0); w.Write((short)1); w.Write((short)32); // 256 is stored as 0
        w.Write(frames[i].Length); w.Write(offset);
        offset += frames[i].Length;
    }
    foreach (var frame in frames) w.Write(frame);
}
using (var b = Tile(512)) File.WriteAllBytes($"{Assets}/skyreach.png", Png(b));

(string Type, int Size)[] slots = [("icp4", 16), ("ic11", 32), ("icp5", 32), ("ic12", 64), ("ic07", 128), ("ic13", 256), ("ic08", 256), ("ic14", 512), ("ic09", 512), ("ic10", 1024)];
using (var stream = new MemoryStream())
{
    void BigEndian(int value) { var b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, value); stream.Write(b); }
    var parts = slots.Select(s => { using var b = Tile(s.Size, mac: true); return (s.Type, Data: Png(b)); }).ToArray();
    stream.Write("icns"u8); BigEndian(8 + parts.Sum(p => 8 + p.Data.Length));
    foreach (var (type, data) in parts) { stream.Write(System.Text.Encoding.ASCII.GetBytes(type)); BigEndian(8 + data.Length); stream.Write(data); }
    File.WriteAllBytes($"{Assets}/skyreach.icns", stream.ToArray());
}

string N(float v) => v.ToString(CultureInfo.InvariantCulture);
var shapes = string.Join("\n", faces.Select(f => $"  <polygon fill=\"{f.Color}\" points=\"{string.Join(" ", f.Points.Chunk(2).Select(c => $"{N(c[0])},{N(c[1])}"))}\"/>"));
const string Head = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 1024 1024\">\n";
File.WriteAllText($"{Docs}/skyreach-mark.svg", $"{Head}{shapes}\n</svg>\n");
var scale = 1024 * .585f / MarkWidth;
File.WriteAllText($"{Docs}/skyreach-tile.svg",
    $"{Head}<rect width=\"1024\" height=\"1024\" rx=\"{N(1024 * CornerShare)}\" fill=\"#fff\"/>\n" +
    $"<rect x=\"4\" y=\"4\" width=\"1016\" height=\"1016\" rx=\"{N(1024 * CornerShare - 4)}\" fill=\"none\" stroke=\"#1C3C74\" stroke-opacity=\".18\" stroke-width=\"8\"/>\n" +
    $"<g transform=\"translate(512 512) scale({N(scale)}) translate({N(-CenterX)} {N(-CenterY)})\">\n{shapes}\n</g>\n</svg>\n");

// Compare the redrawn mark with the chosen picture. Only its soft edges may differ.
using (var original = SKBitmap.Decode("docs/icon-prototype/flow-02-variants/02a-lighter-fold.png"))
using (var redrawn = new SKBitmap(new SKImageInfo(1024, 1024, SKColorType.Bgra8888, SKAlphaType.Premul)))
{
    using (var canvas = new SKCanvas(redrawn)) { canvas.Clear(SKColors.White); canvas.Translate(0, CenterY - 512); DrawMark(canvas, 512, MarkWidth, true); }
    int Off(int x, int y, int x2, int y2) { var a = original.GetPixel(x, y); var b = redrawn.GetPixel(x2, y2); return Math.Max(Math.Abs(a.Red - b.Red), Math.Max(Math.Abs(a.Green - b.Green), Math.Abs(a.Blue - b.Blue))); }
    int differs = 0, moved = 0;
    for (var y = 2; y < 1022; y++)
        for (var x = 2; x < 1022; x++)
        {
            if (Off(x, y, x, y) <= 24) continue;
            differs++;
            // The original has soft, slightly tinted edges. Away from an edge of the vector nothing may differ.
            var near = false;
            for (var dy = -2; dy <= 2 && !near; dy++) for (var dx = -2; dx <= 2 && !near; dx++) near = redrawn.GetPixel(x + dx, y + dy) != redrawn.GetPixel(x, y);
            if (!near) moved++;
        }
    Console.WriteLine($"Original against vector: {differs} pixels differ, {moved} of them more than 2 px from an edge (of {1024 * 1024}).");
}

// The check sheet reads the frames back from the finished ICO: actual size, then enlarged.
var ico = File.ReadAllBytes($"{Assets}/skyreach.ico");
SKBitmap Frame(int index)
{
    int start = BitConverter.ToInt32(ico, 6 + 16 * index + 12), length = BitConverter.ToInt32(ico, 6 + 16 * index + 8), n = sizes[index];
    if (n == 256) return SKBitmap.Decode(ico.AsSpan(start, length).ToArray());
    var b = new SKBitmap(new SKImageInfo(n, n, SKColorType.Bgra8888, SKAlphaType.Unpremul));
    for (var y = 0; y < n; y++) for (var x = 0; x < n; x++) { var p = start + 40 + ((n - 1 - y) * n + x) * 4; b.SetPixel(x, y, new SKColor(ico[p + 2], ico[p + 1], ico[p], ico[p + 3])); }
    return b;
}
using (var sheet = new SKBitmap(1200, 900))
{
    using var canvas = new SKCanvas(sheet);
    foreach (var (color, top) in new[] { ("#F3F3F3", 0), ("#1C1C1C", 450) })
    {
        using var back = new SKPaint { Color = SKColor.Parse(color) };
        canvas.DrawRect(0, top, 1200, 450, back);
        float x = 20;
        for (var i = 0; i < sizes.Length; i++) { using var f = Frame(i); if (sizes[i] > 128) continue; canvas.DrawBitmap(f, x, top + 20); x += sizes[i] + 16; }
        x = 20;
        for (var i = 0; i < 5; i++) if (sizes[i] != 30)
        {
            using var f = Frame(i); using var image = SKImage.FromBitmap(f);
            canvas.DrawImage(image, SKRect.Create(x, top + 165, sizes[i] * 8, sizes[i] * 8), new SKSamplingOptions(SKFilterMode.Nearest)); x += sizes[i] * 8 + 24;
        }
        using var large = Frame(sizes.Length - 1); canvas.DrawBitmap(large, 930, top + 165);
    }
    File.WriteAllBytes($"{Docs}/check-sheet.png", Png(sheet));
}

using System.Text.Json;

namespace Skyreach.Core.Pets;

/// <summary>A Codex-format pet. Logical frames are 192×208 even on Skyreach's optional 3× sheets.</summary>
public sealed record PetInfo(string Directory, string DisplayName, string SpritesheetPath, int SpriteVersion)
{
    public const int FrameWidth = 192;
    public const int FrameHeight = 208;
    public int Rows => SpriteVersion == 2 ? 11 : 9;

    public (int Width, int Height) FramePixels(int sheetWidth, int sheetHeight)
    {
        // Only opt into 3× for a complete matching grid. Preserve legacy crops on nonstandard sheets.
        return sheetWidth == 8 * FrameWidth * 3 && sheetHeight == Rows * FrameHeight * 3
            ? (FrameWidth * 3, FrameHeight * 3)
            : (FrameWidth, FrameHeight);
    }
}

/// <summary>Animation rows and per-frame durations, in milliseconds.</summary>
public static class PetAnimations
{
    public static readonly IReadOnlyDictionary<string, (int Row, int[] Durations)> All = new Dictionary<string, (int, int[])>
    {
        ["idle"] = (0, [280, 110, 110, 140, 140, 320]),
        ["running-right"] = (1, [120, 120, 120, 120, 120, 120, 120, 220]),
        ["running-left"] = (2, [120, 120, 120, 120, 120, 120, 120, 220]),
        ["waving"] = (3, [140, 140, 140, 280]),
        ["jumping"] = (4, [140, 140, 140, 140, 280]),
        ["failed"] = (5, [140, 140, 140, 140, 140, 140, 140, 240]),
        ["waiting"] = (6, [150, 150, 150, 150, 150, 260]),
        ["running"] = (7, [120, 120, 120, 120, 120, 220]),
        ["review"] = (8, [150, 150, 150, 150, 150, 280]),
    };
}

public static class PetCatalog
{
    public const string DefaultPetFolder = "skyreach-navigator";

    public static string DefaultPetDirectory => Path.Combine(AppPaths.BundledPetsDirectory, DefaultPetFolder);

    public static IReadOnlyList<PetInfo> Available()
    {
        var pets = new List<PetInfo>();
        if (Load(DefaultPetDirectory) is { } bundled) pets.Add(bundled);
        var root = AppPaths.DownloadedPetsDirectory;
        if (Directory.Exists(root))
            foreach (var folder in Directory.GetDirectories(root).Order())
                if (Load(folder) is { } pet) pets.Add(pet);
        return pets;
    }

    public static PetInfo? LoadSelected(string? path)
    {
        // An in-place upgrade can leave obsolete files beside the executable. Only the
        // current default belongs there. A user-installed pet may have the same old name.
        if (!string.IsNullOrWhiteSpace(path) && Load(path) is { } pet &&
            (string.Equals(pet.Directory, DefaultPetDirectory, StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(pet.Directory)),
                AppPaths.BundledPetsDirectory, StringComparison.OrdinalIgnoreCase)))
            return pet;
        return Load(DefaultPetDirectory);
    }

    public static PetInfo? Load(string path)
    {
        var manifest = Directory.Exists(path) ? Path.Combine(path, "pet.json") : path;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifest).TrimStart('﻿'));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var folder = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
            var name = root.TryGetProperty("displayName", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : Path.GetFileName(folder);
            var sheet = root.TryGetProperty("spritesheetPath", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "spritesheet.webp";
            var version = root.TryGetProperty("spriteVersionNumber", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 1;
            if (version is not (1 or 2)) return null;
            var sheetPath = Path.Combine(folder, sheet);
            return File.Exists(sheetPath) ? new PetInfo(folder, name, sheetPath, version) : null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}

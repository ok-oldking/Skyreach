namespace Skyreach.Tests;

/// <summary>The names of <see cref="Directory.CreateTempSubdirectory"/> can end in .key or .pfx, and then Skyreach rightly treats every command
/// in the folder as one about credentials.</summary>
internal static class TestFolders
{
    /// <summary>A new folder whose name has no extension.</summary>
    public static DirectoryInfo Create(string prefix) => Make(prefix + Hex(12));

    /// <summary>A new folder with a name like one of <see cref="Directory.CreateTempSubdirectory"/>, in letters that spell no kind of key file.</summary>
    public static DirectoryInfo Random(string prefix) => Make(prefix + Hex(8) + "." + Hex(3));

    private static DirectoryInfo Make(string name) => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), name));
    private static string Hex(int length) => Guid.NewGuid().ToString("N")[..length];
}

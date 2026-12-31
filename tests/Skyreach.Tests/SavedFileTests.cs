using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class SavedFileTests
{
    [Fact]
    public void AFileThatSomebodyReadsRightNowIsSavedAllTheSame()
    {
        var folder = Directory.CreateTempSubdirectory("skyreach-saved-");
        try
        {
            var path = Path.Combine(folder.FullName, "state.json");
            Assert.True(SavedFile.Write(path, new[] { "old" }));
            var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var tries = 0;
            Assert.True(SavedFile.Write(path, new[] { "new" }, wait: () => { if (++tries == 3) reader.Dispose(); }));
            Assert.Equal(3, tries);
            Assert.Equal(["new"], SavedFile.Read<string[]>(path)!);
        }
        finally { folder.Delete(true); }
    }
}

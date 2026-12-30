using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class SavedFileTests
{
    [Fact]
    public async Task AFileThatSomebodyReadsRightNowIsSavedAllTheSame()
    {
        var folder = Directory.CreateTempSubdirectory("skyreach-saved-");
        try
        {
            var path = Path.Combine(folder.FullName, "state.json");
            Assert.True(SavedFile.Write(path, new[] { "old" }));
            var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var done = Task.Run(async () =>
            {
                await Task.Delay(30);
                reader.Dispose();
            });
            Assert.True(SavedFile.Write(path, new[] { "new" }));
            await done;
            Assert.Equal(["new"], SavedFile.Read<string[]>(path)!);
        }
        finally { folder.Delete(true); }
    }
}

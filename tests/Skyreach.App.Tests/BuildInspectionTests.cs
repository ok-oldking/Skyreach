using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Platform.Windows;

namespace Skyreach.App.Tests;

public sealed class BuildInspectionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-inspection-");
    public void Dispose() => _root.Delete(true);

    [Theory]
    [InlineData("unchanged")]
    [InlineData("replaced")]
    [InlineData("busy")]
    [InlineData("junction")]
    [InlineData("nested repository")]
    [InlineData("added file")]
    [InlineData("read only")]
    public void ApprovalInspectsTheSameDirectoryAndItsTreeWithoutRemovingFiles(string scenario)
    {
        var folder = _root.FullName;
        Directory.CreateDirectory(Path.Combine(folder, ".cache"));
        const string path = @".cache\build-53111680637";
        var directory = Path.Combine(folder, path);
        string Command(string script) => $"\"{LocalTestOperation.Shells[0].Replace("\\", "\\\\")}\" -NoProfile -Command '{script}'";
        JsonElement Item(bool completed) => JsonSerializer.SerializeToElement(new
        {
            id = "created", type = "commandExecution", cwd = folder, exitCode = 0,
            command = Command($"New-Item -ItemType Directory -Path {path}"), status = completed ? "completed" : "inProgress"
        });
        using var builds = new TemporaryBuilds(folder, BuildOutputHandles.Inspect);
        builds.Observe(Item(false), false);
        Directory.CreateDirectory(directory);
        builds.Observe(Item(true), true);
        var file = Path.Combine(directory, "a.txt");
        File.WriteAllText(file, "fixture");
        var request = new CodexCommandReview(JsonSerializer.SerializeToElement(1), JsonSerializer.SerializeToElement(new
        {
            threadId = "child", turnId = "own", itemId = "cleanup", cwd = folder,
            command = Command($"Remove-Item -LiteralPath {path} -Recurse -Force")
        })) { Builds = builds };
        var first = SafeCommand.Check(request, folder);
        Assert.NotNull(first.Build);
        using var busy = scenario == "busy" ? File.OpenWrite(file) : null;
        if (scenario == "nested repository") Directory.CreateDirectory(Path.Combine(directory, ".git"));
        if (scenario == "added file") File.WriteAllText(Path.Combine(directory, "other.txt"), "other");
        if (scenario == "replaced")
        {
            Directory.Move(directory, directory + "-old");
            Directory.CreateDirectory(directory);
        }
        if (scenario == "junction")
        {
            var link = Path.Combine(directory, "link");
            using var junction = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                $"/d /c mklink /J \"{link}\" \"{_root.CreateSubdirectory("outside").FullName}\"")
                { CreateNoWindow = true, RedirectStandardOutput = true })!;
            junction.WaitForExit();
            Assert.Equal(0, junction.ExitCode);
            try
            {
                Assert.Equal(CommandConcern.Deleting, SafeCommand.Check(request, folder).Concern);
                Assert.True(Directory.Exists(link));
            }
            finally { Directory.Delete(link); }
            return;
        }
        var second = SafeCommand.Check(request, folder, scenario == "read only");
        Assert.Equal(scenario == "unchanged", first.Build == second.Build);
        Assert.Equal(scenario is "unchanged" or "added file", second.Concern == CommandConcern.None);
        Assert.True(File.Exists(scenario == "replaced" ? Path.Combine(directory + "-old", "a.txt") : file));
    }
}

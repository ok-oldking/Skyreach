using LiveAI.Core.Chat;

namespace LiveAI.Tests;

public sealed class CodexCliTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("liveai-codex-cli-");
    public void Dispose() => _root.Delete(recursive: true);

    private string Add(string folder, params string[] files)
    {
        var path = Directory.CreateDirectory(Path.Combine(_root.FullName, folder)).FullName;
        foreach (var file in files) File.WriteAllText(Path.Combine(path, file), "");
        return path;
    }

    [Fact]
    public void ProgramsOfDesktopAppsAreNeverUsed()
    {
        var installer = Add(@"Programs\OpenAI\Codex\bin", "codex.exe");
        var npm = Add("npm", "codex", "codex.cmd");
        string[] apps = [Add(@"OpenAI\Codex\bin\abc", "codex.exe"), Add(@"Microsoft\WindowsApps", "codex.exe"), Add(@"Program Files\WindowsApps\OpenAI.Codex_26\app\resources", "codex.exe")];
        var found = CodexCli.Installed(_root.FullName, string.Join(';', [.. apps, "relative", $"\"{npm}\"", npm]));
        Assert.Equal([Path.Combine(installer, "codex.exe"), Path.Combine(npm, "codex.cmd")], found);
    }

    [Theory]
    [InlineData("codex-cli 0.180.0", "0.180.0")]
    [InlineData("codex-cli 0.179.0-alpha.3", "0.179.0")]
    [InlineData("not a version", null)]
    [InlineData(null, null)]
    public void ReadsTheVersion(string? output, string? version) => Assert.Equal(version, CodexCli.Version(output)?.ToString());

    [Fact]
    public async Task TheNewestOneWins() =>
        Assert.Equal("b", await CodexCli.FindAsync(["a", "b", "c", "d"], file => Task.FromResult(file switch { "a" => "0.179.0", "b" => "0.181.1", "c" => "0.181.1", _ => null })));

    [Theory]
    [InlineData(CodexCli.Missing)]
    [InlineData(CodexCli.TooOld, "codex-cli 0.167.1")]
    [InlineData(CodexCli.Unusable, "")]
    public async Task SaysWhetherItIsMissingTooOldOrBroken(string error, params string[] versions) =>
        Assert.Equal(error, (await Assert.ThrowsAsync<CodexAppServerException>(() => CodexCli.FindAsync(versions, v => Task.FromResult<string?>(v)))).Message);
}

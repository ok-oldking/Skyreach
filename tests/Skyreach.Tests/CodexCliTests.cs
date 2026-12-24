using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class CodexCliTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-codex-cli-");
    public void Dispose() => _root.Delete(recursive: true);

    private string Add(string folder, params string[] files)
    {
        var path = Directory.CreateDirectory(Path.Combine(_root.FullName, folder)).FullName;
        foreach (var file in files) File.WriteAllText(Path.Combine(path, file), "");
        return path;
    }

    [Fact]
    public void FindsWhatTheUserInstalledWithoutOldCopiesAndLinksOfDesktop()
    {
        var installer = Add(@"Programs\OpenAI\Codex\bin", "codex.exe");
        var npm = Add("npm", "codex", "codex.cmd");
        string[] apps = [Add(@"OpenAI\Codex\bin\abc", "codex.exe"), Add(@"Microsoft\WindowsApps", "codex.exe"), Add(@"Program Files\WindowsApps\OpenAI.Codex_26\app\resources", "codex.exe")];
        var found = CodexCli.Installed(_root.FullName, string.Join(';', [.. apps, "relative", $"\"{npm}\"", npm]));
        Assert.Equal([Path.Combine(installer, "codex.exe"), Path.Combine(npm, "codex.cmd")], found);
    }

    [Theory]
    [InlineData("codex-cli 0.180.0", "0.180.0")]
    [InlineData("codex-cli 0.180.0-alpha.5", "0.180.0-alpha.5")]
    [InlineData("codex-cli 0.179.0-alpha.5.1\n", "0.179.0-alpha.5.1")]
    [InlineData("not a version", null)]
    [InlineData(null, null)]
    public void ReadsTheVersion(string? output, string? version) => Assert.Equal(version, CodexCli.Version(output)?.ToString());

    [Fact]
    public void FindsTheProgramInsideDesktop()
    {
        var old = Add("OpenAI.Codex_1");
        Assert.Null(CodexCli.Bundled([]));
        Assert.Null(CodexCli.Bundled([old]));
        Assert.Equal(Path.Combine(Add(@"OpenAI.Codex_2\app\resources", "codex.exe"), "codex.exe"), CodexCli.Bundled([old, Path.Combine(_root.FullName, "OpenAI.Codex_2")]));
    }

    [Fact]
    public void VersionsAreInOrder()
    {
        string[] order = ["0.167.1", "0.179.0-alpha.5", "0.179.0-alpha.5.1", "0.179.0", "0.179.1", "0.180.0-alpha", "0.180.0-alpha.5", "0.180.0-alpha.10",
            "0.180.0-alpha.beta", "0.180.0-beta.2", "0.180.0", "0.180.1-alpha.1", "1.0.0"];
        for (var i = 0; i < order.Length; i++)
            for (var j = 0; j < order.Length; j++)
                Assert.Equal(i.CompareTo(j), Math.Sign(CodexCli.Version(order[i])!.CompareTo(CodexCli.Version(order[j]))));
    }

    /// <summary>Null: the program is there but does not start. "-": it is not there.</summary>
    [Theory]
    [InlineData("0.167.1", "0.180.0-alpha.5", "desktop")]
    [InlineData("0.180.0", "0.180.0-alpha.5", "own")]
    [InlineData("0.180.0-alpha.10", "0.180.0-alpha.5", "own")]
    [InlineData("0.180.0-alpha.5", "0.180.0-alpha.10", "desktop")]
    [InlineData("0.179.0", "0.180.0-alpha.5", "desktop")]
    [InlineData("0.181.0-alpha.1", "0.180.0", "own")]
    [InlineData("0.180.0", "0.180.0", "own")]
    [InlineData("-", "0.180.0-alpha.5", "desktop")]
    [InlineData("0.180.0", "-", "own")]
    [InlineData(null, "0.180.0-alpha.5", "desktop")]
    [InlineData("0.179.0-alpha.5.1", null, "own")]
    public async Task TheNewerOfTheUsersAndDesktopsIsUsed(string? own, string? desktop, string used)
    {
        var versions = new Dictionary<string, string?> { ["own"] = own, ["desktop"] = desktop }.Where(v => v.Value != "-").ToDictionary();
        Assert.Equal(used, await CodexCli.FindAsync([.. versions.Keys], file => Task.FromResult(versions[file])));
    }

    [Fact]
    public async Task TheNewestOneWins() =>
        Assert.Equal("b", await CodexCli.FindAsync(["a", "b", "c", "d"], file => Task.FromResult(file switch { "a" => "0.179.0", "b" => "0.181.1", "c" => "0.181.1", _ => null })));

    [Theory]
    [InlineData(CodexCli.Missing)]
    [InlineData(CodexCli.TooOld, "codex-cli 0.167.1")]
    [InlineData(CodexCli.TooOld, "codex-cli 0.167.1", "codex-cli 0.178.0-alpha.9")]
    [InlineData(CodexCli.Unusable, "")]
    public async Task SaysWhetherItIsMissingTooOldOrBroken(string error, params string[] versions) =>
        Assert.Equal(error, (await Assert.ThrowsAsync<CodexAppServerException>(() => CodexCli.FindAsync(versions, v => Task.FromResult<string?>(v)))).Message);
}

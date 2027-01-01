using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>
/// What builds and tests a project before a merge. Skyreach chooses it from a fixed list by the build files that the main branch has already. Nothing that a task answers or has on
/// its own branch takes part in that, and no text from a file ever becomes a part of the command, apart from plain file names.
/// </summary>
/// <param name="Folder">Where it runs, from the top of the repository, or "".</param>
/// <param name="Key">Stands for this command in this folder of this repository. A merge remembers which one it passed.</param>
internal sealed partial record ProjectCheck(string Command, string Folder, string Key)
{
    private const int Deepest = 3;
    // A script with the ending .cmd ends the one that starts it, unless that says "call". Then the tests after an installation would never run, and it would look like a success.
    private static readonly string Call = OperatingSystem.IsWindows() ? "call " : "";
    private static readonly string Alone = OperatingSystem.IsWindows() ? "set \"CI=true\" && " : "export CI=true && ";

    [GeneratedRegex(@"^\w[\w .\-]*$")] private static partial Regex PlainName();

    /// <summary>The check for the project as it is in <paramref name="commit"/>, or null when Skyreach does not know one for certain.</summary>
    public static async Task<ProjectCheck?> FindAsync(string repo, string top, string commit, CancellationToken token)
    {
        var files = (await RepoWorktrees.MustAsync(top, token, "ls-tree", "-r", "-z", "--name-only", commit)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var folders = files.Select(f => (Folder: f.LastIndexOf('/') is var at && at < 0 ? "" : f[..at], Name: f[(f.LastIndexOf('/') + 1)..])).Where(f => !f.Folder.Split('/').Contains("node_modules"))
            .GroupBy(f => f.Folder, f => f.Name).GroupBy(g => g.Key.Length == 0 ? 0 : g.Key.Count(c => c == '/') + 1).Where(d => d.Key <= Deepest).OrderBy(d => d.Key);
        foreach (var depth in folders)
        {
            List<(string Folder, string Command)> found = [];
            foreach (var folder in depth)
                if (await CommandAsync(folder.Key, folder.ToHashSet(StringComparer.Ordinal)) is { } command) found.Add((folder.Key, command));
            // Several projects side by side: checking only one of them would say too little.
            if (found.Count > 1 || found is [{ Command: "" }]) return null;
            if (found is [var only])
                return new(only.Command, only.Folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"auto\n{repo.ToUpperInvariant()}\n{only.Folder}\n{only.Command}"))));
        }
        return null;

        // Null when nothing is to be built here, and "" when it is not clear how.
        async Task<string?> CommandAsync(string folder, HashSet<string> names)
        {
            List<string> steps = [];
            foreach (var endings in new string[][] { [".slnx"], [".sln"], [".csproj", ".fsproj", ".vbproj"] })
            {
                var projects = names.Where(n => endings.Contains(Path.GetExtension(n).ToLowerInvariant())).ToList();
                if (projects.Count == 0) continue;
                if (projects is not [var project] || !PlainName().IsMatch(project)) return "";
                steps.Add($"dotnet build \"{project}\" && dotnet test \"{project}\" --no-build");
                break;
            }
            if (names.Contains("package.json"))
            {
                var scripts = await ScriptsAsync(top, commit, folder.Length == 0 ? "package.json" : folder + "/package.json", token);
                var runs = new[] { "build", "test" }.Where(s => scripts.TryGetValue(s, out var text) && !text.Contains("no test specified", StringComparison.Ordinal)).ToList();
                if (runs.Count > 0)
                {
                    var (tool, install) = names.Contains("pnpm-lock.yaml") ? ("pnpm", "install --frozen-lockfile") : names.Contains("yarn.lock") ? ("yarn", "install --frozen-lockfile")
                        : names.Contains("bun.lock") || names.Contains("bun.lockb") ? ("bun", "install --frozen-lockfile")
                        : ("npm", names.Contains("package-lock.json") || names.Contains("npm-shrinkwrap.json") ? "ci" : "install --no-package-lock");
                    steps.Add(Alone + string.Join(" && ", runs.Select(r => $"{tool} run {r}").Prepend($"{tool} {install}").Select(s => Call + s)));
                }
            }
            if (names.Contains("Cargo.toml")) steps.Add("cargo test --workspace");
            if (names.Contains("go.mod")) steps.Add("go build ./... && go test ./...");
            var gradle = OperatingSystem.IsWindows() ? "gradlew.bat" : "gradlew";
            if (names.Contains(gradle)) steps.Add($"{Call}{(OperatingSystem.IsWindows() ? ".\\" : "sh ./")}{gradle} --no-daemon build");
            else if (names.Contains("pom.xml")) steps.Add(Call + "mvn -B test");
            return steps.Count == 0 ? null : string.Join(" && ", steps);
        }
    }

    /// <summary>The scripts of a package.json in a commit, or none when it cannot be read.</summary>
    internal static async Task<Dictionary<string, string>> ScriptsAsync(string top, string commit, string file, CancellationToken token)
    {
        if (await RepoWorktrees.GitAsync(top, token, "cat-file", "blob", $"{commit}:{file}") is not (0, var text, _)) return [];
        try
        {
            using var json = JsonDocument.Parse(text.TrimStart('\uFEFF'));
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object
                ? scripts.EnumerateObject().Where(s => s.Value.ValueKind == JsonValueKind.String).DistinctBy(s => s.Name).ToDictionary(s => s.Name, s => s.Value.GetString()!) : [];
        }
        catch (JsonException) { return []; }
    }

    /// <summary>Text and pictures. A project without a check that Skyreach knows can take these without one.</summary>
    internal static bool IsDocument(string file) => Path.GetExtension(file).ToLowerInvariant() is ".md" or ".txt" or ".rst" or ".adoc" or ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".pdf"
        && !Path.GetFileName(file).Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(file).StartsWith("requirements", StringComparison.OrdinalIgnoreCase);
}

using System.Text.Json;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>Only the destination is visible to the chat. OK-Script secrets stay in the selected project's
/// own record. Check the instance again on every request, including session termination.</summary>
internal sealed class McpTarget
{
    public string Url { get; init; } = "";
    public string Program { get; init; } = "";
    public string[] Arguments { get; init; } = [];
    public string Folder { get; init; } = "";
    public int Pid { get; init; }
    public double Started { get; init; }
    public string? Bearer { get; set; }
    internal McpTarget Copy() => (McpTarget)MemberwiseClone();
    internal string Label => Program.Length != 0 ? Path.GetFileName(Program) : Pid > 0 ? $"{Url} PID {Pid}" : Url;

    internal bool CanEnterToken => Pid == 0 && Url.Length != 0 &&
        (new Uri(Url).Scheme == "https" || Loopback(new Uri(Url)));

    private static bool Loopback(Uri uri) => uri.Host is "127.0.0.1" or "[::1]" or "localhost";
    internal string Preview => Program.Length != 0
        ? $"{CliProcess.CommandLine(CliProcess.Command(Program, Folder, Arguments))}\n{Folder}"
        : Pid > 0 ? $"{Url}   PID {Pid}\n{Folder}" : Url;

    private static bool Safe(string value) => value.Length <= 4096 && !value.Any(c =>
        char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);
    private static string Local(string path)
    {
        if (!Safe(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//")
            || OperatingSystem.IsWindows() && !char.IsAsciiLetter(path[0])) throw new ArgumentException();
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    internal static McpTarget Parse(JsonElement args)
    {
        var url = args.Str("url");
        if (url.Length > 0)
        {
            if (args.Str("command").Length != 0 || args.Str("project").Length != 0 ||
                url.Length > 512 || !Safe(url) || url.IndexOfAny(['?', '#', '@', '\\']) >= 0 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0 || uri.Port < 1 || uri.Host.Length == 0)
                throw new ArgumentException();
            return new() { Url = uri.AbsoluteUri };
        }
        var program = args.Str("command");
        if (args.Str("project").Length != 0 || !Safe(program) || program.Length == 0 || program.Contains('"')) throw new ArgumentException();
        if (Path.GetFileName(program) == program)
        {
            if (OperatingSystem.IsWindows() && !program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) program += ".exe";
            program = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Where(p => Path.IsPathFullyQualified(p) && !p.StartsWith(@"\\")).Select(p => Path.Combine(p, program))
                .FirstOrDefault(File.Exists) ?? throw new ArgumentException();
        }
        program = Local(program);
        var folder = args.Str("cwd").Length > 0 ? Local(args.Str("cwd")) : Path.GetDirectoryName(program)!;
        if (!File.Exists(program) || !Directory.Exists(folder) || OperatingSystem.IsWindows() && !program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || args.Prop("argv").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Array)) throw new ArgumentException();
        var argv = args.Items("argv").Select(a => a.GetString() ?? throw new ArgumentException()).ToArray();
        if (argv.Any(a => !Safe(a)) || argv.Sum(a => a.Length + 1) > 8192 ||
            Regex.IsMatch(string.Join(" ", argv), @"(?i)(bearer\s|--?(?:token|api[-_]?key|password|secret|authorization)\b|://[^/ ]+@)"))
            throw new ArgumentException();
        return new() { Program = program, Folder = folder, Arguments = argv };
    }

    internal static string Project(string path) => Local(path);
    internal static bool ValidToken(string value) => value.Length is > 0 and <= 4096 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || "-._~+/=".Contains(c));

    private static string DirectoryOf(string project) => Path.Combine(project, "logs", "mcp", "connections");

    internal static IEnumerable<McpTarget> Instances(string project, Func<int, double, int, bool> owns)
    {
        var dir = DirectoryOf(project);
        if (!Directory.Exists(dir)) yield break;
        foreach (var file in Directory.EnumerateFiles(dir, "*-*.json").Take(512))
            if (Read(file, project, owns) is { } target) yield return target;
    }

    private static McpTarget? Read(string path, string project, Func<int, double, int, bool> owns)
    {
        try
        {
            if (new FileInfo(path) is not { Length: > 0 and <= 16384, LinkTarget: null }) return null;
            var record = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(path));
            var url = record.Str("url");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Port < 1 || url != $"http://127.0.0.1:{uri.Port}/mcp"
                || !record.Prop("pid").TryGetInt32(out var pid) || pid <= 0 || record.Num("process_start_time") is not > 0
                || Path.GetFileName(path) != $"{pid}-{uri.Port}.json" || !ValidToken(record.Str("token"))
                || !Local(record.Str("project_directory")).Equals(project, StringComparison.OrdinalIgnoreCase)) return null;
            var started = record.Num("process_start_time")!.Value;
            if (!owns(pid, started, uri.Port)) return null;
            return new() { Url = url, Pid = pid, Started = started, Folder = project, Bearer = record.Str("token") };
        }
        catch (Exception) { return null; } // Missing, stale, inaccessible or malformed. Never log the record.
    }

    internal McpTransport Open(Func<int, double, int, bool> owns)
    {
        if (Program.Length != 0) return new(Program, Folder, Arguments);
        var uri = new Uri(Url);
        if (Pid == 0) return new(uri, Bearer, null);
        var file = Path.Combine(DirectoryOf(Folder), $"{Pid}-{uri.Port}.json");
        var record = Read(file, Folder, owns);
        if (record == null || record.Started != Started || record.Url != Url) throw new InvalidDataException();
        return new(uri, record.Bearer, () => owns(Pid, Started, uri.Port));
    }
}

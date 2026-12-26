using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

/// <summary>
/// One Codex sign-in with a Codex home of its own: its config.toml, its sign-in, its chats and its limits. Skyreach never changes
/// which one Codex itself uses. It only starts its own Codex processes with the home of the account that a chat or task belongs to.
/// </summary>
/// <param name="Id">"" for the default one, which is what Codex uses without Skyreach.</param>
public sealed partial record CodexAccount(string Id, string Name, string Home)
{
    public const string Prefix = "codex@";
    public bool IsDefault => Id.Length == 0;
    /// <summary>What tasks, schedules and limits call it: "codex" for the default account, otherwise "codex@id".</summary>
    public string App => IsDefault ? AgentTasks.Codex : Prefix + Id;
    /// <summary>The model provider that its config.toml chooses, or "" for OpenAI's own.</summary>
    public string Provider { get; init; } = "";
    /// <summary>The environment variable that its provider reads the key from, or "".</summary>
    public string KeyVariable { get; init; } = "";
    /// <summary>
    /// Whether Codex can tell its remaining limits. Only a ChatGPT sign-in has them. A provider with an API key reports none, so how much is
    /// left is unknown: neither nothing nor unlimited.
    /// </summary>
    public bool ReportsUsage => Provider is "" or "openai";
}

/// <summary>
/// The Codex accounts on this PC. Besides the default one, each folder <c>%USERPROFILE%\.codex-&lt;id&gt;</c> with a config.toml is one.
/// A key that its provider needs is read from <c>key.dpapi</c> in that folder, encrypted for this Windows user, and only given to the
/// Codex process of that account. It is never written anywhere or logged.
/// </summary>
public static partial class CodexAccounts
{
    /// <summary>Where the folders are looked for. Tests change it, and then call <see cref="Reload"/>.</summary>
    internal static string Profile { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    /// <summary>The home of the default account, or null for what Codex itself takes.</summary>
    internal static string? DefaultHome { get; set; }
    private static readonly AsyncLocal<IReadOnlyList<CodexAccount>?> _scoped = new();
    private static IReadOnlyList<CodexAccount>? _all;
    private static readonly string[] Inherited = ["OPENAI_API_KEY", "OPENAI_BASE_URL", "CODEX_API_KEY"];
    internal const string KeyFile = "key.dpapi";

    /// <summary>The default account first.</summary>
    public static IReadOnlyList<CodexAccount> All => _scoped.Value ?? (_all ??= Discover(Profile, DefaultHome));
    public static CodexAccount Default => All[0];
    internal static void Reload() => _all = null;

    /// <summary>Scopes account discovery to <paramref name="profile"/> for the current async flow so parallel tests stay isolated.</summary>
    internal static IDisposable UseForTest(string profile, string? defaultHome = null)
    {
        var previous = _scoped.Value;
        _scoped.Value = Discover(profile, defaultHome);
        return new Scope(() => _scoped.Value = previous);
    }

    private sealed class Scope(Action restore) : IDisposable { public void Dispose() => restore(); }

    /// <summary>Whether this app is Codex, with any account, also one that is no longer on this PC.</summary>
    public static bool IsCodex(string app) => app == AgentTasks.Codex || app.StartsWith(CodexAccount.Prefix, StringComparison.Ordinal);
    /// <summary>The account of a Codex app, or null for another agent or an account that is gone.</summary>
    public static CodexAccount? Of(string app) => All.FirstOrDefault(a => a.App == app);
    /// <summary>The account with this ID, "" being the default one, or null.</summary>
    public static CodexAccount? Find(string? id) => All.FirstOrDefault(a => a.Id == (id ?? ""));
    /// <summary>"codex@id" whose account is not on this PC.</summary>
    internal static string Missing(string app) => $"The Codex account {app[CodexAccount.Prefix.Length..]} is not set up on this PC. It needs a folder .codex-{app[CodexAccount.Prefix.Length..]} with a config.toml in the user's folder.";

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,31}$")]
    private static partial Regex ValidId();
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex ValidVariable();

    private static IReadOnlyList<CodexAccount> Discover(string profile, string? defaultHome)
    {
        var home = defaultHome ?? (Environment.GetEnvironmentVariable("CODEX_HOME") is { } set && !string.IsNullOrWhiteSpace(set) ? set : Path.Combine(profile, ".codex"));
        var found = new List<CodexAccount> { Read("", "Codex", Path.GetFullPath(home)) };
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(profile, ".codex-*").Order(StringComparer.OrdinalIgnoreCase))
            {
                var id = Path.GetFileName(folder)[".codex-".Length..].ToLowerInvariant();
                if (!ValidId().IsMatch(id) || !File.Exists(Path.Combine(folder, "config.toml")) || found.Any(a => a.Id == id)
                    || Path.GetFullPath(folder).Equals(found[0].Home, StringComparison.OrdinalIgnoreCase)) continue;
                found.Add(Read(id, $"Codex ({id})", Path.GetFullPath(folder)));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return found;
    }

    private static CodexAccount Read(string id, string name, string home)
    {
        var (provider, variable) = ("", "");
        try
        {
            var config = Path.Combine(home, "config.toml");
            if (File.Exists(config)) (provider, variable) = Provider(File.ReadAllLines(config));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return new(id, name, home) { Provider = provider, KeyVariable = ValidVariable().IsMatch(variable) ? variable : "" };
    }

    /// <summary>The model provider that a config.toml chooses at its top, and the variable of its key. Only what Skyreach needs of TOML.</summary>
    internal static (string Provider, string KeyVariable) Provider(IEnumerable<string> lines)
    {
        string provider = "", section = "";
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line[0] == '[')
            {
                section = line.Trim('[', ']', ' ');
                continue;
            }
            var equals = line.IndexOf('=');
            if (equals <= 0) continue;
            var (key, value) = (line[..equals].Trim(), Unquote(line[(equals + 1)..]));
            if (section.Length == 0 && key == "model_provider") provider = value;
            else if (key == "env_key" && section.StartsWith("model_providers.", StringComparison.Ordinal))
                keys[section["model_providers.".Length..].Trim('"', '\'')] = value;
        }
        return (provider, keys.GetValueOrDefault(provider, ""));

        static string Unquote(string value)
        {
            value = value.Trim();
            if (value.Length > 0 && value[0] is '"' or '\'' && value.IndexOf(value[0], 1) is var end && end > 0) return value[1..end];
            var comment = value.IndexOf('#');
            return (comment >= 0 ? value[..comment] : value).Trim();
        }
    }

    /// <summary>Whether this account has the key it needs (or needs none), without decrypting it.</summary>
    internal static bool CanConfigure(CodexAccount account) =>
        account.IsDefault || account.KeyVariable.Length == 0
        || File.Exists(Path.Combine(account.Home, KeyFile))
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(account.KeyVariable));

    /// <summary>
    /// Let a Codex process work with this account. Nothing changes for the default one. Another one gets its own home, none of the
    /// keys that the user's environment has for OpenAI, and the key of its provider.
    /// </summary>
    internal static void Configure(ProcessStartInfo launch, CodexAccount? account)
    {
        if (account is null || account.IsDefault) return;
        launch.Environment["CODEX_HOME"] = account.Home;
        foreach (var name in Inherited) launch.Environment.Remove(name);
        if (account.KeyVariable.Length == 0) return;
        var file = Path.Combine(account.Home, KeyFile);
        if (!File.Exists(file))
        {
            // The user may have the key in the environment instead.
            if (string.IsNullOrEmpty(launch.Environment.TryGetValue(account.KeyVariable, out var set) ? set : null))
                throw new CodexAppServerException($"The Codex account {account.Id} needs its key in {KeyFile} or in {account.KeyVariable}.");
            return;
        }
        launch.Environment[account.KeyVariable] = ReadKey(file) ?? throw new CodexAppServerException($"Skyreach could not read the key of the Codex account {account.Id}.");
    }

    /// <summary>What PowerShell's ConvertFrom-SecureString wrote without a key: the DPAPI blob of the UTF-16 text, as hex. Null when it cannot be read.</summary>
    internal static string? ReadKey(string file)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var hex = File.ReadAllText(file).Trim();
            return Unprotect(Convert.FromHexString(hex)) is { } plain ? Encoding.Unicode.GetString(plain) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException) { return null; }
    }

    [SupportedOSPlatform("windows")]
    private static unsafe byte[]? Unprotect(byte[] data)
    {
        fixed (byte* pointer = data)
        {
            var input = new Blob { Size = data.Length, Data = (nint)pointer };
            if (!CryptUnprotectData(ref input, 0, 0, 0, 0, UiForbidden, out var output)) return null;
            try
            {
                var plain = new byte[output.Size];
                Marshal.Copy(output.Data, plain, 0, output.Size);
                return plain;
            }
            finally
            {
                new Span<byte>((void*)output.Data, output.Size).Clear();
                LocalFree(output.Data);
            }
        }
    }

    private const int UiForbidden = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Size;
        public nint Data;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(ref Blob input, nint description, nint entropy, nint reserved, nint prompt, int flags, out Blob output);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);
}

using System.Diagnostics;
using System.Text.RegularExpressions;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>
/// One Claude Code sign-in with a configuration folder of its own: its credentials, settings, chats, models and limits. Skyreach never
/// changes which folder Claude Code itself uses. It only starts its own Claude Code processes with the folder of the account that a chat
/// or task belongs to.
/// </summary>
/// <param name="Id">"" for the default one, which is what Claude Code uses without Skyreach.</param>
public sealed partial record ClaudeAccount(string Id, string Name, string Home)
{
    public const string Prefix = "claude@";
    public bool IsDefault => Id.Length == 0;
    /// <summary>What tasks, schedules and limits call it: "claude" for the default account, otherwise "claude@id".</summary>
    public string App => IsDefault ? AgentTasks.Claude : Prefix + Id;
    /// <summary>How the user signs in for this account in a terminal.</summary>
    public string SignInCommand => IsDefault
        ? "claude auth login"
        : OperatingSystem.IsWindows()
            ? $"$env:CLAUDE_CONFIG_DIR=\"{Home}\"; claude auth login"
            : $"CLAUDE_CONFIG_DIR=\"{Home}\" claude auth login";
}

/// <summary>
/// The Claude Code accounts on this PC. Besides the default one, each folder <c>%USERPROFILE%\.claude-&lt;id&gt;</c> is discovered as
/// <c>claude@&lt;id&gt;</c>. Project tasks choose between all of them by their quota. The main chat never switches to an additional one by itself.
/// </summary>
public static partial class ClaudeAccounts
{
    /// <summary>Where the folders are looked for. Tests change it, and then call <see cref="Reload"/>.</summary>
    internal static string Profile { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    /// <summary>The configuration folder of the default account, or null for what Claude Code itself takes.</summary>
    internal static string? DefaultHome { get; set; }
    private static readonly AsyncLocal<(string Profile, IReadOnlyList<ClaudeAccount> Accounts)?> _scoped = new();
    private static IReadOnlyList<ClaudeAccount>? _all;

    /// <summary>The default account first.</summary>
    public static IReadOnlyList<ClaudeAccount> All => _scoped.Value?.Accounts ?? (_all ??= Discover(Profile, DefaultHome));
    public static ClaudeAccount Default => All[0];
    internal static void Reload() => _all = null;

    /// <summary>Scopes account discovery to <paramref name="profile"/> for the current async flow so parallel tests stay isolated.</summary>
    internal static IDisposable UseForTest(string profile, string? defaultHome = null)
    {
        var previous = _scoped.Value;
        _scoped.Value = (profile, Discover(profile, defaultHome));
        return new Scope(() => _scoped.Value = previous);
    }

    private sealed class Scope(Action restore) : IDisposable { public void Dispose() => restore(); }

    /// <summary>Whether this app is Claude Code, with any account, also one that is no longer on this PC.</summary>
    public static bool IsClaude(string app) => app == AgentTasks.Claude || app.StartsWith(ClaudeAccount.Prefix, StringComparison.Ordinal);
    /// <summary>Whether this app is an additional <c>claude@&lt;name&gt;</c> account rather than the default <c>claude</c>.</summary>
    public static bool IsSecondary(string app) => app.StartsWith(ClaudeAccount.Prefix, StringComparison.Ordinal);
    /// <summary>The account of a Claude Code app, or null for another agent or an account that is gone.</summary>
    public static ClaudeAccount? Of(string app) => All.FirstOrDefault(a => a.App == app);
    /// <summary>The account with this ID, "" being the default one, or null.</summary>
    public static ClaudeAccount? Find(string? id) => All.FirstOrDefault(a => a.Id == (id ?? ""));

    /// <summary>Represents a configured secondary account ID even when its <c>.claude-&lt;id&gt;</c> folder is missing, so Skyreach keeps the choice and reports the missing folder without falling back.</summary>
    public static ClaudeAccount Unconfigured(string id)
    {
        var normalized = id.Trim().ToLowerInvariant();
        var profile = _scoped.Value?.Profile ?? Profile;
        return new(normalized, $"{ClaudeCodeBackend.Name} ({normalized})", Path.GetFullPath(Path.Combine(profile, $".claude-{normalized}")));
    }

    /// <summary>Whether the configuration folder of a secondary account exists on disk.</summary>
    internal static bool Exists(ClaudeAccount account) => account.IsDefault || Directory.Exists(account.Home);

    /// <summary>"claude@id" whose folder is not on this PC.</summary>
    internal static string Missing(string app)
    {
        var id = app.StartsWith(ClaudeAccount.Prefix, StringComparison.Ordinal) ? app[ClaudeAccount.Prefix.Length..] : app;
        return Localizer.T("The Claude Code account {0} is not set up on this PC. It needs a folder .claude-{0} in the user's folder.", id);
    }

    /// <summary>Clear error when an account is not signed in.</summary>
    internal static string SignedOut(ClaudeAccount? account) => account is null or { IsDefault: true }
        ? ClaudeCli.SignedOut
        : Localizer.T("The Claude Code account {0} is not signed in. Sign in for .claude-{0} with “{1}” and try again.", account.Id, account.SignInCommand);

    internal static bool IsMissingError(string message) =>
        message.StartsWith("The Claude Code account ", StringComparison.Ordinal) && message.Contains(" is not set up on this PC.", StringComparison.Ordinal)
        || message.StartsWith("这台电脑尚未配置 Claude Code 账号 ", StringComparison.Ordinal);

    internal static bool IsSignedOutError(string message) =>
        message == ClaudeCli.SignedOut
        || message.StartsWith("The Claude Code account ", StringComparison.Ordinal) && message.Contains(" is not signed in.", StringComparison.Ordinal)
        || message.StartsWith("Claude Code 账号 ", StringComparison.Ordinal) && message.Contains(" 尚未登录", StringComparison.Ordinal);

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,31}$")]
    private static partial Regex ValidId();

    private static IReadOnlyList<ClaudeAccount> Discover(string profile, string? defaultHome)
    {
        var home = defaultHome ?? (Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { } set && !string.IsNullOrWhiteSpace(set) ? set : Path.Combine(profile, ".claude"));
        var found = new List<ClaudeAccount> { new("", ClaudeCodeBackend.Name, Path.GetFullPath(home)) };
        try
        {
            if (!Directory.Exists(profile)) return found;
            foreach (var folder in Directory.EnumerateDirectories(profile, ".claude-*").Order(StringComparer.OrdinalIgnoreCase))
            {
                var id = Path.GetFileName(folder)[".claude-".Length..].ToLowerInvariant();
                if (!ValidId().IsMatch(id) || found.Any(a => a.Id == id)
                    || Path.GetFullPath(folder).Equals(found[0].Home, StringComparison.OrdinalIgnoreCase)) continue;
                found.Add(new(id, $"{ClaudeCodeBackend.Name} ({id})", Path.GetFullPath(folder)));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return found;
    }

    /// <summary>
    /// Let a Claude Code process work with this account. Nothing changes for the default one. Another one gets its own
    /// <c>CLAUDE_CONFIG_DIR</c> and none of the Claude or Anthropic credentials from the ambient environment.
    /// </summary>
    internal static void Configure(ProcessStartInfo launch, ClaudeAccount? account)
    {
        if (account is null || account.IsDefault) return;
        if (!Directory.Exists(account.Home)) throw new ClaudeError(Missing(account.App));
        foreach (var name in launch.Environment.Keys.Where(k =>
            k.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) || k.StartsWith("ANTHROPIC", StringComparison.OrdinalIgnoreCase)).ToList())
            launch.Environment.Remove(name);
        launch.Environment["CLAUDE_CONFIG_DIR"] = account.Home;
    }
}

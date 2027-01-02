using System.ComponentModel;
using System.Text.Json;
using Skyreach.Core.Chat.Antigravity;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>Whether an agent can be used on this PC.</summary>
public enum AgentReadiness { Ready, SignedOut, Missing, TooOld, Unusable, Unknown }

/// <summary>What the user needs to know and do before an agent can run Skyreach's main chat.</summary>
/// <param name="Program">The program that Skyreach starts, by its own name.</param>
/// <param name="SignIn">The command that signs in.</param>
/// <param name="Guide">The page of its maker about installing it.</param>
/// <param name="CheckAsync">Looks for the program and asks it whether it is signed in. No chat is touched and no model is asked.</param>
public sealed record AgentSetup(string Program, string SignIn, string Guide, Func<CancellationToken, Task<AgentReadiness>> CheckAsync)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    public static AgentSetup Codex { get; } = CodexOf(null);

    internal static AgentSetup CodexOf(CodexAccount? account) => new("Codex CLI", "codex login", "https://developers.openai.com/codex/cli", token => Try(async () =>
    {
        string exe;
        try { exe = await CodexCli.FindAsync(token); }
        catch (CodexAppServerException error)
        {
            return error.Message switch
            {
                CodexCli.Missing => AgentReadiness.Missing,
                CodexCli.TooOld => AgentReadiness.TooOld,
                CodexCli.Unusable => AgentReadiness.Unusable,
                _ => AgentReadiness.Unknown
            };
        }
        if (account == null) return ByExitCode(await Ask(exe, token, "login", "status"));
        // A secondary home has its own login. A custom provider uses its configured key instead.
        if (!account.ReportsUsage) return CodexAccounts.CanConfigure(account) ? AgentReadiness.Ready : AgentReadiness.SignedOut;
        var command = CliProcess.Command(exe, Path.GetTempPath(), "login", "status");
        command.Environment["CODEX_HOME"] = account.Home;
        return ByExitCode(await CliProcess.RunAsync(command, Limit, token));
    }, token));

    public static AgentSetup ClaudeCode { get; } = ClaudeOf(null);

    public static AgentSetup ClaudeOf(ClaudeAccount? account) => account is null or { IsDefault: true }
        ? new("Claude Code CLI", "claude auth login", "https://code.claude.com/docs/en/setup", token => Try(async () =>
            ClaudeCli.Find() is { } exe ? ByLoggedIn(await Ask(exe, token, "auth", "status", "--json")) : AgentReadiness.Missing, token))
        : new("Claude Code CLI", account.SignInCommand, "https://code.claude.com/docs/en/setup", token => Try(async () =>
        {
            if (ClaudeCli.Find() is not { } exe) return AgentReadiness.Missing;
            if (!ClaudeAccounts.Exists(account)) return AgentReadiness.SignedOut;
            var command = ClaudeCli.Hidden(exe, Path.GetTempPath(), account);
            foreach (var argument in (string[])["auth", "status", "--json"]) command.ArgumentList.Add(argument);
            return ByLoggedIn(await CliProcess.RunAsync(command, Limit, token));
        }, token));

    public static AgentSetup Antigravity { get; } = new("Antigravity CLI (agy)", "agy login", "https://antigravity.google/docs/getting-started", token => Try(async () =>
        AntigravityCli.Find() is { } exe ? ByExitCode(await Ask(exe, token, "login", "--status")) : AgentReadiness.Missing, token));

    public static AgentSetup DeepSeekHarness { get; } = new("DeepSeek Harness", "DeepSeek Harness", "https://www.deepseek.com/", token => Try(async () =>
    {
        if (Dsh.DshCli.Find() is not { } exe) return AgentReadiness.Missing;
        // The CLI has no login status command. Do not start a conversation to check credentials.
        var help = await CliProcess.RunAsync(Dsh.DshCli.Command(exe, Path.GetTempPath(), true, false, help: true), Limit, token);
        return help switch { null => AgentReadiness.Unusable, (0, _) => AgentReadiness.Unknown, _ => AgentReadiness.TooOld };
    }, token));

    private static Task<(int Code, string Output)?> Ask(string exe, CancellationToken token, params string[] arguments) =>
        CliProcess.RunAsync(CliProcess.Command(exe, Path.GetTempPath(), arguments), Limit, token);

    // The folders and programs are looked for on a worker thread, because PATH can name a slow drive.
    private static Task<AgentReadiness> Try(Func<Task<AgentReadiness>> check, CancellationToken token) => Task.Run(async () =>
    {
        try { return await check(); }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not check whether an agent is set up ({error.GetType().Name}).");
            return AgentReadiness.Unknown;
        }
    }, token);

    /// <summary>Null when the program did not answer.</summary>
    internal static AgentReadiness ByExitCode((int Code, string Output)? answer) => answer switch
    {
        (0, _) => AgentReadiness.Ready,
        (1, _) => AgentReadiness.SignedOut,
        _ => AgentReadiness.Unknown
    };

    /// <summary>An older version does not know the question, and its exit code would say nothing. Only its own answer counts.</summary>
    internal static AgentReadiness ByLoggedIn((int Code, string Output)? answer)
    {
        if (answer is not (_, var output)) return AgentReadiness.Unknown;
        try
        {
            return JsonSerializer.Deserialize<JsonElement>(output).Prop("loggedIn").ValueKind switch
            {
                JsonValueKind.True => AgentReadiness.Ready,
                JsonValueKind.False => AgentReadiness.SignedOut,
                _ => AgentReadiness.Unknown
            };
        }
        catch (JsonException) { return AgentReadiness.Unknown; }
    }
}

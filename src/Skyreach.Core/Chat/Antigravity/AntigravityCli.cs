using System.Diagnostics;
using System.Text.Json;

namespace Skyreach.Core.Chat.Antigravity;

/// <summary>Antigravity's command line program, which speaks the Agent Client Protocol.</summary>
internal static class AntigravityCli
{
    internal const string Missing = "Antigravity's command line program (agy) is not installed. Install it as https://antigravity.google/docs/getting-started describes, sign in with \"agy login\", and send the task again.";
    internal const string SignedOut = "Antigravity's command line program (agy) is not signed in. Sign in with \"agy login\" and send the task again.";
    internal const string TooOld = "The installed Antigravity command line program (agy) does not start for Skyreach. Update it with \"agy update\" and send the task again.";
    internal const string NoModels = "Antigravity did not tell which models it offers. Update its command line program (agy) or sign in again with \"agy login\".";
    internal const string Ended = "Antigravity's command line program ended before the task finished.";

    internal static string? Find(string path, string localData) => path.Split(Path.PathSeparator).Select(f => f.Trim().Trim('"')).Append(Path.Combine(localData, "agy", "bin"))
        .Where(Path.IsPathFullyQualified).Select(f => Path.Combine(f, OperatingSystem.IsWindows() ? "agy.exe" : "agy")).FirstOrDefault(File.Exists);
    public static string? Find() => InstalledAgents.Hidden ? null : Find(Environment.GetEnvironmentVariable("PATH") ?? "", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary>Only this process works without approvals. What the user's rules forbid stays forbidden.</summary>
    internal static ProcessStartInfo Command(string exe, string folder) => CliProcess.Command(exe, folder, "acp", "--dangerously-skip-permissions");

    /// <summary>Everything it saves goes to a folder of its own, without the user's settings, servers and rules. It asks before it acts, and Skyreach says no.</summary>
    internal static ProcessStartInfo PrivateCommand(string exe, string folder, string data) => CliProcess.Command(exe, folder, "acp", "--gemini-dir", data);

    public static async Task<AgentModels> ModelsAsync(CancellationToken token)
    {
        var exe = Find() ?? throw new AgentError(Missing);
        Task<(int Code, string Output)?> Ask(params string[] arguments) => CliProcess.RunAsync(CliProcess.Command(exe, Path.GetTempPath(), arguments), TimeSpan.FromSeconds(25), token);
        try
        {
            if (await Ask("models") is (0, var output) && AgentModels.Antigravity(output) is { Models.Count: > 0 } models) return models;
            throw new AgentError(await Ask("login", "--status") is (1, _) ? SignedOut : NoModels);
        }
        catch (System.ComponentModel.Win32Exception error) { throw new AgentError(error.Message); }
    }

    /// <summary>What is left of the subscription, as /usage shows it. No model is asked and no conversation is made.</summary>
    public static async Task<JsonElement> UsageAsync(CancellationToken token)
    {
        var exe = Find() ?? throw new AgentError(Missing);
        Task<(int Code, string Output)?> Ask(params string[] arguments) => CliProcess.RunAsync(CliProcess.Command(exe, Path.GetTempPath(), arguments), TimeSpan.FromSeconds(30), token);
        if (await Ask("usage", "--json") is (0, var output))
            try
            {
                var answer = JsonSerializer.Deserialize<JsonElement>(output);
                if (answer.Str("status") == "SUCCESS") return answer;
            }
            catch (JsonException) { }
        throw new AgentError(await Ask("login", "--status") is (1, _) ? UsageLimits.SignedOut : UsageLimits.Failed);
    }

    public static Task<IAcp> StartAsync(string folder, CancellationToken token) =>
        StartAsync(Command(Find() ?? throw new AgentError(Missing), folder), token);

    public static Task<IAcp> StartForTaskAsync(string folder, CancellationToken token)
    {
        var command = Command(Find() ?? throw new AgentError(Missing), folder);
        command.Environment[CliProcess.TaskVariable] = "1";
        return StartAsync(command, token, keepTree: true);
    }

    public static Task<IAcp> StartAsync(ProcessStartInfo command, CancellationToken token, bool keepTree = false) =>
        AcpConnection.StartAsync(command, new("Antigravity", TooOld, SignedOut, Ended), token, keepTree);

    internal static object Rejection(JsonElement request) => AcpConnection.Rejection(request);
}

using System.Diagnostics;
using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>One private question per look. Claude Code saves nothing of it, and has no tools, settings or project instructions there.</summary>
public sealed class ClaudeObserver : IWindowObserver, IPrivateModel
{
    internal const string Model = "sonnet";
    internal ClaudeAccount? Account { get; init; }
    internal Func<string?> Find { get; init; } = ClaudeCli.Find;
    internal Func<ProcessStartInfo, string, CancellationToken, Task<JsonElement>> Ask { get; init; } = AskAsync;

    public string LastReason { get; private set; } = "";

    internal static ProcessStartInfo Command(string exe, PrivateQuestion question, ClaudeAccount? account = null)
    {
        var info = ClaudeCli.Hidden(exe, Path.GetTempPath(), account);
        foreach (var argument in (string[])["-p", "--safe-mode", "--tools", "", "--strict-mcp-config", "--no-chrome", "--disable-slash-commands", "--no-session-persistence",
            "--model", Model, "--effort", question.Careful ? "medium" : "low", "--json-schema", JsonSerializer.Serialize(question.Schema), "--system-prompt", question.Rules,
            "--input-format", "stream-json", "--output-format", "stream-json", "--verbose"])
            info.ArgumentList.Add(argument);
        return info;
    }

    internal static string Input(PrivateQuestion question) => JsonSerializer.Serialize(new
    {
        type = "user", message = new
        {
            role = "user", content = new object?[]
            {
                question.Png == null ? null : new { type = "image", source = new { type = "base64", media_type = "image/png", data = question.Png } },
                new { type = "text", text = question.Text }
            }.OfType<object>()
        }
    });

    public async Task<string?> CheckAsync(Observation observation, CancellationToken token)
    {
        (LastReason, var hint) = WindowHints.Read(await AskAsync(new PrivateQuestion(WindowHints.Rules, WindowHints.Describe(observation), WindowHints.Schema, observation.Frame.Png), token));
        return hint;
    }

    public async Task<JsonElement> AskAsync(PrivateQuestion question, CancellationToken token)
    {
        var exe = Find() ?? throw new ClaudeError(ClaudeCli.Missing);
        JsonElement result;
        try { result = await Ask(Command(exe, question, Account), Input(question), token); }
        catch (ClaudeError error) when (error.Message == ClaudeCli.SignedOut) { throw new ClaudeError(ClaudeAccounts.SignedOut(Account)); }
        return result.Prop("structured_output") is { ValueKind: JsonValueKind.Object } answer ? answer : throw new InvalidOperationException("Observation failed.");
    }

    private static async Task<JsonElement> AskAsync(ProcessStartInfo info, string question, CancellationToken token)
    {
        using var process = ClaudeCli.Start(info);
        try
        {
            _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await process.StandardInput.WriteLineAsync(question.AsMemory(), token);
            process.StandardInput.Close();
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                JsonElement row;
                try { row = JsonSerializer.Deserialize<JsonElement>(line); }
                catch (JsonException) { continue; }
                if (row.Str("error") == "authentication_failed") throw new ClaudeError(ClaudeCli.SignedOut);
                if (row.Str("type") != "result") continue;
                if (!row.Bool("is_error")) return row;
                if (ClaudeCli.LimitIn(row) is { } limit) throw new ClaudeError(limit);
                Log.Warning($"A private question to Claude Code failed ({row.Str("subtype")}).");
                break;
            }
            throw new ClaudeError(ClaudeCli.Failed);
        }
        finally { process.Kill(); }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

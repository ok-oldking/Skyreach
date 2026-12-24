using System.Diagnostics;
using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>One private question per look. Claude Code saves nothing of it, and has no tools, settings or project instructions there.</summary>
public sealed class ClaudeObserver : IWindowObserver
{
    internal const string Model = "sonnet";
    internal Func<string?> Find { get; init; } = ClaudeCli.Find;
    internal Func<ProcessStartInfo, string, CancellationToken, Task<JsonElement>> Ask { get; init; } = AskAsync;

    public string LastReason { get; private set; } = "";

    internal static ProcessStartInfo Command(string exe)
    {
        var info = ClaudeCli.Hidden(exe, Path.GetTempPath());
        foreach (var argument in (string[])["-p", "--safe-mode", "--tools", "", "--strict-mcp-config", "--no-chrome", "--disable-slash-commands", "--no-session-persistence",
            "--model", Model, "--effort", "low", "--json-schema", JsonSerializer.Serialize(WindowHints.Schema), "--system-prompt", WindowHints.Rules,
            "--input-format", "stream-json", "--output-format", "stream-json", "--verbose"])
            info.ArgumentList.Add(argument);
        return info;
    }

    internal static string Input(Observation observation) => JsonSerializer.Serialize(new
    {
        type = "user", message = new
        {
            role = "user", content = new object[]
            {
                new { type = "image", source = new { type = "base64", media_type = "image/png", data = observation.Frame.Png } },
                new { type = "text", text = WindowHints.Describe(observation) }
            }
        }
    });

    public async Task<string?> CheckAsync(Observation observation, CancellationToken token)
    {
        var exe = Find() ?? throw new ClaudeError(ClaudeCli.Missing);
        var result = await Ask(Command(exe), Input(observation), token);
        if (result.Prop("structured_output") is not { ValueKind: JsonValueKind.Object } decision) throw new InvalidOperationException("Observation failed.");
        (LastReason, var hint) = WindowHints.Read(decision);
        return hint;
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
                Log.Warning($"Claude Code could not look at the window ({row.Str("subtype")}).");
                break;
            }
            throw new ClaudeError(ClaudeCli.Failed);
        }
        finally { process.Kill(); }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

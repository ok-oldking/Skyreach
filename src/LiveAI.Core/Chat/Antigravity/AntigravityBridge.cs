using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat.Antigravity;

/// <summary>
/// Antigravity takes messages only from a sidecar, a small program that it starts itself. LiveAI adds one, turns it on
/// together with its setting, and exchanges files with it. See bridge.ps1.
/// </summary>
internal sealed class AntigravityBridge(string config, bool owns = true)
{
    internal const string NoAnswer = "Antigravity did not take the message. Open Antigravity and send the task again.";
    internal const string Unsure = "Antigravity did not confirm the message. Look into the chat before you send the task again.";
    private const string Id = "liveai", Script = "bridge.ps1";
    internal static TimeSpan TakenWithin = TimeSpan.FromSeconds(12), AnsweredWithin = TimeSpan.FromSeconds(50), StopsWithin = TimeSpan.FromSeconds(3);
    private static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly SemaphoreSlim _switching = new(1);
    private volatile bool _on;

    private string Folder => Path.Combine(config, "sidecars", Id);
    private string Jobs => Path.Combine(Folder, "jobs");
    private string Settings => Path.Combine(config, "config.json");

    private static string Embedded()
    {
        using var stream = typeof(AntigravityBridge).Assembly.GetManifestResourceStream("LiveAI.Antigravity.bridge.ps1")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Manifest() => JsonSerializer.Serialize(new
    {
        display_name = "LiveAI",
        description = "Lets LiveAI give tasks to your conversations. LiveAI turns this on and off with its setting.",
        command = "powershell.exe",
        // Windows runs no script files unless it is told to. This applies to this one process.
        args = new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Script },
        restart_policy = "on-failure"
    }, Readable);

    public async Task SwitchAsync(bool on)
    {
        // Another LiveAI, such as a test, must not turn off what this one never turned on.
        if (!on && !_on || !Directory.Exists(config)) return;
        await _switching.WaitAsync();
        try
        {
            if (on)
            {
                Directory.CreateDirectory(Jobs);
                if (Write(Script, Embedded()) | Write("sidecar.json", Manifest()) && Enabled(false)) await Task.Delay(StopsWithin);
            }
            var changed = Enabled(on);
            if (changed) Log.Info($"Antigravity sidecar {(on ? "on" : "off")}");
            // All copies of LiveAI share this switch. One with separate settings leaves it on for the others if it was on before.
            _on = on && (_on || changed || owns);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Log.Warning($"Could not switch the Antigravity sidecar ({error.GetType().Name}).");
        }
        finally { _switching.Release(); }
    }

    private bool Write(string name, string text)
    {
        var path = Path.Combine(Folder, name);
        if (File.Exists(path) && File.ReadAllText(path) == text) return false;
        File.WriteAllText(path, text);
        return true;
    }

    /// <summary>Change this one switch and keep everything else in the user's settings. Returns whether it changed.</summary>
    private bool Enabled(bool on)
    {
        var settings = File.Exists(Settings) ? JsonNode.Parse(File.ReadAllText(Settings))!.AsObject() : [];
        var sidecars = settings["sidecars"] as JsonObject;
        if (sidecars == null) settings["sidecars"] = sidecars = [];
        var own = sidecars[Id] as JsonObject;
        if ((own?["enabled"]?.GetValue<bool>() ?? false) == on) return false;
        if (own == null) sidecars[Id] = own = [];
        own["enabled"] = on;
        var draft = Settings + ".liveai";
        File.WriteAllText(draft, settings.ToJsonString(Readable));
        File.Move(draft, Settings, overwrite: true);
        return true;
    }

    /// <summary>Start a conversation in one of the user's projects. Returns its ID.</summary>
    public async Task<string> StartAsync(string project, string title, string message, CancellationToken token, string model = "")
    {
        var answer = await CallAsync(project, ["new-conversation", .. Model(model), "--title=" + title, "--", message], token);
        var id = answer.Prop("response").Prop("newConversation").Str("conversationId");
        return Guid.TryParse(id, out _) ? id : throw new AgentError(Unsure);
    }

    public Task SendAsync(string conversation, string message, CancellationToken token, string model = "") =>
        CallAsync(null, ["send-message", "--as-user", .. Model(model), conversation, message], token);

    /// <summary>Antigravity runs a model that it does not have on its flash tier without saying so. Pass only one from its own list.</summary>
    private static string[] Model(string model) => model.Length == 0 ? [] : ["--model=" + model];

    private async Task<JsonElement> CallAsync(string? project, string[] args, CancellationToken token)
    {
        var name = Path.Combine(Jobs, Guid.NewGuid().ToString("N"));
        string job = name + ".job", answer = name + ".answer";
        try
        {
            Directory.CreateDirectory(Jobs);
            await File.WriteAllTextAsync(name + ".tmp", JsonSerializer.Serialize(new { project, args }), token);
            File.Move(name + ".tmp", job);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw new AgentError(NoAnswer); }
        var started = DateTime.UtcNow;
        while (!File.Exists(answer))
        {
            var waited = DateTime.UtcNow - started;
            // Whoever moves the file first has it, so a late sidecar cannot send what LiveAI gave up on.
            if ((waited > TakenWithin || token.IsCancellationRequested) && Take(job))
            {
                token.ThrowIfCancellationRequested();
                throw new AgentError(NoAnswer);
            }
            if (waited > AnsweredWithin) throw new AgentError(Unsure);
            await Task.Delay(100, CancellationToken.None);
        }
        JsonElement result;
        try
        {
            result = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(answer, CancellationToken.None));
            File.Delete(answer);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { throw new AgentError(Unsure); }
        if (result.Str("code") != "0")
        {
            Log.Warning($"Antigravity refused a request (code {result.Str("code")}).");
            var reason = result.Str("error").Trim();
            throw new AgentError("Antigravity refused the message. " + (reason.Length > 300 ? reason[..300] : reason));
        }
        try { return JsonSerializer.Deserialize<JsonElement>(result.Str("output")); }
        catch (JsonException) { return default; }
    }

    private static bool Take(string job)
    {
        try
        {
            File.Move(job, job + ".old");
            File.Delete(job + ".old");
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}

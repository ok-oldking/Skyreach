using System.Text.Json;
using System.Threading.Channels;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

/// <summary>One private, disposable model conversation. Never feeds the chat or speech streams.</summary>
public sealed class CodexObserver(string folder) : IWindowObserver, IPrivateModel
{
    internal Func<CancellationToken, Task<ICodexAppServer>> Connect { get; init; } =
        async token => await CodexAppServer.StartAsync(token);

    internal bool Research { get; init; }
    internal ModelRun? ResearchModel { get; init; }
    public string LastReason { get; private set; } = "";

    private ICodexAppServer? _server;
    private string? _rules;
    private string? _thread;
    private readonly Channel<(string Method, JsonElement Data)> _events =
        Channel.CreateUnbounded<(string, JsonElement)>();

    private async Task StartAsync(string rules, CancellationToken token)
    {
        await DisposeAsync();
        var server = _server = await Connect(token);
        server.Notified += OnEvent;
        var settings = (await server.CallAsync("config/read", new { }, token)).Prop("config").Prop("mcp_servers");
        var config = new Dictionary<string, object>
        {
            ["memories.use_memories"] = false, ["memories.generate_memories"] = false,
            ["web_search"] = Research ? "live" : "disabled", ["features.apps"] = false, ["features.shell_tool"] = false
        };
        if (settings.ValueKind == JsonValueKind.Object)
            config["mcp_servers"] = settings.EnumerateObject().ToDictionary(p => p.Name, _ => new { enabled = false });
        if (ResearchModel is { Model.Length: > 0 } run) config["model"] = run.Model;
        if (Research) config["features.multi_agent"] = false;
        var result = await server.CallAsync("thread/start", new
        {
            cwd = folder, ephemeral = true, sandbox = "read-only", approvalPolicy = "never", config,
            developerInstructions = rules
        }, token);
        if (ResearchModel is { Id.Length: > 0 } requested && result.Str("model") != requested.Id)
            throw new InvalidOperationException("Lookup model unavailable.");
        var thread = result.Prop("thread");
        if (thread.Prop("ephemeral").ValueKind != JsonValueKind.True || thread.Str("id").Length == 0)
            throw new InvalidOperationException("Ephemeral observation is unavailable.");
        _thread = thread.Str("id");
        _rules = rules;
    }

    private void OnEvent(string method, JsonElement data)
    {
        if (method is "turn/completed" or "item/completed" or "item/started")
            _events.Writer.TryWrite((method, data));
    }

    public async Task<string?> CheckAsync(Observation observation, CancellationToken token)
    {
        (LastReason, var hint) = WindowHints.Read(await AskAsync(new(observation.Instructions + WindowHints.Rules, WindowHints.Describe(observation),
            WindowHints.Schema, observation.Frame.Png), token));
        return hint;
    }

    public async Task<JsonElement> AskAsync(PrivateQuestion question, CancellationToken token)
    {
        if (_server == null || _rules != question.Rules) await StartAsync(question.Rules, token);
        var server = _server!;
        while (_events.Reader.TryRead(out _)) { }
        var result = await server.CallAsync("turn/start", new
        {
            threadId = _thread, effort = Research ? ResearchModel?.Effort is { Length: > 0 } level ? level : null : question.Careful ? "medium" : "low", input = Array.Empty<object>(), outputSchema = question.Schema,
            toolOutput = new
            {
                name = "skyreach_observation", retain = false,
                output = new object?[]
                {
                    new { type = "input_text", text = question.Text },
                    question.Png == null ? null : new { type = "input_image", image_url = "data:image/png;base64," + Convert.ToBase64String(question.Png) }
                }.OfType<object>()
            }
        }, token);
        var id = result.Prop("turn").Str("id");
        if (id.Length == 0) throw new InvalidOperationException("Missing observation turn.");
        string? final = null;
        await foreach (var (method, data) in _events.Reader.ReadAllAsync(token))
        {
            if (data.Str("threadId") != _thread || data.Str("turnId", data.Prop("turn").Str("id")) != id) continue;
            var item = data.Prop("item");
            if (method == "item/started" && item.Str("type") is "commandExecution" or "mcpToolCall" or "fileChange")
                throw new InvalidOperationException("Unexpected tool use during observation.");
            if (method == "item/completed" && item.Str("type") == "agentMessage" && item.Str("phase") != "commentary")
                final = item.Str("text");
            if (method != "turn/completed") continue;
            if (data.Prop("turn").Str("status") != "completed" || final == null)
                throw new InvalidOperationException(CodexThreads.TurnError(data.Prop("turn")) is { } error && UserErrors.IsLimit(error) ? error : "Observation failed.");
            using var parsed = JsonDocument.Parse(final);
            return parsed.RootElement.Clone();
        }
        throw new InvalidOperationException("Observation failed.");
    }

    public async ValueTask DisposeAsync()
    {
        var server = _server;
        _server = null;
        _thread = null;
        if (server == null) return;
        server.Notified -= OnEvent;
        await server.DisposeAsync();
    }
}

using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LiveAI.Core.Chat;

public sealed record ToolResult(string Text, bool Error = false, byte[]? Image = null);

/// <summary>Stateless Streamable HTTP, one bearer token per LiveAI connection.</summary>
public sealed class CodexMcpHost(Func<string, JsonElement, CancellationToken, Task<ToolResult>>? call, bool presentation = false) : IAsyncDisposable
{
    private const string TokenVariable = "LIVEAI_MCP_KEY";
    private readonly string _key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly CancellationTokenSource _lifetime = new(TimeSpan.FromHours(1));
    private WebApplication? _app;
    private volatile string? _thread;
    internal string Url { get; private set; } = "";
    public CancellationToken Expiry => _lifetime.Token;
    public event Action<string>? Status;
    internal void Report(string status) => Status?.Invoke(status);
    internal void ConfigureProcess(ProcessStartInfo launch) => launch.Environment[TokenVariable] = _key;
    internal void Bind(string? thread) => _thread = thread;

    /// <summary>What proactive mode is doing, as JSON. Called on a server thread.</summary>
    internal Func<string?>? ProactiveState { get; set; }
    /// <summary>The current message came from an open microphone, so Codex may drop it.</summary>
    internal volatile bool CanIgnore;

    internal bool PresentationEnabled => presentation;
    internal bool ControlsEnabled => call != null;

    private sealed record Tool(string Description, Dictionary<string, object> Args);
    private readonly Dictionary<string, Tool> _tools = BuildTools(call != null, presentation);

    private static Dictionary<string, Tool> BuildTools(bool controls, bool output)
    {
        var tools = controls ? ControlTools() : new Dictionary<string, Tool>();
        if (output)
            tools.Add(CodexPresentation.StatusTool, new("Read whether proactive mode is on, its focus, the lasting notes that guide it and its recent hints.", new()));
        if (output)
            foreach (var (name, spec) in CodexPresentation.Tools)
                tools.Add(name, new Tool(spec.Description, new()
                {
                    ["text"] = new { type = "string", minLength = 1, maxLength = spec.Limit }
                }));
        return tools;
    }

    // Mutations are proposals. The host requires a separate UI action to apply them.
    private static Dictionary<string, Tool> ControlTools() => new()
    {
        ["get_status"] = new("Read LiveAI observation state and editable settings.", new()),
        ["memory_read"] = new("Read the preferences enabled in this LiveAI chat.", new()),
        ["capture_screen"] = new("Read the window the user is currently sharing with LiveAI. Never starts capture.", new()),
        ["memory_propose"] = new("Propose a lasting preference explicitly requested in the latest user message. Requires user review. Supply an exact quote from that message as evidence.", new()
        {
            ["topic"] = new { type = "string", @enum = new[] { "general", "coding", "gaming", "comparison", "research" } },
            ["preference"] = new { type = "string", maxLength = 180 },
            ["evidence"] = new { type = "string", maxLength = 240 }
        }),
        ["change_setting"] = new("Propose an auto_hide boolean or pet_idle_seconds (1-3600) change for user review.", new()
        {
            ["setting"] = new { type = "string", @enum = new[] { "auto_hide", "pet_idle_seconds" } },
            ["value"] = new { type = new[] { "boolean", "integer" } }
        }),
        ["list_sessions"] = new("List the destination chat explicitly selected by the user in LiveAI.", new()),
        ["send_to_session"] = new("Request a message to the selected session. Requires user review. Never relay recursively.", new()
        {
            ["session"] = new { type = "string" }, ["message"] = new { type = "string", maxLength = 2000 }
        }),
        ["request_status"] = new("Check the status of a previous request.", new() { ["id"] = new { type = "string" } })
    };

    internal Dictionary<string, object> Config()
    {
        var config = CodexProjects.MemoryConfig.ToDictionary(k => k.Key, k => (object)k.Value);
        config["mcp_servers"] = new
        {
            liveai = new
            {
                url = Url, bearer_token_env_var = TokenVariable,
                enabled_tools = _tools.Keys.ToArray(),
                tools = _tools.Keys.ToDictionary(name => name, _ => new { approval_mode = "approve" }),
                tool_timeout_sec = 10
            }
        };
        return config;
    }

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Limits.MaxRequestBodySize = 131072;
            options.Limits.MaxConcurrentConnections = 12;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
        });
        _app = builder.Build();
        _app.Run(HandleAsync);
        await _app.StartAsync(Expiry);
        Url = _app.Urls.Single() + "/mcp";
    }

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        if (request.Path != "/mcp" || request.Host.Value != $"127.0.0.1:{context.Connection.LocalPort}" ||
            request.Headers.ContainsKey("Origin")) { response.StatusCode = 403; return; }
        if (Expiry.IsCancellationRequested || request.Headers.Authorization.ToString() != "Bearer " + _key)
        { response.StatusCode = 401; return; }
        if (request.Method != "POST") { response.StatusCode = 405; return; }
        if (!request.HasJsonContentType()) { response.StatusCode = 415; return; }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, Expiry);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var json = await JsonSerializer.DeserializeAsync<JsonElement>(request.Body, cancellationToken: limit.Token);
            if (json.Str("jsonrpc") != "2.0") { response.StatusCode = 400; return; }
            var id = json.Prop("id");
            if (id.ValueKind == JsonValueKind.Undefined) { response.StatusCode = 202; return; }
            var args = json.Prop("params");
            object? result = json.Str("method") switch
            {
                "initialize" => new
                {
                    protocolVersion = args.Str("protocolVersion") is "2025-03-26" or "2025-11-25"
                        ? args.Str("protocolVersion") : "2025-06-18",
                    capabilities = new { tools = new { } }, serverInfo = new { name = "liveai", version = "1.0" }
                },
                "ping" => new { },
                "tools/list" => new { tools = _tools.Select(t => new
                {
                    name = t.Key, description = t.Value.Description,
                    inputSchema = new { type = "object", properties = t.Value.Args, required = t.Value.Args.Keys, additionalProperties = false }
                }) },
                "tools/call" => await InvokeAsync(args, limit.Token),
                _ => null
            };
            limit.Token.ThrowIfCancellationRequested();
            object envelope = result == null
                ? new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } }
                : new { jsonrpc = "2.0", id, result };
            await response.WriteAsJsonAsync(envelope, limit.Token);
        }
        catch (JsonException) { response.StatusCode = 400; }
        catch (OperationCanceledException) { context.Abort(); }
    }

    private async Task<object> InvokeAsync(JsonElement parameters, CancellationToken token)
    {
        var thread = _thread;
        var name = parameters.Str("name");
        var args = parameters.Prop("arguments");
        ToolResult answer = new("Tool unavailable or invalid arguments.", true);
        if (!string.IsNullOrEmpty(thread) && parameters.Prop("_meta").Str("threadId") == thread &&
            _tools.TryGetValue(name, out var spec) && args.ValueKind == JsonValueKind.Object &&
            args.EnumerateObject().Count() == spec.Args.Count && spec.Args.Keys.All(k => args.TryGetProperty(k, out _)))
        {
            try
            {
                if (presentation && name == CodexPresentation.StatusTool)
                    answer = ProactiveState?.Invoke() is { } state ? new(state) : new("Proactive mode is unavailable.", true);
                else if (presentation && CodexPresentation.Tools.ContainsKey(name))
                {
                    // Codex returns this receipt in the turn's completed MCP item. The
                    // consumer handles it only after the thread and turn both match.
                    if (name == CodexPresentation.IgnoreTool && !CanIgnore)
                        answer = new("This message was meant for you. Answer it.", true);
                    else if (CodexPresentation.Text(name, args) != null)
                        answer = new(CodexPresentation.Accepted);
                }
                else if (call != null) answer = await call(name, args, token);
            }
            catch (Exception) when (!token.IsCancellationRequested) { answer = new("LiveAI could not complete this request.", true); }
        }
        if (thread != _thread) answer = new("Chat changed.", true);
        var content = new List<object> { new { type = "text", text = answer.Text } };
        if (answer.Image != null)
            content.Add(new { type = "image", mimeType = "image/png", data = Convert.ToBase64String(answer.Image) });
        return new { isError = answer.Error, content };
    }

    public async ValueTask DisposeAsync()
    {
        _thread = null;
        _lifetime.Cancel();
        if (_app != null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}

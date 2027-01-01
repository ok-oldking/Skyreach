using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;

namespace Skyreach.Core.Chat;

public sealed record ToolResult(string Text, bool Error = false, byte[]? Image = null)
{
    public string ImageType { get; init; } = "image/png";
}

/// <summary>
/// Skyreach's tools for the agent of its main chat. Stateless Streamable HTTP. Only the chat that is bound can call a tool. Codex names
/// its chat in each call. An agent that does not is told apart by the key that only its process got.
/// </summary>
public sealed class CodexMcpHost : IAsyncDisposable
{
    public CodexMcpHost(bool presentation = false, TimeSpan? lifetime = null)
    {
        PresentationEnabled = presentation;
        _tools = BuildTools(presentation);
        _timer = new Timer(_ => Expire(), null, lifetime ?? TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
    }

    internal const string TokenVariable = "SKYREACH_MCP_KEY";
    private readonly string _key = NewKey();
    private static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Timer _timer;
    private readonly Lock _expiryGate = new();
    private bool _expired, _mainTurn;
    private int _reportedUnauthorized;
    private WebApplication? _app;
    private volatile string? _thread;
    internal string Url { get; private set; } = "";
    public CancellationToken Expiry => _lifetime.Token;

    // Codex gets one endpoint and key for the turn. Reserve them before configuring
    // the thread so the deadline cannot interrupt setup or an in-flight call.
    internal bool TryBeginMainTurn()
    {
        lock (_expiryGate)
        {
            if (_expired) return false;
            _mainTurn = true;
            return true;
        }
    }

    internal void Expire()
    {
        lock (_expiryGate)
        {
            _expired = true;
            if (_mainTurn) return;
        }
        if (Desktop is TaskAccess) Desktop = null;
        _lifetime.Cancel();
    }

    internal void EndMainTurn()
    {
        if (_thread != null) Bind(null);
        lock (_expiryGate)
        {
            _mainTurn = false;
            if (!_expired) return;
        }
        _lifetime.Cancel();
    }

    internal void ConfigureProcess(ProcessStartInfo launch) => launch.Environment[TokenVariable] = _key;
    internal void Bind(string? thread)
    {
        _processKey = null;
        _thread = thread;
        // A stopped task must not keep operating windows.
        var ended = Interlocked.Exchange(ref _turn, new ToolTurn());
        ended.Cancel();
    }
    private ToolTurn _turn = new();

    private sealed class ToolTurn : CancellationTokenSource
    {
        // Stateless clients may reuse an id for different calls. Only suppress the same request,
        // and never cache an answer, argument or bearer for a subsequent turn.
        private readonly HashSet<string> _seen = [];
        private readonly HashSet<string> _denied = [];

        internal async Task<ToolResult> ExternalAsync(McpConnections connections, JsonElement id, string name,
            JsonElement args, bool pc, CancellationToken token)
        {
            if (name is not ("mcp_connect" or "mcp_discover" or "mcp_call" or "mcp_forget"))
                return await connections.InvokeAsync(name, args, pc, token);
            var action = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { name, args })));
            lock (_seen)
                if (_denied.Contains(action) || !_seen.Add(id.GetRawText() + ":" + action))
                    return new("Duplicate or declined MCP request. Stop here.", true);
            var answer = await connections.InvokeAsync(name, args, pc, token);
            if (ReferenceEquals(answer, McpConnections.Denied))
                lock (_seen) _denied.Add(action);
            return answer;
        }
    }

    /// <summary>
    /// Let one process call the tools until the next <see cref="Bind"/>. Its key works for nothing else, and never appears on its command line.
    /// </summary>
    internal void BindProcess(ProcessStartInfo launch)
    {
        var key = NewKey();
        Bind(key);
        _processKey = key;
        launch.Environment[TokenVariable] = key;
    }
    private volatile string? _processKey;

    /// <summary>
    /// Let a process that outlives a turn, such as "agy acp", connect and list the tools at any time. It can call them only from
    /// <see cref="Bind"/> with this key until the next one.
    /// </summary>
    internal string AdmitSession() => _sessionKey = NewKey();
    private volatile string? _sessionKey;

    /// <summary>Set while the user lets this chat control the PC. Clearing it also ends the call in progress.</summary>
    internal IDesktopControl? Desktop
    {
        get => _desktop;
        set
        {
            var previous = Interlocked.Exchange(ref _desktop, value);
            if (value == null)
            {
                RequestAccess = null;
                StartAdmin = null;
                Interlocked.Exchange(ref _admin, null)?.Dispose();
                Volatile.Read(ref _turn).Cancel();
            }
            if (previous is TaskAccess access && previous != value) access.Dispose();
        }
    }
    private volatile IDesktopControl? _desktop;
    /// <summary>An app that hangs must not cost Codex the answer, so this ends before Codex gives up on the call.</summary>
    internal TimeSpan DesktopLimit = TimeSpan.FromSeconds(DesktopTools.TimeoutSeconds - 8);
    /// <summary>The title of the window a call is about to operate. Raised on a server thread.</summary>
    internal event Action<string>? Operating;

    /// <summary>Set while the user lets this chat give work to other chats.</summary>
    internal bool RequiresDesktop { get; set; }
    internal volatile Func<string, CancellationToken, Task<ToolResult>>? RequestAccess;
    /// <summary>Set for a task whose project has a launcher that Skyreach may start as administrator. See <see cref="AdminMcp"/>.</summary>
    internal volatile Func<JsonElement, CancellationToken, Task<ToolResult>>? StartAdmin;
    /// <summary>Ends with this task's access: what it waits for, and the server that was started for it.</summary>
    internal IDisposable? Admin { set => Interlocked.Exchange(ref _admin, value)?.Dispose(); }
    private IDisposable? _admin;
    private bool ProjectHistory => History is ConversationHistory { Project: true };
    internal bool TaskAvailable => Desktop is TaskAccess { Closed: false } || !RequiresDesktop && (ProjectHistory || Lookup != null || RequestAccess != null || StartAdmin != null);
    internal ProjectLookup? Lookup { get; set; }
    internal IAgentTools? Agents { get => _agents; set => _agents = value; }
    private volatile IAgentTools? _agents;
    /// <summary>The pictures of Auto screenshot mode. Set for Skyreach's own chat.</summary>
    internal ISnapshotTools? Snapshots { get => _snapshots; set => _snapshots = value; }
    private volatile ISnapshotTools? _snapshots;
    /// <summary>What was said earlier in the open conversation. Set for Skyreach's own chat.</summary>
    internal IHistoryTools? History { get => _history; set => _history = value; }
    private volatile IHistoryTools? _history;
    /// <summary>The tools for Skyreach itself. Set for Skyreach's own chat.</summary>
    internal IAppTools? App { get => _appTools; set => _appTools = value; }
    private volatile IAppTools? _appTools;
    /// <summary>The current message is the result of a task, so nothing in it may send another one or change Skyreach.</summary>
    internal volatile bool IsReport;

    /// <summary>What the watcher is doing, as JSON. Called on a server thread.</summary>
    internal Func<string?>? ProactiveState { get; set; }
    /// <summary>Why a chosen window cannot be watched, or null. Called on a server thread.</summary>
    internal Func<string, string?>? WatchProblem { get; set; }
    /// <summary>The current message came from an open microphone, so Codex may drop it.</summary>
    internal volatile bool CanIgnore;

    internal bool PresentationEnabled { get; }

    // DSH has no presentation tools. Carry the correction on a call it was already making.
    internal Action<string>? VoiceFix { get; init; }

    private sealed record Tool(string Description, Dictionary<string, object> Args);
    private readonly Dictionary<string, Tool> _tools;

    private static Dictionary<string, Tool> BuildTools(bool output)
    {
        var tools = new Dictionary<string, Tool>();
        if (!output) return tools;
        tools.Add(CodexPresentation.StatusTool, new("", new()));
        foreach (var (name, spec) in CodexPresentation.Tools)
            tools.Add(name, new Tool(spec.Description, CodexPresentation.Properties(name)));
        return tools;
    }

    /// <summary>The tools that wait behind more_tools now.</summary>
    private bool MainMcp => App is IMainMcp && !RequiresDesktop && Desktop is not TaskAccess
        && RequestAccess == null && StartAdmin == null && Lookup == null;

    internal IReadOnlyList<OnDemandTools.Group> Groups() => StartAdmin != null ? [.. OtherGroups(), AdminMcp.Group]
        : MainMcp ? [.. OtherGroups(), McpConnections.Group] : OtherGroups();

    private IReadOnlyList<OnDemandTools.Group> OtherGroups()
    {
        IReadOnlyList<OnDemandTools.Group> groups = Desktop switch
    {
            TaskAccess access => access.Closed ? [] : [access.Group],
            null when RequestAccess != null => [TaskAccess.Ask],
            var desktop => OnDemandTools.Of(PresentationEnabled, desktop != null, Agents != null, Snapshots != null, App != null, History != null && !ProjectHistory)
        };
        return ProjectHistory ? [.. groups, HistoryTools.ProjectGroup] : groups;
    }

    /// <summary>The tools as the agent sees them in every message.</summary>
    private Dictionary<string, (string Description, object Properties, IEnumerable<string> Required)> Offered()
    {
        var offered = _tools.Where(t => !OnDemandTools.Has(t.Key)).ToDictionary(t => t.Key, t => (t.Value.Description, Properties: (object)t.Value.Args, Required: (IEnumerable<string>)t.Value.Args.Keys));
        foreach (var (name, tool) in AgentTools.All.Where(_ => Agents != null).Concat(SnapshotTools.All.Where(_ => Snapshots != null)).Where(t => !OnDemandTools.Has(t.Key))
            .Concat(OnDemandTools.Gateway(Groups())))
            offered.Add(name, (tool.Description, tool.Properties, tool.Required));
        if (Lookup != null)
            offered.Add(ProjectLookup.Tool, (ProjectLookup.Instructions, new { question = new { type = "string", maxLength = 1500 } }, new[] { "question" }));
        if (VoiceFix != null)
            foreach (var (name, spec) in offered.ToArray())
            {
                var properties = JsonSerializer.SerializeToNode(spec.Properties)!.AsObject();
                properties["fix"] = JsonSerializer.SerializeToNode(new { type = "string" });
                offered[name] = (spec.Description, properties, spec.Required);
            }
        return offered;
    }

    // A project task must see the gateway before its message is submitted.
    internal TaskCompletionSource Listed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Dictionary<string, object> Config(bool projectTask = false)
    {
        var names = Offered().Keys.ToArray();
        var config = (projectTask ? CodexProjects.MemoryConfig : CodexProjects.MainChatConfig).ToDictionary(k => k.Key, k => (object)k.Value);
        config["mcp_servers"] = new
        {
            skyreach = new
            {
                url = Url, required = projectTask, bearer_token_env_var = TokenVariable,
                enabled_tools = names,
                tools = names.ToDictionary(name => name, _ => new { approval_mode = "approve" }),
                tool_timeout_sec = MainMcp || Lookup != null || RequestAccess != null || StartAdmin != null ? 120 : Desktop != null ? DesktopTools.TimeoutSeconds : Agents != null || History != null ? AgentTools.TimeoutSeconds : 10
            }
        };
        return config;
    }

    /// <summary>What Claude Code takes as --mcp-config. It reads the key from its environment, and offers the tools without a search for them.</summary>
    internal string ClaudeConfig() => JsonSerializer.Serialize(new
    {
        mcpServers = new
        {
            skyreach = new { type = "http", url = Url, headers = new { Authorization = $"Bearer ${{{TokenVariable}}}" }, alwaysLoad = true }
        }
    });

    /// <summary>The user's prompt and how to use the tools that this chat has now.</summary>
    internal string Instructions(string? prompt, string agent = "Codex") =>
        string.Join("\n\n", new[] { prompt?.Trim(), Lookup != null ? ProjectLookup.Instructions : null, PresentationEnabled ? CodexPresentation.Instructions.Replace("Codex", agent) : null,
            Agents != null ? AgentTools.Instructions : null,
            Snapshots != null ? SnapshotTools.Instructions : null,
            OnDemandTools.Instructions(Groups()) }.Where(s => !string.IsNullOrEmpty(s)))
            // A checkout with Windows line ends must not make every message longer.
            .Replace("\r\n", "\n");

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
        var authorization = request.Headers.Authorization.ToString();
        var key = authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? authorization["Bearer ".Length..] : "";
        var fromProcess = key.Length > 0 && (key == _processKey || key == _sessionKey);
        var expired = Expiry.IsCancellationRequested;
        if (expired || !fromProcess && authorization != "Bearer " + _key)
        {
            if (Interlocked.Exchange(ref _reportedUnauthorized, 1) == 0)
                Log.Warning(expired ? "MCP request rejected: host expired." : "MCP request rejected: missing or invalid credentials.");
            response.StatusCode = 401;
            return;
        }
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
            var called = json.Str("method") == "tools/call" ? OnDemandTools.Unwrap(args.Str("name"), args.Prop("arguments")).Tool : "";
            if (MainMcp && McpConnections.Group.Tools.ContainsKey(called)) limit.CancelAfter(TimeSpan.FromSeconds(110));
            if (Lookup != null && called == ProjectLookup.Tool || called == TaskAccess.Request && RequestAccess != null || called == AdminMcp.Tool && StartAdmin != null) limit.CancelAfter(TimeSpan.FromSeconds(110));
            if (Desktop != null && (DesktopTools.All.ContainsKey(called) || called is TaskAccess.Click or TaskAccess.InspectTab))
                limit.CancelAfter(DesktopLimit + TimeSpan.FromSeconds(5));
            if (Agents != null && AgentTools.All.ContainsKey(called) || History != null && HistoryTools.All.ContainsKey(called))
                limit.CancelAfter(TimeSpan.FromSeconds(AgentTools.TimeoutSeconds - 3));
            object? result = json.Str("method") switch
            {
                "initialize" => new
                {
                    protocolVersion = args.Str("protocolVersion") is "2025-03-26" or "2025-11-25"
                        ? args.Str("protocolVersion") : "2025-06-18",
                    capabilities = new { tools = new { } }, serverInfo = new { name = "skyreach", version = "1.0" }
                },
                "ping" => new { },
                "tools/list" => new { tools = Offered().Select(t => new
                {
                    name = t.Key, description = t.Value.Description,
                    inputSchema = new { type = "object", properties = t.Value.Properties, required = t.Value.Required, additionalProperties = false }
                }) },
                "tools/call" => await InvokeAsync(id, args, fromProcess ? key : args.Prop("_meta").Str("threadId"), limit.Token),
                _ => null
            };
            limit.Token.ThrowIfCancellationRequested();
            object envelope = result == null
                ? new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } }
                : new { jsonrpc = "2.0", id, result };
            await response.WriteAsJsonAsync(envelope, limit.Token);
            if (json.Str("method") == "tools/list" && TaskAvailable) Listed.TrySetResult();
        }
        catch (JsonException) { response.StatusCode = 400; }
        catch (OperationCanceledException) { context.Abort(); }
    }

    private async Task<object> InvokeAsync(JsonElement rpcId, JsonElement parameters, string caller, CancellationToken token)
    {
        var binding = Volatile.Read(ref _turn);
        var thread = _thread;
        var name = parameters.Str("name");
        var args = parameters.Prop("arguments");
        ToolResult answer = new("Tool unavailable or invalid arguments.", true);
        var bound = !string.IsNullOrEmpty(thread) && caller == thread;
        if (bound && VoiceFix != null && args.Prop("fix").ValueKind != JsonValueKind.Undefined)
        {
            var fix = args.Str("fix").Trim();
            if (fix.Length is > 0 and <= 16000 && !fix.Any(char.IsControl) && Offered().ContainsKey(name)) VoiceFix(fix);
            args = JsonSerializer.SerializeToElement(args.EnumerateObject().Where(p => p.Name != "fix").ToDictionary(p => p.Name, p => p.Value));
        }
        var checkedAt = Stopwatch.GetTimestamp();
        var held = bound ? OnDemandTools.Check(Groups(), name, args) : null;
        (name, args) = OnDemandTools.Unwrap(name, args);
        if (HistoryTools.All.ContainsKey(name) && History != null && (!bound || held != null || IsReport))
            Log.Info(ConversationHistory.Event(name, ProjectHistory, (long)Stopwatch.GetElapsedTime(checkedAt).TotalMilliseconds, 0, "denied"));
        if (bound && Lookup is { } lookup && name == ProjectLookup.Tool)
        {
            using var turn = CancellationTokenSource.CreateLinkedTokenSource(token, _turn.Token);
            answer = await lookup.AskAsync(args.Str("question"), turn.Token);
        }
        else if (held != null) answer = held;
        else if (bound && !IsReport && MainMcp && parameters.Str("name") == OnDemandTools.Use
            && McpConnections.Group.Tools.ContainsKey(name) && App is IMainMcp { Connections: { } connections })
        {
            using var turn = CancellationTokenSource.CreateLinkedTokenSource(token, binding.Token);
            answer = await binding.ExternalAsync(connections, rpcId, name, args, Desktop != null, turn.Token);
        }
        else if (bound && parameters.Str("name") == OnDemandTools.Use && name == TaskAccess.Request && RequestAccess is { } request)
        {
            using var turn = CancellationTokenSource.CreateLinkedTokenSource(token, _turn.Token);
            answer = await request(args.Str("reason"), turn.Token);
        }
        else if (bound && parameters.Str("name") == OnDemandTools.Use && name == AdminMcp.Tool && StartAdmin is { } start)
        {
            using var turn = CancellationTokenSource.CreateLinkedTokenSource(token, _turn.Token);
            answer = await start(args, turn.Token);
        }
        else if (bound && Desktop is { } desktop && (desktop is TaskAccess access
            ? parameters.Str("name") == OnDemandTools.Use && access.Group.Tools.ContainsKey(name) : DesktopTools.All.ContainsKey(name)))
        {
            var stopped = Volatile.Read(ref _turn).Token;
            using var turn = CancellationTokenSource.CreateLinkedTokenSource(token, stopped);
            turn.CancelAfter(DesktopLimit);
            try { answer = await desktop.CallAsync(name, args, title => Operating?.Invoke(title), turn.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) 
            {
                answer = new(stopped.IsCancellationRequested ? "The user stopped this."
                    : "The app took too long to answer. Some steps may have run. Inspect the window before you repeat any.", true);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Log.Warning($"PC control failed ({name}: {error.GetType().Name}).");
                answer = new("Skyreach could not complete this request.", true);
            }
        }
        else if (bound && Agents is { } agents && AgentTools.All.ContainsKey(name))
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(AgentTools.TimeoutSeconds - 6));
            try { answer = await agents.CallAsync(name, args, maySend: !IsReport, limit.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                answer = new("Codex took too long to answer. Check task_status before you send a task again.", true);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Log.Warning($"Agent tool failed ({name}: {error.GetType().Name}).");
                answer = new("Skyreach could not complete this request.", true);
            }
        }
        else if (bound && Snapshots is { } snapshots && SnapshotTools.All.ContainsKey(name))
        {
            try { answer = await snapshots.CallAsync(name, args, token); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Log.Warning($"Snapshot tool failed ({name}: {error.GetType().Name}).");
                answer = new("Skyreach could not complete this request.", true);
            }
        }
        else if (bound && History is { } history && HistoryTools.All.ContainsKey(name))
        {
            // A report is text of another agent. It must not make this one bring out what the user said.
            if (IsReport) answer = new("This message is a report, not a request from the user. Look into the history only for the user.", true);
            else
                try
                {
                    using var turn = CancellationTokenSource.CreateLinkedTokenSource(token, binding.Token);
                    answer = await history.CallAsync(name, args, turn.Token);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    answer = new("Skyreach could not complete this request.", true);
                }
        }
        else if (bound && App is { } app && AppTools.All.ContainsKey(name))
        {
            try { answer = await app.CallAsync(name, args, mayChange: !IsReport, token); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Log.Warning($"App tool failed ({name}: {error.GetType().Name}: {error.Message}).");
                answer = new("Skyreach could not complete this request. Check app_status and list_settings before you try again.", true);
            }
        }
        else if (bound &&
            _tools.TryGetValue(name, out var spec) && args.ValueKind == JsonValueKind.Object &&
            args.EnumerateObject().All(a => spec.Args.ContainsKey(a.Name)) &&
            spec.Args.Keys.All(k => k == CodexPresentation.WindowArgument || args.TryGetProperty(k, out _)))
        {
            try
            {
                if (PresentationEnabled && name == CodexPresentation.StatusTool)
                    answer = ProactiveState?.Invoke() is { } state ? new(state) : new("Watching is unavailable.", true);
                else if (PresentationEnabled && CodexPresentation.Tools.ContainsKey(name))
                {
                    // Codex returns this receipt in the turn's completed MCP item. The
                    // consumer handles it only after the thread and turn both match.
                    if (name == CodexPresentation.IgnoreTool && !CanIgnore)
                        answer = new("This message was meant for you. Answer it.", true);
                    else if (CodexPresentation.Text(name, args) is { } text)
                        // The agent has to learn of a wrong window now. The consumer has no way to tell it.
                        answer = name == CodexPresentation.StartTool && WatchRequest.Parse(text).Window is { Length: > 0 } window
                            && WatchProblem?.Invoke(window) is { } problem
                            ? new("Nothing was changed. " + problem, true) : new(CodexPresentation.Accepted);
                }
            }
            catch (Exception) when (!token.IsCancellationRequested) { answer = new("Skyreach could not complete this request.", true); }
        }
        if (thread != _thread) answer = new("Chat changed.", true);
        var content = new List<object> { new { type = "text", text = answer.Text } };
        if (answer.Image != null)
            content.Add(new { type = "image", mimeType = answer.ImageType, data = Convert.ToBase64String(answer.Image) });
        return new { isError = answer.Error, content };
    }

    public async ValueTask DisposeAsync()
    {
        _timer.Dispose();
        lock (_expiryGate) _expired = true;
        _thread = null;
        Desktop = null;
        _lifetime.Cancel();
        if (_app != null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}

using System.Collections.Concurrent;
using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>JSON-RPC connection to Codex's app server. Notifications may arrive on a worker thread.</summary>
internal interface ICodexAppServer : IAsyncDisposable
{
    Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token);
    event Action<string, JsonElement>? Notified;
    CodexCommandReviews? Reviews => null;
    /// <summary>The user stopped its work: when it closes, end everything that it started too, also what it left in the background.</summary>
    void EndAll() { }
}

/// <summary>A failed app-server call. <see cref="Refused"/> means the server answered with an error and is still running.</summary>
internal sealed class CodexAppServerException(string message, bool refused = false, int? code = null) : Exception(message)
{
    public bool Refused { get; } = refused;
    public int? Code { get; } = code;
}

/// <summary>Runs <c>codex app-server</c> over stdio.</summary>
internal sealed class CodexAppServer : ICodexAppServer
{
    /// <summary>Codex saves it as the originator of each chat that Skyreach starts.</summary>
    internal const string ClientName = "Skyreach";
    private readonly CliProcess _process;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _write = new(1);
    private readonly Task _reader;
    private long _id;
    public CodexCommandReviews Reviews { get; } = new();
    public event Action<string, JsonElement>? Notified;

    private CodexAppServer(CliProcess process)
    {
        _process = process;
        _reader = Task.Run(ReadAsync);
    }

    /// <param name="account">Null or the default one for what Codex itself uses.</param>
    public static async Task<CodexAppServer> StartAsync(CancellationToken token, CodexMcpHost? tools = null, bool forTasks = false, CodexAccount? account = null)
    {
        CliProcess process;
        try
        {
            var launch = CliProcess.Command(await CodexCli.FindAsync(token), "", "app-server");
            tools?.ConfigureProcess(launch);
            CodexAccounts.Configure(launch, account);
            if (forTasks) launch.Environment[CliProcess.TaskVariable] = "1";
            process = CliProcess.Start(launch, keepTree: forTasks);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new CodexAppServerException(error.Message == CliProcess.KeepsRights ? error.Message : "Could not start the Codex app server.");
        }
        _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        var server = new CodexAppServer(process);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            await server.CallAsync("initialize", new
            {
                clientInfo = new { name = ClientName, version = typeof(CodexAppServer).Assembly.GetName().Version!.ToString() },
                // The queue methods are experimental.
                capabilities = new { experimentalApi = true }
            }, deadline.Token);
            await server.WriteAsync(new { jsonrpc = "2.0", method = "initialized" }, deadline.Token);
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    public async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
    {
        var id = Interlocked.Increment(ref _id);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = reply;
        try
        {
            await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, token);
            var response = await reply.Task.WaitAsync(token);
            if (response.Prop("error") is { ValueKind: JsonValueKind.Object } error)
                throw new CodexAppServerException(error.Str("message", "The Codex app server refused the request."), refused: true,
                    code: error.Prop("code") is { ValueKind: JsonValueKind.Number } code && code.TryGetInt32(out var n) ? n : null);
            return response.Prop("result");
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task WriteAsync(object message, CancellationToken token)
    {
        await _write.WaitAsync(token);
        try
        {
            await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), token);
            await _process.StandardInput.FlushAsync(token);
        }
        finally { _write.Release(); }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                JsonElement message;
                try { message = JsonSerializer.Deserialize<JsonElement>(line); }
                catch (JsonException) { continue; }
                var method = message.Str("method");
                var hasId = message.Prop("id").ValueKind is JsonValueKind.Number or JsonValueKind.String;
                if (method.Length == 0)
                {
                    if (hasId && message.Num("id") is { } id && _pending.TryGetValue((long)id, out var reply))
                        reply.TrySetResult(message);
                }
                else if (hasId && method == CodexCommandReview.Method && Reviews.Requested != null)
                    _ = ReviewAsync(message);
                else if (hasId) await DeclineAsync(message, method);
                else
                {
                    Reviews.Observe(method, message.Prop("params"));
                    try { Notified?.Invoke(method, message.Prop("params")); }
                    catch (Exception error) { Log.Warning($"Codex notification handler failed ({error.GetType().Name})."); }
                }
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
        Reviews.Close();
        foreach (var pending in _pending.Values)
            pending.TrySetException(new CodexAppServerException("The Codex app server stopped."));
    }

    private async Task ReviewAsync(JsonElement request)
    {
        try
        {
            if (await Reviews.ReplyAsync(request) is { } reply) await WriteAsync(reply, CancellationToken.None);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Log.Warning("Could not send a command review to Codex.");
        }
    }

    // Unsupported requests and connections without a user review path stay closed.
    private async Task DeclineAsync(JsonElement request, string method)
    {
        Log.Warning($"Declined a Codex request Skyreach cannot answer ({method}).");
        try
        {
            await WriteAsync(new
            {
                jsonrpc = "2.0", id = request.Prop("id"),
                error = new { code = -32601, message = "Skyreach cannot answer this request." }
            }, CancellationToken.None);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    private volatile bool _endAll;
    public void EndAll() => _endAll = true;

    public async ValueTask DisposeAsync()
    {
        Reviews.Close();
        try
        {
            var ended = _process.HasExited;
            if (!ended)
            {
                _process.StandardInput.Close();
                ended = _process.WaitForExit(1000);
            }
            if (!ended || _endAll) _process.Kill();
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { }
        await _reader.WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => { });
        _process.Dispose();
        _write.Dispose();
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

/// <summary>An ACP error reply. A failed prompt may already have reached the agent.</summary>
internal sealed class AcpException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>A connection to one ACP process. Updates arrive in order on a worker thread.</summary>
internal interface IAcp : IAsyncDisposable
{
    Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token);
    Task NotifyAsync(string method, object parameters);
    /// <summary>What happens in the session, as the "update" of the protocol.</summary>
    event Action<JsonElement>? Updated;
    /// <summary>The agent wanted an approval for this, and nobody is there to give one.</summary>
    event Action<string>? Refused;
    /// <summary>It accepts recordings. Whether the model hears them is another question.</summary>
    bool TakesAudio => true;
    bool TakesImages => false;
    bool SupportsHttp => false;
    void ListenTo(string sessionId) { }
    /// <summary>The process is gone.</summary>
    bool HasEnded => false;
    /// <summary>The user stopped its work: when it closes, end everything that it started too, also what it left in the background.</summary>
    void EndAll() { }
}

internal sealed class AcpConnection : IAcp
{
    internal sealed record Errors(string Name, string TooOld, string SignedOut, string Ended);
    private readonly Errors _errors;
    private volatile string? _session;
    public void ListenTo(string sessionId) => _session = sessionId;
    public bool TakesImages { get; private set; }
    public bool SupportsHttp { get; private set; }
    private readonly CliProcess _process;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _write = new(1);
    private readonly Task _reader;
    private long _id;
    private volatile bool _over;
    public event Action<JsonElement>? Updated;
    public event Action<string>? Refused;
    public bool TakesAudio { get; private set; }
    public bool HasEnded => _over;

    private AcpConnection(CliProcess process, Errors errors)
    {
        _process = process;
        _errors = errors;
        // Its diagnostics can contain private text.
        _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        _reader = Task.Run(ReadAsync);
    }

    public static async Task<IAcp> StartAsync(ProcessStartInfo command, Errors errors, CancellationToken token, bool keepTree)
    {
        AcpConnection agent;
        try { agent = new(CliProcess.Start(command, keepTree), errors); }
        catch (System.ComponentModel.Win32Exception error) { throw new AgentError(error.Message == CliProcess.KeepsRights ? error.Message : errors.TooOld); }
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var about = await agent.CallAsync("initialize", new
            {
                protocolVersion = 1, clientInfo = new { name = "Skyreach", version = typeof(AcpConnection).Assembly.GetName().Version!.ToString() },
                clientCapabilities = new { fs = new { readTextFile = false, writeTextFile = false }, terminal = false }
            }, limit.Token);
            if (about.Num("protocolVersion") != 1 || about.Prop("agentCapabilities").Prop("sessionCapabilities").Prop("resume").ValueKind != JsonValueKind.Object) throw new AgentError(errors.TooOld);
            agent.TakesAudio = about.Prop("agentCapabilities").Prop("promptCapabilities").Bool("audio");
            agent.TakesImages = about.Prop("agentCapabilities").Prop("promptCapabilities").Bool("image");
            agent.SupportsHttp = about.Prop("agentCapabilities").Prop("mcpCapabilities").Bool("http");
            return agent;
        }
        catch (Exception error)
        {
            await agent.DisposeAsync();
            // An older version knows no "acp" and ends at once.
            if (error is AcpException or IOException || error is OperationCanceledException && !token.IsCancellationRequested) throw new AgentError(errors.TooOld);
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
            if (_over) throw new IOException(_errors.Ended);
            await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }).WaitAsync(token);
            var response = await reply.Task.WaitAsync(token);
            if (response.Prop("error") is { ValueKind: JsonValueKind.Object } error)
            {
                var code = (int)(error.Num("code") ?? 0);
                Log.Warning($"{_errors.Name} refused {method} (code {code}).");
                throw code == -32000 ? new AgentError(_errors.SignedOut) : new AcpException(code, error.Str("message"));
            }
            return response.Prop("result");
        }
        finally { _pending.TryRemove(id, out _); }
    }

    public Task NotifyAsync(string method, object parameters) => WriteAsync(new { jsonrpc = "2.0", method, @params = parameters });

    private async Task WriteAsync(object message)
    {
        await _write.WaitAsync();
        try
        {
            await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message));
            await _process.StandardInput.FlushAsync();
        }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException) { throw new IOException(_errors.Ended); }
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
                if (message.Str("method") is not { Length: > 0 } method)
                {
                    if (message.Num("id") is { } id && _pending.TryGetValue((long)id, out var reply)) reply.TrySetResult(message);
                }
                else if (message.Prop("id").ValueKind is JsonValueKind.Number or JsonValueKind.String) await AnswerAsync(message, method);
                else if (method == "session/update" && (_session == null || message.Prop("params").Str("sessionId") == _session))
                    try { Updated?.Invoke(message.Prop("params").Prop("update")); }
                    catch (Exception error) { Log.Warning($"An update from {_errors.Name} could not be handled ({error.GetType().Name})."); }
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
        _over = true;
        foreach (var pending in _pending.Values) pending.TrySetException(new IOException(_errors.Ended));
    }

    /// <summary>A rule of the user asks before this action even now. Only the user can allow it, so the answer is no.</summary>
    internal static object Rejection(JsonElement request) =>
        request.Items("options").FirstOrDefault(o => o.Str("kind") == "reject_once") is { ValueKind: JsonValueKind.Object } no
            ? new { outcome = new { outcome = "selected", optionId = no.Str("optionId") } } : new { outcome = new { outcome = "cancelled" } };

    private async Task AnswerAsync(JsonElement message, string method)
    {
        Log.Warning($"Declined a {_errors.Name} request Skyreach cannot answer ({method}).");
        var asks = method == "session/request_permission";
        if (asks) Refused?.Invoke(message.Prop("params").Prop("toolCall").Str("kind", "other"));
        try
        {
            await WriteAsync(asks ? new { jsonrpc = "2.0", id = message.Prop("id"), result = Rejection(message.Prop("params")) }
                : new { jsonrpc = "2.0", id = message.Prop("id"), error = new { code = -32601, message = "Skyreach cannot answer this request." } });
        }
        catch (IOException) { }
    }

    private volatile bool _endAll;
    public void EndAll() => _endAll = true;

    public async ValueTask DisposeAsync()
    {
        try
        {
            _process.StandardInput.Close();
            if (!_process.WaitForExit(2000) || _endAll) _process.Kill();
        }
        catch (Exception error) when (error is InvalidOperationException or IOException) { _process.Kill(); }
        await _reader.WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => { }, TaskScheduler.Default);
        _process.Dispose();
    }
}

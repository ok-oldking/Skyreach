using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat.Antigravity;

/// <summary>Antigravity answered with an error, so it did not do what it was asked.</summary>
internal sealed class AcpException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>A connection to one <c>agy acp</c> process. Updates arrive in order on a worker thread.</summary>
internal interface IAcp : IAsyncDisposable
{
    Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token);
    Task NotifyAsync(string method, object parameters);
    /// <summary>What happens in the session, as the "update" of the protocol.</summary>
    event Action<JsonElement>? Updated;
    /// <summary>Antigravity wanted an approval for this, and nobody is there to give one.</summary>
    event Action<string>? Refused;
    /// <summary>It accepts recordings. Whether the model hears them is another question.</summary>
    bool TakesAudio => true;
    /// <summary>The process is gone.</summary>
    bool HasEnded => false;
    /// <summary>The user stopped its work: when it closes, end everything that it started too, also what it left in the background.</summary>
    void EndAll() { }
}

/// <summary>Antigravity's command line program, which speaks the Agent Client Protocol.</summary>
internal sealed class AntigravityCli : IAcp
{
    internal const string Missing = "Antigravity's command line program (agy) is not installed. Install it as https://antigravity.google/docs/getting-started describes, sign in with \"agy login\", and send the task again.";
    internal const string SignedOut = "Antigravity's command line program (agy) is not signed in. Sign in with \"agy login\" and send the task again.";
    internal const string TooOld = "The installed Antigravity command line program (agy) does not start for Skyreach. Update it with \"agy update\" and send the task again.";
    internal const string NoModels = "Antigravity did not tell which models it offers. Update its command line program (agy) or sign in again with \"agy login\".";
    internal const string Ended = "Antigravity's command line program ended before the task finished.";
    private const int NeedsSignIn = -32000;

    internal static string? Find(string path, string localData) => path.Split(Path.PathSeparator).Select(f => f.Trim().Trim('"')).Append(Path.Combine(localData, "agy", "bin"))
        .Where(Path.IsPathFullyQualified).Select(f => Path.Combine(f, OperatingSystem.IsWindows() ? "agy.exe" : "agy")).FirstOrDefault(File.Exists);
    public static string? Find() => Find(Environment.GetEnvironmentVariable("PATH") ?? "", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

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

    private AntigravityCli(CliProcess process)
    {
        _process = process;
        // Its diagnostics can contain private text.
        _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        _reader = Task.Run(ReadAsync);
    }

    public static Task<IAcp> StartAsync(string folder, CancellationToken token) =>
        StartAsync(Command(Find() ?? throw new AgentError(Missing), folder), token);

    public static Task<IAcp> StartForTaskAsync(string folder, CancellationToken token)
    {
        var command = Command(Find() ?? throw new AgentError(Missing), folder);
        command.Environment[CliProcess.TaskVariable] = "1";
        return StartAsync(command, token, keepTree: true);
    }

    public static async Task<IAcp> StartAsync(ProcessStartInfo command, CancellationToken token, bool keepTree = false)
    {
        AntigravityCli agent;
        try { agent = new(CliProcess.Start(command, keepTree)); }
        catch (System.ComponentModel.Win32Exception error) { throw new AgentError(error.Message == CliProcess.KeepsRights ? error.Message : TooOld); }
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var about = await agent.CallAsync("initialize", new
            {
                protocolVersion = 1, clientInfo = new { name = "Skyreach", version = typeof(AntigravityCli).Assembly.GetName().Version!.ToString() },
                clientCapabilities = new { fs = new { readTextFile = false, writeTextFile = false }, terminal = false }
            }, limit.Token);
            if (about.Num("protocolVersion") != 1 || about.Prop("agentCapabilities").Prop("sessionCapabilities").Prop("resume").ValueKind != JsonValueKind.Object) throw new AgentError(TooOld);
            agent.TakesAudio = about.Prop("agentCapabilities").Prop("promptCapabilities").Bool("audio");
            return agent;
        }
        catch (Exception error)
        {
            await agent.DisposeAsync();
            // An older version knows no "acp" and ends at once.
            if (error is AcpException or IOException || error is OperationCanceledException && !token.IsCancellationRequested) throw new AgentError(TooOld);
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
            if (_over) throw new IOException(Ended);
            await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters });
            var response = await reply.Task.WaitAsync(token);
            if (response.Prop("error") is { ValueKind: JsonValueKind.Object } error)
            {
                var code = (int)(error.Num("code") ?? 0);
                Log.Warning($"Antigravity refused {method} (code {code}).");
                throw code == NeedsSignIn ? new AgentError(SignedOut) : new AcpException(code, error.Str("message"));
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
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException) { throw new IOException(Ended); }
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
                else if (method == "session/update")
                    try { Updated?.Invoke(message.Prop("params").Prop("update")); }
                    catch (Exception error) { Log.Warning($"An update from Antigravity could not be handled ({error.GetType().Name})."); }
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
        _over = true;
        foreach (var pending in _pending.Values) pending.TrySetException(new IOException(Ended));
    }

    /// <summary>A rule of the user asks before this action even now. Only the user can allow it, so the answer is no.</summary>
    internal static object Rejection(JsonElement request) =>
        request.Items("options").FirstOrDefault(o => o.Str("kind") == "reject_once") is { ValueKind: JsonValueKind.Object } no
            ? new { outcome = new { outcome = "selected", optionId = no.Str("optionId") } } : new { outcome = new { outcome = "cancelled" } };

    private async Task AnswerAsync(JsonElement message, string method)
    {
        Log.Warning($"Declined an Antigravity request Skyreach cannot answer ({method}).");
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

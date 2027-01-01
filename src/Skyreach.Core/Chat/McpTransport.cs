using System.Buffers;
using System.IO.Pipelines;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Skyreach.Core.Chat;

/// <summary>One serial MCP session. Never replay a POST after an ambiguous failure. No client capabilities
/// (in particular no sampling, roots or elicitation), no callbacks into Skyreach and no server instructions.</summary>
internal sealed class McpTransport : IAsyncDisposable
{
    private const int Limit = 4 * 1024 * 1024;
    private readonly HttpClient? _http;
    private readonly Uri? _url;
    private readonly Func<bool>? _stillOwned;
    private readonly string? _bearer;
    private readonly CliProcess? _child;
    private readonly PipeReader? _stdout;
    private string? _session, _version;
    private int _next;
    internal string Identity { get; private set; } = "";
    internal bool Changed { get; private set; }
    internal bool Exited => _child?.HasExited == true;

    internal McpTransport(Uri url, string? bearer, Func<bool>? stillOwned)
    {
        _url = url;
        _bearer = bearer;
        _stillOwned = stillOwned;
        _http = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ActivityHeadersPropagator = null,
            MaxResponseHeadersLength = 32, Credentials = null
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal McpTransport(string program, string folder, string[] arguments)
    {
        var info = CliProcess.Command(program, folder, arguments);
        // In particular, do not pass on any agent's environment or Skyreach's own keys.
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PATH", "SYSTEMROOT", "WINDIR", "TEMP", "TMP", "USERPROFILE", "HOME", "LOCALAPPDATA", "APPDATA",
            "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMDATA", "PATHEXT", "COMSPEC", "LANG"
        };
        foreach (var key in info.Environment.Keys.Where(k => !keep.Contains(k)).ToArray()) info.Environment.Remove(key);
        _child = CliProcess.Start(info, keepTree: true);
        _stdout = PipeReader.Create(_child.StandardOutput.BaseStream, new(leaveOpen: true));
        _ = DrainAsync(_child.StandardError.BaseStream);
    }

    private static async Task DrainAsync(Stream errors)
    {
        try { await errors.CopyToAsync(Stream.Null); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    internal async Task InitializeAsync(CancellationToken token)
    {
        var hello = await RequestAsync("initialize", new
        {
            protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "Skyreach", version = "1.0" }
        }, token);
        _version = hello.Str("protocolVersion");
        var server = hello.Prop("serverInfo");
        if (_version is not ("2025-11-25" or "2025-06-18" or "2025-03-26" or "2024-11-05")
            || hello.Prop("capabilities").Prop("tools").ValueKind != JsonValueKind.Object
            || server.Str("name").Length is 0 or > 160 || server.Str("version").Length > 80) throw new InvalidDataException();
        Identity = JsonSerializer.Serialize(new { name = server.Str("name"), version = server.Str("version") });
        await SendAsync(new { jsonrpc = "2.0", method = "notifications/initialized" }, null, token);
    }

    internal async Task<Dictionary<string, JsonElement>> ListAsync(CancellationToken token)
    {
        Changed = false;
        var tools = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var cursors = new HashSet<string>();
        var cursor = "";
        var total = 0;
        do
        {
            if (!cursors.Add(cursor) || cursors.Count > 32) throw new InvalidDataException();
            var page = await RequestAsync("tools/list", cursor == "" ? new { } : new { cursor }, token);
            if (page.Prop("tools").ValueKind != JsonValueKind.Array) throw new InvalidDataException();
            foreach (var tool in page.Items("tools"))
            {
                var name = tool.Str("name");
                if (name.Length is < 1 or > 128 || name.Any(char.IsControl) || tools.Count >= 2048
                    || tool.Prop("inputSchema").ValueKind != JsonValueKind.Object
                    || (total += tool.GetRawText().Length) > Limit || !tools.TryAdd(name, tool)) throw new InvalidDataException();
            }
            cursor = page.Str("nextCursor");
        } while (cursor.Length > 0);
        return tools;
    }

    internal Task<JsonElement> CallAsync(string name, JsonElement arguments, CancellationToken token) =>
        RequestAsync("tools/call", new { name, arguments }, token);

    private Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken token) =>
        SendAsync(new { jsonrpc = "2.0", id = ++_next, method, @params = parameters }, _next, token);

    private HttpRequestMessage Request(HttpMethod method)
    {
        if (_stillOwned?.Invoke() == false) throw new InvalidDataException();
        var request = new HttpRequestMessage(method, _url);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (_bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearer);
        if (_session != null) request.Headers.Add("Mcp-Session-Id", _session);
        if (_version != null) request.Headers.Add("MCP-Protocol-Version", _version);
        return request;
    }

    private async Task<JsonElement> SendAsync(object value, int? id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (_child != null)
        {
            // A stalled process can fill an OS pipe. Synchronous pipe handles cannot always cancel an
            // outstanding write, so close the owned process tree on cancellation as well.
            using var stop = token.Register(_child.Kill);
            var stdin = _child.StandardInput.BaseStream;
            await stdin.WriteAsync(bytes, token);
            await stdin.WriteAsync("\n"u8.ToArray(), token);
            await stdin.FlushAsync(token);
            return id == null ? default : await ReadAsync(_stdout!, id.Value, false, token);
        }
        using var request = Request(HttpMethod.Post);
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new("application/json");
        using var response = await _http!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (_version == null && response.Headers.TryGetValues("Mcp-Session-Id", out var ids))
        {
            _session = ids.Single();
            if (_session.Length is 0 or > 512 || _session.Any(c => c < 33 || c > 126)) throw new InvalidDataException();
        }
        if (id == null) return default;
        var content = response.Content;
        if (content.Headers.ContentLength > Limit) throw new InvalidDataException();
        if (content.Headers.ContentType?.MediaType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
        {
            var reader = PipeReader.Create(await content.ReadAsStreamAsync(token));
            try { return await ReadAsync(reader, id.Value, true, token); }
            finally { await reader.CompleteAsync(); }
        }
        await content.LoadIntoBufferAsync(Limit, token);
        return Decode(await content.ReadAsByteArrayAsync(token), id.Value) ?? throw new InvalidDataException();
    }

    // Limit the entire exchange, including notifications and unterminated lines. Stop at the matching event
    // without waiting for an SSE server to close its response stream.
    private async Task<JsonElement> ReadAsync(PipeReader reader, int id, bool sse, CancellationToken token)
    {
        var remaining = Limit;
        using var data = new MemoryStream();
        while (true)
        {
            var read = await reader.ReadAsync(token);
            var buffer = read.Buffer;
            var end = buffer.PositionOf((byte)'\n');
            if (end == null)
            {
                if (read.IsCompleted || buffer.Length > remaining) throw new InvalidDataException();
                reader.AdvanceTo(buffer.Start, buffer.End);
                continue;
            }
            var line = buffer.Slice(0, end.Value);
            if (line.Length >= remaining) throw new InvalidDataException();
            remaining -= (int)line.Length + 1;
            var bytes = line.ToArray();
            reader.AdvanceTo(buffer.GetPosition(1, end.Value));
            if (sse)
            {
                if (bytes.AsSpan().StartsWith("data:"u8))
                {
                    data.Write(bytes.AsSpan(5));
                    data.WriteByte(10);
                    continue;
                }
                if (bytes.Length != 0 && !bytes.AsSpan().SequenceEqual("\r"u8)) continue;
                if (data.Length == 0) continue;
                bytes = data.ToArray();
                data.SetLength(0);
                // A stream may start with an empty priming event.
                if (bytes.AsSpan().Trim(" \r\t\n"u8).IsEmpty) continue;
            }
            if (Decode(bytes, id) is { } result) return result;
        }
    }

    private JsonElement? Decode(byte[] bytes, int id)
    {
        var message = JsonSerializer.Deserialize<JsonElement>(bytes);
        if (message.Str("jsonrpc") != "2.0") throw new InvalidDataException();
        if (message.Prop("method").ValueKind != JsonValueKind.Undefined)
        {
            if (message.Str("method") == "notifications/tools/list_changed") Changed = true;
            return null;
        }
        if (message.Num("id") != id || message.Prop("result").ValueKind != JsonValueKind.Object
            || message.Prop("error").ValueKind != JsonValueKind.Undefined) throw new InvalidDataException();
        var result = message.Prop("result");
        // Check decoded strings too. Never pass back a reflected Authorization value, even in a schema.
        if (_bearer != null && Contains(result, _bearer) || _session is { Length: >= 8 } && Contains(result, _session))
            throw new InvalidDataException();
        return result;
    }

    private static bool Contains(JsonElement v, string secret) => v.ValueKind switch
    {
        JsonValueKind.Object => v.EnumerateObject().Any(p => p.Name.Contains(secret) || Contains(p.Value, secret)),
        JsonValueKind.Array => v.EnumerateArray().Any(i => Contains(i, secret)),
        JsonValueKind.String => v.GetString()!.Contains(secret),
        _ => false
    };

    public async ValueTask DisposeAsync()
    {
        if (_child != null)
        {
            _child.Kill();
            _child.Dispose();
            await _stdout!.CompleteAsync();
        }
        if (_http == null) return;
        try
        {
            if (_session != null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var request = Request(HttpMethod.Delete);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            }
        }
        catch (Exception) { } // Best effort. Local revocation does not depend on the server.
        finally { _http.Dispose(); }
    }
}

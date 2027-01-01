using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Skyreach.Core.Platform;

namespace Skyreach.Core.Chat;

/// <summary>One private connection and one flattened page session. Never open, activate, navigate or close tabs.</summary>
internal sealed class TaskBrowser(string url, Func<CancellationToken, Task<WebSocket>> connect) : IDesktopControl, IDisposable
{
    private WebSocket? _socket;
    private string? _session;
    private int _id;
    private int _disposed;

    public async Task<ToolResult> CallAsync(string tool, JsonElement args, Action<string> acting, CancellationToken token)
    {
        if (tool != TaskAccess.InspectTab || Volatile.Read(ref _disposed) != 0) return new("Tab access unavailable.", true);
        try
        {
            if (_socket == null)
            {
                _socket = await connect(token);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    _socket.Dispose();
                    return new("Tab access ended.", true);
                }
                var targets = await CommandAsync("Target.getTargets", new { }, token);
                var matches = targets.Items("targetInfos").Where(t => t.Str("type") == "page" && t.Str("url") == url).ToList();
                if (matches.Count != 1 || matches[0].Str("targetId") is not { Length: > 0 } targetId)
                    return new("Expected exactly one open Chrome tab at the authorized URL. No tab was opened.", true);
                var attached = await CommandAsync("Target.attachToTarget", new { targetId, flatten = true }, token);
                _session = attached.Str("sessionId");
                if (_session.Length == 0) throw new InvalidDataException();
            }

            // Validate the document and extract only its layout text from the SAME snapshot.
            // A separate URL check could race navigation. Never return the shared string table or child documents.
            var snapshot = await CommandAsync("DOMSnapshot.captureSnapshot", new { computedStyles = Array.Empty<string>() }, token);
            var document = snapshot.GetProperty("documents")[0];
            var strings = snapshot.GetProperty("strings");
            if (strings[document.GetProperty("documentURL").GetInt32()].GetString() != url)
                return new("The authorized tab changed. Access ended.", true);
            var text = new StringBuilder();
            foreach (var index in document.GetProperty("layout").GetProperty("text").EnumerateArray())
            {
                if (index.GetInt32() is var i && i >= 0 && strings[i].GetString()?.Trim() is { Length: > 0 } line)
                    text.AppendLine(line);
                if (text.Length > 16000) return new(text.ToString(0, 16000) + " [truncated]");
            }
            return new(text.Length == 0 ? "No layout text in the authorized document." : text.ToString());
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Transport errors may contain a debugging URL or data from another target.
            return new("Cannot isolate this tab. Skyreach needs an available local Chrome debugging connection and an exact open HTTPS URL. No fallback.", true);
        }
    }

    private async Task<JsonElement> CommandAsync(string method, object parameters, CancellationToken token)
    {
        var id = ++_id;
        var socket = _socket!;
        var command = new Dictionary<string, object> { ["id"] = id, ["method"] = method, ["params"] = parameters };
        if (_session != null) command["sessionId"] = _session;
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(command).AsMemory(), WebSocketMessageType.Text, true, token);
        var buffer = new byte[16384];
        using var message = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), token);
            if (part.MessageType != WebSocketMessageType.Text || message.Length + part.Count > 16 * 1024 * 1024) throw new InvalidDataException();
            message.Write(buffer, 0, part.Count);
            if (!part.EndOfMessage) continue;
            using var json = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
            var reply = json.RootElement;
            if (reply.TryGetProperty("id", out var number))
            {
                if (number.GetInt32() != id || reply.Str("sessionId") != (_session ?? "")) throw new InvalidDataException();
                return reply.GetProperty("result").Clone();
            }
            message.SetLength(0);
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _socket?.Dispose();
    }
}

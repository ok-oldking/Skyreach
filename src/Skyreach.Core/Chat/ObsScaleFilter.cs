using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Skyreach.Core.Chat;

/// <summary>OBS WebSocket v5 has no standard scale filter request. Use only our narrow vendor extension.</summary>
public static class ObsScaleFilter
{
    internal static readonly string[] Filters = ["disabled", "point", "bicubic", "bilinear", "lanczos", "area"];
    private const string Unavailable = "OBS scale filtering unavailable. Check the local OBS WebSocket server, authentication and Skyreach OBS bridge. No menu was opened.";
    private const string Unconfirmed = "OBS did not confirm the change. Read the filter before trying again. No menu was opened.";

    public static Task<ToolResult> CallAsync(JsonElement args, Action<string> acting, CancellationToken token) =>
        RunAsync(args, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "obs-studio", "plugin_config", "obs-websocket", "config.json"), acting, token);

    internal static async Task<ToolResult> RunAsync(JsonElement args, string path, Action<string> acting, CancellationToken token)
    {
        var scene = args.Str("scene");
        var source = args.Str("source");
        var filter = args.Str("filter");
        var id = args.Prop("item_id");
        if (string.IsNullOrWhiteSpace(scene) || string.IsNullOrWhiteSpace(source) || scene.Contains('\0') || source.Contains('\0') ||
            args.Prop("filter").ValueKind != JsonValueKind.Undefined && !Filters.Contains(filter) ||
            id.ValueKind != JsonValueKind.Undefined && (id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var n) || n < 1))
            return new("Give an exact scene, source, optional positive item_id and a supported filter.", true);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        var ct = limit.Token;
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        bool writing = false;
        try
        {
            var config = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllBytesAsync(path, ct));
            if (config.Prop("server_enabled").ValueKind != JsonValueKind.True) return new("OBS WebSocket is disabled. No menu was opened.", true);
            var port = config.Prop("server_port");
            if (port.ValueKind != JsonValueKind.Number || !port.TryGetInt32(out var number) || number is < 1 or > 65535)
                return new(Unavailable, true);
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{number}/"), ct);
            var hello = await ReadAsync(0);
            var auth = hello.Prop("authentication");
            var identify = new Dictionary<string, object> { ["rpcVersion"] = 1, ["eventSubscriptions"] = 0 };
            if (auth.ValueKind == JsonValueKind.Object)
            {
                if (config.Str("server_password") is not { Length: > 0 } password ||
                    auth.Str("salt") is not { Length: > 0 } salt || auth.Str("challenge") is not { Length: > 0 } challenge)
                    return new(Unavailable, true);
                identify["authentication"] = Digest(Digest(password + salt) + challenge);
            }
            else if (config.Bool("auth_required")) return new(Unavailable, true);
            await SendAsync(1, identify);
            await ReadAsync(2);

            long item = id.ValueKind == JsonValueKind.Number ? id.GetInt64() : 0;
            var before = await RequestAsync("");
            if (before.Str("error") == "ambiguous") return new("Multiple matching sources. Specify item_id.", true);
            if (before.Str("error") == "missing") return new("No matching scene item in OBS.", true);
            if (!Valid(before)) return new(Unavailable, true);
            item = before.Prop("itemId").GetInt64();
            if (filter.Length > 0 && before.Str("filter") != filter)
            {
                acting("OBS Studio");
                writing = true;
                var after = await RequestAsync(filter);
                if (!Valid(after) || after.Str("filter") != filter) return new(Unconfirmed, true);
            }
            return new(JsonSerializer.Serialize(new { scene, source, item_id = item, filter = filter.Length == 0 ? before.Str("filter") : filter }));

            bool Valid(JsonElement result) => result.Str("scene") == scene && result.Str("source") == source &&
                result.Prop("itemId") is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var found) &&
                found > 0 && (item == 0 || item == found) && Filters.Contains(result.Str("filter"));

            async Task<JsonElement> RequestAsync(string set)
            {
                var requestId = Guid.NewGuid().ToString("N");
                await SendAsync(6, new
                {
                    requestId, requestType = "CallVendorRequest",
                    requestData = new { vendorName = "skyreach", requestType = "ScaleFilter", requestData = new { scene, source, itemId = item, filter = set } }
                });
                var reply = await ReadAsync(7);
                if (reply.Str("requestId") != requestId || reply.Str("requestType") != "CallVendorRequest" || reply.Prop("requestStatus").Prop("result").ValueKind != JsonValueKind.True)
                    throw new InvalidDataException();
                return reply.Prop("responseData").Prop("responseData");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or WebSocketException
            or JsonException or OperationCanceledException or InvalidOperationException)
        {
            // Neither the config, challenge response, nor arbitrary server errors belong in the chat or logs.
            return new(writing ? Unconfirmed : Unavailable, true);
        }

        static string Digest(string text) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        Task SendAsync(int op, object d) => socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(new { op, d })),
            WebSocketMessageType.Text, true, ct);

        async Task<JsonElement> ReadAsync(int op)
        {
            var buffer = new byte[16384];
            int length = 0;
            while (length < buffer.Length)
            {
                var part = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
                if (part.MessageType != WebSocketMessageType.Text) throw new InvalidDataException();
                length += part.Count;
                if (!part.EndOfMessage) continue;
                var packet = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, length));
                if (packet.Num("op") != op) throw new InvalidDataException();
                return packet.Prop("d");
            }
            throw new InvalidDataException();
        }
    }
}

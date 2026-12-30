using System.Text;
using System.Text.Json;

namespace Skyreach.Core.Chat.Dsh;

/// <summary>One prompt per process. Resume in the same folder and attach only this turn's MCP server.</summary>
internal sealed class DshTurn(DshCli.Connect connect)
{
    internal Action<string>? Opened;
    internal Action? Accepted;
    internal Action<string>? Output;
    internal Action<ModelUse>? Used;
    internal Action<string>? Progress;
    internal AgentSteps Steps { get; } = new();
    internal bool Submitted { get; private set; }
    internal bool Confirmed { get; private set; }
    internal bool Cancelled { get; private set; }
    internal TokenUse? Tokens { get; private set; }
    private readonly StringBuilder _answer = new();
    private bool _afterTool, _refused, _unsupported;

    private void Accept()
    {
        if (Confirmed) return;
        Confirmed = true;
        Accepted?.Invoke();
    }

    private void Update(JsonElement update)
    {
        Steps.Antigravity(update);
        switch (update.Str("sessionUpdate"))
        {
            case "tool_call":
            case "tool_call_update":
                Accept();
                _afterTool = true;
                if (update.Str("title") is { Length: > 0 } title) Progress?.Invoke(title);
                break;
            case "agent_message_chunk":
                var content = update.Prop("content");
                if (content.Str("type") != "text") { _unsupported = true; break; }
                if (content.Str("text") is not { Length: > 0 } text) break;
                Accept();
                if (_afterTool) _answer.Clear();
                _afterTool = false;
                _answer.Append(text);
                Output?.Invoke(_answer.ToString());
                break;
            // Thought and context usage notifications are not answers or proof of delivery.
        }
    }

    internal static List<object> Input(ChatRequest request, string instructions, bool images)
    {
        if (request.OggOpus != null && string.IsNullOrWhiteSpace(request.Transcript))
            throw new AgentError("DeepSeek Harness needs a transcript. Enable local speech recognition in Skyreach.");
        if (!images && request.Pictures.Count > 0 || request.Attachments.Count(a => a.Kind == AttachmentKind.Image) > request.Pictures.Count)
            throw new AgentError(DshCli.Images);
        var parts = new List<object>();
        void Text(string? text)
        {
            if (!string.IsNullOrEmpty(text)) parts.Add(new { type = "text", text = text + "\n\n" });
        }
        Text(instructions);
        if (request.Handover is { Length: > 0 } handover) Text(ClaudeCli.Note(ClaudeCli.HandoverNote, handover));
        if (request.Heard is { Length: > 0 } heard) Text(ClaudeCli.Note(ClaudeCli.HeardNote, heard));
        if (request.Snapshots is { Length: > 0 } snapshots) Text(ClaudeCli.Note(ClaudeCli.SnapshotsNote, snapshots));
        if (request.FreeMic) Text(ClaudeCli.OpenMicrophone);
        var recording = request.OggOpus != null && request.Stamp?.VoiceId != null;
        if (recording) Text(request.Stamp!.Add(request.Transcript!.Trim()));
        else if (request.OggOpus != null && request.Transcript != request.Text) Text(request.Transcript);
        foreach (var bytes in request.Pictures)
        {
            var data = bytes.AsSpan();
            var mime = data.StartsWith(new byte[] { 137, 80, 78, 71 }) ? "image/png"
                : data.StartsWith(new byte[] { 255, 216, 255 }) ? "image/jpeg"
                : data.StartsWith("GIF8"u8) ? "image/gif"
                : data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8) ? "image/webp"
                : throw new AgentError(DshCli.Images);
            parts.Add(new { type = "image", mimeType = mime, data = Convert.ToBase64String(bytes) });
        }
        if ((recording ? request.Message : request.AgentMessage) is { Length: > 0 } message)
            parts.Add(new { type = "text", text = recording ? "Typed text and attachments:\n" + message : message });
        return parts;
    }

    internal async Task<string> RunAsync(string folder, string? chat, bool readOnly, bool task, ChatRequest request,
        ModelChoice? choice, CodexMcpHost? host, string? instructions, CancellationToken token)
    {
        using var start = CancellationTokenSource.CreateLinkedTokenSource(token);
        start.CancelAfter(TimeSpan.FromSeconds(45));
        await using var acp = await connect(folder, readOnly, task, start.Token);
        if (host != null && !acp.SupportsHttp) throw new AgentError(DshCli.Unavailable);
        var key = host?.AdmitSession();
        var parameters = new Dictionary<string, object>
        {
            ["cwd"] = folder,
            ["mcpServers"] = host == null ? Array.Empty<object>() : new[] { new { type = "http", name = "skyreach", url = host.Url,
                headers = new[] { new { name = "Authorization", value = "Bearer " + key } } } }
        };
        if (chat != null) parameters["sessionId"] = chat;
        var opened = await acp.CallAsync(chat == null ? "session/new" : "session/resume", parameters, start.Token);
        var id = opened.Str("sessionId", chat ?? "");
        if (string.IsNullOrWhiteSpace(id) || chat != null && id != chat || opened.ValueKind != JsonValueKind.Object)
            throw new AgentError(DshCli.Gone);
        try
        {
            acp.ListenTo(id);
            var options = opened;
            if (DshCli.Models(opened).Models.Count == 0) throw new AgentError(DshCli.NoModels);
            string Current(string field) => DshCli.Option(options, field).Str("currentValue");
            async Task Select(string field, string value)
            {
                if (value.Length == 0 || value == Current(field)) return;
                var list = DshCli.Models(options);
                if (field == "model" ? list.Find(value) == null : !list.AnyEfforts.Contains(value)) throw new AgentError(DshCli.Model);
                options = await acp.CallAsync("session/set_config_option", new { sessionId = id, configId = field, value }, start.Token);
                if (Current(field) != value) throw new AgentError(DshCli.Model);
            }
            if (choice != null)
            {
                await Select("model", choice.Model);
                await Select("reasoning_effort", choice.Effort);
                if (choice.Model.Length > 0 && choice.Model != Current("model")) throw new AgentError(DshCli.Model);
            }
            // Resume can retain a now unauthorized selection. Check it without changing
            // this conversation or sending anything to a different provider.
            if (Current("model") == DshCli.Option(opened, "model").Str("currentValue") && DshCli.MayBePlaceholder(opened)
                && (await DshCli.ModelsAsync(connect, folder, start.Token)).Find(Current("model")) == null)
                throw new AgentError(DshCli.Model);
            var prompt = Input(request, host?.Instructions(instructions, DshCli.Name) ?? instructions ?? "", acp.TakesImages);
            var model = Current("model");
            var selected = DshCli.Models(options).Find(model) ?? throw new AgentError(DshCli.Model);
            Used?.Invoke(new(task ? model : selected.Name, Current("reasoning_effort")));
            token.ThrowIfCancellationRequested();
            Opened?.Invoke(id);
            acp.Updated += Update;
            acp.Refused += Denied;
            host?.Bind(key);
            Submitted = true;
            var result = await acp.CallAsync("session/prompt", new { sessionId = id, prompt }, token);
            token.ThrowIfCancellationRequested();
            if (result.Str("stopReason") == "cancelled")
            {
                Cancelled = true;
                throw new OperationCanceledException();
            }
            if (_refused) throw new AgentError(DshCli.Refused);
            if (result.Str("stopReason") != "end_turn") throw new AgentError(DshCli.Failed);
            if (_unsupported || _afterTool || string.IsNullOrWhiteSpace(_answer.ToString()))
                throw new AgentError("DeepSeek Harness ended without a final text answer.");
            Tokens = TokenUse.OfAntigravity(result.Prop("usage"));
            return _answer.ToString();
        }
        finally
        {
            host?.Bind(null);
            acp.Updated -= Update;
            acp.Refused -= Denied;
            using var close = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                if (token.IsCancellationRequested && Submitted)
                {
                    acp.EndAll();
                    await acp.NotifyAsync("session/cancel", new { sessionId = id }).WaitAsync(close.Token);
                }
                await acp.CallAsync("session/close", new { sessionId = id }, close.Token);
                if (token.IsCancellationRequested && Submitted) Cancelled = true;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or AcpException or AgentError) { acp.EndAll(); }
        }

        void Denied(string _) => _refused = true;
    }
}

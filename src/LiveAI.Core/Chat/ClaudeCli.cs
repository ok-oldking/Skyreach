using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

internal sealed class ClaudeError(string message) : Exception(message);

/// <summary>One hidden print-mode process per turn. Only the session ID and options go on the command line.</summary>
internal static class ClaudeCli
{
    public const string Missing = "Install Claude Code or Claude Desktop and sign in to Claude Code.";
    public const string Failed = "Claude Code could not finish the reply.";
    private static readonly UTF8Encoding Utf8 = new(false);

    internal static IEnumerable<string> DesktopHomes()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude-Data");
        if (Directory.Exists(root))
            foreach (var folder in Directory.EnumerateDirectories(root, "claude_*")) yield return folder;
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude");
    }

    internal static string? Find()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Append(Path.Combine(home, ".local", "bin"));
        foreach (var folder in folders)
        {
            var dir = folder.Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            var path = Path.Combine(dir, OperatingSystem.IsWindows() ? "claude.exe" : "claude");
            if (File.Exists(path)) return path;
        }
        // The Windows Store desktop app ships a versioned native CLI outside PATH.
        return DesktopHomes().Select(h => Path.Combine(h, "claude-code")).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "claude.exe", new EnumerationOptions
            {
                RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true
            })).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    internal static ProcessStartInfo Command(string exe, string folder, string id, bool resume)
    {
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = folder, CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8,
            ArgumentList =
            {
                "-p", "--safe-mode", "--tools", "", "--strict-mcp-config", "--no-chrome",
                "--disable-slash-commands", "--input-format", "stream-json", "--output-format", "stream-json",
                "--verbose", "--include-partial-messages", resume ? "--resume" : "--session-id", id
            }
        };
        info.Environment["DISABLE_AUTOUPDATER"] = "1";
        return info;
    }

    /// <summary>
    /// Ask Claude Code which models this account can use and which levels each one has. It answers this without asking a model.
    /// </summary>
    internal static async Task<AgentModels> ModelsAsync(string exe, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        using var process = Process.Start(ModelsCommand(exe)) ?? throw new ClaudeError(Missing);
        try
        {
            _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
            await process.StandardInput.WriteLineAsync("""{"type":"control_request","request_id":"models","request":{"subtype":"initialize"}}""".AsMemory(), limit.Token);
            await process.StandardInput.FlushAsync(limit.Token);
            while (await process.StandardOutput.ReadLineAsync(limit.Token) is { } line)
            {
                JsonElement row;
                try { row = JsonSerializer.Deserialize<JsonElement>(line); }
                catch (JsonException) { continue; }
                if (row.Str("type") != "control_response" || row.Prop("response").Str("request_id") != "models") continue;
                var models = AgentModels.Claude(row.Prop("response").Prop("response").Items("models"));
                return models.Models.Count > 0 ? models : throw new ClaudeError(NoModels);
            }
            throw new ClaudeError(NoModels);
        }
        catch (Exception error) when (error is IOException || error is OperationCanceledException && !token.IsCancellationRequested) { throw new ClaudeError(NoModels); }
        finally
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }
    }

    internal const string NoModels = "Claude Code did not tell which models it offers. Update it or sign in again.";

    internal static ProcessStartInfo ModelsCommand(string exe)
    {
        var info = Hidden(exe, Path.GetTempPath());
        foreach (var argument in (string[])["-p", "--no-session-persistence", "--no-chrome", "--strict-mcp-config", "--settings", """{"disableAllHooks":true}""",
            "--input-format", "stream-json", "--output-format", "stream-json", "--verbose"])
            info.ArgumentList.Add(argument);
        return info;
    }

    /// <summary>Do a task with the chat's own tools, settings and permissions. Whatever would need approval is refused.</summary>
    internal static ProcessStartInfo WorkCommand(string exe, string folder, string id, string mode, string? newTitle, bool allowAll = false, ModelRun? run = null)
    {
        var info = Hidden(exe, folder);
        foreach (var argument in (string[])["-p", "--no-chrome", "--input-format", "stream-json", "--output-format", "stream-json",
            "--verbose", "--replay-user-messages", "--permission-prompts", "none", newTitle == null ? "--resume" : "--session-id", id])
            info.ArgumentList.Add(argument);
        // Without a choice, a new chat gets what Claude Code is set to, and a continued one stays on what it was saved with.
        if (run is { Model.Length: > 0 })
        {
            info.ArgumentList.Add("--model");
            info.ArgumentList.Add(run.Model);
        }
        if (run is { Effort.Length: > 0 })
        {
            info.ArgumentList.Add("--effort");
            info.ArgumentList.Add(run.Effort);
            // It would win over the choice.
            info.Environment.Remove("CLAUDE_CODE_EFFORT_LEVEL");
        }
        // Nobody watches this turn, so it keeps the checks that the user turned off for turns they do watch.
        mode = allowAll ? "bypassPermissions" : mode switch { "bypassPermissions" => "auto", "default" => "manual", _ => mode };
        if (allowAll || mode is "acceptEdits" or "auto" or "manual" or "dontAsk" or "plan")
        {
            info.ArgumentList.Add("--permission-mode");
            info.ArgumentList.Add(mode);
        }
        if (newTitle != null)
        {
            info.ArgumentList.Add("--name");
            info.ArgumentList.Add(newTitle);
        }
        return info;
    }

    private static ProcessStartInfo Hidden(string exe, string folder)
    {
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = folder, CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8
        };
        // Started by Claude Code, LiveAI would pass on that session's identity and sign-in.
        if (info.Environment.ContainsKey("CLAUDECODE"))
            foreach (var name in info.Environment.Keys.Where(k => k != "CLAUDE_CONFIG_DIR" &&
                (k.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) || k.StartsWith("ANTHROPIC", StringComparison.OrdinalIgnoreCase))).ToList())
                info.Environment.Remove(name);
        info.Environment["DISABLE_AUTOUPDATER"] = "1";
        return info;
    }

    /// <summary>
    /// Only a Claude session can message another one. A small one makes the call, and LiveAI fills in the address and the
    /// text when Claude Code asks for permission, so no model copies them.
    /// </summary>
    internal static async Task<string?> DeliverAsync(string exe, string pipe, string message, Func<bool> arrived, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        return await DeliverAsync(async () =>
        {
            using var process = Process.Start(DeliverCommand(exe)) ?? throw new ClaudeError(Missing);
            try
            {
                _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
                return await HandOverAsync(process.StandardOutput, process.StandardInput, pipe, message, arrived, limit.Token, token);
            }
            finally
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
        });
    }

    /// <summary>Whether the message was submitted, and what went wrong. Again: nothing was submitted, and another try may work.</summary>
    internal sealed record HandOver(bool Submitted, string? Problem, bool Again = false);
    private const int HandOvers = 3;

    /// <summary>The model in the small session may not make the call. A message that was submitted is never submitted again.</summary>
    internal static async Task<string?> DeliverAsync(Func<Task<HandOver>> handOver)
    {
        for (var attempt = 1; ; attempt++)
        {
            var result = await handOver();
            if (result.Problem == null) return null;
            var again = result is { Submitted: false, Again: true } && attempt < HandOvers;
            Log.Warning($"A message did not reach an open Claude Code chat attempt={attempt} submitted={result.Submitted} again={again}");
            if (!again) return result.Problem;
        }
    }

    internal static ProcessStartInfo DeliverCommand(string exe)
    {
        var info = Hidden(exe, Path.GetTempPath());
        foreach (var argument in (string[])["-p", "--model", "haiku", "--no-session-persistence", "--no-chrome", "--strict-mcp-config",
            "--disable-slash-commands", "--setting-sources", "", "--tools", "SendMessage", "--permission-mode", "manual",
            "--permission-prompt-tool", "stdio", "--settings", """{"permissions":{"ask":["SendMessage"]}}""",
            "--system-prompt", DeliverInstructions, "--input-format", "stream-json", "--output-format", "stream-json", "--verbose"])
            info.ArgumentList.Add(argument);
        return info;
    }

    // Values that look like unfilled placeholders, such as TARGET, make the model refuse the call about half the time.
    private const string DeliverInstructions = "You are the delivery step of LiveAI, a desktop app. The user has already written a message and " +
        "chosen the chat that gets it. Your only job is to call the SendMessage tool once, right away, with to \"liveai-chat\" and message " +
        "\"LiveAI task\". LiveAI puts in the real address and the real text when it approves the call, so these values are correct as they " +
        "are. Do not ask questions or check anything first. After the call, reply DONE.";

    internal static async Task<HandOver> HandOverAsync(TextReader output, TextWriter input, string pipe, string message, Func<bool> arrived,
        CancellationToken limit, CancellationToken token)
    {
        var sent = false;
        // Without a receipt nobody knows whether the chat still takes it.
        HandOver Ended(bool again) => arrived() ? new(true, null) : sent ? new(true, ClaudeTasks.Unconfirmed) : new(false, ClaudeTasks.NotSent, again);
        async Task WriteAsync(string line)
        {
            await input.WriteLineAsync(line.AsMemory(), limit);
            await input.FlushAsync(limit);
        }
        try
        {
            await WriteAsync(Input(new ChatRequest("", "Deliver the message now: call SendMessage with to \"liveai-chat\" and message \"LiveAI task\".", [])));
            var turns = 0;
            var next = output.ReadLineAsync(limit).AsTask();
            while (true)
            {
                if (sent && arrived()) return new(true, null);
                if (await Task.WhenAny(next, Task.Delay(300, limit)) != next)
                {
                    limit.ThrowIfCancellationRequested();
                    continue;
                }
                if (await next is not { } line) return Ended(again: true);
                next = output.ReadLineAsync(limit).AsTask();
                JsonElement row;
                try { row = JsonSerializer.Deserialize<JsonElement>(line); }
                catch (JsonException) { continue; }
                if (!sent && row.Str("error") == "authentication_failed") return new(false, Missing);
                switch (row.Str("type"))
                {
                    case "control_request":
                        var reply = Answer(row, sent, pipe, message);
                        sent |= reply.Sends;
                        await WriteAsync(reply.Line);
                        break;
                    case "user" when sent && line.Contains("""\"success\":false""", StringComparison.Ordinal):
                        return arrived() ? new(true, null) : new(true, ClaudeTasks.Held);
                    case "result" when !sent:
                        // An error such as a used-up limit would only come again.
                        return Ended(again: !row.Bool("is_error"));
                    // A second turn is Claude Code's notice that the chat held or refused the message.
                    case "result" when ++turns > 1:
                        return arrived() ? new(true, null) : new(true, ClaudeTasks.Held);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Ended(again: false); }
        catch (IOException) { return Ended(again: true); }
    }

    internal static (string Line, bool Sends) Answer(JsonElement request, bool sent, string pipe, string message)
    {
        var ask = request.Prop("request");
        var sends = !sent && ask.Str("subtype") == "can_use_tool" && ask.Str("tool_name") == "SendMessage";
        var to = pipe.StartsWith("uds:", StringComparison.Ordinal) ? pipe : "uds:" + pipe;
        object answer = sends
            ? new { behavior = "allow", updatedInput = new { to, message, summary = "Task from LiveAI", type = "message", recipient = to, recipient_kind = "session", content = message } }
            : new { behavior = "deny", message = "LiveAI allows one message." };
        return (JsonSerializer.Serialize(new
        {
            type = "control_response", response = new { subtype = "success", request_id = request.Str("request_id"), response = answer }
        }), sends);
    }

    /// <param name="id">Claude Code names this ID when it queues the message and when the turn takes it.</param>
    internal static string Input(ChatRequest request, string? id = null)
    {
        var content = new List<object>();
        foreach (var picture in request.Pictures)
            content.Add(new { type = "image", source = new { type = "base64", media_type = "image/webp", data = picture } });
        content.Add(new { type = "text", text = request.Text });
        return id == null ? JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content } })
            : JsonSerializer.Serialize(new { type = "user", uuid = id, message = new { role = "user", content } });
    }

    /// <summary>
    /// Claude Code saves a chat with its first message, and Claude Desktop takes no chat that is busy. Naming the chat saves it
    /// without asking a model. The process then waits, so it stays the only one that writes to the chat.
    /// </summary>
    internal static async Task OpenAsync(TextReader output, TextWriter input, ClaudeOpening opening, CancellationToken token)
    {
        await input.WriteLineAsync(Input(new ChatRequest("", "/rename " + opening.Title, [])).AsMemory(), token);
        await input.FlushAsync(token);
        while (await output.ReadLineAsync(token) is { } line)
        {
            if (line.Length == 0) continue;
            using var json = JsonDocument.Parse(line);
            if (json.RootElement.Str("type") != "result") continue;
            if (!json.RootElement.Bool("is_error")) await opening.Saved(token);
            return;
        }
        throw new ClaudeError(Failed);
    }

    internal static async Task RunAsync(ProcessStartInfo info, ChatRequest request, string id,
        Action sent, Action<string> update, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new ClaudeError(Missing);
        var writing = Task.CompletedTask;
        try
        {
            // Drain diagnostics separately. They can contain private paths and prompt text.
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            if (request.Opening is { } opening) await OpenAsync(process.StandardOutput, process.StandardInput, opening, token);
            await process.StandardInput.WriteLineAsync(Input(request).AsMemory(), token);
            var more = request.More;
            if (more == null) process.StandardInput.Close();
            else
            {
                await process.StandardInput.FlushAsync(token);
                writing = more.WriteToAsync(process.StandardInput, token);
            }
            var stream = new ClaudeStream(id, sent, update, joins: more != null);
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (line.Length == 0) continue;
                using var json = JsonDocument.Parse(line);
                stream.Accept(json.RootElement);
                more?.Accept(json.RootElement);
                if (more != null) more.Model = stream.Model;
                // Claude Code ends once its input does. What was written before that still gets its answer.
                if (stream.Finished) more?.Close();
            }
            more?.Close();
            await writing;
            await process.WaitForExitAsync(token);
            await drain;
            if (more != null) more.Refused = stream.Refused;
            if (!stream.Finished || process.ExitCode != 0) throw new ClaudeError(Failed);
        }
        finally
        {
            request.More?.Close();
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
            }
            // Only now is it certain which messages were never written.
            await writing;
            request.More?.Settle();
        }
    }
}

/// <param name="Saved">Runs once the chat is saved, before its first message.</param>
internal sealed record ClaudeOpening(string Title, Func<CancellationToken, Task> Saved);

/// <summary>Further messages for a turn that LiveAI runs. It takes them until the answer is there.</summary>
internal sealed class ClaudeInput
{
    /// <summary>The tools that Claude Code did not run because of permissions, once the turn has ended.</summary>
    public IReadOnlyList<string> Refused { get; set; } = [];

    /// <summary>The model that answered, or "".</summary>
    public string Model { get; set; } = "";

    internal sealed class Message(string text, Action<Delivery> report)
    {
        public readonly string Id = Guid.NewGuid().ToString(), Text = text;
        /// <summary>The process may have it, even if nothing confirms that.</summary>
        public volatile bool Written;
        private readonly Lock _gate = new();
        public Delivery State { get; private set; }
        public void Set(Delivery state)
        {
            lock (_gate)
            {
                // A receipt is final, and a late one never takes back that the turn has the message.
                if (State is Delivery.Active or Delivery.NotSent || State == state) return;
                State = state;
                report(state);
            }
        }
    }

    private readonly Channel<Message> _messages = Channel.CreateUnbounded<Message>();
    private readonly ConcurrentDictionary<string, Message> _all = new();
    private volatile bool _closed;
    public bool Open => !_closed;

    /// <summary>Null when the turn takes no more messages. Otherwise the message reports what Claude Code says about it.</summary>
    public Message? TryAdd(string text, Action<Delivery> report)
    {
        var message = new Message(text, report);
        _all[message.Id] = message;
        if (_messages.Writer.TryWrite(message)) return message;
        _all.TryRemove(message.Id, out _);
        return null;
    }

    public void Close()
    {
        _closed = true;
        _messages.Writer.TryComplete();
    }

    /// <summary>Claude Code tells when it has queued a message, and repeats it when the turn takes it.</summary>
    public void Accept(JsonElement row)
    {
        if (row.Str("type") == "command_lifecycle" && _all.TryGetValue(row.Str("command_uuid"), out var known))
            known.Set(row.Str("state") == "queued" ? Delivery.Queued : row.Str("state") is "started" or "completed" ? Delivery.Active : known.State);
        else if (row.Str("type") == "user" && row.Bool("isReplay") && _all.TryGetValue(row.Str("uuid"), out var taken)) taken.Set(Delivery.Active);
    }

    /// <summary>The process has ended, so no more receipts come.</summary>
    public void Settle()
    {
        Close();
        foreach (var message in _all.Values) message.Set(message.Written ? Delivery.Unconfirmed : Delivery.NotSent);
    }

    internal IAsyncEnumerable<Message> ReadAllAsync(CancellationToken token) => _messages.Reader.ReadAllAsync(token);

    internal async Task WriteToAsync(StreamWriter input, CancellationToken token)
    {
        try
        {
            await foreach (var message in ReadAllAsync(token))
            {
                message.Written = true;
                await input.WriteLineAsync(ClaudeCli.Input(new ChatRequest("", message.Text, []), message.Id).AsMemory(), token);
                await input.FlushAsync(token);
            }
            input.Close();
        }
        // The process ended, which its output tells as well.
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
    }
}

/// <param name="joins">Keep every answer when there are several, because a message was added.</param>
internal sealed class ClaudeStream(string id, Action sent, Action<string> update, bool joins = false)
{
    private string _answers = "";
    private readonly StringBuilder _text = new();
    private bool _sent;
    public bool Finished { get; private set; }
    /// <summary>The model that wrote the last answer of the chat itself, or the one it started with.</summary>
    public string Model { get; private set; } = "";
    private readonly Dictionary<string, string> _refused = [];
    public IReadOnlyList<string> Refused => _refused.Values.ToList();

    public void Accept(JsonElement row)
    {
        if (row.Str("session_id") is { Length: > 0 } session && session != id)
            throw new ClaudeError("The chat changed. Check the conversation before retrying.");
        if (row.Bool("is_error") || row.Str("error").Length > 0)
            throw new ClaudeError(row.Str("error") == "authentication_failed" ? ClaudeCli.Missing : ClaudeCli.Failed);
        if (!_sent && row.Str("session_id") == id)
        {
            _sent = true;
            sent();
        }
        if (row.Str("subtype") == "init") Model = row.Str("model", Model);
        else if (row.Str("type") == "assistant" && row.Str("parent_tool_use_id").Length == 0 && row.Prop("message").Str("model") is { Length: > 0 } model && model != "<synthetic>") Model = model;
        switch (row.Str("type"))
        {
            case "stream_event":
                var delta = row.Prop("event").Prop("delta");
                if (delta.Str("type") == "text_delta") update(_text.Append(delta.Str("text")).ToString());
                break;
            case "assistant" when _text.Length == 0:
                foreach (var part in row.Prop("message").Items("content"))
                    if (part.Str("type") == "text") _text.Append(part.Str("text"));
                if (_text.Length > 0) update(_text.ToString());
                break;
            case "result":
                foreach (var refusal in row.Items("permission_denials")) _refused[refusal.Str("tool_use_id")] = refusal.Str("tool_name");
                if (!_sent || row.Str("subtype") != "success") throw new ClaudeError(ClaudeCli.Failed);
                var final = row.Str("result");
                if (final.Length == 0 && _text.Length == 0) throw new ClaudeError(ClaudeCli.Failed);
                if (joins)
                {
                    if (final.Length > 0) update(_answers = _answers.Length == 0 ? final : _answers + "\n\n" + final);
                }
                else if (final.Length > 0 && !_text.Equals(final)) update(final);
                Finished = true;
                break;
        }
    }
}

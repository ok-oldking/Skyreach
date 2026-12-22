using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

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

    /// <summary>Do a task with the chat's own tools, settings and permissions. Whatever would need approval is refused.</summary>
    internal static ProcessStartInfo WorkCommand(string exe, string folder, string id, string mode, string? newTitle)
    {
        var info = Hidden(exe, folder);
        foreach (var argument in (string[])["-p", "--no-chrome", "--input-format", "stream-json", "--output-format", "stream-json",
            "--verbose", "--permission-prompts", "none", newTitle == null ? "--resume" : "--session-id", id])
            info.ArgumentList.Add(argument);
        // Nobody watches this turn, so it keeps the checks that the user turned off for turns they do watch.
        mode = mode switch { "bypassPermissions" => "auto", "default" => "manual", _ => mode };
        if (mode is "acceptEdits" or "auto" or "manual" or "dontAsk" or "plan")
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
        var info = Hidden(exe, Path.GetTempPath());
        foreach (var argument in (string[])["-p", "--model", "haiku", "--no-session-persistence", "--no-chrome", "--strict-mcp-config",
            "--disable-slash-commands", "--setting-sources", "", "--tools", "SendMessage", "--permission-mode", "manual",
            "--permission-prompt-tool", "stdio", "--settings", """{"permissions":{"ask":["SendMessage"]}}""",
            "--input-format", "stream-json", "--output-format", "stream-json", "--verbose"])
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new ClaudeError(Missing);
        try
        {
            _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
            Task WriteAsync(string line) => process.StandardInput.WriteLineAsync(line.AsMemory(), limit.Token);
            await WriteAsync(Input(new ChatRequest("", "Call SendMessage exactly once, with to \"TARGET\" and message \"TEXT\". " +
                "LiveAI replaces both with the real values. Then reply DONE.", [])));
            await process.StandardInput.FlushAsync(limit.Token);
            var sent = false;
            var turns = 0;
            var next = process.StandardOutput.ReadLineAsync(limit.Token).AsTask();
            while (true)
            {
                if (sent && arrived()) return null;
                if (await Task.WhenAny(next, Task.Delay(300, limit.Token)) != next)
                {
                    limit.Token.ThrowIfCancellationRequested();
                    continue;
                }
                if (await next is not { } line) return sent ? ClaudeTasks.Held : Failed;
                next = process.StandardOutput.ReadLineAsync(limit.Token).AsTask();
                JsonElement row;
                try { row = JsonSerializer.Deserialize<JsonElement>(line); }
                catch (JsonException) { continue; }
                switch (row.Str("type"))
                {
                    case "control_request":
                        var reply = Answer(row, sent, pipe, message);
                        sent |= reply.Sends;
                        await WriteAsync(reply.Line);
                        await process.StandardInput.FlushAsync(limit.Token);
                        break;
                    case "user" when sent && line.Contains("""\"success\":false""", StringComparison.Ordinal):
                        return ClaudeTasks.Held;
                    // A second turn is Claude Code's notice that the chat held or refused the message.
                    case "result" when !sent || ++turns > 1:
                        return arrived() ? null : sent ? ClaudeTasks.Held : Failed;
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return ClaudeTasks.Held; }
        finally
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }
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

    internal static string Input(ChatRequest request)
    {
        var content = new List<object>();
        foreach (var picture in request.Pictures)
            content.Add(new { type = "image", source = new { type = "base64", media_type = "image/webp", data = picture } });
        content.Add(new { type = "text", text = request.Text });
        return JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content } });
    }

    internal static async Task RunAsync(ProcessStartInfo info, ChatRequest request, string id,
        Action sent, Action<string> update, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new ClaudeError(Missing);
        try
        {
            // Drain diagnostics separately. They can contain private paths and prompt text.
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await process.StandardInput.WriteLineAsync(Input(request).AsMemory(), token);
            var more = request.More;
            var writing = Task.CompletedTask;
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
                // Claude Code ends once its input does. What was written before that still gets its answer.
                if (stream.Finished) more?.Close();
            }
            more?.Close();
            await writing;
            await process.WaitForExitAsync(token);
            await drain;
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
        }
    }
}

/// <summary>Further messages for a turn that LiveAI runs. It takes them until the answer is there.</summary>
internal sealed class ClaudeInput
{
    private readonly Channel<string> _messages = Channel.CreateUnbounded<string>();
    public bool TryAdd(string message) => _messages.Writer.TryWrite(message);
    public void Close() => _messages.Writer.TryComplete();
    internal IAsyncEnumerable<string> ReadAllAsync(CancellationToken token) => _messages.Reader.ReadAllAsync(token);

    internal async Task WriteToAsync(StreamWriter input, CancellationToken token)
    {
        try
        {
            await foreach (var message in ReadAllAsync(token))
            {
                await input.WriteLineAsync(ClaudeCli.Input(new ChatRequest("", message, [])).AsMemory(), token);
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

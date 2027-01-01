using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

internal sealed class ClaudeError(string message) : Exception(message)
{
    /// <summary>What Claude Code said about an error that ended a turn, or null when it said nothing.</summary>
    public TurnFailure? Failure { get; init; }
}

/// <summary>One hidden print-mode process per turn. Only the session ID and options go on the command line.</summary>
internal static class ClaudeCli
{
    public const string Missing = "Claude Code is not installed. Install its command line version and sign in with \"claude auth login\".";
    public const string SignedOut = "Claude Code is not signed in. Sign in with \"claude auth login\" and try again.";
    public const string TooOld = "The installed Claude Code is too old for Skyreach. Update it with \"claude update\" and try again.";
    public const string NoFullAccess = "Claude Code did not allow this task to run without approvals, so Skyreach stopped it before it did anything. An administrator or your organization may have limited it.";
    public const string Failed = "Claude Code could not finish the reply.";

    /// <summary>What Claude Code says about a used-up limit in a row that reports an error, or null when the error is another one.</summary>
    internal static string? LimitIn(JsonElement row)
    {
        var text = ErrorText(row);
        if (text.Length > 300) text = text[..299] + "…";
        return UserErrors.IsLimit(text) ? text : row.Str("error") == "rate_limit" ? ("Claude Code usage limit. " + text).Trim() : null;
    }
    internal static string ErrorText(JsonElement row)
    {
        var content = row.Prop("message").Prop("content");
        return row.Str("result") is { Length: > 0 } result ? result : content.ValueKind == JsonValueKind.String ? content.GetString()!
            : string.Join("\n", content.Items().Select(p => p.Str("text")).Where(t => t.Length > 0));
    }
    internal const string FullAccess = "bypassPermissions";

    internal static string? Find()
    {
        if (InstalledAgents.Hidden) return null;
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
        return null;
    }

    /// <summary>
    /// Ask Claude Code which models this account can use and which levels each one has. It answers this without asking a model.
    /// </summary>
    internal static Task<AgentModels> ModelsAsync(string exe, CancellationToken token) => ModelsAsync(exe, token, null);

    internal static async Task<AgentModels> ModelsAsync(string exe, CancellationToken token, ClaudeAccount? account)
    {
        var response = await AskAsync(exe, ["initialize"], NoModels, token, account);
        if (response[0].Prop("account").Str("tokenSource") == "none") throw new ClaudeError(ClaudeAccounts.SignedOut(account));
        var models = AgentModels.Claude(response[0].Items("models"));
        return models.Models.Count > 0 ? models : throw new ClaudeError(NoModels);
    }

    /// <summary>How much of the subscription is used, as /usage shows it. Claude Code asks its service with its own sign-in, and no model.</summary>
    internal static Task<JsonElement> UsageAsync(string exe, CancellationToken token) => UsageAsync(exe, token, null);

    internal static async Task<JsonElement> UsageAsync(string exe, CancellationToken token, ClaudeAccount? account)
    {
        var responses = await AskAsync(exe, ["get_usage", "initialize"], UsageLimits.Failed, token, account);
        if (responses[0].Prop("rate_limits").ValueKind != JsonValueKind.Object && responses[1].Prop("account").Str("tokenSource") == "none")
            throw new ClaudeError(ClaudeAccounts.SignedOut(account));
        return responses[0];
    }

    /// <summary>Ask Claude Code itself something, in a process that gets no message.</summary>
    private static async Task<JsonElement[]> AskAsync(string exe, string[] questions, string failure, CancellationToken token, ClaudeAccount? account)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        using var process = Start(ModelsCommand(exe, account));
        try
        {
            _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
            var answers = new JsonElement[questions.Length];
            for (var i = 0; i < questions.Length; i++)
            {
                var question = questions[i];
                if (i == 1 && answers[0].Prop("rate_limits").ValueKind == JsonValueKind.Object) break;
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { type = "control_request", request_id = question, request = new { subtype = question } }).AsMemory(), limit.Token);
                await process.StandardInput.FlushAsync(limit.Token);
                var answered = false;
                while (await process.StandardOutput.ReadLineAsync(limit.Token) is { } line)
                {
                    JsonElement row;
                    try { row = JsonSerializer.Deserialize<JsonElement>(line); }
                    catch (JsonException) { continue; }
                    if (row.Str("type") != "control_response" || row.Prop("response").Str("request_id") != question) continue;
                    answers[i] = row.Prop("response").Prop("response");
                    answered = true;
                    break;
                }
                if (!answered) throw new ClaudeError(failure);
            }
            return answers;
        }
        catch (Exception error) when (error is IOException || error is OperationCanceledException && !token.IsCancellationRequested) { throw new ClaudeError(failure); }
        finally
        {
            process.Kill();
        }
    }

    internal const string NoModels = "Claude Code did not tell which models it offers. Update it or sign in again.";

    internal static ProcessStartInfo ModelsCommand(string exe, ClaudeAccount? account = null)
    {
        var info = Hidden(exe, Path.GetTempPath(), account);
        foreach (var argument in (string[])["-p", "--no-session-persistence", "--no-chrome", "--strict-mcp-config", "--settings", """{"disableAllHooks":true}""",
            "--input-format", "stream-json", "--output-format", "stream-json", "--verbose"])
            info.ArgumentList.Add(argument);
        return info;
    }

    internal static CliProcess Start(ProcessStartInfo info, bool keepTree = false)
    {
        try { return CliProcess.Start(info, keepTree); }
        catch (System.ComponentModel.Win32Exception error) { throw new ClaudeError(error.Message == CliProcess.KeepsRights ? error.Message : Failed); }
    }

    /// <summary>
    /// One turn of Skyreach's main chat. It works like a task, with Skyreach's tools, instructions and the text while it is written.
    /// </summary>
    /// <param name="copyTo">Continue in a copy with this ID, or null.</param>
    /// <param name="mcp">Skyreach's tool server as JSON, or "".</param>
    /// <param name="instructions">A file, because a command line is visible to other programs.</param>
    /// <param name="compactAt">The size in tokens at which Claude Code shortens the chat by itself, or 0 for its own limit.</param>
    internal static ProcessStartInfo ChatCommand(string exe, string folder, string id, string? newTitle, string? copyTo, ModelRun? run, string mcp,
        string instructions, IReadOnlyCollection<string> withoutTools, int compactAt = 0, ClaudeAccount? account = null)
    {
        var info = WorkCommand(exe, folder, id, newTitle, run, account);
        // The main chat remembers in the user's AGENTS.md, which other agents share.
        info.Environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";
        // Otherwise a continued chat keeps the instructions that it started with.
        foreach (var argument in (string[])["--include-partial-messages", "--system-prompt-snapshot", "off"]) info.ArgumentList.Add(argument);
        void Add(string option, string value)
        {
            info.ArgumentList.Add(option);
            info.ArgumentList.Add(value);
        }
        if (copyTo != null)
        {
            info.ArgumentList.Add("--fork-session");
            Add("--session-id", copyTo);
        }
        if (mcp.Length > 0) Add("--mcp-config", mcp);
        if (instructions.Length > 0) Add("--append-system-prompt-file", instructions);
        if (compactAt > 0) Add(AutoCompact, compactAt.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (withoutTools.Count > 0) Add("--disallowedTools", string.Join(",", withoutTools));
        return info;
    }

    internal const string AutoCompact = "--autocompact";

    /// <summary>
    /// Do a task with the chat's own tools and settings, without asking for approval. Rules that refuse something still apply, and
    /// what they leave to the user is refused too. Only this process works that way.
    /// </summary>
    internal static ProcessStartInfo WorkCommand(string exe, string folder, string id, string? newTitle, ModelRun? run = null, ClaudeAccount? account = null)
    {
        var info = Hidden(exe, folder, account);
        foreach (var argument in (string[])["-p", "--no-chrome", "--input-format", "stream-json", "--output-format", "stream-json",
            "--verbose", "--replay-user-messages", "--permission-mode", FullAccess, "--permission-prompts", "none", newTitle == null ? "--resume" : "--session-id", id])
            info.ArgumentList.Add(argument);
        info.Environment[CliProcess.TaskVariable] = "1";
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
        if (newTitle != null)
        {
            info.ArgumentList.Add("--name");
            info.ArgumentList.Add(newTitle);
        }
        return info;
    }

    /// <summary>Claude Code tells its mode before it asks a model, so nothing has happened by then.</summary>
    internal static void RequireFullAccess(JsonElement row)
    {
        if (row.Str("type") != "system" || row.Str("subtype") != "init" || row.Str("permissionMode") == FullAccess) return;
        Log.Warning($"Claude Code started a task with permission mode {row.Str("permissionMode")}.");
        throw new ClaudeError(NoFullAccess);
    }

    internal static ProcessStartInfo Hidden(string exe, string folder, ClaudeAccount? account = null)
    {
        var info = CliProcess.Command(exe, folder);
        // Started by Claude Code, Skyreach would pass on that session's identity and sign-in.
        if (info.Environment.ContainsKey("CLAUDECODE"))
            foreach (var name in info.Environment.Keys.Where(k => k != "CLAUDE_CONFIG_DIR" &&
                (k.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) || k.StartsWith("ANTHROPIC", StringComparison.OrdinalIgnoreCase))).ToList())
                info.Environment.Remove(name);
        ClaudeAccounts.Configure(info, account);
        info.Environment["DISABLE_AUTOUPDATER"] = "1";
        return info;
    }

    /// <summary>
    /// Only a Claude session can message another one. A small one makes the call, and Skyreach fills in the address and the
    /// text when Claude Code asks for permission, so no model copies them.
    /// </summary>
    internal static Task<string?> DeliverAsync(string exe, string pipe, string message, Func<bool> arrived, CancellationToken token) =>
        DeliverAsync(exe, pipe, message, arrived, token, null);

    internal static async Task<string?> DeliverAsync(string exe, string pipe, string message, Func<bool> arrived, CancellationToken token, ClaudeAccount? account)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        var problem = await DeliverAsync(async () =>
        {
            using var process = Start(DeliverCommand(exe, account));
            try
            {
                _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
                return await HandOverAsync(process.StandardOutput, process.StandardInput, pipe, message, arrived, limit.Token, token);
            }
            finally
            {
                process.Kill();
            }
        });
        return problem == SignedOut ? ClaudeAccounts.SignedOut(account) : problem;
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

    internal static ProcessStartInfo DeliverCommand(string exe, ClaudeAccount? account = null)
    {
        var info = Hidden(exe, Path.GetTempPath(), account);
        foreach (var argument in (string[])["-p", "--model", "haiku", "--no-session-persistence", "--no-chrome", "--strict-mcp-config",
            "--disable-slash-commands", "--setting-sources", "", "--tools", "SendMessage", "--permission-mode", "manual",
            "--permission-prompt-tool", "stdio", "--settings", """{"permissions":{"ask":["SendMessage"]}}""",
            "--system-prompt", DeliverInstructions, "--input-format", "stream-json", "--output-format", "stream-json", "--verbose"])
            info.ArgumentList.Add(argument);
        return info;
    }

    // Values that look like unfilled placeholders, such as TARGET, make the model refuse the call about half the time.
    private const string DeliverInstructions = "You are the delivery step of Skyreach, a desktop app. The user has already written a message and " +
        "chosen the chat that gets it. Your only job is to call the SendMessage tool once, right away, with to \"skyreach-chat\" and message " +
        "\"Skyreach task\". Skyreach puts in the real address and the real text when it approves the call, so these values are correct as they " +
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
            await WriteAsync(Input(new ChatRequest("", "Deliver the message now: call SendMessage with to \"skyreach-chat\" and message \"Skyreach task\".", [])));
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
                if (!sent && row.Str("error") == "authentication_failed") return new(false, SignedOut);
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
            ? new { behavior = "allow", updatedInput = new { to, message, summary = "Task from Skyreach", type = "message", recipient = to, recipient_kind = "session", content = message } }
            : new { behavior = "deny", message = "Skyreach allows one message." };
        return (JsonSerializer.Serialize(new
        {
            type = "control_response", response = new { subtype = "success", request_id = request.Str("request_id"), response = answer }
        }), sends);
    }

    internal const string HeardNote = "skyreach_heard", SnapshotsNote = "skyreach_snapshots", HandoverNote = Chat.HandoverNote.Tag, FreeMicNote = "skyreach_free_mic";
    /// <summary>The history needs it to tell a question from speech that was ignored together with other speech.</summary>
    internal static readonly string OpenMicrophone = Note(FreeMicNote, "The open microphone picked up this message.");
    internal static string Note(string name, string text) => $"<{name}>\n{text}\n</{name}>";

    /// <param name="id">Claude Code names this ID when it queues the message and when the turn takes it.</param>
    internal static string Input(ChatRequest request, string? id = null)
    {
        var content = new List<object>();
        // Kept apart from the user's own words, and hidden again in the history: see ClaudeTranscript.
        if (request.Handover is { Length: > 0 } handover) content.Add(new { type = "text", text = Note(HandoverNote, handover) });
        if (request.Heard is { Length: > 0 } heard) content.Add(new { type = "text", text = Note(HeardNote, heard) });
        if (request.Snapshots is { Length: > 0 } snapshots) content.Add(new { type = "text", text = Note(SnapshotsNote, snapshots) });
        if (request.FreeMic) content.Add(new { type = "text", text = OpenMicrophone });
        foreach (var picture in request.Pictures)
            content.Add(new { type = "image", source = new { type = "base64", media_type = "image/webp", data = picture } });
        content.Add(new { type = "text", text = request.AgentMessage });
        return id == null ? JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content } })
            : JsonSerializer.Serialize(new { type = "user", uuid = id, message = new { role = "user", content } });
    }

    /// <summary>Whether it does not know what Skyreach asks for. Nothing else of its diagnostics is kept, because they can contain private text.</summary>
    private static async Task<bool> ProblemAsync(TextReader errors, CancellationToken token)
    {
        var tooOld = false;
        while (await errors.ReadLineAsync(token) is { } line) tooOld |= line.Contains("unknown option", StringComparison.OrdinalIgnoreCase);
        return tooOld;
    }

    internal static async Task RunAsync(ProcessStartInfo info, ChatRequest request, string id,
        Action sent, Action<string> update, CancellationToken token)
    {
        var more = request.More;
        var message = Guid.NewGuid().ToString();
        var stream = new ClaudeStream(id, sent, update, joins: more != null, message, more);
        if (more != null) more.Tokens = stream.Tokens;
        await FollowAsync(info, Input(request, message), more, row =>
        {
            more?.Steps.Claude(row);
            stream.Accept(row);
            if (more != null) (more.Model, more.Refused, more.Written) = (stream.Model, stream.Refused, stream.Written);
            return stream.Finished;
        }, token);
    }

    /// <summary>Send the first message and hand each row of the answer to <paramref name="accept"/>, which tells whether the answer is complete.</summary>
    internal static async Task FollowAsync(ProcessStartInfo info, string first, ClaudeInput? more, Func<JsonElement, bool> accept, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Start(info, keepTree: true);
        var writing = Task.CompletedTask;
        try
        {
            // Drain diagnostics separately. They can contain private paths and prompt text.
            var problem = ProblemAsync(process.StandardError, token);
            await process.StandardInput.WriteLineAsync(first.AsMemory(), token);
            if (more == null) process.StandardInput.Close();
            else
            {
                await process.StandardInput.FlushAsync(token);
                writing = more.WriteToAsync(process.StandardInput, token);
            }
            var finished = false;
            var fullAccess = info.ArgumentList.Contains(FullAccess);
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (line.Length == 0) continue;
                using var json = JsonDocument.Parse(line);
                if (fullAccess) RequireFullAccess(json.RootElement);
                finished = accept(json.RootElement);
                more?.Accept(json.RootElement);
                // Claude Code ends once its input does. What was written before that still gets its answer.
                if (finished) more?.Finish();
            }
            more?.Close();
            await writing;
            await process.WaitForExitAsync(token);
            var tooOld = await problem;
            if (!finished || process.ExitCode != 0) throw new ClaudeError(tooOld ? TooOld : Failed);
        }
        finally
        {
            more?.Close();
            // A shell that it left in the background can outlive it.
            if (!process.HasExited || token.IsCancellationRequested)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
            // Only now is it certain which messages were never written.
            await writing;
            more?.Settle();
        }
    }
}

/// <summary>Further messages for a turn that Skyreach runs. It takes them until the answer is there.</summary>
internal sealed class ClaudeInput
{
    public ApiUsageTracker Usage { get; } = new();
    public bool Reused { get; init; }
    public Action<string>? TurnResult { get; init; }

    /// <summary>The tools that Claude Code did not run because of permissions, once the turn has ended.</summary>
    public IReadOnlyList<string> Refused { get; set; } = [];

    /// <summary>The model that answered, or "".</summary>
    public string Model { get; set; } = "";

    /// <summary>What the turn does.</summary>
    public AgentSteps Steps { get; } = new();

    private volatile string _written = "";
    /// <summary>Counts while the turn runs.</summary>
    public ClaudeTokens? Tokens { get; set; }

    /// <summary>All messages of the chat so far. The answer is only the last one.</summary>
    public string Written { get => _written; set => _written = value; }

    internal sealed class Message(string id, ChatRequest request, Action<Delivery> report)
    {
        public readonly string Id = id;
        public readonly ChatRequest Request = request;
        /// <summary>A request to Claude Code itself instead of a message.</summary>
        public string? Control { get; init; }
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
    public Message? TryAdd(string text, Action<Delivery> report) => TryAdd(Guid.NewGuid().ToString(), new ChatRequest("", text, []), report);

    public Message? TryAdd(string id, ChatRequest request, Action<Delivery> report)
    {
        var message = new Message(id, request, report);
        _all[message.Id] = message;
        if (_messages.Writer.TryWrite(message)) return message;
        _all.TryRemove(message.Id, out _);
        return null;
    }

    /// <summary>A message that was accepted still has to join, so another answer comes.</summary>
    public bool Waiting => _all.Values.Any(m => m.State is not (Delivery.Active or Delivery.NotSent));

    public void Close()
    {
        _closed = true;
        _messages.Writer.TryComplete();
    }

    private volatile bool _lingers;
    /// <summary>The process had work in the background, so it takes messages after its answer too. Whoever set this closes the input.</summary>
    public bool Lingers { get => _lingers; set => _lingers = value; }

    /// <summary>The answer is complete.</summary>
    public void Finish()
    {
        if (!_lingers) Close();
    }

    /// <summary>Ask Claude Code itself for something, in order with the messages. No answer is awaited. False when the input is closed.</summary>
    public bool TryControl(object request)
    {
        var id = Guid.NewGuid().ToString();
        return _messages.Writer.TryWrite(new Message(id, new ChatRequest("", "", []), _ => { })
        {
            Control = JsonSerializer.Serialize(new { type = "control_request", request_id = id, request })
        });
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
                await input.WriteLineAsync((message.Control ?? ClaudeCli.Input(message.Request, message.Id)).AsMemory(), token);
                await input.FlushAsync(token);
            }
            input.Close();
        }
        // The process ended, which its output tells as well.
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
    }
}

/// <summary>
/// Tells a turn for Skyreach's message from one that Claude Code runs before it. When a chat was cut off during a background command, a
/// resumed one first notes that the command is gone. That is a turn of its own, usually an empty one, and the message waits behind it.
/// </summary>
/// <param name="message">The ID that the message was sent with, or "".</param>
internal sealed class ClaudeTurnOrder(string message)
{
    private bool _queued, _begun;
    public bool Begun => _begun;

    /// <summary>True for the result of a turn that came before the message. The one for the message is still to come.</summary>
    public bool IsEarlier(JsonElement row)
    {
        switch (row.Str("type"))
        {
            case "command_lifecycle" when message.Length > 0 && row.Str("command_uuid") == message:
                if (row.Str("state") == "queued") _queued = true;
                else if (row.Str("state") is "started" or "completed") _begun = true;
                break;
            case "user" when message.Length > 0 && row.Bool("isReplay") && row.Str("uuid") == message:
                _begun = true;
                break;
            // Without a word about the message, only a result that names another origin is certain not to be its own.
            case "result" when !_begun && (_queued || row.Prop("origin").Str("kind") == "task-notification"):
                Log.Info("Claude Code ended a turn of its own before it took the message.");
                return true;
        }
        return false;
    }
}

/// <param name="joins">Keep every answer when there are several, because a message was added.</param>
/// <param name="message">The ID that the message was sent with, or "".</param>
internal sealed partial class ClaudeStream(string id, Action sent, Action<string> update, bool joins = false, string message = "", ClaudeInput? input = null)
{
    private readonly ClaudeTurnOrder _order = new(message);
    private string _answers = "";
    private readonly StringBuilder _text = new();
    private bool _sent;
    public bool Finished { get; private set; }
    /// <summary>The model that wrote the last answer of the chat itself, or the one it started with.</summary>
    public string Model { get; private set; } = "";
    /// <summary>All messages of the chat itself, without those of its subagents.</summary>
    public string Written { get; private set; } = "";
    public ClaudeTokens Tokens { get; } = new(saved: false);
    private readonly Dictionary<string, string> _refused = [];
    public IReadOnlyList<string> Refused => _refused.Values.ToList();

    // What was certainly done when an error ends the turn.
    private readonly HashSet<string> _running = [];
    private bool _background, _begun;
    private (string Kind, int? Status)? _retry;

    private void Observe(JsonElement row)
    {
        switch (row.Str("type"))
        {
            case "system" when row.Str("subtype") == "api_retry":
                _retry = (row.Str("error"), Status(row, "error_status"));
                Log.Info($"Claude Code retries its API request by itself ({TurnFailure.Describe(_retry.Value.Kind, _retry.Value.Status)}) attempt={row.Num("attempt")}/{row.Num("max_retries")}");
                break;
            case "system" when row.Str("subtype") == "background_tasks_changed":
                _background = row.Items("tasks").Any();
                _begun |= _background;
                break;
            case "system" when row.Str("subtype") == "task_started":
                _begun = _background = true;
                break;
            case "stream_event":
            case "assistant" when row.Str("error").Length == 0:
                (_begun, _retry) = (true, null);
                foreach (var part in row.Prop("message").Items("content"))
                    if (part.Str("type") == "tool_use")
                    {
                        _running.Add(part.Str("id"));
                        // The result can be a launch acknowledgement. Only a later empty task list clears this.
                        _background |= part.Prop("input").Bool("run_in_background");
                    }
                break;
            case "user":
                foreach (var part in row.Prop("message").Items("content"))
                    if (part.Str("type") == "tool_result")
                    {
                        _begun = true;
                        _running.Remove(part.Str("tool_use_id"));
                    }
                break;
        }
    }

    private static int? Status(JsonElement row, string field) => row.Num(field) is >= 100 and < 600 and var code ? (int)code : null;

    /// <summary>Claude Code has made its own retries when it ends a turn with an API error.</summary>
    private ClaudeError Failure(JsonElement row)
    {
        var kind = row.Str("error");
        if (kind == "authentication_failed") return new(ClaudeCli.SignedOut);
        var limit = ClaudeCli.LimitIn(row);
        var status = Status(row, "api_error_status") ?? (ApiError().Match(ClaudeCli.ErrorText(row)) is { Success: true } named ? int.Parse(named.Groups[1].Value) : _retry?.Status);
        // A retry count alone says nothing about the cause. Only use a known classification for this request.
        static bool Temporary(string? of) => of is "server_error" or "overloaded";
        var temporary = limit == null && (status is { } code ? TurnFailure.IsTemporary(code) && (kind is "" or "unknown" || Temporary(kind))
            : Temporary(kind) || kind is "" or "unknown" && Temporary(_retry?.Kind));
        var cause = TurnFailure.Describe(kind is "" or "unknown" && _retry is { } retry ? retry.Kind : kind, status);
        return new(limit ?? ClaudeCli.Failed) { Failure = new(temporary, cause, _running.Count == 0 && !_background, !_begun && _running.Count == 0) };
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^API Error: (?:Repeated )?(\d{3})\b")] private static partial System.Text.RegularExpressions.Regex ApiError();

    public void Accept(JsonElement row)
    {
        if (row.Str("session_id") is { Length: > 0 } session && session != id)
            throw new ClaudeError("The chat changed. Check the conversation before retrying.");
        if (_order.IsEarlier(row))
        {
            _text.Clear();
            return;
        }
        if (input != null && (!input.Reused || _order.Begun) && row.Str("session_id") == id)
            input.Usage.Claude(row, out _);
        Tokens.Accept(row);
        Observe(row);
        if (row.Str("type") == "system" && row.Str("subtype") == "api_retry") return;
        // What the system tells names errors too that did not end the turn, such as one that Claude Code retries by itself.
        if (row.Bool("is_error") || row.Str("error").Length > 0 && row.Str("type") != "system") throw Failure(row);
        if (!_sent && row.Str("session_id") == id)
        {
            _sent = true;
            sent();
        }
        if (row.Str("subtype") == "init") Model = row.Str("model", Model);
        else if (row.Str("type") == "assistant" && row.Str("parent_tool_use_id").Length == 0 && row.Prop("message").Str("model") is { Length: > 0 } model && model != "<synthetic>") Model = model;
        if (row.Str("type") == "assistant" && row.Str("parent_tool_use_id").Length == 0)
            foreach (var text in row.Prop("message").Items("content").Where(p => p.Str("type") == "text").Select(p => p.Str("text").Trim()).Where(t => t.Length > 0))
                Written = Written.Length == 0 ? text : Written + "\n\n" + text;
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
            case "result" when row.Str("parent_tool_use_id").Length == 0:
                foreach (var refusal in row.Items("permission_denials")) _refused[refusal.Str("tool_use_id")] = refusal.Str("tool_name");
                if (!_sent || row.Str("subtype") != "success") throw new ClaudeError(ClaudeCli.Failed);
                var final = row.Str("result");
                if (final.Length == 0 && _text.Length == 0) throw new ClaudeError(ClaudeCli.Failed);
                if (joins)
                {
                    if (final.Length > 0) update(_answers = _answers.Length == 0 ? final : _answers + "\n\n" + final);
                }
                else if (final.Length > 0 && !_text.Equals(final)) update(final);
                // Closing input does not end the process. Background work can keep it alive.
                input?.Close();
                if (final.Length > 0) input?.TurnResult?.Invoke(final);
                Finished = true;
                break;
        }
    }
}

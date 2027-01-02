using System.Diagnostics;
using System.Text.Json;

namespace Skyreach.Core.Chat;

internal sealed record ClaudeSession(string Id, string Title, ChatProject Project, string File, DateTime Modified)
{
    /// <summary>A program ran it with claude -p and gave it no name.</summary>
    public bool Scripted { get; init; }
}

/// <summary>A chat that a Claude Code process has open.</summary>
/// <param name="Rereads">The program that has it open reads the transcript again before its next turn, so it does not mind that another process adds one.</param>
internal sealed record ClaudeLive(string Status, string Pipe, bool Rereads = false)
{
    public bool Idle => Status is "idle" or "stopped";
}

/// <summary>Read-only view of local Claude Code transcripts.</summary>
internal sealed class ClaudeSessions(string config, PromptHistory? prompts = null, string agentName = ClaudeCodeBackend.Name)
{
    public string ConfigDirectory => config;
    public PromptHistory? Prompts => prompts;

    public static ClaudeSessions Local(ClaudeAccount? account = null)
    {
        if (account is { IsDefault: false })
            return new ClaudeSessions(account.Home, new PromptHistory(Path.Combine(AppPaths.ConfigDirectory, $"claude-prompts-{account.Id}.json")), account.Name);
        var config = account?.Home;
        if (string.IsNullOrWhiteSpace(config)) config = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(config))
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        return new ClaudeSessions(config, new PromptHistory(Path.Combine(AppPaths.ConfigDirectory, "claude-prompts.json")));
    }

    private static IEnumerable<string> Files(string folder, string pattern, bool recursive = false) =>
        Directory.Exists(folder) ? Directory.EnumerateFiles(folder, pattern, new EnumerationOptions
        {
            IgnoreInaccessible = true, RecurseSubdirectories = recursive, MaxRecursionDepth = 2,
            AttributesToSkip = FileAttributes.ReparsePoint
        }) : [];

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static JsonElement ReadObject(string path)
    {
        try
        {
            using var file = Open(path);
            return JsonSerializer.Deserialize<JsonElement>(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return default; }
    }

    /// <summary>The file of a chat, or null.</summary>
    public string? Transcript(string id)
    {
        try
        {
            return Directory.EnumerateDirectories(Path.Combine(config, "projects")).Select(project => Path.Combine(project, id + ".jsonl")).FirstOrDefault(File.Exists);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Where Claude Code keeps the transcripts of the subagents of a chat, or null when it has none.</summary>
    public string? AgentsFolder(string id)
    {
        try
        {
            return Directory.EnumerateDirectories(Path.Combine(config, "projects")).Select(project => Path.Combine(project, id, "subagents")).FirstOrDefault(Directory.Exists);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public bool Busy(string id)
    {
        foreach (var file in Files(Path.Combine(config, "sessions"), "*.json"))
        {
            var state = ReadObject(file);
            if (state.Str("sessionId") != id || state.Str("status") is "idle" or "" or "stopped") continue;
            if (!int.TryParse(state.Str("pid"), out var pid)) continue;
            try
            {
                using var process = Process.GetProcessById(pid);
                if (!process.HasExited) return true;
            }
            catch (ArgumentException) { } // Stale session registration.
        }
        return false;
    }

    /// <summary>
    /// The user's own MCP servers that would control the PC beside Skyreach. A plugin can bring such a server too, which only its files tell.
    /// </summary>
    public IReadOnlyList<string> ServersThatControlThePc(bool task = false)
    {
        // Claude Code keeps this file beside its folder, unless the folder was moved.
        var settings = ReadObject(File.Exists(Path.Combine(config, ".claude.json")) ? Path.Combine(config, ".claude.json") : config + ".json");
        var servers = settings.Prop("mcpServers");
        return servers.ValueKind != JsonValueKind.Object ? [] : servers.EnumerateObject()
            .Where(s =>
            {
                var command = $"{s.Name} {s.Value.Str("command")} {string.Join(' ', s.Value.Items("args"))}";
                return DesktopTools.ControlsPc(command) || task && DesktopTools.ControlsBrowser(command + " " + s.Value.Str("url"));
            }).Select(s => s.Name).ToList();
    }

    /// <summary>The process that works on the chat, or else one that has it open.</summary>
    public ClaudeLive? Live(string id)
    {
        ClaudeLive? open = null;
        foreach (var file in Files(Path.Combine(config, "sessions"), "*.json"))
        {
            var state = ReadObject(file);
            if (state.Str("sessionId") != id || !int.TryParse(state.Str("pid"), out var pid)) continue;
            try
            {
                using var process = Process.GetProcessById(pid);
                // Windows gives the number of an ended process to another one.
                if (process.StartTime.ToUniversalTime() > DateTime.UnixEpoch.AddMilliseconds(state.Num("startedAt") ?? 0).AddMinutes(1)) continue;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException) { continue; }
            catch (System.ComponentModel.Win32Exception) { } // An elevated process. It runs.
            var live = new ClaudeLive(state.Str("status"), state.Str("messagingSocketPath"), state.Str("entrypoint") == "claude-desktop");
            // A process has no status while it starts.
            if (live is { Idle: false, Status.Length: > 0 }) return live;
            open ??= live;
        }
        return open;
    }

    /// <summary>The model and level of the chat's last answer.</summary>
    public static ModelUse LastUse(ClaudeSession session, CancellationToken token) => Last(session, token).Use;

    /// <summary>The same, with the size of the chat in tokens, or 0 when nothing tells it, and how long its cache lasts.</summary>
    public static (ModelUse Use, int Context, TimeSpan CacheLasts) Last(ClaudeSession session, CancellationToken token)
    {
        var (last, context, lasts) = (new ModelUse(""), 0, CacheLife.Claude);
        using var reader = new StreamReader(Open(session.File));
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (!line.Contains("\"assistant\"", StringComparison.Ordinal) && !line.Contains("\"compact_boundary\"", StringComparison.Ordinal)) continue;
            try
            {
                var row = JsonSerializer.Deserialize<JsonElement>(line);
                context = ClaudeTurn.ContextOf(row) ?? context;
                lasts = CacheLife.OfClaude(row) ?? lasts;
                if (row.Str("type") == "assistant" && !row.Bool("isSidechain") && row.Prop("message").Str("model") is { Length: > 0 } model && model != "<synthetic>")
                    last = new(model, row.Str("effort"));
            }
            catch (JsonException) { }
        }
        return (last, context, lasts);
    }

    /// <summary>Only the chats of one folder. Claude Code keeps them together, under a name made from its path.</summary>
    public List<ClaudeSession> List(string folder, CancellationToken token)
    {
        folder = Path.TrimEndingDirectorySeparator(folder);
        var name = string.Concat(folder.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'));
        // It shortens a long name and adds a hash.
        return List(token, name[..Math.Min(name.Length, 180)] + "*").Where(s => string.Equals(s.Project.Id, folder, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public List<ClaudeSession> List(CancellationToken token, string folders = "*")
    {
        var sessions = new List<ClaudeSession>();
        var projects = Path.Combine(config, "projects");
        if (!Directory.Exists(projects)) return sessions;
        foreach (var folder in Directory.EnumerateDirectories(projects, folders, new EnumerationOptions()))
        foreach (var file in Files(folder, "*.jsonl")) // Exclude nested subagent transcripts.
        {
            token.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(file);
            if (!Guid.TryParseExact(id, "D", out _)) continue;
            var (cwd, title, scripted) = ("", "", false);
            try
            {
                // Claude writes terminal renames near the end. Keep browsing independent of transcript size.
                title = Rows(file, token, tail: true).LastOrDefault(row => row.Str("type") == "custom-title"
                    && row.Str("sessionId") == id).Str("customTitle");
                var named = !string.IsNullOrWhiteSpace(title);
                foreach (var row in Rows(file, token, headerOnly: true))
                {
                    if (row.Str("sessionId") != id || row.Bool("isSidechain")) continue;
                    // In a long chat, the name it was started with is only at the beginning.
                    if (!named && row.Str("type") == "custom-title" && row.Str("customTitle") is { Length: > 0 } first)
                        (title, named) = (first, true);
                    if (string.IsNullOrWhiteSpace(cwd)) cwd = row.Str("cwd");
                    if (!named && row.Str("entrypoint") == "sdk-cli") scripted = true;
                    if (string.IsNullOrWhiteSpace(title) && row.Str("type") == "user")
                    {
                        var text = VisibleText(row);
                        if (prompts?.Contains(id, text) != true) title = Preview(text);
                    }
                    if (!string.IsNullOrWhiteSpace(cwd) && !string.IsNullOrWhiteSpace(title)) break;
                }
                if (string.IsNullOrWhiteSpace(cwd) || !Path.IsPathFullyQualified(cwd)) continue;
                cwd = Path.TrimEndingDirectorySeparator(cwd);
                var name = Path.GetFileName(cwd);
                var project = new ChatProject(cwd, name.Length == 0 ? cwd : name, agentName);
                sessions.Add(new ClaudeSession(id, string.IsNullOrWhiteSpace(title) ? id : title,
                    project, file, File.GetLastWriteTimeUtc(file)) { Scripted = scripted });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return sessions.OrderByDescending(s => s.Modified).DistinctBy(s => s.Id).ToList();
    }

    public static string Preview(string text)
    {
        var line = text.Trim().ReplaceLineEndings(" ");
        return line.Length > 60 ? line[..57] + "…" : line;
    }

    /// <param name="with">Read only the rows that contain this text.</param>
    internal static IEnumerable<JsonElement> Rows(string path, CancellationToken token, bool headerOnly = false, bool tail = false, string with = "")
    {
        using var file = Open(path);
        if (tail && file.Length > 16 * 1024) file.Seek(-16 * 1024, SeekOrigin.End);
        using var reader = new StreamReader(file);
        while ((!headerOnly || file.Position < 256 * 1024) && reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (tail && !line.Contains("customTitle", StringComparison.Ordinal) || with.Length > 0 && !line.Contains(with, StringComparison.Ordinal)) continue;
            JsonElement row;
            try { row = JsonSerializer.Deserialize<JsonElement>(line); }
            catch (JsonException) { continue; } // Another process may still be writing the last row.
            yield return row;
        }
    }

    /// <summary>Claude Code closes a turn that was cut off with this when it resumes the chat. No model wrote it, and it answers nothing.</summary>
    internal static bool IsFiller(JsonElement row) => row.Str("type") == "assistant" && row.Prop("message") is var message && message.Str("model") == "<synthetic>"
        && message.Items("content").Select(p => p.Str("text").Trim()).SequenceEqual(["No response requested."]);

    internal static string VisibleText(JsonElement row)
    {
        if (row.Bool("isMeta") || row.Bool("isCompactSummary") || IsFiller(row)) return "";
        var content = row.Prop("message").Prop("content");
        // Skyreach names a new chat this way before the first message.
        if (content.ValueKind == JsonValueKind.String && content.GetString()!.StartsWith("<command-name>/rename<", StringComparison.Ordinal)) return "";
        IEnumerable<string> parts = content.ValueKind == JsonValueKind.String ? [content.GetString()!]
            : content.Items().Where(p => p.Str("type") == "text").Select(p => p.Str("text"));
        if (row.Str("type") == "user") parts = parts.Select(MessageStamp.Remove);
        return HandoverNote.Remove(string.Join("\n", parts.Where(p => !p.TrimStart().StartsWith("<system-reminder>", StringComparison.Ordinal))).Trim());
    }

    private static bool IsVoiceInput(JsonElement row)
    {
        if (row.Str("type") != "user" || row.Bool("isMeta") || row.Bool("isCompactSummary")) return false;
        var content = row.Prop("message").Prop("content");
        IEnumerable<string> parts = content.ValueKind == JsonValueKind.String ? [content.GetString()!]
            : content.Items().Where(p => p.Str("type") == "text").Select(p => p.Str("text"));
        return parts.Any(p => MessageStamp.ReadInput(p) is MessageInput.Voice or MessageInput.Mic);
    }

    // Follow the current branch, ignoring abandoned responses, tool results and private thinking.
    public static IReadOnlyList<ChatMessage> History(ClaudeSession session, CancellationToken token)
    {
        var nodes = new Dictionary<string, (string Parent, ChatMessage? Message)>();
        string last = "";
        foreach (var row in Rows(session.File, token))
        {
            if (row.Str("sessionId") != session.Id || row.Bool("isSidechain") || row.Str("uuid") is not { Length: > 0 } id) continue;
            var role = row.Str("type");
            var text = role is "assistant" or "user" ? VisibleText(row) : "";
            nodes[id] = (row.Str("parentUuid"), text.Length == 0 ? null : new ChatMessage(role, text) { IsVoice = role == "user" && IsVoiceInput(row) });
            if (text.Length > 0) last = id;
        }
        var messages = new List<ChatMessage>();
        var turns = 0;
        while (nodes.Remove(last, out var node))
        {
            last = node.Parent;
            if (node.Message is not { } message) continue;
            if (!message.IsUser && messages.LastOrDefault() is { IsUser: false }) continue;
            messages.Add(CodexReply.Format(message));
            if (message.IsUser && ++turns == 10) break;
        }
        messages.Reverse();
        return messages;
    }
}

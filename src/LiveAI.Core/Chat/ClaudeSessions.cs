using System.Diagnostics;
using System.Text.Json;

namespace LiveAI.Core.Chat;

internal sealed record ClaudeSession(string Id, string Title, ChatProject Project, string File, DateTime Modified)
{
    /// <summary>A program ran it with claude -p and gave it no name.</summary>
    public bool Scripted { get; init; }
    /// <summary>Claude Desktop's permission mode for it, or "".</summary>
    public string Mode { get; init; } = "";
    /// <summary>Claude Desktop took it over from another program. It then says "default", whatever the chat was started with.</summary>
    public bool Adopted { get; init; }
}

/// <summary>A chat that a Claude Code process has open.</summary>
internal sealed record ClaudeLive(string Status, string Pipe, bool Desktop = false)
{
    public bool Idle => Status is "idle" or "stopped";
}

/// <summary>Read-only view of local Claude Code transcripts. Desktop uses a different ID in its sidebar.</summary>
internal sealed class ClaudeSessions(string config, IReadOnlyList<string> desktopRoots, PromptHistory? prompts = null)
{
    public PromptHistory? Prompts => prompts;

    public static ClaudeSessions Local()
    {
        var config = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(config))
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        return new ClaudeSessions(config,
            ClaudeCli.DesktopHomes().Select(home => Path.Combine(home, "claude-code-sessions")).ToList(),
            new PromptHistory(Path.Combine(AppPaths.ConfigDirectory, "claude-prompts.json")));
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

    /// <summary>Whether Claude Desktop knows this chat. Its sidebar shows only those, unless the user archived it.</summary>
    public bool InDesktop(string id) => desktopRoots.Any(folder => Files(folder, $"local_{id}.json", recursive: true).Any());

    /// <summary>The process that works on the chat, or else one that has it open. Claude Desktop opens its own next to LiveAI's.</summary>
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
            // Claude Desktop's process has no status while it starts.
            if (live is { Idle: false, Status.Length: > 0 }) return live;
            open ??= live;
        }
        return open;
    }

    /// <summary>
    /// The permission mode that this chat has in Claude, or "" when the user never chose one there. What a program passed to
    /// Claude Code is not the user's choice, and neither is what Claude Desktop says about a chat it took over.
    /// </summary>
    public string Mode(ClaudeSession session, CancellationToken token)
    {
        if (session.Mode.Length > 0 && !(session.Adopted && session.Mode == "default")) return session.Mode;
        var mode = "";
        using var reader = new StreamReader(Open(session.File));
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (!line.Contains("\"permissionMode\"", StringComparison.Ordinal)) continue;
            try
            {
                var row = JsonSerializer.Deserialize<JsonElement>(line);
                if (!row.Str("entrypoint").StartsWith("sdk", StringComparison.Ordinal)) mode = row.Str("permissionMode", mode);
            }
            catch (JsonException) { }
        }
        return mode;
    }

    /// <summary>The model and level of the chat's last answer.</summary>
    public static ModelUse LastUse(ClaudeSession session, CancellationToken token)
    {
        var last = new ModelUse("");
        using var reader = new StreamReader(Open(session.File));
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (!line.Contains("\"assistant\"", StringComparison.Ordinal)) continue;
            try
            {
                var row = JsonSerializer.Deserialize<JsonElement>(line);
                if (row.Str("type") == "assistant" && !row.Bool("isSidechain") && row.Prop("message").Str("model") is { Length: > 0 } model && model != "<synthetic>")
                    last = new(model, row.Str("effort"));
            }
            catch (JsonException) { }
        }
        return last;
    }

    public List<ClaudeSession> List(CancellationToken token)
    {
        var desktop = new Dictionary<string, (string Cwd, string Title, bool Archived, string Mode, bool Adopted)>();
        foreach (var folder in desktopRoots)
        foreach (var path in Files(folder, "*.json", recursive: true))
        {
            token.ThrowIfCancellationRequested();
            var info = ReadObject(path);
            if (Guid.TryParseExact(info.Str("cliSessionId"), "D", out var id))
                desktop[id.ToString()] = (info.Str("cwd"), info.Str("title"), info.Bool("isArchived"), info.Str("permissionMode"), info.Bool("fromCliTranscript"));
        }

        var sessions = new List<ClaudeSession>();
        var projects = Path.Combine(config, "projects");
        if (!Directory.Exists(projects)) return sessions;
        foreach (var folder in Directory.EnumerateDirectories(projects, "*", new EnumerationOptions()))
        foreach (var file in Files(folder, "*.jsonl")) // Exclude nested subagent transcripts.
        {
            token.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(file);
            if (!Guid.TryParseExact(id, "D", out _)) continue;
            var (cwd, title, archived, mode, adopted) = desktop.GetValueOrDefault(id);
            if (archived) continue;
            var scripted = false;
            try
            {
                if (string.IsNullOrWhiteSpace(cwd) || string.IsNullOrWhiteSpace(title))
                {
                    // Claude writes terminal renames near the end. Keep browsing independent of transcript size.
                    if (string.IsNullOrWhiteSpace(title))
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
                }
                if (string.IsNullOrWhiteSpace(cwd) || !Path.IsPathFullyQualified(cwd)) continue;
                cwd = Path.TrimEndingDirectorySeparator(cwd);
                var name = Path.GetFileName(cwd);
                var project = new ChatProject(cwd, name.Length == 0 ? cwd : name, "Claude Code");
                sessions.Add(new ClaudeSession(id, string.IsNullOrWhiteSpace(title) ? id : title,
                    project, file, File.GetLastWriteTimeUtc(file)) { Scripted = scripted, Mode = mode ?? "", Adopted = adopted });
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

    private static IEnumerable<JsonElement> Rows(string path, CancellationToken token, bool headerOnly = false, bool tail = false)
    {
        using var file = Open(path);
        if (tail && file.Length > 16 * 1024) file.Seek(-16 * 1024, SeekOrigin.End);
        using var reader = new StreamReader(file);
        while ((!headerOnly || file.Position < 256 * 1024) && reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (tail && !line.Contains("customTitle", StringComparison.Ordinal)) continue;
            JsonElement row;
            try { row = JsonSerializer.Deserialize<JsonElement>(line); }
            catch (JsonException) { continue; } // Another process may still be writing the last row.
            yield return row;
        }
    }

    internal static string VisibleText(JsonElement row)
    {
        if (row.Bool("isMeta") || row.Bool("isCompactSummary")) return "";
        var content = row.Prop("message").Prop("content");
        // LiveAI names a new chat this way before the first message.
        if (content.ValueKind == JsonValueKind.String && content.GetString()!.StartsWith("<command-name>/rename<", StringComparison.Ordinal)) return "";
        IEnumerable<string> parts = content.ValueKind == JsonValueKind.String ? [content.GetString()!]
            : content.Items().Where(p => p.Str("type") == "text").Select(p => p.Str("text"));
        return string.Join("\n", parts.Where(p => !p.TrimStart().StartsWith("<system-reminder>", StringComparison.Ordinal))).Trim();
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
            nodes[id] = (row.Str("parentUuid"), text.Length == 0 ? null : new ChatMessage(role, text));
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

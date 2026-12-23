using System.Text;
using System.Text.Json;

namespace LiveAI.Core.Chat.Antigravity;

/// <summary>Read-only view of Antigravity's conversations. Its format is not documented, so anything unknown counts as missing.</summary>
internal sealed partial class AntigravityStore(string root)
{
    public const string App = "antigravity";
    // Step types and states in Antigravity's database.
    private const int UserInput = 14, Response = 15, Failure = 17;
    private const int Pending = 1, Running = 2, Done = 3, Cancelled = 6, Generating = 8, Waiting = 9, Queued = 11, Interrupted = 12;

    /// <param name="Arrived">The step with the message, or null.</param>
    /// <param name="Over">The next turn has started, so this one changes no more.</param>
    internal sealed record Progress(long? Arrived, bool Ended, bool Stopped, bool WaitsForUser, string Answer, string Message, bool Over = false);

    /// <summary>Tests replace it to stay out of the user's Antigravity.</summary>
    internal static string LocalFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini");
    public static AntigravityStore Local() => new(LocalFolder);

    public string Config => Path.Combine(root, "config");
    private string Data => Path.Combine(root, "antigravity");
    private string Summaries => Path.Combine(Data, "conversation_summaries.db");
    private string Conversation(string id) => Path.Combine(Data, "conversations", $"{Guid.Parse(id):D}.db");
    public bool Installed => File.Exists(Summaries);

    public static string Folder(string uri)
    {
        // Antigravity writes the drive as "c%3A".
        if (!Uri.TryCreate(uri.Replace("%3A", ":", StringComparison.OrdinalIgnoreCase), UriKind.Absolute, out var parsed) || !parsed.IsFile) return "";
        var path = parsed.LocalPath;
        return Path.TrimEndingDirectorySeparator(path.Length > 1 && path[1] == ':' ? char.ToUpperInvariant(path[0]) + path[1..] : path);
    }

    private static JsonElement ReadJson(string text)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(text); }
        catch (JsonException) { return default; }
    }

    /// <summary>The user's conversations that belong to a folder, without those of subagents and archived ones.</summary>
    public List<OtherChat> List()
    {
        if (!Installed) return [];
        return SystemSqlite.Query(Summaries, """
            select conversation_id, title, preview, workspace_uris, last_modified_time from conversation_summaries
            where coalesce(parent_conversation_id, '') = '' and coalesce(killed, 0) = 0
            """, row => (Id: row.Text(0), Title: row.Text(1), Preview: row.Text(2), Folders: row.Text(3), Time: row.Text(4)))
            .Where(c => Guid.TryParse(c.Id, out _) && !Archived(c.Id))
            .Select(c => new OtherChat(App, c.Id, ClaudeSessions.Preview(c.Title.Length > 0 ? c.Title : c.Preview),
                ReadJson(c.Folders).Items().Select(u => Folder(u.GetString() ?? "")).FirstOrDefault(f => f.Length > 0) ?? "",
                DateTimeOffset.TryParse(c.Time, System.Globalization.CultureInfo.InvariantCulture, out var time) && time.Year > 1
                    ? time.UtcDateTime : DateTime.UtcNow)) // A new conversation has no time yet.
            .Where(c => c.Folder.Length > 0).OrderByDescending(c => c.Active).ToList();
    }

    private bool Archived(string id)
    {
        try { return File.ReadAllText(Path.Combine(Data, "annotations", id + ".pbtxt")).Contains("archived:true", StringComparison.Ordinal); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The ID of the user's project for this folder, or null.</summary>
    public string? Project(string folder)
    {
        var projects = Path.Combine(Config, "projects");
        if (!Directory.Exists(projects)) return null;
        foreach (var file in Directory.EnumerateFiles(projects, "*.json").Order(StringComparer.Ordinal))
        {
            JsonElement project;
            try { project = ReadJson(File.ReadAllText(file)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            var folders = project.Prop("projectResources").Items("resources")
                .Select(r => Folder(r.Str("folderUri", r.Prop("gitFolder").Str("folderUri")))).ToList();
            // A project with several folders may work in another one.
            if (folders is [var only] && only.Equals(folder, StringComparison.OrdinalIgnoreCase) && project.Str("id").Length > 0) return project.Str("id");
        }
        return null;
    }

    /// <param name="Working">The agent is writing or using a tool.</param>
    /// <param name="Background">The agent has stopped, but something it started goes on, such as a command or a subagent.</param>
    internal sealed record Activity(bool Working, bool Background, DateTime Changed);

    public Activity Now(string id)
    {
        if (!Installed) return new(false, false, default);
        var row = SystemSqlite.Query(Summaries, "select conversation_id, status, coalesce(not_fully_idle, 0), last_modified_time from conversation_summaries",
            row => (Id: row.Text(0), Idle: row.Text(1) == "CASCADE_RUN_STATUS_IDLE", Leftover: row.Number(2) != 0, Time: row.Text(3))).FirstOrDefault(c => c.Id == id);
        if (row.Id == null) return new(false, false, default);
        return new(!row.Idle, row.Idle && row.Leftover, DateTimeOffset.TryParse(row.Time, System.Globalization.CultureInfo.InvariantCulture, out var time)
            && time.Year > 1 ? time.UtcDateTime : DateTime.UtcNow);
    }

    public bool Busy(string id) => Now(id).Working;

    /// <summary>The number of the last step, or -1.</summary>
    public long LastStep(string id) => SystemSqlite.Query(Conversation(id), "select coalesce(max(idx), -1) from steps", row => row.Number(0))[0];

    private sealed record Step(long Index, long Type, long State, string Text);

    private static List<Step> Steps(string path, long after) => SystemSqlite.Query(path,
        "select idx, step_type, status, step_payload from steps where idx > ? order by idx", row => new Step(row.Number(0), row.Number(1), row.Number(2),
            row.Number(1) switch { UserInput => Text(row.Bytes(3), 19, 2), Response => Text(row.Bytes(3), 20, 1), _ => "" }), after);

    /// <summary>A message typed while Antigravity works joins that turn. One after its answer starts the next.</summary>
    private static bool Starts(List<Step> steps, int at) => steps[at].Type == UserInput && (at == 0
        || steps[at - 1] is { Type: Response, State: Done, Text.Length: > 0 } or { Type: Failure } or { State: Cancelled or Interrupted });

    private static Progress Turn(List<Step> steps, int at)
    {
        if (at < 0) return new(null, false, false, false, "", "");
        var end = at + 1;
        while (end < steps.Count && !Starts(steps, end)) end++;
        var turn = steps[(at + 1)..end];
        // A command can go on in the background after the answer, and some stay marked as running for good.
        var answered = turn.LastOrDefault() is { Type: Response, State: Done, Text.Length: > 0 };
        var active = turn.Any(s => s.State == Waiting || !answered && s.State is (Pending or Running or Generating or Queued));
        return new(steps[at].Index, turn.Count > 0 && !active, turn.LastOrDefault()?.State is Cancelled or Interrupted, turn.Any(s => s.State == Waiting),
            turn.LastOrDefault(s => s is { Type: Response, Text.Length: > 0 })?.Text ?? "", steps[at].Text, end < steps.Count);
    }

    /// <summary>What became of the first message after a step.</summary>
    public Progress Read(string id, long after)
    {
        var steps = Steps(Conversation(id), after);
        return Turn(steps, steps.FindIndex(s => s.Type == UserInput));
    }

    public Progress Latest(string id)
    {
        var steps = Steps(Conversation(id), -1);
        var at = steps.Count - 1;
        while (at >= 0 && !Starts(steps, at)) at--;
        return Turn(steps, at);
    }

    public IReadOnlyList<ChatMessage> History(string id)
    {
        var rows = SystemSqlite.Query(Conversation(id), "select step_type, step_payload from steps where step_type in (14, 15) order by idx desc limit 60",
            row => row.Number(0) == UserInput ? new ChatMessage("user", Text(row.Bytes(1), 19, 2)) : new ChatMessage("assistant", Text(row.Bytes(1), 20, 1)));
        rows.Reverse();
        var messages = new List<ChatMessage>();
        foreach (var message in rows.Where(m => m.Text.Length > 0))
        {
            // Only the last text of a turn is its answer.
            if (!message.IsUser && messages.LastOrDefault() is { IsUser: false }) messages.RemoveAt(messages.Count - 1);
            messages.Add(message);
        }
        return messages;
    }

    /// <summary>
    /// The models that Antigravity offered in its latest conversations, or null. Every turn saves the list. Some turns have only the names for its
    /// tiers, so a longer list from a little earlier is better.
    /// </summary>
    public AgentModels? Models()
    {
        var folder = new DirectoryInfo(Path.Combine(Data, "conversations"));
        if (!folder.Exists) return null;
        AgentModels? tiers = null;
        foreach (var file in folder.EnumerateFiles("*.db").OrderByDescending(f => f.LastWriteTimeUtc).Take(30))
        {
            List<(string Name, string Id)> listed;
            try
            {
                listed = SystemSqlite.Query(file.FullName, "select data from executor_metadata order by idx desc limit 1", row => row.Bytes(0)).SelectMany(b => All(b, 10, 1, 13, 39, 10, 1, 5))
                    .Select(m => (Text(m, 1), Text(m, 2, 1))).Where(m => m.Item1.Length > 0 && ModelId().IsMatch(m.Item2)).ToList();
            }
            catch (IOException) { continue; } // Empty, locked or from an older version.
            if (listed.Count == 0) continue;
            var models = AgentModels.Antigravity(listed, file.LastWriteTimeUtc);
            if (models.Models.Count > 0) return models;
            tiers ??= models;
        }
        return tiers;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[a-z0-9][a-z0-9._-]*$")] private static partial System.Text.RegularExpressions.Regex ModelId();

    /// <summary>The model of the chat's last answer, or "". Antigravity keeps it only in the last of these rows.</summary>
    public string UsedModel(string id) => SystemSqlite.Query(Conversation(id), "select data from gen_metadata order by idx desc limit 3", row => Text(row.Bytes(0), 3, 28))
        .FirstOrDefault(m => m.Length > 0) ?? "";

    /// <summary>Everything at a path of protobuf fields, each of which can be there several times.</summary>
    internal static List<byte[]> All(byte[] data, params ReadOnlySpan<int> path)
    {
        List<byte[]> found = [data];
        foreach (var field in path)
        {
            var inner = new List<byte[]>();
            foreach (var part in found)
            {
                ReadOnlySpan<byte> rest = part;
                while (Field(rest, field, out var value, out rest)) inner.Add(value.ToArray());
            }
            found = inner;
        }
        return found;
    }

    /// <summary>The text at a path of protobuf fields, or "".</summary>
    internal static string Text(ReadOnlySpan<byte> data, params ReadOnlySpan<int> path)
    {
        foreach (var field in path)
        {
            if (!Field(data, field, out var inner, out _)) return "";
            data = inner;
        }
        return Encoding.UTF8.GetString(data).Trim();
    }

    /// <param name="rest">What comes behind the field.</param>
    private static bool Field(ReadOnlySpan<byte> data, int wanted, out ReadOnlySpan<byte> found, out ReadOnlySpan<byte> rest)
    {
        found = rest = default;
        while (data.Length > 0)
        {
            if (!Number(ref data, out var key)) return false;
            ulong length = 0;
            switch (key & 7)
            {
                case 0: if (!Number(ref data, out _)) return false; break;
                case 1: length = 8; break;
                case 5: length = 4; break;
                case 2: if (!Number(ref data, out length)) return false; break;
                default: return false;
            }
            if (length > (ulong)data.Length) return false;
            if ((key & 7) == 2 && key >> 3 == (ulong)wanted)
            {
                found = data[..(int)length];
                rest = data[(int)length..];
                return true;
            }
            data = data[(int)length..];
        }
        return false;
    }

    private static bool Number(ref ReadOnlySpan<byte> data, out ulong value)
    {
        value = 0;
        for (var i = 0; i < data.Length && i < 10; i++)
        {
            value |= (ulong)(data[i] & 127) << 7 * i;
            if (data[i] >= 128) continue;
            data = data[(i + 1)..];
            return true;
        }
        return false;
    }
}

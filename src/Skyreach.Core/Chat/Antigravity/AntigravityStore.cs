using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat.Antigravity;

/// <summary>Read-only view of Antigravity's conversations. Its format is not documented, so anything unknown counts as missing.</summary>
/// <param name="data">The folder of the program whose conversations these are. The app and the command line program share none.</param>
internal sealed partial class AntigravityStore(string root, string data)
{
    public const string App = "antigravity";
    // Step types and states in Antigravity's database.
    private const int UserInput = 14, Response = 15, Failure = 17;
    private const int Pending = 1, Running = 2, Done = 3, Cancelled = 6, Generating = 8, Waiting = 9, Queued = 11, Interrupted = 12;

    /// <param name="Arrived">The step with the message, or null.</param>
    /// <param name="Over">The next turn has started, so this one changes no more.</param>
    /// <param name="Written">All messages of the turn. The answer is only the last one.</param>
    /// <param name="Next">The step that starts the next turn, or null.</param>
    /// <param name="Final">The last step is an answer. Text that more work follows is not, so without it nothing shows that the work was finished.</param>
    /// <param name="Failure">Why the last step ended the turn with an error, or null when it did not.</param>
    internal sealed record Progress(long? Arrived, bool Ended, bool Stopped, bool WaitsForUser, string Answer, string Message, bool Over = false, string Written = "", long? Next = null,
        bool Final = false, string? Failure = null, long? WaitingStep = null);

    /// <summary>Tests replace it to stay out of the user's Antigravity.</summary>
    internal static string LocalFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini");
    private const string Cli = "antigravity-cli";
    public static AntigravityStore OfCli(string root) => new(root, Cli);
    public static AntigravityStore OfApp(string root) => new(root, "antigravity");

    private string Data => Path.Combine(root, data);
    private string Summaries => Path.Combine(Data, "conversation_summaries.db");
    private string Conversation(string id) => Path.Combine(Data, "conversations", $"{Guid.Parse(id):D}.db");
    public bool Installed => File.Exists(Summaries);
    public bool Has(string id) => Guid.TryParse(id, out _) && File.Exists(Conversation(id));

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
        // The command line program also lists what the app has, but it cannot open that.
        return SystemSqlite.Query(Summaries, """
            select conversation_id, title, preview, workspace_uris, last_modified_time from conversation_summaries
            where coalesce(parent_conversation_id, '') = '' and coalesce(killed, 0) = 0
            """ + (data == Cli ? $" and app_data_dir = '{Cli}'" : ""), row => (Id: row.Text(0), Title: row.Text(1), Preview: row.Text(2), Folders: row.Text(3), Time: row.Text(4)))
            .Where(c => Guid.TryParse(c.Id, out _) && !Archived(c.Id))
            .Select(c => new OtherChat(App, c.Id, ClaudeSessions.Preview(MessageStamp.Remove(c.Title.Length > 0 ? c.Title : c.Preview)),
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

    /// <summary>When something was last written into a conversation. The summary only tells when its last turn ended.</summary>
    public DateTime Written(string id)
    {
        static DateTime At(string file)
        {
            if (!File.Exists(file)) return default;
            // The folder can show an old time while a program has the file open.
            using var open = File.OpenHandle(file, share: FileShare.ReadWrite | FileShare.Delete);
            return File.GetLastWriteTimeUtc(open);
        }
        var (saved, log) = (At(Conversation(id)), At(Conversation(id) + "-wal"));
        return saved > log ? saved : log;
    }

    /// <summary>The number of the last step, or -1.</summary>
    public long LastStep(string id) => SystemSqlite.Query(Conversation(id), "select coalesce(max(idx), -1) from steps", row => row.Number(0))[0];

    /// <summary>The number of the last step if an error ended the work there, otherwise null.</summary>
    public long? Failed(string id) => SystemSqlite.Query(Conversation(id), "select idx, step_type from steps order by idx desc limit 1",
        row => row.Number(1) == Failure ? row.Number(0) : (long?)null).FirstOrDefault();

    private sealed record Step(long Index, long Type, long State, string Text);

    private static List<Step> Steps(string path, long after) => SystemSqlite.Query(path,
        "select idx, step_type, status, step_payload from steps where idx > ? order by idx", row => new Step(row.Number(0), row.Number(1), row.Number(2),
            row.Number(1) switch { UserInput => MessageStamp.Remove(HandoverNote.Remove(Text(row.Bytes(3), 19, 2))), Response => Text(row.Bytes(3), 20, 1), Failure => Reason(row.Bytes(3)), _ => "" }), after);

    /// <summary>What an error said. It tells only how long a limit lasts from then on, so the time that comes with it takes that place: this can be read much later.</summary>
    private static string Reason(byte[] payload)
    {
        var reason = Text(payload, 24, 3, 1);
        return ResetStamp().Match(Text(payload, 24, 3)) is { Success: true } reset ? ResetIn().Replace(reason, $"Resets at {reset.Groups[1].Value}") : reason;
    }

    [GeneratedRegex("\"quotaResetTimeStamp\"\\s*:\\s*\"([0-9TZ:.+-]+)\"")] private static partial Regex ResetStamp();
    [GeneratedRegex(@"Resets in (\d+(\.\d+)?[dhms]\s*)+", RegexOptions.IgnoreCase)] private static partial Regex ResetIn();

    /// <summary>A message typed while Antigravity works joins that turn. One after its answer starts the next. Asking it to go on after an error starts none.</summary>
    private static bool Starts(List<Step> steps, int at) => steps[at].Type == UserInput && (at == 0
        || !AntigravityQueue.IsWake(steps[at].Text) && steps[at - 1] is { Type: Response, State: Done, Text.Length: > 0 } or { Type: Failure } or { State: Cancelled or Interrupted });

    private static Progress Turn(List<Step> steps, int at)
    {
        if (at < 0) return new(null, false, false, false, "", "");
        var end = at + 1;
        while (end < steps.Count && !Starts(steps, end)) end++;
        var turn = steps[(at + 1)..end];
        // A command can go on in the background after the answer, and some stay marked as running for good.
        var answered = turn.LastOrDefault() is { Type: Response, State: Done, Text.Length: > 0 };
        var active = turn.Any(s => s.State == Waiting || !answered && s.State is (Pending or Running or Generating or Queued));
        var waiting = turn.FirstOrDefault(s => s.State == Waiting)?.Index;
        return new(steps[at].Index, turn.Count > 0 && !active, turn.LastOrDefault()?.State is Cancelled or Interrupted, waiting != null,
            turn.LastOrDefault(s => s is { Type: Response, Text.Length: > 0 })?.Text ?? "", steps[at].Text, end < steps.Count,
            string.Join("\n\n", turn.Where(s => s is { Type: Response, Text.Length: > 0 }).Select(s => s.Text)), end < steps.Count ? steps[end].Index : null,
            answered, turn.LastOrDefault() is { Type: Failure } failure ? failure.Text : null, waiting);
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
            row =>
            {
                if (row.Number(0) != UserInput) return new ChatMessage("assistant", Text(row.Bytes(1), 20, 1));
                var raw = Text(row.Bytes(1), 19, 2);
                return new ChatMessage("user", MessageStamp.Remove(raw))
                {
                    IsVoice = MessageStamp.ReadInput(raw) is MessageInput.Voice or MessageInput.Mic
                };
            });
        rows.Reverse();
        var messages = new List<ChatMessage>();
        foreach (var message in rows.Where(m => m.Text.Length > 0 && !AntigravityQueue.IsWake(m.Text)))
        {
            // Only the last text of a turn is its answer.
            if (!message.IsUser && messages.LastOrDefault() is { IsUser: false }) messages.RemoveAt(messages.Count - 1);
            messages.Add(message);
        }
        return messages;
    }

    /// <summary>All of a conversation of Skyreach, as the overlay showed it.</summary>
    public IReadOnlyList<PastMessage> Past(string id)
    {
        var transcript = new AntigravityTranscript();
        foreach (var (type, data, time) in SystemSqlite.Query(Conversation(id), $"select step_type, step_payload, metadata from steps where step_type in ({UserInput}, {Response}) order by idx",
            row => (row.Number(0), row.Bytes(1), row.Bytes(2))))
        {
            DateTime? at = Field(time, 1, out var start, out _) && Value(start, 1) is > 0 and < 100_000_000_000 and var seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : null;
            if (!Field(data, type == UserInput ? 19 : 20, out var step, out _)) continue;
            if (type == UserInput)
            {
                // Each part of the message, or all of them as one text.
                var parts = new List<string>();
                for (var rest = step; Field(rest, 3, out var part, out rest);)
                    if (Text(part, 1) is { Length: > 0 } text) parts.Add(text);
                transcript.AcceptSaved(at, parts.Count > 0 ? parts : [Text(step, 2)]);
            }
            else
            {
                var calls = new List<(string, string)>();
                for (var rest = step; Field(rest, 7, out var call, out rest);) calls.Add((Text(call, 2), Text(call, 3)));
                transcript.AcceptSaved(at, Text(step, 1), calls);
            }
        }
        return transcript.Past();
    }

    /// <summary>The model of the chat's last answer, or "". Antigravity keeps it only in the last of these rows.</summary>
    public string UsedModel(string id) => SystemSqlite.Query(Conversation(id), "select data from gen_metadata order by idx desc limit 3", row => Text(row.Bytes(0), 3, 28))
        .FirstOrDefault(m => m.Length > 0) ?? "";

    /// <summary>
    /// The tokens of the model calls that wrote the steps after one step and before another. Antigravity keeps one row for each call, with the
    /// numbers of its steps and what the call used. Null when it has none.
    /// </summary>
    public TokenUse? Tokens(string id, long after, long? before)
    {
        var (use, missing) = (new TokenUse(0, 0, 0), false);
        var written = Written(id);
        foreach (var data in SystemSqlite.Query(Conversation(id), "select data from gen_metadata order by idx", row => row.Bytes(0)))
        {
            if (!Field(data, 2, out var steps, out _) || !Number(ref steps, out var step) || (long)step <= after || (long)step >= (before ?? long.MaxValue)) continue;
            if (Field(data, 1, out var call, out _) && Field(call, 4, out var usage, out _) && Value(usage, 2) is { } input)
                use += ModelPrices.Call(Text(data, 1, 19), input, Value(usage, 5) ?? 0, Value(usage, 3) ?? 0, at: written);
            else missing = true;
        }
        return (use with { AtLeast = missing }).OrNone();
    }

    /// <summary>The size of the conversation in tokens after its last call, or 0 when nothing tells.</summary>
    public int Context(string id) => SystemSqlite.Query(Conversation(id), "select data from gen_metadata order by idx desc limit 3", row => row.Bytes(0))
        .Select(data => Field(data, 1, out var call, out _) && Field(call, 4, out var usage, out _) && Value(usage, 2) is { } input
            ? (int)(input + (Value(usage, 5) ?? 0) + (Value(usage, 3) ?? 0)) : 0).FirstOrDefault(size => size > 0);

    /// <summary>When the agent worked: each step but the messages, from its beginning to its end.</summary>
    public IReadOnlyList<ActiveSpan> Active(string id) => SystemSqlite.Query(Conversation(id), $"select metadata from steps where step_type <> {UserInput} order by idx", row =>
    {
        var data = row.Bytes(0);
        DateTime? At(int field) => Field(data, field, out var time, out _) && Value(time, 1) is > 0 and < 100_000_000_000 and var seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : null;
        return At(1) is not { } start ? default : new ActiveSpan(start, At(8) is { } end && end > start ? end : start);
    }).Where(s => s.Start != default).ToList();

    /// <summary>Subagents have conversations of their own.</summary>
    public bool HasAgents(string id) => SystemSqlite.Query(Summaries, "select parent_conversation_id from conversation_summaries where coalesce(parent_conversation_id, '') <> ''",
        row => row.Text(0)).Contains(id);

    /// <summary>A number among protobuf fields, or null.</summary>
    private static long? Value(ReadOnlySpan<byte> data, int wanted)
    {
        while (data.Length > 0)
        {
            if (!Number(ref data, out var key)) return null;
            ulong length = 0;
            switch (key & 7)
            {
                case 0:
                    if (!Number(ref data, out var value)) return null;
                    if (key >> 3 == (ulong)wanted) return (long)value;
                    break;
                case 1: length = 8; break;
                case 5: length = 4; break;
                case 2: if (!Number(ref data, out length)) return null; break;
                default: return null;
            }
            if (length > (ulong)data.Length) return null;
            data = data[(int)length..];
        }
        return null;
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

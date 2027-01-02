using System.Text.Json.Serialization;

namespace Skyreach.Core.Chat;

/// <summary>One session of an agent within a conversation. It says where the messages are, and holds none of them.</summary>
/// <param name="Number">Counts from 1 within the conversation.</param>
/// <param name="App">Where to look: "codex", "codex@id", "claude" or "antigravity".</param>
/// <param name="Reason">Why the conversation went on here: "start", "new_session", "switched" or "copied".</param>
/// <param name="Used">Something was said in it. An agent can forget a session without a message.</param>
public sealed record ConversationPart(int Number, string App, string Chat, DateTime From, string Reason, bool Used = false, DateTime? To = null, DateTime? Compacted = null)
{
    public DateTimeOffset? LastHuman { get; init; }
    public CacheHistory? Cache { get; init; }
    public decimal? LastHit { get; init; }
    public bool AwaitingUsage { get; init; }
    public string[]? CompactionIds { get; init; }
    public bool NeedsDate { get; init; } = true;
}

/// <param name="Parts">In the order in which the conversation reached them.</param>
public sealed record ConversationLine(string Id, IReadOnlyList<ConversationPart> Parts)
{
    [JsonIgnore] public DateTime Last => Parts.Count == 0 ? default : Parts.Max(p => p.To ?? p.From);
    [JsonIgnore] public DateTimeOffset? LastHuman => Parts.Max(p => p.LastHuman);
}

/// <summary>Behind which question of a conversation a result came. The agent keeps the messages, so this only holds what finds the question again.</summary>
/// <param name="Chat">The session that was open. "" while it had no ID.</param>
/// <param name="Question">A digest of the question. "" when there was none yet.</param>
/// <param name="Turn">How many questions of the user there were.</param>
public sealed record ResultPlace(string Chat, string Question, int Turn)
{
    /// <summary>At the end of these messages.</summary>
    public static ResultPlace After(IEnumerable<ChatMessage> messages, string chat)
    {
        var questions = messages.Where(m => m.IsUser).ToList();
        return new(chat, questions.Count == 0 ? "" : Digest(questions[^1].Text), questions.Count);
    }

    /// <summary>Where a result belongs in these messages: behind its question, the reply and the results that are there already.</summary>
    public static int Find(IReadOnlyList<ChatMessage> messages, ResultPlace? place, string chat)
    {
        if (place == null) return messages.Count;
        var questions = Enumerable.Range(0, messages.Count).Where(i => messages[i].IsUser).ToList();
        // The same words can be there more than once, and a recording can have other words now.
        var turn = Enumerable.Range(0, questions.Count).Where(i => Digest(messages[questions[i]].Text) == place.Question).OrderBy(i => Math.Abs(i + 1 - place.Turn)).FirstOrDefault(-1);
        if (turn < 0 && (place.Chat.Length == 0 || chat.Length == 0 || place.Chat == chat)) turn = Math.Min(place.Turn, questions.Count) - 1;
        var end = turn + 1 < questions.Count ? questions[turn + 1] : messages.Count;
        for (var i = turn < 0 ? 0 : questions[turn] + 1; i < end; i++)
            if (messages[i].IsDivider) return i;
        // It is from an earlier session, whose messages are not here.
        return turn < 0 && place.Question.Length > 0 ? Enumerable.Range(0, end).FirstOrDefault(i => !messages[i].IsReport, end) : end;
    }

    private static string Digest(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))))[..16];
}

/// <summary>
/// Which sessions belong to one conversation of the user, across agents, models and accounts. All of it is the history of one user, so an account is only
/// the place where a session is found. No text or title is written to disk. The messages stay with the agents that have them.
/// </summary>
public sealed class ConversationLedger
{
    private const int Most = 300;
    private sealed record Saved(int Version, List<ConversationLine> Conversations);

    private readonly string _file;
    private readonly Lock _gate = new();
    private readonly List<ConversationLine> _lines = [];

    public ConversationLedger(string? file = null)
    {
        _file = file ?? Path.Combine(AppPaths.ConfigDirectory, "conversations.json");
        if (!File.Exists(_file)) return;
        if (SavedFile.Read<Saved>(_file) is { Conversations: { } lines })
            _lines.AddRange(lines.Where(l => l is { Id.Length: > 0, Parts: not null }).Select(l => l with { Parts = l.Parts.Where(p => p is { App.Length: > 0, Chat.Length: > 0 }).Select(p => p.AwaitingUsage ? p with { Cache = null } : p).ToList() }));
        else
            // The next change writes the file again, so keep what could not be read.
            try { File.Copy(_file, _file + ".unreadable", overwrite: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Diagnostics.Log.Warning($"Could not keep an unreadable file ({error.GetType().Name})."); }
    }

    // Provider transcripts cannot contain locally delivered answers. Write before acknowledging
    // the task. A crash between the two writes replays the same id into the same conversation.
    private string ResultsPath(string id) => Path.Combine(Path.GetDirectoryName(_file)!, "conversation-results", id + ".json");

    public IReadOnlyList<ChatMessage> Results(string? id)
    {
        lock (_gate)
            return Guid.TryParseExact(id, "N", out _) ? SavedFile.Read<List<ChatMessage>>(ResultsPath(id!)) ?? [] : [];
    }

    public bool Deliver(string id, ChatMessage message, out bool added)
    {
        lock (_gate)
        {
            added = false;
            if (message.Task is not { Id.Length: > 0 } task || !Guid.TryParseExact(id, "N", out _)) return false;
            var results = Results(id).ToList();
            if (results.Any(m => m.Task?.Id == task.Id)) return true;
            results.Add(message);
            if (!SavedFile.Write(ResultsPath(id), results)) return false;
            return added = true;
        }
    }

    /// <summary>A result that came while its conversation was closed gets its place when that is opened.</summary>
    public void Place(string id, IReadOnlyDictionary<string, ResultPlace> places)
    {
        lock (_gate)
        {
            var results = Results(id).ToList();
            var changed = false;
            for (var i = 0; i < results.Count; i++)
                if (results[i] is { Place: null, Task: { } task } && places.TryGetValue(task.Id, out var place))
                    (results[i], changed) = (results[i] with { Place = place }, true);
            if (changed) SavedFile.Write(ResultsPath(id), results);
        }
    }

    public ConversationLine? Get(string? id) { lock (_gate) return _lines.Find(l => l.Id == id); }

    /// <summary>A chat is open. One that is already known stays in its conversation.</summary>
    /// <param name="conversation">The conversation that goes on in this chat, or null when a new one starts.</param>
    /// <param name="used">It already has messages.</param>
    /// <returns>The ID of its conversation.</returns>
    public string Open(string? conversation, string app, string chat, string reason, bool used, bool trackCompactions = false)
    {
        lock (_gate)
        {
            if (_lines.Find(l => l.Parts.Any(p => p.App == app && p.Chat == chat)) is { } known)
            {
                if (used && known.Parts.Any(p => p.App == app && p.Chat == chat && !p.Used)) Change(app, chat, p => p with { Used = true });
                return known.Id;
            }
            var at = _lines.FindIndex(l => l.Id == conversation);
            var line = at >= 0 ? _lines[at] : new(Guid.NewGuid().ToString("N"), []);
            line = line with { Parts = [.. line.Parts, new(line.Parts.Count + 1, app, chat, DateTime.UtcNow, line.Parts.Count == 0 ? "start" : reason, used) { CompactionIds = trackCompactions && !used ? [] : null, Cache = trackCompactions && !used ? CacheHistory.Empty : null }] };
            if (at >= 0) _lines[at] = line;
            else _lines.Add(line);
            while (_lines.Count > Most) _lines.Remove(_lines.Where(l => l != line).MinBy(l => l.Last)!);
            Save();
            return line.Id;
        }
    }

    /// <summary>A message arrived in the chat, or its reply ended.</summary>
    public void Use(string app, string chat, DateTimeOffset? human = null) => Change(app, chat, p => p with
    {
        Used = true, To = DateTime.UtcNow, AwaitingUsage = human != null || p.AwaitingUsage,
        LastHuman = p.LastHuman == null || human > p.LastHuman ? human : p.LastHuman,
        NeedsDate = human == null && p.NeedsDate
    });

    public void Report(string app, string chat, ApiUsage usage) => Change(app, chat, part =>
    {
        // A new main session starts at zero. A larger first counter means
        // we missed requests. A task in a reused thread has no such baseline.
        var next = part.Cache?.Seen.Count == 0 && usage.Sample is { Cumulative: { } total } first && total != first.Input
            ? null : part.Cache?.Add(usage.Sample);
        if (next != null && next == part.Cache) return part;
        return part with { Cache = next, LastHit = usage.CacheHit, AwaitingUsage = false };
    });

    public void FinishUsage(string app, string chat) => Change(app, chat, part =>
        part.AwaitingUsage ? part with { Cache = null, AwaitingUsage = false } : part);

    /// <summary>The agent shortened the chat, so it no longer knows all of it. Its record still has everything.</summary>
    public void Compact(string app, string chat, string? eventId = null) => Change(app, chat, p =>
    {
        if (eventId != null && p.CompactionIds?.Contains(eventId) == true) return p;
        return p with
        {
            Compacted = DateTime.UtcNow, NeedsDate = true,
            CompactionIds = p.CompactionIds == null || eventId == "" ? null :
                [.. p.CompactionIds, eventId ?? Guid.NewGuid().ToString("N")]
        };
    });

    private void Change(string app, string chat, Func<ConversationPart, ConversationPart> change)
    {
        if (chat.Length == 0) return;
        lock (_gate)
        {
            var at = _lines.FindIndex(l => l.Parts.Any(p => p.App == app && p.Chat == chat));
            if (at < 0) return;
            _lines[at] = _lines[at] with { Parts = _lines[at].Parts.Select(p => p.App == app && p.Chat == chat ? change(p) : p).ToList() };
            Save();
        }
    }

    private void Save() => SavedFile.Write(_file, new Saved(1, _lines));
}

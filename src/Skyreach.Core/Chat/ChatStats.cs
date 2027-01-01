namespace Skyreach.Core.Chat;

/// <summary>A time in which something went on, in UTC.</summary>
public readonly record struct ActiveSpan(DateTime Start, DateTime End);

/// <summary>How long a conversation was really going on.</summary>
public static class ActiveTime
{
    /// <summary>A break up to this long still belongs to the conversation, such as reading an answer.</summary>
    public static readonly TimeSpan Bridge = TimeSpan.FromMinutes(3);
    /// <summary>In less time than this, a rate would say nothing.</summary>
    public static readonly TimeSpan LeastForRate = TimeSpan.FromMinutes(1);

    /// <summary>What overlaps, or is at most <paramref name="bridge"/> apart, becomes one. In the order of time.</summary>
    public static List<ActiveSpan> Merge(IEnumerable<ActiveSpan> spans, TimeSpan bridge)
    {
        List<ActiveSpan> merged = [];
        foreach (var span in spans.Where(s => s.End >= s.Start).OrderBy(s => s.Start))
            if (merged.Count > 0 && span.Start - merged[^1].End <= bridge)
            {
                if (span.End > merged[^1].End) merged[^1] = merged[^1] with { End = span.End };
            }
            else merged.Add(span);
        return merged;
    }

    public static TimeSpan Total(IEnumerable<ActiveSpan> spans) => Merge(spans, Bridge).Aggregate(TimeSpan.Zero, (sum, span) => sum + (span.End - span.Start));

    /// <summary>Null when there is too little time for it.</summary>
    public static long? PerHour(long tokens, TimeSpan active) => active < LeastForRate ? null : (long)Math.Round(tokens / active.TotalHours);
}

/// <summary>What the files of an agent tell about one chat.</summary>
/// <param name="Ids">The chat, and those that it was copied from. Their part is in the numbers too.</param>
public sealed record ChatUse(TokenUse? Tokens, IReadOnlyList<ActiveSpan> Spans, IReadOnlyList<string> Ids);

/// <summary>A conversation with the tasks that it gave.</summary>
/// <param name="Chat">Main conversation only, before adding any dispatched tasks.</param>
/// <param name="Tasks">The part of the tasks.</param>
/// <param name="Missing">Some of its tasks are from before Skyreach wrote them down, so there was more of everything.</param>
public sealed record ChatStats(TokenUse? Chat, TokenUse? Tasks, TimeSpan Active, bool Missing, bool UncountedTasks = false)
{
    public TokenUse? Tokens
    {
        get
        {
            var sum = Chat == null ? Tasks : Tasks == null ? Chat : Chat + Tasks;
            return sum != null && (Chat == null || Missing || UncountedTasks) ? sum with { AtLeast = true } : sum;
        }
    }

    public long? PerHour => Tokens is { } use ? ActiveTime.PerHour(use.Total, Active) : null;
    /// <summary>What an active hour would cost at API prices. Null without a price, or with too little time.</summary>
    public decimal? CostPerHour => Tokens?.Cost is { } cost && Active >= ActiveTime.LeastForRate ? cost / (decimal)Active.TotalHours : null;
}

/// <summary>
/// Which tasks a chat gave, what they used and when they ran, and when the user spoke. Skyreach writes it down here, because no agent keeps it with the
/// chat. It never goes to a model. Use it from one thread.
/// </summary>
public sealed class ChatLog
{
    private static readonly TimeSpan Keep = TimeSpan.FromDays(90), SaveAfter = TimeSpan.FromMinutes(1);

    /// <param name="Own">Without the interrupted tasks that it continues, which have entries of their own.</param>
    /// <param name="Shown">With them, as the task list counts.</param>
    /// <param name="Start">Null while it waits for its turn.</param>
    /// <param name="Seen">When Skyreach last knew about it.</param>
    internal sealed record Entry(string Id, string Chat, DateTime? Start, DateTime? End, DateTime Seen, TokenUse? Own, TokenUse? Shown, ApiUsage? FinalUsage = null);
    internal sealed record Saved(Dictionary<string, List<ActiveSpan>> Chats, List<Entry> Tasks);

    private readonly string _path;
    private readonly Dictionary<string, List<ActiveSpan>> _chats;
    private readonly Dictionary<string, Entry> _tasks;
    private HashSet<string> _running = [];
    private bool _changed;
    private DateTime _saved;

    public ChatLog(string directory, DateTime now)
    {
        _path = Path.Combine(directory, "chat-usage.json");
        var saved = SavedFile.Read<Saved>(_path);
        _chats = (saved?.Chats ?? []).Select(c => (c.Key, Spans: c.Value.Where(s => now - s.End < Keep).ToList())).Where(c => c.Spans.Count > 0).ToDictionary(c => c.Key, c => c.Spans);
        _tasks = (saved?.Tasks ?? []).Where(t => now - t.Seen < Keep).DistinctBy(t => t.Id).ToDictionary(t => t.Id);
        _saved = now;
    }

    /// <summary>The user spoke, or a reply was under way.</summary>
    public void Active(string chat, ActiveSpan span)
    {
        if (!_chats.TryGetValue(chat, out var spans)) _chats[chat] = spans = [];
        // Ticks follow each other, so this usually makes the last one longer.
        spans.Add(span);
        _chats[chat] = ActiveTime.Merge(spans, TimeSpan.FromSeconds(2));
        _changed = true;
    }

    /// <summary>All tasks that Skyreach has now. One that is new belongs to this chat, or to the next one when it is "".</summary>
    public void Tasks(string chat, IReadOnlyList<AgentTaskView> tasks, DateTime now)
    {
        var urgent = false;
        _running = [];
        // What another app was asked by the user is not work of this conversation.
        foreach (var task in tasks.Where(t => !t.Followed))
        {
            var known = _tasks.GetValueOrDefault(task.Id);
            if (task.NeverSent)
            {
                urgent |= _tasks.Remove(task.Id);
                continue;
            }
            var waits = task.Ended == null && task.Stage is AgentTaskStage.WaitsForTask or AgentTaskStage.Queued;
            if (task.Ended == null && !waits) _running.Add(task.Id);
            var start = known?.Start ?? (waits ? null : known == null ? task.Since : task.Ended is { } end && end < now ? end : now);
            var entry = new Entry(task.Id, known is { Chat.Length: > 0 } ? known.Chat : chat, start, task.Ended, task.Ended ?? now, task.OwnTokens ?? known?.Own, task.Tokens ?? known?.Shown,
                task.Ended == null ? null : task.Usage ?? known?.FinalUsage);
            if (entry == known) continue;
            _tasks[task.Id] = entry;
            _changed = true;
            urgent |= known == null || known.End != entry.End || known.Chat != entry.Chat;
        }
        if (urgent || _changed && now - _saved >= SaveAfter) Save(now);
    }

    public void Save(DateTime now)
    {
        if (!_changed) return;
        (_changed, _saved) = (false, now);
        SavedFile.Write(_path, new Saved(_chats, _tasks.Values.ToList()));
    }

    public ApiUsage? FinalUsageOf(string task) => _tasks.GetValueOrDefault(task)?.FinalUsage;
    public bool Knows(string task) => _tasks.ContainsKey(task);
    /// <summary>As the task list counts. Null when the agent did not tell.</summary>
    public TokenUse? TokensOf(string task) => _tasks.GetValueOrDefault(task)?.Shown;

    /// <param name="chats">The names of the chat here, with those that it was copied from.</param>
    /// <param name="use">What its agent's files tell, or null.</param>
    /// <param name="reported">The tasks whose results are in the conversation.</param>
    public ChatStats Stats(IReadOnlyCollection<string> chats, ChatUse? use, IEnumerable<string> reported, DateTime now)
    {
        var tasks = _tasks.Values.Where(t => chats.Contains(t.Chat)).ToList();
        var missing = reported.Any(id => !_tasks.ContainsKey(id));
        var counted = tasks.Select(t => t.Own).OfType<TokenUse>().ToList();
        var ofTasks = counted.Count == 0 ? null : counted.Aggregate((a, b) => a + b);
        var uncounted = tasks.Any(t => t is { End: not null, Own: null });
        // One that Skyreach lost ran at least until it was last seen.
        var spans = tasks.Where(t => t.Start != null).Select(t => new ActiveSpan(t.Start!.Value, t.End ?? (_running.Contains(t.Id) ? now : t.Seen)))
            .Concat(chats.SelectMany(c => _chats.GetValueOrDefault(c) ?? [])).Concat(use?.Spans ?? []);
        return new(use?.Tokens, ofTasks, ActiveTime.Total(spans), missing, uncounted);
    }
}

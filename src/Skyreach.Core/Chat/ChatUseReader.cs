using System.Globalization;
using System.Text.Json;
using Skyreach.Core.Chat.Antigravity;

namespace Skyreach.Core.Chat;

/// <summary>
/// Reads what a main chat used and when it worked from the files that its agent keeps on this computer. No agent and no model is asked.
/// It goes on where it stopped, so reading again is quick. Use one at a time.
/// </summary>
public sealed class ChatUseReader
{
    private readonly string _codex;
    private readonly ClaudeSessions _claude;
    private readonly AntigravityStore _antigravity;
    private string _chat = "";
    private Func<ChatUse?> _read = () => null;

    public ChatUseReader() : this(CodexHome(), ClaudeSessions.Local(), AntigravityStore.OfCli(AntigravityStore.LocalFolder)) { }
    internal ChatUseReader(string codex, ClaudeSessions claude, AntigravityStore antigravity) => (_codex, _claude, _antigravity) = (codex, claude, antigravity);

    private static string CodexHome() => Environment.GetEnvironmentVariable("CODEX_HOME") is { } home && !string.IsNullOrWhiteSpace(home) ? home
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

    /// <param name="app">As in <see cref="ChatProvider.App"/>.</param>
    /// <returns>Null when there is nothing about this chat.</returns>
    public ChatUse? Read(string app, string id)
    {
        if (_chat != app + ":" + id)
        {
            _chat = app + ":" + id;
            _read = app switch
            {
                "codex" => new CodexChat(_codex, id).Read,
                _ when CodexAccounts.Of(app) is { } account => new CodexChat(account.Home, id).Read,
                "claude" => new ClaudeChat(_claude, id).Read,
                _ when ClaudeAccounts.Of(app) is { } account && ClaudeAccounts.Exists(account) => new ClaudeChat(new ClaudeSessions(account.Home), id).Read,
                "antigravity" => Antigravity(id),
                _ => () => null
            };
        }
        try { return _read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    private Func<ChatUse?> Antigravity(string id)
    {
        var (written, last) = (DateTime.MinValue, (ChatUse?)null);
        return () =>
        {
            if (!_antigravity.Has(id)) return null;
            var now = _antigravity.Written(id);
            if (last != null && now == written) return last;
            var tokens = _antigravity.Tokens(id, -1, null);
            if (tokens != null && _antigravity.HasAgents(id)) tokens = tokens with { AtLeast = true };
            written = now;
            return last = new(tokens, _antigravity.Active(id), [id]);
        };
    }

    private static DateTime? Time(JsonElement row) =>
        DateTime.TryParse(row.Str("timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    private static JsonElement Row(string line)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(line); }
        catch (JsonException) { return default; }
    }

    /// <summary>
    /// Codex can go on with a chat in a new file, which names the file and the place where the earlier part ends. A copy of a chat starts the same way.
    /// The total of the tokens goes on over all of them.
    /// </summary>
    private sealed class CodexChat(string home, string id)
    {
        private readonly Dictionary<string, (string Id, string Base, long End)> _heads = [];
        private string? _path;
        private Part? _last;
        private List<Part> _earlier = [];
        private List<string> _ids = [];

        public ChatUse? Read()
        {
            var files = new[] { "sessions", "archived_sessions" }.Select(f => Path.Combine(home, f)).Where(Directory.Exists)
                .SelectMany(f => new DirectoryInfo(f).EnumerateFiles("*.jsonl", SearchOption.AllDirectories)).OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.FullName).ToList();
            if (files.FirstOrDefault(f => Head(f).Id == id) is not { } path) return null;
            if (path != _path)
            {
                (_path, _last, _earlier, _ids) = (path, new Part(path, long.MaxValue), [], [id]);
                for (var head = Head(path); head.Base.Length > 0 && _earlier.Count < 100;)
                {
                    var name = head.Base;
                    if (files.FirstOrDefault(f => f.EndsWith(name + ".jsonl", StringComparison.OrdinalIgnoreCase)) is not { } from) break;
                    var part = new Part(from, head.End);
                    part.Read();
                    _earlier.Add(part);
                    head = Head(from);
                    if (!_ids.Contains(head.Id)) _ids.Add(head.Id);
                }
            }
            _last!.Read();
            var parts = _earlier.Prepend(_last).ToList();
            var tokens = parts.Select(p => p.Tokens).FirstOrDefault(t => t != null);
            // Each file knows the cost of its own calls.
            var cost = parts.Aggregate(new TokenUse(0, 0, 0), (sum, part) => sum + part.Cost.Sum);
            if (tokens != null && cost.Cost != null) tokens = tokens with { Cost = cost.Cost, CostAtLeast = cost.CostAtLeast || cost.Total < tokens.Total };
            return new(tokens != null && parts.Any(p => p.Agents) ? tokens with { AtLeast = true } : tokens, parts.SelectMany(p => p.Spans).ToList(), _ids);
        }

        private (string Id, string Base, long End) Head(string path)
        {
            if (_heads.TryGetValue(path, out var known)) return known;
            try
            {
                using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                var data = Row(reader.ReadLine() ?? "").Prop("payload");
                var from = data.Prop("history_base");
                known = (data.Str("id"), from.Str("thread_id"), (long)(from.Num("end_byte_offset") ?? 0));
            }
            catch (IOException) { return ("", "", 0); }
            // A new file can still be without its first line.
            return known.Id.Length > 0 ? _heads[path] = known : known;
        }

        private sealed class Part(string path, long end)
        {
            private readonly LineReader _file = new(path, end: end);
            private readonly List<ActiveSpan> _spans = [];
            private DateTime? _started, _seen;
            public TokenUse? Tokens { get; private set; }
            public CodexCost Cost { get; } = new();
            public bool Agents { get; private set; }
            public IEnumerable<ActiveSpan> Spans => _started is { } start && _seen is { } seen ? _spans.Append(new(start, seen)) : _spans;

            public void Read() => _file.Read(line =>
            {
                if (!line.Contains("\"token_count\"", StringComparison.Ordinal) && !line.Contains("\"task_", StringComparison.Ordinal) && !line.Contains("\"turn_aborted\"", StringComparison.Ordinal)
                    && !line.Contains("\"collab_", StringComparison.Ordinal) && !line.Contains("\"spawn_agent\"", StringComparison.Ordinal) && !CodexCost.TellsModel(line)) return;
                var row = Row(line);
                Cost.Note(row);
                if (Time(row) is not { } time) return;
                var data = row.Prop("payload");
                var type = data.Str("type");
                if (type == "task_started")
                {
                    // One that never ended was cut off after what was last seen of it.
                    if (_started is { } cut && _seen is { } seen) _spans.Add(new(cut, seen));
                    (_started, _seen) = (time, time);
                }
                else if (type is "task_complete" or "turn_aborted")
                {
                    if (_started is { } start) _spans.Add(new(start, time));
                    _started = null;
                }
                else if (type == "token_count")
                {
                    _seen = time;
                    if (CodexCost.Read(data.Prop("info").Prop("total_token_usage"), saved: true) is not { } total) return;
                    Cost.Add(total, CodexCost.Read(data.Prop("info").Prop("last_token_usage"), saved: true));
                    Tokens = new TokenUse(Math.Max(0, total[0] - total[1]), total[1], total[2]).OrNone() ?? Tokens;
                }
                else if (type.StartsWith("collab_", StringComparison.Ordinal) || data.Str("name") == "spawn_agent") Agents = true;
            });
        }
    }

    private sealed class ClaudeChat(ClaudeSessions sessions, string id)
    {
        private readonly ClaudeTokens _tokens = new(saved: true);
        private readonly List<ActiveSpan> _spans = [];
        private LineReader? _file;
        private DateTime? _started, _seen;

        public ChatUse? Read()
        {
            if (_file == null)
            {
                if (sessions.Transcript(id) is not { } path) return null;
                _file = new(path);
            }
            _file.Read(line =>
            {
                if (!line.Contains("\"assistant\"", StringComparison.Ordinal) && !line.Contains("\"user\"", StringComparison.Ordinal)) return;
                var row = Row(line);
                if (row.Str("type") is not ("assistant" or "user") || row.Bool("isSidechain") || Time(row) is not { } time) return;
                var works = row.Str("type") == "assistant" || row.Prop("message").Prop("content") is { ValueKind: JsonValueKind.Array } parts && parts.Items().Any(p => p.Str("type") == "tool_result");
                // A message opens a turn, which lasts until the last thing that the agent did in it.
                if (!works)
                {
                    End();
                    _started = _seen = time;
                    return;
                }
                _started ??= time;
                _seen = time;
                if (row.Str("type") == "assistant") _tokens.Accept(row);
            });
            var spans = _started is { } start && _seen is { } seen ? _spans.Append(new(start, seen)).ToList() : _spans.ToList();
            return new(_tokens.WithAgents(sessions.AgentsFolder(id)), spans, [id]);
        }

        private void End()
        {
            if (_started is { } start && _seen is { } seen && seen > start) _spans.Add(new(start, seen));
        }
    }
}

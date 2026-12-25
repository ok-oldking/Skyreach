using System.Text.Json;
using System.Text.Json.Serialization;

namespace Skyreach.Core.Chat;

/// <summary>The tokens that an agent says a task has used. Every model call counts, so the same context counts again with each one, mostly as cached.</summary>
/// <param name="Input">Read by the model without the cache, or written to it.</param>
/// <param name="Cached">Read from the cache.</param>
/// <param name="Output">Written by the model, with its thinking.</param>
/// <param name="AtLeast">Something is known to be missing, such as the work of a subagent.</param>
public sealed record TokenUse(long Input, long Cached, long Output, bool AtLeast = false)
{
    [JsonIgnore] public long Total => Input + Cached + Output;
    /// <summary>What the API of the provider would ask for this, in US dollars (see <see cref="ModelPrices"/>). Null when no part has a known price.</summary>
    public decimal? Cost { get; init; }
    /// <summary>A part of the tokens has no known price and is not in <see cref="Cost"/>.</summary>
    public bool CostAtLeast { get; init; }

    public static TokenUse operator +(TokenUse a, TokenUse b)
    {
        static bool Unpriced(TokenUse use) => use is { Cost: null, Total: > 0 };
        var cost = a.Cost == null ? b.Cost : a.Cost + (b.Cost ?? 0);
        return new(a.Input + b.Input, a.Cached + b.Cached, a.Output + b.Output, a.AtLeast || b.AtLeast)
        {
            Cost = cost, CostAtLeast = a.CostAtLeast || b.CostAtLeast || cost != null && (Unpriced(a) || Unpriced(b))
        };
    }

    /// <summary>Null when nothing was counted. No turn works without tokens, so zero only means that nobody told.</summary>
    internal TokenUse? OrNone() => Total > 0 ? this : null;

    private static long Count(JsonElement usage, string name) => (long)(usage.Num(name) ?? 0);

    /// <param name="model">"" when it is not known, which leaves the cost open.</param>
    internal static TokenUse OfClaude(JsonElement usage, string model, long? prompt = null)
    {
        var written = Count(usage, "cache_creation_input_tokens");
        var hour = Math.Min(written, Count(usage.Prop("cache_creation"), "ephemeral_1h_input_tokens"));
        return ModelPrices.Call(model, Count(usage, "input_tokens"), Count(usage, "cache_read_input_tokens"), Count(usage, "output_tokens"), written - hour, hour, Speed(usage), prompt);
    }

    internal static string Speed(JsonElement usage) => usage.Str("speed") is "fast" ? "fast" : "";

    /// <summary>What Antigravity answers for a turn. It does not carry over from earlier turns of the chat.</summary>
    internal static TokenUse? OfAntigravity(JsonElement usage) => usage.Num("inputTokens") == null ? null
        : new TokenUse(Count(usage, "inputTokens") + Count(usage, "cachedWriteTokens"), Count(usage, "cachedReadTokens"), Count(usage, "outputTokens")).OrNone();
}

/// <summary>
/// Adds up what the model calls of a Codex chat cost. Codex tells the total of the chat after each call, and sometimes the same one again. Only what is
/// new since the last total is priced, with the model of that moment.
/// </summary>
internal sealed class CodexCost
{
    private long[]? _seen;
    private TokenUse _sum = new(0, 0, 0);
    public string Model { get; set; } = "";
    /// <summary>The service tier, such as "priority" for the fast mode.</summary>
    public string Tier { get; set; } = "";
    public TokenUse Sum => _sum;

    /// <summary>Input, its cached part, output, and what of the input was written to the cache. Null when there are no numbers.</summary>
    public static long[]? Read(JsonElement usage, bool saved) => usage.Num(saved ? "input_tokens" : "inputTokens") is not { } input ? null
        : [(long)input, (long)(usage.Num(saved ? "cached_input_tokens" : "cachedInputTokens") ?? 0), (long)(usage.Num(saved ? "output_tokens" : "outputTokens") ?? 0),
            (long)(usage.Num(saved ? "cache_write_input_tokens" : "cacheWriteInputTokens") ?? 0)];

    /// <summary>A line of a saved chat that <see cref="Note"/> wants.</summary>
    public static bool TellsModel(string line) => line.Contains("\"turn_context\"", StringComparison.Ordinal) || line.Contains("\"thread_settings\"", StringComparison.Ordinal);

    public void Note(JsonElement row)
    {
        var data = row.Prop("payload");
        if (row.Str("type") == "turn_context" && data.Str("model") is { Length: > 0 } model) Model = model;
        if (data.Prop("thread_settings") is { ValueKind: JsonValueKind.Object } settings) Set(settings.Str("model"), settings.Str("service_tier"));
    }

    public void Set(string model, string tier) => (Model, Tier) = (model.Length > 0 ? model : Model, tier);

    public void Add(long[] total, long[]? call)
    {
        var part = _seen == null ? call : total.Zip(_seen, (now, before) => now - before).ToArray();
        if (part != null && part.Any(n => n < 0))
        {
            // Codex started to count again, and so does this.
            _sum = new(0, 0, 0);
            part = call;
        }
        _seen = total;
        if (part is not [var input, var cached, var output, var write] || input < cached) return;
        write = Math.Min(write, input - cached);
        _sum += ModelPrices.Call(Model, input - cached - write, cached, output, write, tier: Tier, prompt: call?[0]);
    }

    /// <summary>These tokens with the cost of the calls that were seen.</summary>
    public TokenUse Of(TokenUse use) => _sum.Cost == null ? use : use with { Cost = _sum.Cost, CostAtLeast = _sum.CostAtLeast || _sum.Total < use.Total };
}

/// <summary>
/// Counts one Codex turn. Codex reports a total for the whole chat, so what was there before the first model call of the turn is taken off.
/// </summary>
internal sealed class CodexTokens
{
    private (long Input, long Cached, long Output)? _before;
    private volatile TokenUse? _use;
    private volatile bool _missing;
    /// <summary>The model and tier of the next calls.</summary>
    public CodexCost Cost { get; } = new();
    public TokenUse? Use => _use is { } use && _missing ? use with { AtLeast = true } : _use;

    /// <summary>A subagent works in a chat of its own, whose tokens are not in this one.</summary>
    public void Item(JsonElement item) => _missing |= item.Str("type") is "collabAgentToolCall" or "subAgentActivity";

    /// <summary>From the app server.</summary>
    public void Report(JsonElement usage) => Add(CodexCost.Read(usage.Prop("total"), saved: false), CodexCost.Read(usage.Prop("last"), saved: false));

    private void Add(long[]? total, long[]? last)
    {
        if (total is not { } now || last is not { } call) return;
        Cost.Add(now, call);
        var before = _before ??= (now[0] - call[0], now[1] - call[1], now[2] - call[2]);
        var (input, cached, output) = (now[0] - before.Input, now[1] - before.Cached, now[2] - before.Output);
        // Codex counts the cached part as input too.
        if (input >= cached && cached >= 0 && output >= 0) _use = Cost.Of(new TokenUse(input - cached, cached, output)).OrNone();
    }

    private const int FirstLook = 4 * 1024 * 1024;

    /// <summary>The size of a saved chat after its last call, or 0 when the end of its file does not tell.</summary>
    public static int ContextIn(string path)
    {
        var size = 0;
        try
        {
            new LineReader(path, Math.Max(0, new FileInfo(path).Length - FirstLook)).Read(line =>
            {
                if (!line.Contains("\"token_count\"", StringComparison.Ordinal)) return;
                try { size = (int)(JsonSerializer.Deserialize<JsonElement>(line).Prop("payload").Prop("info").Prop("last_token_usage").Num("total_tokens") ?? size); }
                catch (JsonException) { }
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return size;
    }

    /// <summary>
    /// Count a turn that another app ran, from the file in which Codex keeps the chat. The file can be very large and the turn is usually near its end,
    /// so more of it is only read when the start of the turn is not there. Null when the file does not have the turn.
    /// </summary>
    public static TokenUse? FromFile(string path, string turnId)
    {
        try
        {
            var length = new FileInfo(path).Length;
            for (long look = FirstLook; ; look *= 4)
            {
                var (tokens, inside, found) = (new CodexTokens(), false, false);
                var whole = new LineReader(path, Math.Max(0, length - look)).Read(line =>
                {
                    if (!line.Contains("\"token_count\"", StringComparison.Ordinal) && !line.Contains("\"task_started\"", StringComparison.Ordinal)
                        && !line.Contains("\"collab_", StringComparison.Ordinal) && !line.Contains("\"spawn_agent\"", StringComparison.Ordinal) && !CodexCost.TellsModel(line)) return;
                    JsonElement row;
                    try { row = JsonSerializer.Deserialize<JsonElement>(line); }
                    catch (JsonException) { return; }
                    tokens.Cost.Note(row);
                    var data = row.Prop("payload");
                    var type = data.Str("type");
                    if (type == "task_started") found |= inside = data.Str("turn_id") == turnId;
                    else if (!inside) return;
                    else if (type == "token_count")
                        tokens.Add(CodexCost.Read(data.Prop("info").Prop("total_token_usage"), saved: true), CodexCost.Read(data.Prop("info").Prop("last_token_usage"), saved: true));
                    else if (type.StartsWith("collab_", StringComparison.Ordinal) || data.Str("name") == "spawn_agent") tokens._missing = true;
                });
                if (!whole) return null;
                if (found) return tokens.Use;
                if (look >= length) return null;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>
/// Counts one Claude Code turn. The totals of a result by model go on from earlier turns of the chat, so they are not used. Its "usage" is only about
/// the turn, but leaves out subagents. Those are counted from their own files.
/// </summary>
/// <param name="saved">The rows are from a transcript, where each message has its final count. While Claude Code writes, only the result has.</param>
internal sealed class ClaudeTokens(bool saved)
{
    // A message has one row for each of its parts, all with the same ID and the same count.
    private readonly Dictionary<string, TokenUse> _messages = [];
    private readonly HashSet<string> _calls = [], _agents = [];
    private TokenUse _results = new(0, 0, 0);
    private string _model = "";
    private long _prompt;
    private volatile TokenUse? _use;
    /// <summary>Without subagents.</summary>
    public TokenUse? Use => _use;

    public void Accept(JsonElement row)
    {
        if (row.Str("parent_tool_use_id").Length > 0) return;
        if (row.Str("type") == "result" && row.Prop("usage").ValueKind == JsonValueKind.Object)
        {
            _results += Result(row);
            _messages.Clear();
        }
        else if (row.Str("type") == "assistant")
        {
            var message = row.Prop("message");
            foreach (var part in message.Items("content").Where(p => p.Str("type") == "tool_use"))
            {
                _calls.Add(part.Str("id"));
                if (part.Str("name") is "Agent" or "Task") _agents.Add(part.Str("id"));
            }
            if (message.Str("id") is not { Length: > 0 } id || message.Prop("usage").ValueKind != JsonValueKind.Object) return;
            var said = _messages[id] = TokenUse.OfClaude(message.Prop("usage"), message.Str("model"));
            if (said.Total > 0) (_model, _prompt) = (message.Str("model"), said.Input + said.Cached);
        }
        else return;
        var use = _messages.Values.Aggregate(_results, (sum, message) => sum + message);
        _use = (use with { AtLeast = !saved && _messages.Count > 0 }).OrNone();
    }

    /// <summary>
    /// A result has the final numbers, but not which model they are of. The messages before it know that, and all of their input. Only their output is
    /// not complete.
    /// </summary>
    private TokenUse Result(JsonElement row)
    {
        var usage = row.Prop("usage");
        var all = TokenUse.OfClaude(usage, "");
        var said = _messages.Values.Aggregate(new TokenUse(0, 0, 0), (sum, message) => sum + message);
        if (said.Total > 0 && said.Input == all.Input && said.Cached == all.Cached && said.Output <= all.Output)
        {
            var priced = said + ModelPrices.Call(_model, 0, 0, all.Output - said.Output, tier: TokenUse.Speed(usage), prompt: _prompt);
            return all with { Cost = priced.Cost, CostAtLeast = priced.CostAtLeast };
        }
        // Some messages were not seen. "modelUsage" also has earlier turns, but when it names a single model, this turn is of that one.
        var models = row.Prop("modelUsage") is { ValueKind: JsonValueKind.Object } named ? named.EnumerateObject().Select(m => m.Name).ToList() : [];
        return models.Count == 1 ? TokenUse.OfClaude(usage, models[0], _prompt) : all;
    }

    /// <summary>Add the subagents that this turn started, and theirs. Call it when the turn is over.</summary>
    /// <param name="folder">Where Claude Code keeps the subagents of the chat, or null.</param>
    public TokenUse? WithAgents(string? folder)
    {
        if (_use is not { } use || _agents.Count == 0) return _use;
        var (calls, open) = (new HashSet<string>(_calls), new HashSet<string>(_agents));
        try
        {
            var files = (folder == null ? [] : Directory.GetFiles(folder, "*.meta.json")).Select(file => (File: file, Meta: Meta(file))).ToList();
            while (files.FindIndex(f => calls.Contains(f.Meta.Str("toolUseId"))) is >= 0 and var at)
            {
                var (file, meta) = files[at];
                files.RemoveAt(at);
                var agent = new ClaudeTokens(saved: true);
                var read = new LineReader(file[..^".meta.json".Length] + ".jsonl").Read(line =>
                {
                    try { agent.Accept(JsonSerializer.Deserialize<JsonElement>(line)); }
                    catch (JsonException) { }
                });
                calls.UnionWith(agent._calls);
                open.UnionWith(agent._agents);
                if (agent._use is { } more) use += more;
                if (read && agent._use != null && meta.Prop("finished").ValueKind != JsonValueKind.False) open.Remove(meta.Str("toolUseId"));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return use with { AtLeast = true }; }
        return open.Count > 0 ? use with { AtLeast = true } : use;
    }

    private static JsonElement Meta(string file)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file)); }
        catch (JsonException) { return default; }
    }
}

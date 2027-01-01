using System.Text.Json;
using System.Collections.Immutable;

namespace Skyreach.Core.Chat;

/// <summary>One provider request. Unknown metrics stay null, independently of cumulative billing.</summary>
public sealed record ApiUsage(long? Context = null, long? Window = null, decimal? CacheHit = null, int? Compactions = null,
    decimal? Average = null, CacheSample? Sample = null);

public sealed record CacheSample(string Id, long Input, long Read, long? Cumulative = null);

// Store only API counters and stable request IDs. A missing history never becomes
// complete just because a later request has a valid reading.
public sealed record CacheHistory(ImmutableDictionary<string, CacheSample> Seen, decimal Input = 0,
    decimal Read = 0, long? Previous = null)
{
    public static CacheHistory Empty => new(ImmutableDictionary<string, CacheSample>.Empty);
    public decimal? Average => Input > 0 ? Read / Input : null;

    public CacheHistory? Add(CacheSample? sample)
    {
        if (sample == null || string.IsNullOrEmpty(sample.Id) || sample.Input < 0 || sample.Read < 0 || sample.Read > sample.Input) return null;
        if (Seen.TryGetValue(sample.Id, out var prior)) return prior == sample ? this : null;
        if (sample.Cumulative is { } total && (total < sample.Input || Previous != null && total - sample.Input != Previous)) return null;
        return new(Seen.Add(sample.Id, sample), Input + sample.Input, Read + sample.Read, sample.Cumulative);
    }
}

public interface IApiUsageSource
{
    // null means a reading, "" means a compaction without a stable identifier.
    event Action<string, ApiUsage, string?>? UsageReported;
}

/// <summary>Owned by one live execution, never by an account or a reused provider session.</summary>
internal sealed class ApiUsageTracker(bool complete = true)
{
    private readonly HashSet<string> _seen = [];
    private CacheHistory? _cache = complete ? CacheHistory.Empty : null;
    private volatile ApiUsage? _latest;
    public ApiUsage? Latest => _latest;

    private static long? Count(JsonElement row, string key) =>
        row.Prop(key) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var value) && value >= 0 ? value : null;

    private static decimal? Rate(long? cached, long? total) =>
        total > 0 && cached <= total ? (decimal?)cached / total : null;

    private static long? Sum(params ReadOnlySpan<long?> parts)
    {
        long sum = 0;
        foreach (var part in parts)
        {
            if (part == null || part > long.MaxValue - sum) return null;
            sum += part.Value;
        }
        return sum;
    }

    private ApiUsage Record(long? context, long? window, string key, long? read, long? input, long? cumulative = null)
    {
        var sample = key.Length > 0 && read <= input ? new CacheSample(key, input!.Value, read!.Value, cumulative) : null;
        var next = _cache?.Add(sample);
        if (next != null && next == _cache && _latest != null) return _latest;
        _cache = next;
        return _latest = new(context, window > 0 && context <= window ? window : null, Rate(read, input),
            complete ? _seen.Count : null, next?.Average, sample);
    }

    public ApiUsage Codex(JsonElement usage, string turn = "")
    {
        // Codex already includes cached input in inputTokens.
        var last = usage.Prop("last");
        var total = Count(usage.Prop("total"), "inputTokens");
        // One turn may make several requests. The running count identifies an update,
        // but only last contributes to the numerator and denominator.
        var key = total != null ? $"{turn}/{total}" : usage.Str("requestId");
        return Record(Count(last, "totalTokens"), Count(usage, "modelContextWindow"), key,
            Count(last, "cachedInputTokens"), Count(last, "inputTokens"), total);
    }

    public ApiUsage? Compact(string key, long? after = null)
    {
        if (key.Length == 0) complete = false;
        else if (!_seen.Add(key)) return null;
        return _latest = new(after, CacheHit: _latest?.Sample != null ? _latest.CacheHit : null,
            Compactions: complete ? _seen.Count : null, Average: _cache?.Average, Sample: _latest?.Sample);
    }

    public ApiUsage? Claude(JsonElement row, out string? boundary)
    {
        boundary = null;
        if (row.Bool("isSidechain") || row.Str("parent_tool_use_id").Length > 0 || row.Bool("isReplay")) return null;
        if (row.Str("type") == "system" && row.Str("subtype") == "compact_boundary")
        {
            boundary = row.Str("uuid");
            return Compact(boundary, Count(row.Prop("compact_metadata"), "post_tokens") ?? Count(row.Prop("compactMetadata"), "postTokens"));
        }
        var message = row.Prop("message");
        if (row.Str("type") != "assistant" || message.Str("model") == "<synthetic>") return null;
        // Claude reports new input, reads and writes separately. The duration breakdown is a subset of writes.
        var usage = message.Prop("usage");
        var read = Count(usage, "cache_read_input_tokens");
        var total = Sum(Count(usage, "input_tokens"), read, Count(usage, "cache_creation_input_tokens"));
        return Record(Sum(total, Count(usage, "output_tokens")), null, message.Str("id"), read, total);
    }
}

namespace Skyreach.Core.Chat;

/// <summary>
/// What the providers ask for their models through their APIs, in US dollars. It is only for an estimate: a subscription is not charged by tokens.
/// A model that is not here has no price, and none is guessed from a similar name.
///
/// To update: change the rows and <see cref="Checked"/>. Sources:
/// https://platform.claude.com/docs/en/about-claude/pricing.md
/// https://developers.openai.com/api/docs/pricing.md (older models: their pages below https://developers.openai.com/api/docs/models)
/// https://ai.google.dev/gemini-api/docs/pricing
/// </summary>
public static class ModelPrices
{
    public static readonly DateOnly Checked = new(2026, 12, 25);

    /// <summary>For a million tokens each.</summary>
    /// <param name="Input">New input.</param>
    /// <param name="Cached">Input read from the cache.</param>
    /// <param name="Write">Input written to the cache for the usual time: 5 minutes at Anthropic, 30 at OpenAI.</param>
    /// <param name="LongWrite">Input written to the cache for longer: an hour at Anthropic, 12 at OpenAI.</param>
    public sealed record Rates(decimal Input, decimal Cached, decimal Output, decimal Write, decimal LongWrite);

    /// <param name="Long">For a call whose whole input, with the cached part, has more than <paramref name="LongAbove"/> tokens. It counts for all of the call.</param>
    /// <param name="Fast">How many times as much the fast mode is, or 0 when it has no price.</param>
    /// <param name="Until">The first moment, in UTC, at which this price is over. The next row of the same model follows it.</param>
    public sealed record Price(string Model, Rates Usual, long LongAbove = long.MaxValue, Rates? Long = null, decimal Fast = 0, DateTime? Until = null);

    // Anthropic: writing costs 1.25 times the input, or 2 times for an hour.
    private static Price Claude(string model, decimal input, decimal cached, decimal output, decimal fast = 0) => new(model, OfClaude(input, cached, output), Fast: fast);
    private static Rates OfClaude(decimal input, decimal cached, decimal output) => new(input, cached, output, input * 1.25m, input * 2);

    // OpenAI since GPT-5.6: writing costs 1.25 or 2.5 times the input. Above 272,000 tokens the output is 1.5 times as much and the rest twice.
    private static Price Gpt(string model, decimal input, decimal cached, decimal output, decimal fast = 2) =>
        new(model, new(input, cached, output, input * 1.25m, input * 2.5m), 272_000, new(input * 2, cached * 2, output * 1.5m, input * 2.5m, input * 5), fast);
    // Earlier ones ask nothing extra for writing.
    private static Price OldGpt(string model, decimal input, decimal cached, decimal output, decimal fast = 0) => new(model, new(input, cached, output, input, input), Fast: fast);

    // Google's own caching costs nothing extra to write.
    private static Rates OfGemini(decimal input, decimal cached, decimal output) => new(input, cached, output, input, input);
    private static Price Gemini(string model, decimal input, decimal cached, decimal output, DateTime? until = null) => new(model, OfGemini(input, cached, output), Until: until);

    private static readonly DateTime NewYear2027 = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static IReadOnlyList<Price> All { get; } =
    [
        Claude("claude-fable-5-2", 8, 0.20m, 40, fast: 2),
        Claude("claude-fable-5-1", 10, 0.25m, 50),
        Claude("claude-fable-5", 10, 1, 50),
        Claude("claude-opus-5-6", 4, 0.20m, 20, fast: 2),
        Claude("claude-opus-5-5", 4, 0.20m, 20, fast: 2),
        Claude("claude-opus-5", 5, 0.50m, 25, fast: 2),
        Claude("claude-opus-4-8", 5, 0.50m, 25),
        Claude("claude-opus-4-7", 5, 0.50m, 25),
        Claude("claude-opus-4-6", 5, 0.50m, 25),
        Claude("claude-opus-4-5", 5, 0.50m, 25),
        Claude("claude-sonnet-5-6", 2, 0.10m, 10),
        Claude("claude-sonnet-5-5", 2, 0.10m, 10),
        Claude("claude-sonnet-5", 2, 0.20m, 10),
        Claude("claude-sonnet-4-6", 3, 0.30m, 15),
        Claude("claude-sonnet-4-5", 3, 0.30m, 15),
        new("claude-haiku-5-5", OfClaude(0.10m, 0.01m, 0.50m), 100_000, OfClaude(0.50m, 0.05m, 2.50m)),
        Claude("claude-haiku-4-5", 1, 0.10m, 5),

        Gpt("gpt-6.3-astra", 8, 0.40m, 40),
        Gpt("gpt-6.2-astra", 8, 0.40m, 40),
        Gpt("gpt-6-astra", 10, 1, 50),
        Gpt("gpt-6.2-sol", 2, 0.10m, 10),
        Gpt("gpt-6.1-sol", 2, 0.10m, 10),
        Gpt("gpt-6-sol", 2, 0.20m, 10),
        Gpt("gpt-6.1-terra", 1, 0.05m, 5),
        Gpt("gpt-6-luna", 0.10m, 0.01m, 0.50m),
        Gpt("gpt-5.6-sol", 5, 0.50m, 30),
        Gpt("gpt-5.6-terra", 2, 0.20m, 12),
        Gpt("gpt-5.6-luna", 0.20m, 0.02m, 1.20m),
        // Their fast mode has no price for long input.
        new("gpt-5.5", new(5, 0.50m, 30, 5, 5), 272_000, new(10, 1, 45, 10, 10)),
        new("gpt-5.4", new(2.50m, 0.25m, 15, 2.50m, 2.50m), 272_000, new(5, 0.50m, 22.50m, 5, 5)),
        OldGpt("gpt-5.4-mini", 0.75m, 0.075m, 4.50m, fast: 2),
        OldGpt("gpt-5.3-codex", 1.75m, 0.175m, 14, fast: 2),
        OldGpt("gpt-5.2-codex", 1.75m, 0.175m, 14),
        OldGpt("gpt-5.2", 1.75m, 0.175m, 14, fast: 2),
        OldGpt("gpt-5.1-codex", 1.25m, 0.125m, 10),
        OldGpt("gpt-5.1", 1.25m, 0.125m, 10, fast: 2),
        OldGpt("gpt-5-codex", 1.25m, 0.125m, 10),

        Gemini("gemini-4-carbon", 4, 0.20m, 20),
        Gemini("gemini-4-neon", 3, 0.15m, 15),
        // Antigravity names this one with the 4, the price list without.
        Gemini("gemini-4-helium", 1.50m, 0.075m, 7.50m),
        Gemini("gemini-helium", 1.50m, 0.075m, 7.50m),
        Gemini("gemini-4-hydrogen", 1.50m, 0.075m, 7.50m),
        Gemini("gemini-3.8-flash", 0.75m, 0.075m, 3.75m, until: NewYear2027),
        Gemini("gemini-3.8-flash", 1.50m, 0.15m, 7.50m),
        Gemini("gemini-3.6-flash", 0.75m, 0.075m, 3.75m, until: NewYear2027),
        Gemini("gemini-3.6-flash", 1.50m, 0.15m, 7.50m),
        Gemini("gemini-3.5-flash-lite", 0.30m, 0.03m, 2.50m),
        Gemini("gemini-3.1-flash-lite", 0.25m, 0.025m, 1.50m),
        new("gemini-3.1-pro-preview", OfGemini(2, 0.20m, 12), 200_000, OfGemini(4, 0.40m, 18)),
        Gemini("gemini-3-flash-preview", 0.50m, 0.05m, 3)
    ];

    private static readonly ILookup<string, Price> ByModel = All.ToLookup(p => p.Model);

    /// <summary>The name in the table: without the date of a version, and without the mark of a large context.</summary>
    private static string Name(string model)
    {
        var name = model.Trim().ToLowerInvariant();
        if (name.EndsWith("[1m]", StringComparison.Ordinal)) name = name[..^4];
        return name.Length > 9 && name[^9] == '-' && name[^8..].All(char.IsAsciiDigit) ? name[..^9] : name;
    }

    /// <summary>What one call of a model used, with its cost when the model has a price.</summary>
    /// <param name="input">New input, without what was written to the cache.</param>
    /// <param name="tier">How fast it ran, as the agent names it, or "".</param>
    /// <param name="prompt">All input of the call, when these tokens are only a part of it.</param>
    /// <param name="at">When it ran, in UTC. Now, when it is null.</param>
    internal static TokenUse Call(string model, long input, long cached, long output, long write = 0, long longWrite = 0, string tier = "", long? prompt = null, DateTime? at = null)
    {
        var use = new TokenUse(input + write + longWrite, cached, output);
        if (use.Total <= 0) return use;
        var when = at ?? DateTime.UtcNow;
        if (ByModel[Name(model)].FirstOrDefault(p => p.Until == null || when < p.Until) is not { } price) return use;
        var times = tier switch { "" or "default" or "standard" or "auto" => 1, "fast" or "priority" => price.Fast, _ => 0 };
        if (times == 0) return use;
        var rates = price.Long is { } more && (prompt ?? use.Input + cached) > price.LongAbove ? more : price.Usual;
        return use with { Cost = times * (input * rates.Input + cached * rates.Cached + output * rates.Output + write * rates.Write + longWrite * rates.LongWrite) / 1_000_000 };
    }
}

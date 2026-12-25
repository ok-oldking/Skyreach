using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>What tokens would cost through the API. Everything is counted here, without a model.</summary>
public sealed class ModelPricesTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("skyreach-prices-");
    public void Dispose() => _root.Delete(recursive: true);
    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
    private static readonly DateTime Today = new(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void NewCachedWrittenAndOutputTokensHaveTheirOwnPrices()
    {
        // 1M new at $4, 2M cached at $0.20, 100k out at $20, 400k written at $5 and 200k for an hour at $8.
        var use = ModelPrices.Call("claude-opus-5-6", 1_000_000, 2_000_000, 100_000, write: 400_000, longWrite: 200_000);
        Assert.Equal(new TokenUse(1_600_000, 2_000_000, 100_000) { Cost = 4 + 0.4m + 2 + 2 + 1.6m }, use);
        // 8 · 0.1 + 0.4 · 0.1 + 40 · 0.01 + 10 · 0.02
        Assert.Equal(0.8m + 0.04m + 0.4m + 0.2m, ModelPrices.Call("gpt-6.3-astra", 100_000, 100_000, 10_000, write: 20_000).Cost);
        Assert.Equal(3 + 0.15m + 15, ModelPrices.Call("gemini-4-neon", 1_000_000, 1_000_000, 1_000_000).Cost);
    }

    [Theory]
    [InlineData("gpt-6.1-sol", 272_000, 0.544)] // $2
    [InlineData("gpt-6.1-sol", 272_001, 1.088004)] // $4 for all of it
    [InlineData("claude-haiku-5-5", 100_000, 0.01)]
    [InlineData("claude-haiku-5-5", 200_000, 0.1)]
    [InlineData("gemini-3.1-pro-preview", 200_001, 0.800004)]
    [InlineData("claude-opus-5-6", 900_000, 3.6)] // The same at any length.
    public void ALongCallHasItsOwnPrice(string model, long input, double cost)
    {
        Assert.Equal((decimal)cost, ModelPrices.Call(model, input, 0, 0).Cost);
        // The cached part counts for the length.
        Assert.Equal(ModelPrices.Call(model, input, 0, 0).Cost, ModelPrices.Call(model, input, 0, 0, prompt: input).Cost);
    }

    [Fact]
    public void TheCachedPartCountsForTheLengthOfACall() =>
        Assert.Equal(100_000 * 4m / 1e6m + 200_000 * 0.2m / 1e6m + 1_000 * 15m / 1e6m, ModelPrices.Call("gpt-6.2-sol", 100_000, 200_000, 1_000).Cost);

    [Theory]
    [InlineData("")]
    [InlineData("<synthetic>")]
    [InlineData("codex-auto-review")]
    [InlineData("gpt-6.3-astra-mini")] // Never the price of a similar name.
    [InlineData("claude-opus-9")]
    public void AModelWithoutAPriceHasNoCost(string model) => Assert.Equal(new TokenUse(10, 20, 30), ModelPrices.Call(model, 10, 20, 30));

    [Fact]
    public void TheNameTheSpeedAndTheDayDecide()
    {
        decimal? Of(string model, string tier = "", DateTime? at = null) => ModelPrices.Call(model, 100_000, 0, 0, tier: tier, at: at ?? Today).Cost;
        Assert.Equal((0.5m, 0.4m), (Of("claude-opus-4-5-20251101"), Of("Claude-Opus-5-6[1m]")));
        Assert.Equal((0.8m, 1.6m, 0.8m), (Of("claude-opus-5-6", "fast"), Of("gpt-6.3-astra", "priority"), Of("gpt-6.3-astra", "default")));
        // No price for this speed, or an unknown one.
        Assert.Null(Of("claude-haiku-4-5", "fast"));
        Assert.Null(Of("gpt-6.3-astra", "ultrafast"));
        Assert.Equal((0.075m, 0.15m), (Of("gemini-3.8-flash", at: new DateTime(2026, 12, 31, 23, 59, 59, DateTimeKind.Utc)), Of("gemini-3.8-flash", at: new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc))));
    }

    [Fact]
    public void TheTableIsSound()
    {
        Assert.All(ModelPrices.All, p =>
        {
            Assert.All(new[] { p.Usual, p.Long }.OfType<ModelPrices.Rates>(), r => Assert.True(r.Cached > 0 && r.Cached < r.Input && r.Input <= r.Write && r.Write <= r.LongWrite && r.Input < r.Output, p.Model));
            Assert.Equal(p.Long == null, p.LongAbove == long.MaxValue);
            Assert.Equal(p.Model.ToLowerInvariant(), p.Model);
        });
        // One price at a time, and the last has no end.
        Assert.All(ModelPrices.All.GroupBy(p => p.Model), g => Assert.True(g.Last().Until == null && g.SkipLast(1).All(p => p.Until != null), g.Key));
    }

    [Fact]
    public void ASumTellsWhenAPartHasNoPrice()
    {
        TokenUse priced = new(100, 0, 0) { Cost = 0.5m }, open = new(50, 0, 0), none = new(0, 0, 0);
        Assert.Equal(new TokenUse(200, 0, 0) { Cost = 1 }, none + priced + priced);
        Assert.Equal(new TokenUse(150, 0, 0) { Cost = 0.5m, CostAtLeast = true }, none + open + priced);
        Assert.Equal(new TokenUse(150, 0, 0) { Cost = 0.5m, CostAtLeast = true }, priced + open);
        Assert.Equal(new TokenUse(100, 0, 0), open + open);
        // What was saved before there were costs can still be read.
        Assert.Equal(new TokenUse(1, 2, 3, true), JsonSerializer.Deserialize<TokenUse>("""{"Input":1,"Cached":2,"Output":3,"AtLeast":true}"""));
        Assert.Equal(priced, JsonSerializer.Deserialize<TokenUse>(JsonSerializer.Serialize(priced)));
    }

    private static string Says(string id, string model, int input, int hour, int output) => JsonSerializer.Serialize(new { type = "assistant", message = new { id, model, usage = new
    {
        input_tokens = input, cache_creation_input_tokens = 1000 + hour, cache_read_input_tokens = 10_000, output_tokens = output, cache_creation = new { ephemeral_5m_input_tokens = 1000, ephemeral_1h_input_tokens = hour }
    } } });

    [Fact]
    public void AClaudeTurnIsPricedByTheModelsOfItsMessages()
    {
        // Opus: 100 · 4 + 1000 · 5 + 2000 · 8 + 10,000 · 0.2 + out · 20. Haiku: 100 · 0.1 + 1000 · 0.125 + 10,000 · 0.01 + out · 0.5.
        const decimal opus = 23_400m / 1_000_000, haiku = 235m / 1_000_000;
        var saved = new ClaudeTokens(saved: true);
        saved.Accept(Json(Says("a", "claude-opus-5-6", 100, 2000, 500)));
        saved.Accept(Json(Says("a", "claude-opus-5-6", 100, 2000, 500)));
        saved.Accept(Json(Says("b", "claude-haiku-5-5", 100, 0, 1000)));
        Assert.Equal(opus + 0.01m + haiku + 0.0005m, saved.Use!.Cost);

        // While it writes, the output of a message is not complete. The result has all of it.
        var live = new ClaudeTokens(saved: false);
        live.Accept(Json(Says("a", "claude-opus-5-6", 100, 2000, 1)));
        live.Accept(Json("""{"type":"result","usage":{"input_tokens":100,"cache_creation_input_tokens":3000,"cache_read_input_tokens":10000,"output_tokens":500}}"""));
        Assert.Equal(new TokenUse(3100, 10_000, 500) { Cost = opus + 0.01m }, live.Use);
        // Nobody saw the messages of this one, but there is only one model that it can be.
        live.Accept(Json("""{"type":"result","usage":{"input_tokens":1000,"output_tokens":100},"modelUsage":{"claude-sonnet-5-6":{}}}"""));
        Assert.Equal((opus + 0.01m + 0.003m, false), (live.Use!.Cost, live.Use.CostAtLeast));
        live.Accept(Json("""{"type":"result","usage":{"input_tokens":1000,"output_tokens":100},"modelUsage":{"claude-sonnet-5-6":{},"claude-opus-5-6":{}}}"""));
        Assert.Equal((opus + 0.01m + 0.003m, true), (live.Use!.Cost, live.Use.CostAtLeast));
    }

    private static string Count(int input, int cached, int output, int written, int lastInput, int lastCached, int lastOutput, int lastWritten) => JsonSerializer.Serialize(new { timestamp = "2026-12-25T10:00:00Z", type = "event_msg", payload = new { type = "token_count", info = new
    {
        total_token_usage = new { input_tokens = input, cached_input_tokens = cached, output_tokens = output, cache_write_input_tokens = written },
        last_token_usage = new { input_tokens = lastInput, cached_input_tokens = lastCached, output_tokens = lastOutput, cache_write_input_tokens = lastWritten }
    } } });
    private static string Runs(string model) => JsonSerializer.Serialize(new { timestamp = "2026-12-25T10:00:00Z", type = "turn_context", payload = new { model } });
    private static string Started(string turn) => JsonSerializer.Serialize(new { timestamp = "2026-12-25T10:00:00Z", type = "event_msg", payload = new { type = "task_started", turn_id = turn } });

    [Fact]
    public void EachCallOfASavedCodexChatIsPricedOnce()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root.FullName, "sessions")).FullName;
        var path = Path.Combine(folder, "rollout-chat.jsonl");
        File.WriteAllLines(path, [
            """{"type":"session_meta","timestamp":"2026-12-25T10:00:00Z","payload":{"id":"chat"}}""",
            Started("a"), Runs("gpt-6.1-sol"), Count(200_000, 0, 1000, 0, 200_000, 0, 1000, 0),
            // The same total again is no other call, and together they are longer than one call may be for the usual price.
            Count(200_000, 0, 1000, 0, 200_000, 0, 1000, 0), Count(400_000, 100_000, 2000, 50_000, 200_000, 100_000, 1000, 50_000),
            Started("b"), Runs("gpt-6.3-astra"), Count(410_000, 100_000, 2100, 50_000, 10_000, 0, 100, 0)]);
        const decimal first = 0.4m + 0.01m, second = 0.1m + 0.01m + 0.125m + 0.01m, third = 0.08m + 0.004m;
        Assert.Equal(new TokenUse(300_000, 100_000, 2000) { Cost = first + second }, CodexTokens.FromFile(path, "a"));
        Assert.Equal(new TokenUse(10_000, 0, 100) { Cost = third }, CodexTokens.FromFile(path, "b"));
        var reader = new ChatUseReader(_root.FullName, new ClaudeSessions(_root.FullName), Skyreach.Core.Chat.Antigravity.AntigravityStore.OfCli(_root.FullName));
        Assert.Equal(new TokenUse(310_000, 100_000, 2100) { Cost = first + second + third }, reader.Read("codex", "chat")!.Tokens);
        // The next model has no price, and the fast mode costs twice as much.
        File.AppendAllLines(path, [Runs("codex-auto-review"), Count(420_000, 100_000, 2100, 50_000, 10_000, 0, 0, 0),
            """{"timestamp":"2026-12-25T10:00:00Z","type":"event_msg","payload":{"type":"thread_settings_applied","thread_settings":{"model":"gpt-6.3-astra","service_tier":"priority"}}}""",
            Count(430_000, 100_000, 2100, 50_000, 10_000, 0, 0, 0)]);
        var more = reader.Read("codex", "chat")!.Tokens!;
        Assert.Equal((first + second + third + 0.16m, true), (more.Cost, more.CostAtLeast));
    }
}

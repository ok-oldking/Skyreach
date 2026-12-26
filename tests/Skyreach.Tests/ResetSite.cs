using System.Collections.Concurrent;
using System.Net;

namespace Skyreach.Tests;

/// <summary>codex-resets.com without the network.</summary>
internal sealed class ResetSite(Func<Task<HttpResponseMessage>> answer) : HttpMessageHandler
{
    /// <summary>What it answered on 2026-12-26, while OpenAI had announced a second reset.</summary>
    public const string Recorded = """
        {"data":{"latest_reset":{"id":"2136595292728484104","reset_type":"regular","announced_at":"2026-12-25T22:49:48.000Z","text":"Mostly propagated. Second reset landing tomorrow by 4pm PST. Enjoy the holidays. https://t.co/eERjrvivMD","source":{"type":"x_post","author":"thsottiaux","url":"https://x.com/thsottiaux/status/2136595292728484104"}},"scheduled_reset":{"id":"2136595292728484104","status":"scheduled","reset_type":"regular","announced_at":"2026-12-25T22:49:48.000Z","scheduled_for":"2026-12-27T00:00:00.000Z","text":"Mostly propagated. Second reset landing tomorrow by 4pm PST. Enjoy the holidays. https://t.co/eERjrvivMD","source":{"type":"x_post","author":"thsottiaux","url":"https://x.com/thsottiaux/status/2136595292728484104"}},"active_watch":null,"stats":{"total":79,"last_reset_at":"2026-12-25T22:49:48.000Z","days_since_last":0.1,"avg_interval_days":6}},"meta":{"api_version":"v1","generated_at":"2026-12-26T00:43:48.699Z"}}
        """;
    private const string Forecast = """{"level":"strong","reset_chance_percent":90,"forecast_window":"next 24 hours","observed_at":"2026-12-26T00:00:00.000Z","expires_at":"2026-12-28T00:00:00.000Z","text":"Soon.","source":{"type":"x_post","author":"thsottiaux","url":"https://x.com/thsottiaux/status/1"}}""";

    /// <summary>The recorded answer, with the announced reset at another time.</summary>
    public static string At(DateTime time) => Recorded.Replace("2026-12-27T00:00:00.000Z", time.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"));

    /// <summary>Answers without a global reset that is officially announced.</summary>
    public static string Without(string what, DateTime time) => what switch
    {
        "nothing" => Scheduled("null"),
        "forecast" => Scheduled("null").Replace("\"active_watch\":null", "\"active_watch\":" + Forecast),
        "banked" => At(time).Replace("\"regular\"", "\"banked\""),
        "no time" => At(time).Replace($"\"{time:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}\"", "null"),
        "only observed" => At(time).Replace("\"x_post\"", "\"observed\""),
        "called off" => At(time).Replace("\"scheduled\"", "\"cancelled\""),
        _ => throw new ArgumentException(what)
    };

    /// <summary>The recorded answer with something else as the announced reset.</summary>
    public static string Scheduled(string json)
    {
        var (from, to) = (Recorded.IndexOf("\"scheduled_reset\":", StringComparison.Ordinal), Recorded.IndexOf(",\"active_watch\"", StringComparison.Ordinal));
        return Recorded[..from] + "\"scheduled_reset\":" + json + Recorded[to..];
    }

    public ResetSite(string body, HttpStatusCode status = HttpStatusCode.OK) : this(() => Task.FromResult(Says(body, status))) { }

    public static HttpResponseMessage Says(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body) };

    public readonly ConcurrentQueue<HttpRequestMessage> Requests = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Requests.Enqueue(request);
        return answer();
    }
}

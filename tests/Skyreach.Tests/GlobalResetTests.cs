using System.Net;
using System.Net.Http.Headers;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>Only what a provider has officially announced for everyone counts as a global reset, and the website that knows it is asked rarely.</summary>
public class GlobalResetTests
{
    private static readonly DateTime Start = new(2026, 12, 26, 0, 44, 0, DateTimeKind.Utc), Announced = new(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("codex")]
    [InlineData("codex@personal")]
    public async Task TheAnnouncedResetOfCodexNamesItsSource(string app)
    {
        var site = new ResetSite(ResetSite.Recorded);
        var reset = await new GlobalResets(new HttpClient(site)).ReadAsync(app);
        var request = Assert.Single(site.Requests);
        Assert.Equal(new GlobalReset(Announced, "codex-resets.com", "https://codex-resets.com"), reset);
        Assert.Equal(DateTimeKind.Utc, reset!.At.Kind);
        Assert.Equal((HttpMethod.Get, "https://codex-resets.com/api/v1/status"), (request.Method, request.RequestUri!.AbsoluteUri));
        // Nothing about the user or the account, and not even which program asks.
        Assert.Empty(request.Headers);
        Assert.Null(request.Content);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("antigravity")]
    public async Task NoSiteIsAskedForTheOtherAgents(string app)
    {
        var site = new ResetSite(ResetSite.Recorded);
        Assert.Null(await new GlobalResets(new HttpClient(site)).ReadAsync(app));
        Assert.Empty(site.Requests);
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("forecast")]
    [InlineData("banked")]
    [InlineData("no time")]
    [InlineData("only observed")]
    [InlineData("called off")]
    public async Task OnlyAnOfficialResetForEveryoneCounts(string what)
    {
        var answer = ResetSite.Without(what, Announced);
        Assert.NotEqual(ResetSite.Recorded, answer);
        Assert.Null(await new GlobalResets(new HttpClient(new ResetSite(answer))).ReadAsync("codex"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>Just a moment…</html>")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"data":null}""")]
    [InlineData("""{"data":{"scheduled_reset":"soon"}}""")]
    [InlineData("""{"data":{"scheduled_reset":{"status":"scheduled","reset_type":"regular","source":{"type":"x_post"}}}}""")]
    [InlineData("""{"data":{"scheduled_reset":{"status":"scheduled","reset_type":"regular","scheduled_for":"tomorrow","source":{"type":"x_post"}}}}""")]
    [InlineData("""{"data":{"scheduled_reset":{"status":"scheduled","reset_type":"regular","scheduled_for":1798329600,"source":{"type":"x_post"}}}}""")]
    [InlineData("""{"data":{"scheduled_reset":{"status":"scheduled","reset_type":"regular","scheduled_for":"2026-12-27T00:00:00.000Z","source":null}}}""")]
    public async Task AnAnswerThatIsNotAsDescribedCountsAsNone(string body) =>
        Assert.Null(await new GlobalResets(new HttpClient(new ResetSite(body))).ReadAsync("codex"));

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(null)] // It does not answer at all.
    public async Task ASiteThatFailsCountsAsNone(HttpStatusCode? status)
    {
        // With the body of a good answer, which must not count.
        var site = new ResetSite(() => status is { } code ? Task.FromResult(ResetSite.Says(ResetSite.Recorded, code)) : throw new TaskCanceledException("The request timed out."));
        Assert.Null(await new GlobalResets(new HttpClient(site)).ReadAsync("codex"));
        Assert.Single(site.Requests);
    }

    [Fact]
    public async Task TheSiteIsAskedRarelyAndLeftAloneWhenItSaysSo()
    {
        var now = Start;
        var gate = new TaskCompletionSource();
        Func<HttpResponseMessage> answer = () => ResetSite.Says(ResetSite.Recorded);
        var site = new ResetSite(async () => { await gate.Task; return answer(); });
        var resets = new GlobalResets(new HttpClient(site)) { Now = () => now };
        async Task AskAsync(TimeSpan after, bool found, int requests)
        {
            now += after;
            Assert.Equal(found ? Announced : null, (await resets.ReadAsync("codex"))?.At);
            Assert.Equal(requests, site.Requests.Count);
        }

        // Two that ask at the same time get one answer, which counts for five minutes.
        var both = new[] { resets.ReadAsync("codex"), resets.ReadAsync("codex@personal") };
        gate.SetResult();
        Assert.Same(await both[0], await both[1]);
        await AskAsync(TimeSpan.FromMinutes(4.9), true, 1);
        await AskAsync(TimeSpan.FromMinutes(0.2), true, 2);

        // What was announced before does not count when the site fails, and a minute later it gets another try.
        answer = () => throw new HttpRequestException("Connection refused");
        await AskAsync(TimeSpan.FromMinutes(5), false, 3);
        await AskAsync(TimeSpan.FromSeconds(59), false, 3);
        // It asks for a longer pause, in seconds or as a time.
        answer = () =>
        {
            var busy = ResetSite.Says("", HttpStatusCode.TooManyRequests);
            busy.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(12));
            return busy;
        };
        await AskAsync(TimeSpan.FromSeconds(1), false, 4);
        await AskAsync(TimeSpan.FromMinutes(11.9), false, 4);
        answer = () =>
        {
            var busy = ResetSite.Says("", HttpStatusCode.ServiceUnavailable);
            busy.Headers.RetryAfter = new RetryConditionHeaderValue(new DateTimeOffset(now.AddMinutes(30)));
            return busy;
        };
        await AskAsync(TimeSpan.FromMinutes(0.1), false, 5);
        answer = () => ResetSite.Says(ResetSite.Recorded);
        await AskAsync(TimeSpan.FromMinutes(29.9), false, 5);
        await AskAsync(TimeSpan.FromMinutes(0.1), true, 6);
        // A pause of no time is still one.
        answer = () =>
        {
            var busy = ResetSite.Says("", HttpStatusCode.TooManyRequests);
            busy.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return busy;
        };
        await AskAsync(TimeSpan.FromMinutes(5), false, 7);
        await AskAsync(TimeSpan.FromSeconds(59), false, 7);
    }
}

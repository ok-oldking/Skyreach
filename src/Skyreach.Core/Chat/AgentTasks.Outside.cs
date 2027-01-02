using System.Text.Json;
using System.Text.RegularExpressions;
using Skyreach.Core.Diagnostics;

namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    // Only explicit targets can end a wait, and only when all of them are met: a run that succeeded, a pull request that was merged, or a release that is
    // public with its files. Never follow a link found in prose, send credentials or follow redirects.
    [GeneratedRegex(@"\A(?<url>https://github\.com/(?<repo>[a-zA-Z0-9-]+/[a-zA-Z0-9_-][a-zA-Z0-9_.-]*)/(?:actions/runs/(?<run>[1-9][0-9]{0,17})|pull/(?<pull>[1-9][0-9]{0,17})|releases/tag/(?<tag>[a-zA-Z0-9][a-zA-Z0-9._-]*)))(?:(?<=/tag/[^/]*) \| (?<files>[1-9][0-9]?))?\z")]
    private static partial Regex PublicTarget();

    private const string WaitPrefix = "SKYREACH-WAIT ";
    private const int MostTargets = 10;
    private static readonly HttpClient PublicGitHub = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 512 * 1024 };
    internal HttpClient RunClient { get; init; } = PublicGitHub;

    // Only an explicit user turn can subscribe. Neither task output nor old WorkLogs
    // can create a subscription. Keep the terminal event until the ledger acknowledges it.
    private const string EventPrefix = "github:";
    private enum PublicResult { Pending, Success, Failed }
    private sealed record Subscription(string Id, string? Conversation, string Target, PublicResult Result = PublicResult.Pending);
    private string EventPath => Path.Combine(Path.GetDirectoryName(_path)!, "public-events.json");
    private List<Subscription>? _events;
    private List<Subscription> Events => _events ??= SavedFile.Read<List<Subscription>>(EventPath) ?? [];
    private DateTime _nextEventCheck;
    private bool _checkingEvents;

    private ToolResult PublicEvent(string target, bool subscribe)
    {
        lock (_gate)
        {
            if (_closing || _denied || !PublicTarget().IsMatch(target)) return new("Expected a public GitHub run, pull or release URL.", true);
            var next = Events.Where(e => e.Target != target || e.Conversation != Conversation).ToList();
            if (subscribe)
            {
                if (next.Count != Events.Count) return new("Already tracking.");
                if (next.Count >= MostTargets) return new("Too many public checks.", true);
                next.Add(new(EventPrefix + Guid.NewGuid().ToString("N"), Conversation, target));
            }
            if (!SavedFile.Write(EventPath, next)) return new("Could not save the public check.", true);
            _events = next;
            return new(subscribe ? "Tracking locally." : "Tracking stopped.");
        }
    }

    internal void CheckPublicEvents()
    {
        lock (_gate)
        {
            if (_closing || _denied || _checkingEvents || _nextEventCheck > UtcNow) return;
            var pending = Events.Where(e => e.Result == PublicResult.Pending && PublicTarget().IsMatch(e.Target)).ToArray();
            if (pending.Length == 0) return;
            _checkingEvents = true;
            _nextEventCheck = UtcNow.AddMinutes(3);
            Track(Task.Run(async () =>
            {
                try
                {
                    foreach (var e in pending)
                    {
                        lock (_gate) if (_closing || _denied || !Events.Contains(e)) continue;
                        var result = await CheckTargetAsync(PublicTarget().Match(e.Target));
                        if (result == PublicResult.Pending) continue;
                        lock (_gate)
                        {
                            if (_closing || !Events.Contains(e)) continue;
                            var next = Events.Select(entry => entry == e ? e with { Result = result } : entry).ToList();
                            if (!SavedFile.Write(EventPath, next)) continue;
                            _events = next;
                        }
                        ReportReady?.Invoke();
                    }
                }
                finally { lock (_gate) _checkingEvents = false; }
            }));
        }
    }

    private AgentReport? PublicEventResult()
    {
        lock (_gate)
        {
            if (Events.FirstOrDefault(e => e.Result != PublicResult.Pending) is not { } e) return null;
            var ok = e.Result == PublicResult.Success;
            var message = $"GitHub · {Localization.Localizer.T(ok ? "Completed" : "Failed")} · {e.Target}";
            return AgentReport.Create(e.Id, ok ? "completed" : "failed", "GitHub", "", e.Target, message,
                ok ? null : message, say: message) with { Conversation = e.Conversation };
        }
    }

    private void AcknowledgeEvent(string id)
    {
        lock (_gate)
        {
            _events = Events.Where(e => e.Id != id).ToList();
            SavedFile.Write(EventPath, _events);
        }
    }

    private async Task<PublicResult> CheckTargetAsync(Match target)
    {
        string Part(string name) => target.Groups[name].Value;
        var (run, pull, tag) = (Part("run"), Part("pull"), Part("tag"));
        var path = run.Length > 0 ? "actions/runs/" + run : pull.Length > 0 ? "pulls/" + pull : "releases/tags/" + tag;
        JsonElement found;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Part("repo")}/{path}");
            request.Headers.UserAgent.ParseAdd("Skyreach");
            using var response = await RunClient.SendAsync(request, _shutdown.Token);
            if (response.StatusCode != System.Net.HttpStatusCode.OK) return PublicResult.Pending;
            found = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(_shutdown.Token));
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
        {
            return PublicResult.Pending;
        }
        if (found.ValueKind != JsonValueKind.Object || found.Str("html_url") != Part("url")) return PublicResult.Pending;
        bool Is(string name, string number) => found.Prop(name) is { ValueKind: JsonValueKind.Number } value && value.GetRawText() == number;
        if (run.Length > 0)
        {
            if (!Is("id", run) || found.Str("status") != "completed") return PublicResult.Pending;
            return found.Str("conclusion") switch
            {
                "success" => PublicResult.Success,
                "failure" or "timed_out" or "startup_failure" => PublicResult.Failed,
                _ => PublicResult.Pending
            };
        }
        if (pull.Length > 0) return Is("number", pull) && found.Prop("merged").ValueKind == JsonValueKind.True ? PublicResult.Success : PublicResult.Pending;
        // A draft has no public page yet, and a file is listed before it is uploaded.
        if (found.Str("tag_name") != tag || found.Prop("draft").ValueKind != JsonValueKind.False || found.Str("published_at").Length == 0)
            return PublicResult.Pending;
        var files = found.Items("assets");
        static bool Uploaded(JsonElement file) => file.Str("state") == "uploaded";
        var ready = Part("files") is { Length: > 0 } least
            ? files.Count(Uploaded) >= int.Parse(least)
            : files.All(Uploaded);
        return ready ? PublicResult.Success : PublicResult.Pending;
    }
}

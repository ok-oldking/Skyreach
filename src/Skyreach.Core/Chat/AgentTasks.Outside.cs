using System.Text.Json;
using System.Text.RegularExpressions;

namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    // Only an explicit, single target can make a successful run conclusive.
    // Never follow a link found in prose, send credentials or follow redirects.
    [GeneratedRegex(@"\Ahttps://github\.com/([a-zA-Z0-9-]+/[a-zA-Z0-9_-][a-zA-Z0-9_.-]*)/actions/runs/([1-9][0-9]*)\z")]
    private static partial Regex PublicRunUrl();

    private const string WaitPrefix = "SKYREACH-WAIT ";
    private static readonly HttpClient PublicGitHub = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 512 * 1024 };
    internal HttpClient RunClient { get; init; } = PublicGitHub;

    private static bool OutsideWait(AgentTask task) => task is
        { IsOpen: true, Waiting: true, Attention.Length: > 0, Problem: not { Length: > 0 }, Delivery: Delivery.Active, Dismissed: false, Scheduled: null };

    private void RecordPublicRun(AgentTask task)
    {
        if (!OutsideWait(task)) return;
        var start = task.Result.LastIndexOf('\n') + 1;
        if (task.Result.IndexOf(WaitPrefix, StringComparison.Ordinal) != start) return;
        var url = task.Result[(start + WaitPrefix.Length)..];
        if (!PublicRunUrl().IsMatch(url)) return;
        task.PublicRun = url;
        task.Result = start == 0 ? task.Attention! : task.Result[..start].TrimEnd();
        _ = CheckAfterBuildAsync(task);
    }

    // Two chances for a build to finish unattended. After that, check only
    // on restart or when the user opens the panel, never on its refresh timer.
    private async Task CheckAfterBuildAsync(AgentTask task)
    {
        try
        {
            foreach (var minutes in new[] { 2, 8 })
            {
                await Task.Delay(TimeSpan.FromMinutes(minutes), _clock, _shutdown.Token);
                lock (_gate)
                    if (!OutsideWait(task) || !_tasks.Contains(task)) return;
                await CheckOutsideWaitsAsync();
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    public Task CheckOutsideWaitsAsync()
    {
        var checks = new List<Task>();
        lock (_gate)
        {
            if (_closing) return Task.CompletedTask;
            foreach (var task in _tasks)
            {
                if (!OutsideWait(task) || task.PublicRun is not { } url || task.NextRunCheck > UtcNow ||
                    PublicRunUrl().Match(url) is not { Success: true } match || !long.TryParse(match.Groups[2].Value, out var id)) continue;
                task.NextRunCheck = UtcNow.AddMinutes(2);
                checks.Add(Task.Run(() => CheckRunAsync(task, match.Groups[1].Value, id, url)));
            }
        }
        return Task.WhenAll(checks);
    }

    private async Task CheckRunAsync(AgentTask task, string repo, long id, string url)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/actions/runs/{id}");
            request.Headers.UserAgent.ParseAdd("Skyreach");
            using var response = await RunClient.SendAsync(request, _shutdown.Token);
            if (response.StatusCode != System.Net.HttpStatusCode.OK) return;
            var run = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(_shutdown.Token));
            if (run.ValueKind != JsonValueKind.Object || !run.TryGetProperty("id", out var number) ||
                number.ValueKind != JsonValueKind.Number || !number.TryGetInt64(out var actual) || actual != id ||
                run.Str("html_url") != url || run.Str("status") != "completed" || run.Str("conclusion") != "success") return;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
        {
            return;
        }

        lock (_gate)
        {
            if (_closing || !_tasks.Contains(task) || !OutsideWait(task) || task.PublicRun != url) return;
            SettleReminder(task);
            SaveHistory();
        }
        Changed?.Invoke();
    }
}

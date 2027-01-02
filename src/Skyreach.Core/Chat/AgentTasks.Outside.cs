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

    private static bool OutsideWait(AgentTask task) => task is
        { Ended: "completed", Problem: not { Length: > 0 }, Delivery: Delivery.Active, Dismissed: false, Scheduled: null }
        && (task is { IsOpen: true, Waiting: true, Attention.Length: > 0 } || task.PublicRun != null);

    private static bool CanCheckItems(AgentTask task) => task is
        { Ended: "completed", Delivery: Delivery.Active, Dismissed: false, Scheduled: null, Work: { } work }
        && (work.Watching is { Length: > 0 } || work.Open.Any(c => c.Target != null && c.Owner == "external"));

    private void RecordPublicRun(AgentTask task)
    {
        if (!OutsideWait(task) || task.Work != null) return;
        var start = task.Result.Length;
        var targets = new List<string>();
        while (start > 1)
        {
            var line = task.Result.LastIndexOf('\n', start - 1 - (targets.Count > 0 ? 1 : 0)) + 1;
            if (!task.Result.AsSpan(line).StartsWith(WaitPrefix)) break;
            targets.Insert(0, task.Result[(line + WaitPrefix.Length)..start].Trim());
            start = line;
        }
        // One that Skyreach cannot check, or one elsewhere in the text, leaves the whole wait to the user.
        if (targets.Count is 0 or > MostTargets || task.Result.IndexOf(WaitPrefix, StringComparison.Ordinal) != start || !targets.All(PublicTarget().IsMatch)) return;
        task.PublicRun = string.Join('\n', targets);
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
                    if (!(OutsideWait(task) || CanCheckItems(task)) || !_tasks.Contains(task)) return;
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
                if (task.NextRunCheck > UtcNow) continue;
                if (CanCheckItems(task))
                {
                    task.NextRunCheck = UtcNow.AddMinutes(2);
                    foreach (var item in task.Work!.Open.Concat(task.Work.Watching ?? []).Where(c => c.Owner == "external" && c.Target != null))
                        if (PublicTarget().Match(item.Target!) is { Success: true } target)
                            checks.Add(Task.Run(() => CheckItemAsync(task, item, target)));
                    continue;
                }
                if (!OutsideWait(task) || task.PublicRun is not { } saved) continue;
                var targets = saved.Split('\n').Select(t => PublicTarget().Match(t)).ToList();
                if (targets.Any(t => !t.Success)) continue;
                task.NextRunCheck = UtcNow.AddMinutes(2);
                checks.Add(Task.Run(() => CheckTargetsAsync(task, targets, saved)));
            }
        }
        return Task.WhenAll(checks);
    }

    private async Task CheckItemAsync(AgentTask task, WorkCriterion item, Match target)
    {
        var outcome = await CheckTargetAsync(target);
        if (outcome == PublicResult.Pending) return;
        lock (_gate)
        {
            if (_closing || !_tasks.Contains(task) || !CanCheckItems(task)) return;
            if (outcome == PublicResult.Failed)
            {
                if (!RecordRunFailure(task, target.Value, item)) return;
            }
            else if (task.Work!.Open.Contains(item)) Accept(task, item.Number.ToString(), task.Id, "GitHub: " + target.Value);
            else if (task.Work.Watching?.Contains(item) == true)
                Observed(task, [item], target.Value);
            else return;
            SaveReview(task);
        }
        Changed?.Invoke();
    }

    private async Task CheckTargetsAsync(AgentTask task, List<Match> targets, string saved)
    {
        var met = true;
        foreach (var target in targets)
        {
            var outcome = await CheckTargetAsync(target);
            if (outcome == PublicResult.Success) continue;
            met = false;
            if (outcome != PublicResult.Failed) continue;
            lock (_gate)
            {
                if (_closing || !_tasks.Contains(task) || !OutsideWait(task) || task.PublicRun != saved) return;
                if (!RecordRunFailure(task, target.Value, null)) continue;
                SaveReview(task);
            }
            Changed?.Invoke();
        }
        if (!met) return;
        lock (_gate)
        {
            if (_closing || !_tasks.Contains(task) || !OutsideWait(task) || task.PublicRun != saved) return;
            var evidence = string.Join(", ", targets.Select(t => t.Value));
            if (task.IsOpen) Settle(task, task.Id, "GitHub: " + evidence);
            else Observed(task, [], evidence);
            task.PublicRun = null;
            SaveReview(task);
        }
        Log.Info($"Task {task.Id} waited for {targets.Count} public GitHub results, and all are there");
        Changed?.Invoke();
    }

    private void Observed(AgentTask task, WorkCriterion[] items, string evidence)
    {
        var work = task.Work!;
        task.Work = work with
        {
            Revision = work.Revision + 1, Watching = [.. (work.Watching ?? []).Except(items)],
            History = [.. work.History, new(UtcNow, task.Id, "observed", items, "GitHub: " + evidence)]
        };
    }

    private bool RecordRunFailure(AgentTask task, string url, WorkCriterion? item)
    {
        var work = task.Work;
        var original = item ?? (task.IsOpen ? Criteria(task)[0] : new WorkCriterion(1, "external", ""));
        var text = "GitHub run failed: " + url;
        if (original.Text == text || item != null && work?.Open.Contains(item) != true && work?.Watching?.Contains(item) != true) return false;
        var failed = original with { Text = text };
        var remaining = (work?.Open ?? []).Where(c => c.Number != original.Number).Append(failed).OrderBy(c => c.Number).ToArray();
        RecordChange(task, remaining, task.Id, "failed", url);
        if (item != null && work?.Watching != null)
            task.Work = task.Work! with { Watching = [.. work.Watching.Except([item])] };
        Project(task, remaining);
        return true;
    }

    private enum PublicResult { Pending, Success, Failed }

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

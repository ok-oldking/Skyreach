using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    public volatile bool PreferQuota = true;

    // A default model may be chosen by the CLI. When its group is ambiguous, use
    // the lowest reported value conservatively and disclose that approximation.
    internal static (double? Left, bool Estimated, double? FiveHour) Remaining(AgentLimits read, string model, DateTime now)
    {
        if (read.Problem.Length > 0 || read.Limits.Count == 0 || read.Read > now || now - read.Read >= UsageLimits.Fresh ||
            read.Limits.Any(l => l.Resets <= now)) return (null, false, null);

        var groups = read.Limits.Where(l => l.Group.Length > 0).ToList();
        static string Key(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var key = Key(model);
        var matched = groups.Where(l => Key(l.Group) is { Length: >= 3 } group &&
            (key.Contains(group) || key.Length >= 3 && group.Contains(key))).ToList();
        var estimated = groups.Count > 0 && matched.Count == 0 &&
            (key.Length == 0 || groups.Count == read.Limits.Count);
        var applicable = estimated ? read.Limits : read.Limits.Where(l => l.Group.Length == 0).Concat(matched);
        return (applicable.Min(l => l.Left), estimated, applicable.Where(l => l.Minutes == 300).Min(l => (double?)l.Left));
    }

    // No provider gives a token-to-percent conversion. Budget at twice an even
    // consumption rate over five hours, using prior successful runs of this job.
    // Cold start floors proxy the scope from the prompt and smart dispatch hint.
    internal static int FiveHourDemand(string message, string workload, TaskSchedule? schedule)
    {
        var floor = workload is "large" or AgentTools.DispatchConfirm || message.Length >= 2000 ? 15
            : workload is "medium" or AgentTools.DispatchBuffered || message.Length >= 500 || schedule != null ? 8 : 3;
        if (schedule == null) return floor;
        var minutes = schedule.Runs.Where(r => r is { State: ScheduleRunState.Completed, Started: not null, Ended: not null })
            .TakeLast(5).Select(r => (r.Ended!.Value - r.Started!.Value).TotalMinutes).Order().ToArray();
        if (minutes.Length == 0) return floor;
        return Math.Max(floor, (int)Math.Ceiling(minutes[minutes.Length / 2] * 200 / 300));
    }

    private async Task<(string App, string Reason)> SelectAgentAsync(string folder, int demand, CancellationToken token)
    {
        if (!PreferQuota || UsageLimits is not { } reader) return (await LastAppAsync(folder, token), "");
        var candidates = CodexAccounts.All.Select(a => a.App).Concat(_others.Select(o => o.App));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(LimitsLookupTimeout);

        async Task<(string App, double? Left, bool Estimated, string Problem)> Check(string app)
        {
            if (CodexAccounts.Of(app) is { } codexAccount && !CodexAccounts.CanConfigure(codexAccount))
                return (app, 0, false, Localizer.T("Unavailable"));
            if (_others.FirstOrDefault(o => o.App == app)?.CannotStart(folder) != null)
                return (app, 0, false, Localizer.T("Unavailable"));
            var model = Choice(app);
            string id = model.Model;
            try
            {
                if (!model.IsDefault)
                {
                    var models = await ModelsAsync(app, false, timeout.Token);
                    id = models.Resolve(model, AppName(app)).Model;
                }
                var read = await reader.ReadAsync(app).WaitAsync(timeout.Token);
                if (read.Problem is UsageLimits.NotInstalled or UsageLimits.SignedOut) return (app, 0, false, Localizer.T("Unavailable"));
                var now = reader.Now();
                var (left, estimated, fiveHour) = Remaining(read, id, now);
                // A failed refresh cannot give a score. A previously depleted window
                // whose reset is still in the future can still rule out fallback.
                if (left == null && read.Limits.Any(l => l.Resets > now))
                {
                    var pending = read with { Read = now, Problem = "", Limits = read.Limits.Where(l => l.Resets > now).ToArray() };
                    var previous = Remaining(pending, id, now);
                    if (previous.Left <= LimitReset.ExhaustedThreshold || previous.FiveHour < demand)
                        return (app, 0, false, Localizer.T("Last known quota insufficient"));
                }
                if (fiveHour < demand)
                    return (app, 0, estimated, Localizer.T("5h quota {0}% below estimated {1}%", fiveHour.Value.ToString("0.#"), demand));
                if (left <= LimitReset.ExhaustedThreshold) return (app, 0, estimated, Localizer.T("Quota exhausted"));
                return (app, left, estimated, left == null ? Localizer.T("Quota unknown") : "");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (app, null, false, Localizer.T("Quota unknown")); }
            catch (Exception e) when (e is AgentError or ClaudeError or CodexAppServerException or IOException or System.ComponentModel.Win32Exception)
            {
                return (app, 0, false, Localizer.T("Unavailable"));
            }
        }

        var results = await Task.WhenAll(candidates.Select(Check));
        token.ThrowIfCancellationRequested();
        var best = results.OrderByDescending(r => r.Left).First();
        var details = string.Concat(results.Where(r => r.Problem.Length > 0).Select(r => $" · {AppName(r.App)}: {r.Problem}"));
        if (best.Left > LimitReset.ExhaustedThreshold)
        {
            var reason = Localizer.T("Most remaining quota ({0}%)", best.Left.Value.ToString("0.#"));
            if (best.Estimated) reason += " · " + Localizer.T("Conservative estimate across model groups");
            return (best.App, reason + details);
        }
        if (results.All(r => r.Left != null)) return ("", Localizer.T("No eligible agent. Nothing was sent.") + details);
        var unknown = results.Where(r => r.Left == null).ToList();
        var fallback = unknown.Count == 1 ? unknown[0].App : await LastAppAsync(folder, token);
        return (unknown.Any(r => r.App == fallback) ? fallback : unknown[0].App, Localizer.T("Fallback because fresh quota is unavailable") + details);
    }
}

using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    public volatile bool PreferQuota = true;

    internal readonly record struct Budget(double? Left, bool Estimated, double? FiveHour,
        double Priority = 0, UsageLimit? Expiring = null, double Minutes = 0, double? InsufficientFiveHour = null);

    // Compare the same provider window only. A changed reset, an increase, or too little
    // history (under a minute) falls back to even usage over the advertised length.
    // Without a length we need a measured rate. Without a reset we never project.
    private static double? Rate(AgentLimits read, UsageLimit window)
    {
        if (read.Previous is { } previous && (read.Read - previous.Read).TotalMinutes >= 1 &&
            previous.Limits.FirstOrDefault(l => l.Group == window.Group && l.Minutes == window.Minutes &&
                l.Resets == window.Resets) is { } old && old.Left >= window.Left)
            return (old.Left - window.Left) / (read.Read - previous.Read).TotalMinutes;

        return window.Minutes > 0 ? 100d / window.Minutes : null;
    }

    // A default model may be chosen by the CLI. When its group is ambiguous, use
    // the lowest reported value conservatively and disclose that approximation.
    internal static Budget Remaining(AgentLimits read, string model, DateTime now, int demand = 0)
    {
        var scoped = read.ForModel(model);
        if (scoped != read)
        {
            read = scoped;
            model = AgentLimits.Family(model) ?? "Gemini";
        }
        if (read.Problem.Length > 0 || read.Limits.Count == 0 || read.Read > now || now - read.Read >= UsageLimits.Fresh ||
            read.Limits.Any(l => l.Resets <= now)) return default;

        var groups = read.Limits.Where(l => l.Group.Length > 0).ToList();
        static string Key(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var key = Key(model);
        var matched = groups.Where(l => Key(l.Group) is { Length: >= 3 } group &&
            (key.Contains(group) || key.Length >= 3 && group.Contains(key))).ToList();
        var estimated = groups.Count > 0 && matched.Count == 0 &&
            (key.Length == 0 || groups.Count == read.Limits.Count);
        var applicable = estimated ? read.Limits : read.Limits.Where(l => l.Group.Length == 0).Concat(matched).ToArray();
        var budget = new Budget(applicable.Min(l => l.Left), estimated,
            applicable.Where(l => l.Minutes == 300).Min(l => (double?)l.Left));
        foreach (var window in applicable)
        {
            var minutes = (window.Resets - now)?.TotalMinutes;
            var rate = Rate(read, window);
            // Within 15 minutes of reset, budget only until then, at least twice
            // the even rate (as in FiveHourDemand). Never waive exhaustion.
            if (window.Minutes == 300 && window.Left < demand &&
                !(minutes <= 15 && window.Left >= Math.Ceiling(minutes.Value * Math.Max(200d / 300, rate ?? 0))))
                return budget with { InsufficientFiveHour = window.Left };

            if (minutes == null || rate == null) continue;
            // Leave other windows (especially weekly limits) a reserve of at least
            // 10% or the task budget. This only removes the preference, not eligibility.
            if (applicable.Any(other => other != window && other.Left < Math.Max(10, demand))) continue;

            // Project from the reading, including time spent in the cache. Rank by
            // percentage points likely to expire per minute remaining until reset.
            var unused = window.Left - rate.Value * (window.Resets!.Value - read.Read).TotalMinutes;
            var priority = unused / minutes.Value;
            if (priority > budget.Priority)
                budget = budget with { Priority = priority, Expiring = window, Minutes = minutes.Value };
        }
        return budget;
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
        // DSH has no subscription meter and can route to paid models. Additional Claude Code accounts are manual-only.
        var candidates = CodexAccounts.All.Select(a => a.App)
            .Concat(_others.Select(o => o.App).Where(app => !ClaudeAccounts.IsSecondary(app) && UsageLimits.ReportsUsage(app)));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(LimitsLookupTimeout);

        var rejected = new Budget(0, false, null);
        async Task<(string App, Budget Budget, string Problem)> Check(string app)
        {
            if (CodexAccounts.Of(app) is { } codexAccount && !CodexAccounts.CanConfigure(codexAccount))
                return (app, rejected, Localizer.T("Unavailable"));
            if (_others.FirstOrDefault(o => o.App == app)?.CannotStart(folder) != null)
                return (app, rejected, Localizer.T("Unavailable"));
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
                if (read.Problem is UsageLimits.NotInstalled or UsageLimits.SignedOut) return (app, rejected, Localizer.T("Unavailable"));
                var now = reader.Now();
                var budget = Remaining(read, id, now, demand);
                // A failed refresh cannot give a score. A previously depleted window
                // whose reset is still in the future can still rule out fallback.
                if (budget.Left == null && read.Limits.Any(l => l.Resets > now))
                {
                    var pending = read with { Read = now, Problem = "", Limits = read.Limits.Where(l => l.Resets > now).ToArray() };
                    var previous = Remaining(pending, id, now);
                    if (previous.Left <= LimitReset.ExhaustedThreshold || previous.FiveHour < demand)
                        return (app, rejected, Localizer.T("Last known quota insufficient"));
                }
                if (budget.InsufficientFiveHour is { } fiveHour)
                    return (app, rejected, Localizer.T("5h quota {0}% below estimated {1}%", fiveHour.ToString("0.#"), demand));
                if (budget.Left <= LimitReset.ExhaustedThreshold) return (app, rejected, Localizer.T("Quota exhausted"));
                return (app, budget, budget.Left == null ? Localizer.T("Quota unknown") : "");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (app, default, Localizer.T("Quota unknown")); }
            catch (Exception e) when (e is AgentError or ClaudeError or CodexAppServerException or IOException or System.ComponentModel.Win32Exception)
            {
                return (app, rejected, Localizer.T("Unavailable"));
            }
        }

        var results = await Task.WhenAll(candidates.Select(Check));
        token.ThrowIfCancellationRequested();
        var best = results.OrderByDescending(r => r.Budget.Priority).ThenByDescending(r => r.Budget.Left).First();
        var details = string.Concat(results.Where(r => r.Problem.Length > 0).Select(r => $" · {AppName(r.App)}: {r.Problem}"));
        if (best.Budget.Left > LimitReset.ExhaustedThreshold)
        {
            var reason = best.Budget.Expiring is { } window
                ? Localizer.T("Quota likely to go unused ({0}% left, resets in {1} min)",
                    window.Left.ToString("0.#"), Math.Ceiling(best.Budget.Minutes))
                : Localizer.T("Most remaining quota ({0}%)", best.Budget.Left.Value.ToString("0.#"));
            if (best.Budget.Estimated) reason += " · " + Localizer.T("Conservative estimate across model groups");
            return (best.App, reason + details);
        }
        if (results.All(r => r.Budget.Left != null)) return ("", Localizer.T("No eligible agent. Nothing was sent.") + details);
        var unknown = results.Where(r => r.Budget.Left == null).ToList();
        var fallback = unknown.Count == 1 ? unknown[0].App : await LastAppAsync(folder, token);
        return (unknown.Any(r => r.App == fallback) ? fallback : unknown[0].App, Localizer.T("Fallback because fresh quota is unavailable") + details);
    }
}

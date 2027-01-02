using Skyreach.Core.Localization;

namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    public volatile bool PreferQuota = true;
    internal Func<string, DateTime, GlobalReset?>? AnnouncedReset { get; set; }

    /// <param name="Short">The window with the least left of those that do not cover the task's estimated need.</param>
    /// <param name="Until">When all of those have reset, or null when nobody knows.</param>
    internal readonly record struct Budget(double? Left, bool Estimated,
        double Priority = 0, UsageLimit? Expiring = null, double Minutes = 0, UsageLimit? Short = null, DateTime? Until = null,
        double Work = 0, bool Measured = false, double PossiblePriority = 0, GlobalReset? Possible = null);

    // Compare the same provider window only. A changed reset, an increase, or too little
    // history (under a minute) falls back to even usage over the advertised length.
    // Without a length we need a measured rate. Without a reset we never project.
    private static double? Rate(AgentLimits read, UsageLimit window)
    {
        double? even = window.Minutes > 0 ? 100d / window.Minutes : null;
        if (read.Previous is not { } previous || (read.Read - previous.Read).TotalMinutes is not (>= 1 and var seen) ||
            previous.Limits.FirstOrDefault(l => l.Group == window.Group && l.Minutes == window.Minutes &&
                l.Resets == window.Resets) is not { } old || old.Left < window.Left) return even;
        var measured = (old.Left - window.Left) / seen;
        // A quiet moment says nothing about the days after it. Slow consumption only counts
        // once it was seen for a tenth of the time that it is projected over.
        return measured >= even || seen * 10 >= (window.Resets - read.Read)?.TotalMinutes ? measured : even;
    }

    // Every window has to cover the task. Within 15 minutes of its reset, budget only until then,
    // at least twice the even five-hour rate (as in FiveHourDemand). Never waive exhaustion.
    private static bool Covers(AgentLimits read, UsageLimit window, int demand, DateTime now) =>
        window.Left >= demand || (window.Resets - now)?.TotalMinutes is <= 15 and var minutes &&
            window.Left > LimitReset.ExhaustedThreshold && window.Left >= Math.Ceiling(minutes * Math.Max(200d / 300, Rate(read, window) ?? 0));

    // A default model may be chosen by the CLI. When its group is ambiguous, use
    // the lowest reported value conservatively and disclose that approximation.
    internal static Budget Remaining(AgentLimits read, string model, DateTime now, int demand = 0,
        GlobalReset? announced = null, IReadOnlyDictionary<UsageLimit, double>? costs = null, bool rank = true)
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
        var budget = new Budget(applicable.Min(l => l.Left), estimated);
        var missing = applicable.Where(l => !Covers(read, l, demand, now)).ToList();
        if (missing.Count > 0)
            return budget with { Short = missing.MinBy(l => l.Left), Until = missing.All(l => l.Resets != null) ? missing.Max(l => l.Resets) : null };
        if (!rank) return budget;
        // Costs are percentage points per comparable task on THIS account.
        // They already reflect its capacity. Keep the admission budget above,
        // including the short bridge to an actual reset, independent of ranking.
        double Cost(UsageLimit window) => costs != null && costs.TryGetValue(window, out var cost) && cost > 0 ? cost : Math.Max(1, demand);
        var work = applicable.Min(l => l.Left / Cost(l));
        budget = budget with { Work = work, Measured = applicable.Any(l => costs?.ContainsKey(l) == true) };
        foreach (var window in applicable)
        {
            var minutes = (window.Resets - now)?.TotalMinutes;
            var rate = Rate(read, window);
            if (minutes == null || rate == null) continue;
            // Leave other windows (especially weekly limits) a reserve of at least
            // 10% or the task budget. This only removes the preference, not eligibility.
            if (applicable.Any(other => other != window && other.Left < Math.Max(10, demand))) continue;

            // The burn rate includes all activity. It forecasts waste, never plan
            // size. Even an expiring window cannot spend more than its siblings allow.
            double Priority(DateTime at) => Math.Min(work, (window.Left - rate.Value * (at - read.Read).TotalMinutes) / Cost(window))
                / (at - now).TotalMinutes;
            var priority = Priority(window.Resets!.Value);
            if (priority > budget.Priority)
                budget = budget with { Priority = priority, Expiring = window, Minutes = minutes.Value };
            // A possible earlier reset can break a tie on confirmed waste only.
            // It never shortens the coverage check or changes a wait.
            if (announced != null && CodexAccounts.IsCodex(read.App) && announced.EarlierThan(window, now))
            {
                var possible = Priority(announced.At);
                if (possible > budget.PossiblePriority)
                    budget = budget with { PossiblePriority = possible, Possible = announced };
            }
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

    private sealed record Quota(string App, Budget Budget, string Problem, WorkEstimate? Estimate = null)
    {
        public bool Enough => Budget.Left > LimitReset.ExhaustedThreshold;
        public bool Unknown => Budget.Left == null;
    }

    private static string Describe(IEnumerable<Quota> results, Func<string, string> name) =>
        string.Concat(results.Where(r => r.Problem.Length > 0).Select(r => $" · {name(r.App)}: {r.Problem}"));

    private static Quota? Best(IEnumerable<Quota> results) => Ranked(results).FirstOrDefault();

    /// <summary>Those with enough quota, the best one first. What Skyreach chooses and what a card offers go by this one order.</summary>
    private static IEnumerable<Quota> Ranked(IEnumerable<Quota> results)
    {
        var eligible = results.Where(r => r.Enough).ToList();
        // Do not compare the consumption of a large turn to a small one just
        // because the two had the same workload hint.
        var samples = eligible.Select(r => r.Estimate).OfType<WorkEstimate>().ToList();
        var comparable = samples.Count >= 2 && samples.All(a => samples.All(b => Comparable(a.Tokens, b.Tokens)));
        return eligible.Select(r => comparable && r.Estimate is { } estimate ? r with { Budget = estimate.Budget } : r)
            .OrderByDescending(r => r.Budget.Priority).ThenByDescending(r => r.Budget.PossiblePriority)
            .ThenByDescending(r => r.Budget.Work).ThenByDescending(r => r.Budget.Left);
    }

    /// <summary>What an account has left, for the choice on a card.</summary>
    /// <param name="Left">In percent, of the window that has the least. Null when nobody knows, which does not mean that it is used up.</param>
    public sealed record AccountQuota(string App, double? Left, UsageLimit? Window = null, AgentLimits? Limits = null, GlobalReset? Announced = null)
    {
        public bool IsUsedUp => Left <= LimitReset.ExhaustedThreshold;
    }

    /// <summary>The accounts that a task could use, by the last readings and without asking anybody: those with enough quota as <see cref="Best"/>
    /// orders them, then those with less than the task may need, then the unknown ones, and last those that have none left.</summary>
    internal AccountQuota[] RankAccounts(string id, IEnumerable<string> apps)
    {
        var demand = 0;
        (string App, ModelChoice Choice)[] wanted;
        lock (_gate)
        {
            if (_tasks.FirstOrDefault(t => t.Id == id) is not { } task || UsageLimits == null) return [.. apps.Select(a => new AccountQuota(a, null))];
            demand = DemandOf(task);
            wanted = [.. apps.Select(a => (a, a == task.App ? Effective(task) : Choice(a)))];
        }
        var reader = UsageLimits;
        var now = reader.Now();
        var results = wanted.Select<(string App, ModelChoice Choice), (Quota Quota, AccountQuota Shown)>(w =>
        {
            if (reader.Known(w.App) is not { } rawRead) return (new(w.App, default, ""), new(w.App, null));
            var read = rawRead;
            // The numbers stay until the next ones are there, which takes a few seconds. A reset that has passed makes them unknown.
            if (read.Problem.Length == 0 && now - read.Read is var age && age >= UsageLimits.Fresh && age < UsageLimits.RefreshInterval + UsageLimits.Fresh) read = read with { Read = now };
            ModelRun? run = null;
            if (!w.Choice.IsDefault && _models.GetValueOrDefault(w.App)?.Models is { } models)
                try { run = models.Resolve(w.Choice, w.App); }
                catch (AgentError) { }
            var model = run?.Model ?? (AgentModels.Tier(w.Choice.Model) == null ? w.Choice.Model : "");
            var left = Remaining(read, model, now).Left;
            // What had nothing left before a failed reading has nothing until its reset.
            if (left == null && Remaining(Lasting(read, now), model, now).Left is <= LimitReset.ExhaustedThreshold and var none) left = none;
            return (Judge(reader, read, w.App, model, run, demand), new AccountQuota(w.App, left,
                read.ForModel(model).Limits.Where(l => l.Left == left).MaxBy(l => l.Resets), rawRead, AnnouncedReset?.Invoke(w.App, now)));
        }).ToList();
        var ranked = Ranked(results.Select(r => r.Quota)).Select(q => q.App).ToList();
        return [.. results.Select(r => r.Shown).OrderBy(s => s.IsUsedUp ? 3 : s.Left == null ? 2 : ranked.Contains(s.App) ? 0 : 1)
            .ThenBy(s => ranked.IndexOf(s.App)).ThenByDescending(s => s.Left)];
    }

    /// <summary>The windows of an old or failed reading that have not started again since.</summary>
    private static AgentLimits Lasting(AgentLimits read, DateTime now) => read with { Read = now, Problem = "", Limits = read.Limits.Where(l =>
        l.Resets > now || l.Resets == null && now - read.Read < UsageLimits.Fresh).ToArray() };

    private static string Reason(Budget budget)
    {
        var reason = budget.Expiring is { } window
            ? Localizer.T("Quota likely to go unused ({0}% left, resets in {1} min)", window.Left.ToString("0.#"), Math.Ceiling(budget.Minutes))
            : budget.Possible != null || budget.Measured
                ? Localizer.T("Remaining quota ({0}%)", budget.Left!.Value.ToString("0.#"))
                : Localizer.T("Most remaining quota ({0}%)", budget.Left!.Value.ToString("0.#"));
        if (budget.Measured) reason += " · " + Localizer.T("About {0} similar tasks left, based on measured usage", budget.Work.ToString("0.#"));
        if (budget.Possible is { } notice)
            reason += " · " + Localizer.T("Possible earlier global reset ({0} UTC, {1})", notice.At.ToString("MM-dd HH:mm"), notice.Url);
        return budget.Estimated ? reason + " · " + Localizer.T("Conservative estimate across model groups") : reason;
    }

    private enum QuotaRead { Proposal, Start, AfterWaitOrLimit }

    /// <summary>What the account itself has left for this task. Each one is read and remembered under its own name.</summary>
    /// <param name="choice">The model that the task would use there.</param>
    private async Task<Quota> QuotaAsync(UsageLimits reader, string app, string folder, int demand, ModelChoice choice, QuotaRead when, CancellationToken timeout, CancellationToken token)
    {
        var rejected = new Budget(0, false);
        if (Roster.CannotRun(app) || CodexAccounts.Of(app) is { } codexAccount && !CodexAccounts.CanConfigure(codexAccount))
            return new(app, rejected, Localizer.T("Unavailable"));
        if (_others.FirstOrDefault(o => o.App == app)?.CannotStart(folder) != null)
            return new(app, rejected, Localizer.T("Unavailable"));
        ModelRun? run = null;
        try
        {
            if (!choice.IsDefault)
            {
                var models = await ModelsAsync(app, false, timeout);
                run = models.Resolve(choice, AppName(app));
            }
            // Share a just-made proposal on immediate dispatch. A queue wait or refusal can invalidate even a very recent reading.
            var read = await (when switch
            {
                QuotaRead.Proposal => reader.ReadAsync(app),
                QuotaRead.Start => reader.RefreshAsync(app),
                _ => reader.ReadAsync(app, again: true)
            }).WaitAsync(timeout);
            if (read.Problem is UsageLimits.NotInstalled or UsageLimits.SignedOut) return new(app, rejected, Localizer.T("Unavailable"));
            return Judge(reader, read, app, run?.Model ?? "", run, demand);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(app, default, Localizer.T("Quota unknown")); }
        catch (Exception e) when (e is AgentError or ClaudeError or CodexAppServerException or IOException or System.ComponentModel.Win32Exception)
        {
            return new(app, rejected, Localizer.T("Unavailable"));
        }
    }

    /// <summary>What a reading says about one account and one task.</summary>
    private Quota Judge(UsageLimits reader, AgentLimits read, string app, string model, ModelRun? run, int demand)
    {
        var rejected = new Budget(0, false);
        var now = reader.Now();
        var announced = AnnouncedReset?.Invoke(app, now);
        var budget = Remaining(read, model, now, demand, announced);
        // A failed refresh cannot give a score. A previously depleted window
        // whose reset is still in the future can still rule out fallback.
        if (budget.Left == null && read.Limits.Count > 0 && Remaining(Lasting(read, now), model, now, demand) is { Short: not null } previous)
            return new(app, rejected with { Until = previous.Until }, Localizer.T("Last known quota insufficient"));
        if (budget.Short is { } window)
            return new(app, rejected with { Until = budget.Until }, window.Minutes == 300
                ? Localizer.T("5h quota {0}% below estimated {1}%", window.Left.ToString("0.#"), demand)
                : Localizer.T("Quota {0}% below estimated {1}%", window.Left.ToString("0.#"), demand));
        if (budget.Left <= LimitReset.ExhaustedThreshold) return new(app, rejected, Localizer.T("Quota exhausted"));
        var estimate = budget.Left != null && run is { Model.Length: > 0 }
            ? EstimateWork(reader, read, run, demand, now, announced) : null;
        return new(app, budget, budget.Left == null ? Localizer.T("Quota unknown") : "", estimate);
    }

    private const string SetupNeeded = "Set up an agent and sign in before sending a task.";

    // Admission uses evidence we already have. A real refusal still goes through normal reset handling.
    private string? DirectProblem(string app, ModelChoice choice, bool queued = false)
    {
        if (WrongApp(app) is { } wrong) return wrong.Text;
        if (Roster.CannotRun(app) || CodexAccounts.Of(app) is { } account && !CodexAccounts.CanConfigure(account))
            return Localizer.T("Unavailable");
        if (UsageLimits is not { } reader || reader.Known(app) is not { } read) return null;
        var now = reader.Now();
        if (read.Problem is UsageLimits.NotInstalled or UsageLimits.SignedOut && now - read.Read < UsageLimits.Fresh)
            return Localizer.T(read.Problem);
        var model = choice.Model;
        if (AgentModels.Tier(model) != null)
        {
            try { model = _models.GetValueOrDefault(app)?.Models?.Resolve(choice, app).Model ?? ""; }
            catch (AgentError error) { return error.Message; }
        }
        var budget = Remaining(Lasting(read, now), model, now, rank: false);
        if (budget.Left is not <= LimitReset.ExhaustedThreshold) return null;
        // A queued task must enter the normal reset handler in every display language.
        return queued ? "Usage limit reached." : Localizer.T("Quota exhausted");
    }

    private async Task<(string App, string Reason)> SelectAgentAsync(string folder, int demand, ModelChoice? overrides, CancellationToken token)
    {
        await InitialDiscovery.WaitAsync(token);
        var roster = Roster;
        if (roster.Empty) return ("", Localizer.T(SetupNeeded));
        if (roster.Only is { } only)
        {
            if (only == Dsh.DshBackend.Id && ChatApp != only) return ("", Localizer.T("No eligible agent. Nothing was sent."));
            var problem = DirectProblem(only, Merge(Choice(only), overrides ?? new()));
            return problem == null ? (only, "") : ("", problem);
        }
        if (!PreferQuota || UsageLimits is not { } reader) return (await LastAppAsync(folder, token), "");
        var candidates = AutomaticApps();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(LimitsLookupTimeout);

        var results = await Task.WhenAll(candidates.Select(app => QuotaAsync(reader, app, folder, demand, Merge(Choice(app), overrides ?? new()), QuotaRead.Proposal, timeout.Token, token)));
        token.ThrowIfCancellationRequested();
        if (Roster != roster) return await SelectAgentAsync(folder, demand, overrides, token);
        var details = Describe(results, AppName);
        if (Best(results) is { } best) return (best.App, Reason(best.Budget) + details);
        if (results.All(r => !r.Unknown)) return ("", Localizer.T("No eligible agent. Nothing was sent.") + details);
        var unknown = results.Where(r => r.Unknown).ToList();
        var fallback = unknown.Count == 1 ? unknown[0].App : await LastAppAsync(folder, token);
        return (unknown.Any(r => r.App == fallback) ? fallback : unknown[0].App, Localizer.T("Fallback because fresh quota is unavailable") + details);
    }
}

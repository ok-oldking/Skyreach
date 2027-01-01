namespace Skyreach.Core.Chat;

public sealed partial class AgentTasks
{
    private sealed record WorkEstimate(TokenUse Tokens, Budget Budget);

    // Keep input, cache hits and output separate. A similar total alone could
    // mean a very different amount of work. Allow a quarter's variation.
    private static bool Comparable(TokenUse a, TokenUse b)
    {
        static bool Close(long x, long y) => Math.Max(x, y) <= 1.25 * Math.Min(x, y);
        return Close(a.Input, b.Input) && Close(a.Cached, b.Cached) && Close(a.Output, b.Output);
    }

    // The meters include other applications. Require two isolated completed
    // turns with matching workload, model and effort and consistent consumption.
    // Only readings already taken in this process can bracket a turn.
    private WorkEstimate? EstimateWork(UsageLimits reader, AgentLimits read, ModelRun run, int demand, DateTime now, GlobalReset? announced)
    {
        var history = reader.Recent(read.App);
        if (history.Length < 3 || history[^1].Ended != read.Read) return null;
        var turns = new List<(TokenUse Tokens, int Start, int End)>();
        lock (_gate)
        {
            var active = _tasks.Where(t => t.App == read.App && t.Began != null &&
                (t.EndedAt == null || t.EndedAt >= history[0].Ended)).ToList();
            foreach (var task in active)
            {
                if (task is not { Ended: "completed", Delivery: Delivery.Active, EndedAt: { } end, Began: { } start,
                        Tokens: { AtLeast: false, Output: > 0 } tokens, ResumeCount: 0, Followed: false, Earlier: null,
                        Development: not null, Added.Count: 0, Run: { } prior } ||
                    prior.Model != run.Model || prior.Effort != run.Effort || DemandOf(task) != demand ||
                    task.Actual is { } actual && (actual.Model != run.Model || actual.Effort.Length > 0 && actual.Effort != run.Effort)) continue;
                var before = Array.FindLastIndex(history, h => h.Ended <= start);
                var after = Array.FindIndex(history, h => h.Started >= end);
                if (before < 0 || after <= before || start - history[before].Started >= UsageLimits.Fresh ||
                    history[after].Ended - end >= UsageLimits.Fresh) continue;
                if (active.Any(t => t != task && t.Began < history[after].Ended &&
                    (t.EndedAt == null || t.EndedAt > history[before].Started))) continue;
                turns.Add((tokens, before, after));
            }
        }
        if (turns.Count < 2) return null;
        // Creation order need not be execution order in a queue.
        var last = turns.MaxBy(t => t.End);
        var previous = turns.Where(t => t.End <= last.Start && Comparable(t.Tokens, last.Tokens)).OrderBy(t => t.End).LastOrDefault();
        if (previous.Tokens == null) return null;

        var costs = new Dictionary<UsageLimit, double>();
        foreach (var window in read.Limits)
        {
            // A reset, a refill, an ambiguous bucket or a missing reading breaks
            // the series. Never transfer the five-hour cost to a weekly limit.
            if (window.Resets == null || window.Minutes <= 0) continue;
            var left = new double[history.Length];
            var i = previous.Start;
            for (; i < history.Length; i++)
            {
                if (history[i].Limits.Where(l => l.Minutes == window.Minutes && l.Group == window.Group &&
                    l.Resets == window.Resets).ToArray() is not [var limit] ||
                    i > previous.Start && limit.Left > left[i - 1]) break;
                left[i] = limit.Left;
            }
            if (i != history.Length) continue;
            var a = left[previous.Start] - left[previous.End];
            var b = left[last.Start] - left[last.End];
            // Ignore sub-point noise and disagreeing samples. Use the larger
            // cost so rounding does not inflate the estimate.
            if (Math.Min(a, b) >= 1 && Math.Max(a, b) <= 1.25 * Math.Min(a, b)) costs[window] = Math.Max(a, b);
        }
        if (costs.Count == 0) return null;
        var budget = Remaining(read, run.Model, now, demand, announced, costs);
        return budget.Measured ? new(last.Tokens, budget) : null;
    }
}

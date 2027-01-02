namespace Skyreach.Core.Chat;

/// <summary>One entry per account, independent of remaining quota, project permissions and model compatibility.
/// An inconclusive setup check cannot rule out an alternative. Before discovery keep the full catalog.</summary>
internal sealed class AgentRoster
{
    internal static readonly AgentRoster Undiscovered = new(null);
    private readonly (string App, AgentReadiness State)[]? _apps;
    private AgentRoster((string App, AgentReadiness State)[]? apps) => _apps = apps;

    internal static AgentRoster From(IEnumerable<(string App, AgentReadiness State)> checks) =>
        new([.. checks.Where(c => c.State is not (AgentReadiness.Missing or AgentReadiness.SignedOut))
            .DistinctBy(c => c.App)]);

    internal bool Empty => _apps is [];
    internal bool Multiple => _apps == null || _apps.Length > 1;
    internal string? Only => _apps is [var account] ? account.App : null;
    internal bool CannotRun(string app) => _apps?.Any(c => c.App == app && c.State is AgentReadiness.TooOld or AgentReadiness.Unusable) == true;
    internal bool Includes(string app) => _apps == null || _apps.Any(c => c.App == app);
    internal bool SameAs(AgentRoster other) => _apps == other._apps || _apps != null && other._apps != null && _apps.SequenceEqual(other._apps);
}

public sealed partial class AgentTasks
{
    private volatile AgentRoster _roster = AgentRoster.Undiscovered;
    internal AgentRoster Roster => _roster;
    internal Task InitialDiscovery { get; set; } = Task.CompletedTask;
    internal event Action? AccountsChanged;

    internal void UpdateAccounts(AgentRoster roster)
    {
        if (_roster.SameAs(roster)) return;
        _roster = roster;
        AccountsChanged?.Invoke();
        Changed?.Invoke();
    }

    private IEnumerable<string> ConfiguredApps() =>
        CodexAccounts.All.Select(a => a.App).Concat(_others.Select(o => o.App)).Where(Roster.Includes).Distinct();

    // DeepSeek Harness may bill a task and requires an explicit assignment.
    private IEnumerable<string> AutomaticApps() => ConfiguredApps().Where(a => IsCodex(a) || UsageLimits.ReportsUsage(a));
}

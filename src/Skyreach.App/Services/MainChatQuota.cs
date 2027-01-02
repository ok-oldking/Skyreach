using System.Text.RegularExpressions;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;

namespace Skyreach.App.Services;

/// <summary>Only the main conversation. Never rebalance a working chat when another account resets.</summary>
internal sealed partial class MainChatQuota(AppHost host)
{
    internal IReadOnlyList<ChatProvider> Providers { get; init; } = ChatProviders.All;
    internal Func<string, CancellationToken, Task<AgentModels>> Models { get; init; } =
        (app, token) => host.Agents.ModelsAsync(app, false, token);

    // A provider can refuse a turn before the next usage reading reflects it.
    private readonly Dictionary<string, DateTime> _refused = [];
    private readonly HashSet<string> _tried = [];

    internal void BeginMessage() => _tried.Clear();

    // IsLimit also covers temporary throttling (e.g. a bare 429), which must not authorize billing.
    [GeneratedRegex(@"hit your (\S+ )?limit\b|(reached|exceeded) (your |the )?(usage|session|weekly|daily|hourly|hour) limit\b|" +
        @"(usage|session|weekly|daily|hourly|hour) limit (has been )?(reached|exceeded|exhausted)|" +
        @"Claude Code usage limit\.|out of (\S+ )?(usage|credits)|credit balance is too low|quota (is |has been )?(reached|exceeded|exhausted|depleted|resets|will reset)|" +
        @"exceeded (your |the )?(current )?quota|insufficient quota", RegexOptions.IgnoreCase)]
    private static partial Regex Exhausted();

    internal bool Blocked(string model, string? error)
    {
        var app = host.Provider.App;
        var now = host.Limits.Now();
        if (error != null)
        {
            var message = error.Replace('_', ' ');
            if (!UserErrors.IsLimit(message)) return false;
            if (!message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) && Exhausted().IsMatch(message))
                _refused[app] = now;
        }
        return RecentlyRefused(app) || Remaining(host.Limits.Known(app), model, now) == 0;
    }

    private bool RecentlyRefused(string app) =>
        _refused.TryGetValue(app, out var at) && host.Limits.Now() - at < UsageLimits.Fresh &&
        !(host.Limits.Known(app) is { Problem.Length: 0 } read && read.Read > at);

    internal static double? Remaining(AgentLimits? read, string model, DateTime now)
    {
        if (read == null || read.Limits.Any(l => !(l.Left is >= 0 and <= 100))) return null;
        var budget = AgentTasks.Remaining(read, model, now, rank: false);
        // An unrelated model's empty window is not proof that the active model is blocked.
        if (budget.Estimated && budget.Left == 0 && !read.Limits.Any(l => l.Group.Length == 0 && l.Left == 0))
            return null;
        return budget.Left;
    }

    internal static bool Billed(ChatProvider provider) =>
        CodexAccounts.Of(provider.App) is { Id: "zhongzhuan", ReportsUsage: false };

    private bool Configured(ChatProvider provider) =>
        host.Agents.Roster.Includes(provider.App) && !host.Agents.Roster.CannotRun(provider.App);

    internal bool HasAlternative => Providers.Any(p => p.App != host.Provider.App && Configured(p));

    internal async Task<ChatProvider?> NextAsync(bool audio, CancellationToken stop)
    {
        try { await host.Agents.InitialDiscovery.WaitAsync(stop); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
        if (!HasAlternative) return null;
        _tried.Add(host.Provider.App);
        var candidates = Providers.Where(p => Configured(p) && !_tried.Contains(p.App) && !RecentlyRefused(p.App)
            && !ClaudeAccounts.IsSecondary(p.App)
            && !(audio && ClaudeAccounts.IsClaude(p.App)) && (CodexAccounts.Of(p.App) is not { } account || CodexAccounts.CanConfigure(account))).ToList();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(AgentTasks.LimitsLookupTimeout);
        var token = timeout.Token;

        async Task<string?> Model(ChatProvider provider)
        {
            var choice = provider.SavedModel?.Invoke(host.Settings) ?? new();
            if (choice.IsDefault && !Billed(provider)) return "";
            try
            {
                // Query the actual Codex home. The setup wizard's login check uses the default account.
                var models = await Models(provider.App, token).WaitAsync(token);
                return models.Resolve(choice, provider.Name).Model;
            }
            catch (Exception error)
            {
                Log.Warning($"Could not check the main chat model for {provider.App} ({error.GetType().Name}).");
                return null;
            }
        }

        async Task<(ChatProvider Provider, double? Left)> Check(ChatProvider provider)
        {
            AgentLimits read;
            try { read = await host.Limits.ReadAsync(provider.App).WaitAsync(token); }
            catch (OperationCanceledException) { return (provider, null); }
            if (read.Problem is UsageLimits.NotInstalled or UsageLimits.SignedOut)
                return (provider, 0);
            if (read.Problem.Length > 0) return (provider, null);
            var model = await Model(provider);
            return (provider, model == null ? null : Remaining(read, model, host.Limits.Now()));
        }

        // In panel order, take the first confirmed subscription. A failed or ambiguous reading
        // is not permission to spend money. Only the explicitly allowed relay can be billed.
        var checks = candidates.Where(p => UsageLimits.ReportsUsage(p.App)).Select(Check).ToArray();
        var unknown = false;
        foreach (var check in checks)
        {
            var (provider, left) = await check;
            if (stop.IsCancellationRequested) return null;
            if (left > 0 && Configured(provider))
            {
                timeout.Cancel();
                return provider;
            }
            unknown |= left == null;
        }
        if (unknown || candidates.FirstOrDefault(Billed) is not { } relay) return null;
        return await Model(relay) != null && Configured(relay) ? relay : null;
    }
}

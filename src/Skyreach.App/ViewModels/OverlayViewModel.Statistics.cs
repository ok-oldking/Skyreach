using CommunityToolkit.Mvvm.ComponentModel;
using Skyreach.Core.Chat;
using Skyreach.Core;
using Skyreach.Core.Configuration;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>One line in the tip of a ring.</summary>
/// <param name="Cost">What it would cost at API prices, or "".</param>
public sealed record UsageFact(string Label, string Value, string Cost = "");

/// <summary>What the tip of a ring says above the limits of the account: about one task, or about the whole conversation.</summary>
public sealed record UsageFacts(string Title, IReadOnlyList<UsageFact> Items, string Note)
{
    /// <summary>For screen readers.</summary>
    public string Text => string.Join("\n", [Title, .. Items.Select(i => $"{i.Label}: {i.Value} {i.Cost}".TrimEnd()), Note]);
}

/// <summary>What the conversation used and how long it was active. API readings are independent of historical token and cost totals.</summary>
public sealed partial class OverlayViewModel
{
    private static readonly TimeSpan StatsEvery = TimeSpan.FromSeconds(10);
    private readonly ChatLog _log = new(AppPaths.ConfigDirectory, DateTime.UtcNow);
    private readonly ChatUseReader _chatUses = new();
    /// <summary>Tests replace it. It gets the agent and the chat, and comes from another thread.</summary>
    internal Func<string, string, ChatUse?>? ReadChatUse { get; set; }
    /// <summary>The ID that the agent gave the open chat, or "" while it has none.</summary>
    private string _chatId = "";
    private readonly List<ActiveSpan> _unnamed = [];
    private DateTime? _activeSince;
    private ChatUse? _chatUse;
    private ApiUsage? _chatUsage;

    internal void ReportUsage(string chat, ApiUsage usage, string? boundary)
    {
        if (chat != _chatId || chat.Length == 0 || _compacting) return;
        _chatUsage = usage;
        if (boundary == null) Lines.Report(_host.Provider.App, chat, usage);
        if (boundary != null) Lines.Compact(_host.Provider.App, chat, boundary);
        if (!_factsAreMadeUp) ShowChatFacts(DateTime.UtcNow);
    }

    internal static UsageFacts WithUsage(UsageFacts facts, ApiUsage? usage, bool main = false)
    {
        if (usage == null) return facts;
        List<UsageFact> items = [.. facts.Items];
        if (usage.Context is { } context)
            items.Add(new(T("Context tokens"), usage.Window is { } window ? $"{context:N0} / {window:N0}" : $"{context:N0}"));
        if (usage.Average is { } average)
            items.Add(new(T(main ? "Session average cache hit" : "Task average cache hit"), $"{average * 100:0.##}%"));
        if (usage.CacheHit is { } hit) items.Add(new(T("Last request cache hit"), $"{hit * 100:0.##}%"));
        if (usage.Compactions is { } count) items.Add(new(T("Compactions"), count.ToString()));
        return facts with { Items = items };
    }
    private DateTime _chatUseAsked;
    private bool _readingChatUse, _factsAreMadeUp;

    [ObservableProperty] private UsageFacts? _chatFacts;
    /// <summary>For the card of a task that ended.</summary>
    public Func<TaskReport, UsageFacts?> ReportFacts => report => WithUsage(report.IsHere ? TaskFacts(null, T(CountsHere), ended: true) : TaskFacts(_log.TokensOf(report.Id) ?? MadeUpTokens?.Invoke(report),
        _log.Knows(report.Id) ? T("{0} did not tell how many tokens this task used.", report.App) : T("This task is from before Skyreach kept its count."), ended: true), report.IsHere ? null : _host.Agents.UsageOf(report.Id) ?? _log.FinalUsageOf(report.Id)) with { Title = TaskHeading(OnlyAccountName == report.App ? "" : report.App, report.Model, AgentModelPicker.Level(report.Effort)) };

    internal static string TaskHeading(params string[] fields) => string.Join(" · ", fields.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.CurrentCultureIgnoreCase));

    private const string CountsHere = "The conversation did this task, so its tokens are counted there.";

    private string ChatKey => _chatId.Length == 0 ? "" : KeyOf(_chatId);
    private string KeyOf(string chat) => _host.Provider.App + ":" + chat;

    internal void OnChatNamed(string id)
    {
        if (id == _chatId) return;
        _chatId = id;
        _chatUsage = null;
        if (!_factsAreMadeUp) ChatFacts = null;
        (_chatUse, _chatUseAsked) = (null, default);
        foreach (var span in _unnamed) _log.Active(ChatKey, span);
        _unnamed.Clear();
        NameLine();
        if (_unnamedHuman is { } sent) Lines.Use(_host.Provider.App, _chatId, sent);
        _unnamedHuman = null;
        SaveEarlierMessages();
        ShowEarlierMessages();
        RestoreResults();
    }

    internal void OnChatLeft()
    {
        _unnamedHuman = null;
        _chatId = "";
        _chatUsage = null;
        (_chatUse, _chatUseAsked, _activeSince) = (null, default, null);
        _unnamed.Clear();
        if (!_factsAreMadeUp) ChatFacts = null;
    }

    /// <summary>Once a second.</summary>
    internal void TickStatistics(DateTime now)
    {
        if (!UserIsTalking && !IsBusy) _activeSince = null;
        else
        {
            if (_activeSince is { } since && since < now)
            {
                if (_chatId.Length > 0) _log.Active(ChatKey, new(since, now));
                else _unnamed.Add(new(since, now));
            }
            _activeSince = now;
        }
        if (_factsAreMadeUp || !IsExpanded || !OverlayShown) return;
        if (_chatId.Length > 0 && !_readingChatUse && now - _chatUseAsked >= StatsEvery) _ = ReadChatUseAsync(now);
        ShowChatFacts(now);
    }

    private async Task ReadChatUseAsync(DateTime now)
    {
        var (app, id, read) = (_host.Provider.App, _chatId, ReadChatUse ?? _chatUses.Read);
        (_readingChatUse, _chatUseAsked) = (true, now);
        ChatUse? use = null;
        try { use = await Task.Run(() => read(app, id)); }
        catch (Exception error) { Log.Warning($"Could not read what the chat used ({error.GetType().Name})."); }
        finally { _readingChatUse = false; }
        if (id != _chatId || app != _host.Provider.App) return;
        _chatUse = use ?? _chatUse;
        if (!_factsAreMadeUp) ShowChatFacts(DateTime.UtcNow);
    }

    private void ShowChatFacts(DateTime now)
    {
        if (_chatId.Length == 0)
        {
            ChatFacts = null;
            return;
        }
        var reported = History.Select(m => m.Task).Append(PromptTask).OfType<TaskReport>().Where(r => !r.IsHere).Select(r => r.Id).Where(id => id.Length > 0);
        var facts = Facts(_log.Stats((_chatUse?.Ids ?? [_chatId]).Append(_chatId).Distinct().Select(KeyOf).ToList(), _chatUse, reported, now));
        var part = Lines.Get(_line)?.Parts.LastOrDefault(p => p.App == _host.Provider.App && p.Chat == _chatId);
        facts = WithUsage(facts, (_chatUsage ?? new()) with
        {
            Compactions = part?.CompactionIds?.Length,
            Average = part?.AwaitingUsage == false ? part.Cache?.Average : null,
            CacheHit = part != null ? part.LastHit : _chatUsage?.CacheHit
        }, main: true);
        // Nothing moves in an open tip unless a number changed.
        if (facts.Text != ChatFacts?.Text) ChatFacts = facts;
    }

    internal static UsageFacts Facts(ChatStats stats)
    {
        // When there are two counts, show the exact integers so rounded k/M values cannot disagree.
        UsageFact Row(string label, TokenUse? use, bool incomplete = false)
        {
            if (use == null) return new(label, "–");
            var count = stats.Tasks == null ? Short(use.Total) : use.Total.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
            return new(label, (use.AtLeast || incomplete ? "≥" : "") + count, Cost(use));
        }
        var unknown = stats.Missing || stats.UncountedTasks;
        List<UsageFact> items = [
            Row(T("Total tokens"), stats.Tokens),
            Row(T("Chat tokens"), stats.Chat),
            stats.Tasks == null && !unknown ? new(T("Task tokens"), "0") : Row(T("Task tokens"), stats.Tasks, unknown)
        ];
        items.Add(new(T("Active time"), (stats.Missing ? "≥" : "") + Duration(stats.Active)));
        // Without a part of the tokens and of the time, the rate is only close.
        items.Add(new(T("Tokens per hour"), stats.PerHour is { } rate ? (stats.Tokens!.AtLeast ? "≈" : "") + Short(rate) : "–", stats.CostPerHour is { } cost ? Dollars(cost) : ""));
        var note = T("Active time is speaking, replies and running tasks, with breaks of up to {0} minutes.", (int)ActiveTime.Bridge.TotalMinutes);
        if (stats.Tokens is { } use) note = Parts(use) + "\n" + CostNote(use) + "\n" + note;
        if (stats.Missing) note += "\n" + T("Some tasks are from before Skyreach kept their count.");
        return new(T("This conversation"), items, note);
    }

    private static string Parts(TokenUse use) => T("{0} new input · {1} from cache · {2} output", Short(use.Input), Short(use.Cached), Short(use.Output));

    private static string CostNote(TokenUse use) => use.Cost == null ? T("Cost unknown: the model or its API price is not known.")
        : use.CostAtLeast ? T("Estimated at API prices, not what your subscription charges. A part has no known price.") : T("Estimated at API prices, not what your subscription charges.");

    private static string Duration(TimeSpan time) => time.TotalMinutes < 1 ? T("under 1 min") : time.TotalHours < 1 ? T("{0} min", (int)time.TotalMinutes) : T("{0} h {1} min", (int)time.TotalHours, time.Minutes);

    /// <param name="unknown">Why there is no number.</param>
    private static UsageFacts TaskFacts(TokenUse? use, string unknown, bool ended)
    {
        var (number, tip) = use == null ? (TaskItem.NoTokens, unknown) : Tokens(use, ended);
        // While it runs, the model of a call may not be known yet.
        if (use != null && (ended || use.Cost != null)) tip += "\n" + CostNote(use);
        return new("", [new(T("Tokens used"), number, use == null ? "" : Cost(use))], tip);
    }

    /// <summary>For the snapshots.</summary>
    internal void ShowMadeUpFacts(ChatStats? stats)
    {
        _factsAreMadeUp = stats != null;
        ChatFacts = stats == null ? null : Facts(stats);
    }
    internal Func<TaskReport, TokenUse?>? MadeUpTokens { get; set; }
}

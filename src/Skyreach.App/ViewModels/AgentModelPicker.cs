using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using Skyreach.Core.Chat.Dsh;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>
/// The model and thinking level of one agent, for Skyreach's own chat and for tasks. The agent's own list decides what can be picked. What was saved stays saved and visible, also
/// when the list no longer has it: only the user changes it. The one for side chats (<paramref name="side"/>) is a wish: without that model, they use another one.
/// </summary>
public sealed partial class AgentModelPicker(string app, string name, AgentTasks agents, Func<ModelChoice> saved, Action<ModelChoice> save, bool side = false, bool draft = false) : ObservableObject
{
    public string ModelLabel => side ? T("Model for side chats") : T("Model for {0}", name);
    public string EffortLabel => side ? T("Thinking level for side chats") : T("Thinking level for {0}", name);
    [ObservableProperty] private IReadOnlyList<Choice> _models = [];
    [ObservableProperty] private Choice? _model;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasEfforts))] private IReadOnlyList<Choice> _efforts = [];
    [ObservableProperty] private Choice? _effort;
    /// <summary>The one for side chats shows the list of the picker above it, which reads it again for both.</summary>
    public bool ShowRefresh { get; init; } = !side;
    public bool HasEfforts => Efforts.Count > 1;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _failed;

    private AgentModels? _list;
    private bool IsDsh => app == DshBackend.Id;
    private string _error = "";
    private bool _active, _showing, _unread;
    private string _dropped = "";

    public void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (active)
        {
            agents.ModelsRead += OnModelsRead;
            Show();
            _ = LoadAsync(refresh: !side);
        }
        else agents.ModelsRead -= OnModelsRead;
    }

    /// <summary>A task may have found a new version meanwhile.</summary>
    private void OnModelsRead(string from, AgentModels models)
    {
        if (from == app) Dispatcher.UIThread.Post(() => Take(models));
    }

    private void Take(AgentModels models)
    {
        (_list, _unread, _error) = (models, false, "");
        Show();
    }

    [RelayCommand]
    public Task RefreshAsync() => LoadAsync(true);

    internal async Task LoadAsync(bool refresh = false)
    {
        if (Busy) return;
        Busy = true;
        Show();
        try { Take(await Task.Run(() => agents.ModelsAsync(app, refresh, CancellationToken.None))); }
        catch (Exception error)
        {
            Log.Warning($"Could not read the models of {app} ({error.GetType().Name}).");
            if (IsDsh)
            {
                _list = null;
                _error = DshCli.Error(error);
            }
            _unread = true;
        }
        finally
        {
            Busy = false;
            Show();
        }
    }

    internal static string Level(string effort) => effort switch
    {
        "low" => T("Low"), "medium" => T("Medium"), "high" => T("High"), "xhigh" => T("Extra high"), "max" => T("Maximum"), "ultra" => T("Ultra"), _ => effort
    };

    internal static string TierName(string tier) => tier switch
    {
        AgentModels.Flagship => T("Flagship"), AgentModels.Balanced => T("Balanced"), AgentModels.Economy => T("Economy"), _ => tier
    };

    /// <summary>An option of the main chat's model menu.</summary>
    internal static string Title(ModelOption option) => AgentModels.Tier(option.Id) is { } tier
        ? option.Available ? T("{0}: {1}", TierName(tier), option.Label) : T("{0}: not available", TierName(tier))
        : option.Id.Length == 0 && option.Label.Length == 0 ? T("Default") : option.Available ? option.Label : T("{0} (not available)", option.Label);

    /// <summary>What can really be chosen now with the levels of each, for a phone. Without the entries that only tell that something is missing.</summary>
    internal IReadOnlyList<(string Id, string Name, IReadOnlyList<string> Efforts)> Offered => _list is not { } list ? [] :
        Models.Where(m => m.Value.Length == 0 ? list.DefaultAvailable : list.Find(m.Value) != null)
            .Select(m => (m.Value, m.Label, (IReadOnlyList<string>)[.. list.Find(m.Value)?.NeedsEffort == true ? Array.Empty<string>() : [""], .. list.Efforts(m.Value) ?? []])).ToList();

    private string Label(string tier) => _list == null ? TierName(tier)
        : _list.Tiers.TryGetValue(tier, out var model) ? T("{0}: {1}", TierName(tier), model.Name) : T("{0}: not available", TierName(tier));

    /// <summary>Show the saved choice with the current list and in the current language.</summary>
    public void Show()
    {
        var choice = saved();
        _showing = true;
        OnPropertyChanged(nameof(ModelLabel));
        OnPropertyChanged(nameof(EffortLabel));
        try
        {
            var models = new List<Choice>();
            if (!side && (!IsDsh || _list?.DefaultAvailable == true)) models.Add(new("", T("Default")));
            if (!IsDsh) models.AddRange(AgentModels.TierNames.Select(t => new Choice(AgentModels.OfTier(t), Label(t))));
            models.AddRange((_list?.Models ?? []).Select(m => new Choice(m.Id, m.Name)));
            if (!IsDsh && models.All(m => m.Value != choice.Model)) models.Add(new(choice.Model, _list == null ? choice.Model : T("{0} (not available)", choice.Model)));
            Models = models;
            Model = models.FirstOrDefault(m => m.Value == choice.Model);

            var selected = _list?.Find(choice.Model);
            var fitting = _list?.Efforts(choice.Model);
            var fallback = side && !IsDsh && selected != null ? AgentModels.SideEffort(selected, choice.Effort) : choice.Effort;
            var efforts = new List<Choice>();
            // Where each level is a model of its own, there may be no default level.
            if ((!side || IsDsh) && (selected?.NeedsEffort != true || choice.Effort.Length == 0)) efforts.Add(new("", T("Default")));
            efforts.AddRange((fitting ?? []).Select(e => new Choice(e, Level(e))));
            if (!IsDsh && efforts.All(e => e.Value != fallback)) efforts.Add(new(fallback, fallback.Length == 0 ? T("No thinking level")
                : _list == null ? Level(fallback) : T("{0} (not available)", Level(fallback))));
            Efforts = efforts;
            Effort = efforts.FirstOrDefault(e => e.Value == fallback) ?? efforts[0];

            var missing = _list != null && (choice.Model.Length > 0 ? selected == null : !_list.DefaultAvailable);
            var unfit = _list != null && !missing && (choice.Effort.Length > 0 && !fitting!.Contains(choice.Effort) || choice.Effort.Length == 0 && _list.Find(choice.Model)?.NeedsEffort == true);
            Failed = _unread || missing || unfit;
            // Why the list is missing is told once, by the picker above it.
            Status = side && _list == null ? ""
                : Busy && _list == null ? T("Loading models…")
                : _error.Length > 0 ? T(_error)
                : IsDsh && (missing || unfit) ? T(DshCli.Model)
                : draft && (missing || unfit) ? T("{0} (not available)", missing ? choice.Model : Effort.Label)
                : unfit && side ? T("{0} does not support {1}. Side chats use {2} instead.", selected!.Name, Level(choice.Effort), Effort.Label)
                : missing && side ? T("{0} does not offer this choice now. Side chats use what {0} is set to until it does.", name)
                : missing ? T("{0} does not offer this choice now. It gets no messages or tasks until you pick another one.", name)
                : unfit ? T("This model does not have the chosen thinking level. The agent gets no messages or tasks until you pick another one.")
                : _unread && !ShowRefresh ? T("Could not read the models of {0}. Check that it is installed and signed in.", name)
                : _unread ? T("Could not read the models of {0}. Check that it is installed and signed in, then refresh.", name)
                : _dropped.Length > 0 ? T("This model does not have the level {0}, so the level is now {1}.", Level(_dropped), Effort.Label) : "";
        }
        finally { _showing = false; }
    }

    partial void OnModelChanged(Choice? value)
    {
        if (_showing || value == null) return;
        var effort = saved().Effort;
        _dropped = "";
        if (_list?.Efforts(value.Value) is { } fitting)
        {
            if (side && !IsDsh && _list.Find(value.Value) is { } model)
            {
                var next = AgentModels.SideEffort(model, effort);
                if (effort != next) _dropped = effort;
                effort = next;
            }
            else if (effort.Length > 0 && !fitting.Contains(effort)) (_dropped, effort) = (effort, "");
            if (effort.Length == 0 && _list.Find(value.Value)?.NeedsEffort == true) effort = fitting.Contains("medium") ? "medium" : fitting[0];
        }
        Save(new(value.Value, effort));
    }

    partial void OnEffortChanged(Choice? value)
    {
        if (_showing || value == null) return;
        _dropped = "";
        Save(new(saved().Model, value.Value));
    }

    private void Save(ModelChoice choice)
    {
        save(choice);
        // Not inside the box's own change.
        Dispatcher.UIThread.Post(Show);
    }
}

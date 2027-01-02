using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>One past run in the history of a schedule.</summary>
public sealed record ScheduleRunItem(string Title, string Text, bool HasFailed);

public sealed partial class ScheduleDay(DayOfWeek day, bool isOn) : ObservableObject
{
    public DayOfWeek Day { get; } = day;
    public string Label { get; } = OverlayViewModel.Culture.DateTimeFormat.GetAbbreviatedDayName(day);
    [ObservableProperty] private bool _isOn = isOn;
}

/// <summary>One schedule in the settings. It is updated in place, so an open history or editor stays.</summary>
public sealed partial class ScheduleItem(string id) : ObservableObject
{
    public string Id { get; } = id;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _timing = "";
    [ObservableProperty] private string _target = "";
    [ObservableProperty] private string _next = "";
    [ObservableProperty] private string _last = "";
    [ObservableProperty] private string _problem = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PauseLabel))] private bool _isPaused;
    [ObservableProperty] private bool _canRun;
    [ObservableProperty] private bool _isLate;
    [ObservableProperty] private bool _confirmsDelete;
    [ObservableProperty] private IReadOnlyList<ScheduleRunItem> _runs = [];
    [ObservableProperty] private ScheduleEditor? _editor;
    public string PauseLabel => IsPaused ? T("Resume") : T("Pause");
}

/// <summary>The fields of a schedule while the user edits it. Its target is changed in the chat, which can look for one.</summary>
public sealed partial class ScheduleEditor : ObservableObject
{
    internal ScheduleEditor(TaskSchedule schedule)
    {
        Schedule = schedule;
        _agent = Agents.FirstOrDefault(a => a.Value == schedule.App) ?? Agents[0];
        (_name, _instructions, _time) = (schedule.Name, schedule.Instructions, schedule.Time.ToString("HH:mm", CultureInfo.InvariantCulture));
        _kind = Kinds.First(k => k.Value == schedule.Kind.ToString());
        _leftOpen = LeftOpens.First(k => k.Value == schedule.LeftOpen.ToString());
        _late = Policies.First(k => k.Value == schedule.Late.ToString());
        (_every, _grace, _catchUp) = (schedule.EveryMinutes > 0 ? schedule.EveryMinutes : 60, schedule.GraceMinutes > 0 ? schedule.GraceMinutes : 60, schedule.CatchUpMinutes / 60);
        var first = OverlayViewModel.Culture.DateTimeFormat.FirstDayOfWeek;
        Days = Enumerable.Range(0, 7).Select(i => (DayOfWeek)(((int)first + i) % 7)).Select(d => new ScheduleDay(d, schedule.Days.Contains(d))).ToList();
    }

    internal TaskSchedule Schedule { get; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanChooseAgent))]
    private bool _singleAgent;
    public bool CanChooseAgent => !SingleAgent && !Schedule.IsMain && Schedule.Project != "side" && Schedule.Chat.Length == 0;
    public IReadOnlyList<Choice> Agents { get; } =
        [new(TaskSchedule.Automatic, T("Automatic")), .. UsageLimits.Agents.Select(a => new Choice(a.App, a.Name))];
    [ObservableProperty] private Choice _agent;
    internal void RefreshKinds()
    {
        var selected = Kind.Value;
        Kinds = Options();
        OnPropertyChanged(nameof(Kinds));
        Kind = Kinds.First(c => c.Value == selected);
    }

    public IReadOnlyList<Choice> Kinds { get; private set; } = Options();
    private static Choice[] Options() =>
        [new("Daily", T("Every day")), new("Weekly", T("On some days of the week")), new("Interval", T("Again and again")), new("AfterStart", T("Once a day after Skyreach starts"))];
    public IReadOnlyList<Choice> LeftOpens { get; } =
        [new("FirstUse", T("When I first use the PC that day")), new("Midnight", T("Right after midnight")), new("NextStart", T("Only after the next start"))];
    public IReadOnlyList<Choice> Policies { get; } = [new("Run", T("Run it without asking")), new("Ask", T("Ask me in the chat")), new("Skip", T("Skip it"))];
    public IReadOnlyList<ScheduleDay> Days { get; }

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _instructions;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasTime), nameof(IsWeekly), nameof(IsInterval), nameof(IsAfterStart), nameof(IsTimed))] private Choice _kind;
    [ObservableProperty] private string _time;
    [ObservableProperty] private decimal? _every;
    [ObservableProperty] private Choice _leftOpen;
    [ObservableProperty] private decimal? _grace;
    [ObservableProperty] private Choice _late;
    /// <summary>In hours. 0 for no limit.</summary>
    [ObservableProperty] private decimal? _catchUp;
    [ObservableProperty] private string _error = "";

    public bool IsWeekly => Kind.Value == "Weekly";
    public bool HasTime => Kind.Value is "Daily" or "Weekly";
    public bool IsInterval => Kind.Value == "Interval";
    public bool IsAfterStart => Kind.Value == "AfterStart";
    public bool IsTimed => !IsAfterStart;

    /// <summary>Null when something is wrong, which <see cref="Error"/> then says.</summary>
    internal TaskSchedule? Read()
    {
        var days = Days.Where(d => d.IsOn).Select(d => d.Day).Order().ToList();
        var time = TimeOnly.MinValue;
        Error = string.IsNullOrWhiteSpace(Name) ? T("Give it a name.")
            : string.IsNullOrWhiteSpace(Instructions) ? T("Write what it should do.")
            : Instructions.Trim().Length > MessageLimit ? T("The instructions are too long. The limit is {0} characters.", MessageLimit)
            : HasTime && !TimeOnly.TryParseExact((Time ?? "").Trim().Replace('：', ':'), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time) ? T("Write the time like 09:00.")
            : IsWeekly && days.Count == 0 ? T("Choose at least one day.")
            : IsTimed && CatchUp > 0 && CatchUp * 60 < (Grace ?? 1) ? T("The limit for late runs is shorter than the time in which it still starts by itself.")
            : "";
        if (Error.Length > 0) return null;
        return Schedule with
        {
            App = CanChooseAgent ? Agent.Value : Schedule.App,
            Name = Name.Trim(), Kind = Enum.Parse<ScheduleKind>(Kind.Value), Time = HasTime ? time : Schedule.Time, Days = IsWeekly ? days : Schedule.Days, EveryMinutes = IsInterval ? (int)(Every ?? 60) : Schedule.EveryMinutes,
            LeftOpen = Enum.Parse<LeftOpen>(LeftOpen.Value), GraceMinutes = (int)(Grace ?? 60), Late = Enum.Parse<LatePolicy>(Late.Value), CatchUpMinutes = (int)(CatchUp ?? 0) * 60
        };
    }
    private const int MessageLimit = 8000;
}

public sealed partial class SettingsViewModel
{
    private const int ShownRuns = 10;

    public ObservableCollection<ScheduleItem> Schedules { get; } = [];
    [ObservableProperty] private bool _hasSchedules;
    [ObservableProperty] private string _scheduleStatus = "";
    /// <summary>Skyreach does not start with Windows, so a schedule only runs once the user starts it.</summary>
    [ObservableProperty] private bool _suggestAutoStart;

    /// <summary>The snapshots replace it.</summary>
    internal TaskSchedules? SampleSchedules { get; set; }
    private TaskSchedules Source => SampleSchedules ?? _host.Agents.Schedules;

    public bool MultipleAgents => _host.Agents.Roster.Multiple;
    public bool SingleAgent => _host.Agents.Roster.Only != null;

    private void OnAccountsChanged()
    {
        OnPropertyChanged(nameof(MultipleAgents));
        OnPropertyChanged(nameof(SingleAgent));
        ShowSchedules();
    }

    private void OnSchedulesChanged() => Dispatcher.UIThread.Post(() => { if (!_detached) ShowSchedules(); });

    internal void ShowSchedules()
    {
        var all = Source.All;
        var now = DateTime.UtcNow;
        for (var i = 0; i < all.Count; i++)
        {
            var item = Schedules.FirstOrDefault(s => s.Id == all[i].Id);
            if (item == null) Schedules.Insert(i, item = new ScheduleItem(all[i].Id));
            Fill(item, all[i], now);
        }
        foreach (var gone in Schedules.Where(s => all.All(a => a.Id != s.Id)).ToList()) Schedules.Remove(gone);
        HasSchedules = all.Count > 0;
        SuggestAutoStart = HasSchedules && !_host.Platform.Desktop.StartWithSystem;
        ScheduleStatus = Source.Failed ? T(TaskSchedules.Unreadable) : HasSchedules && !S.AgentTasks ? T(AgentTasksOff) : "";
    }
    private const string AgentTasksOff = "Giving work to other chats is turned off, so no scheduled task runs.";

    private void Fill(ScheduleItem item, TaskSchedule schedule, DateTime now)
    {
        var schedules = Source;
        (item.Name, item.Timing, item.IsPaused) = (schedule.Name, Timing(schedule), schedule.Paused);
        if (item.Editor is { } editor) editor.SingleAgent = !MultipleAgents;
        var account = _host.Agents.Roster.Only is { } only && (schedule.IsAutomatic || schedule.App == only) ? "" : _host.Agents.AppName(schedule.App);
        item.Target = schedule.IsMain ? T("In Skyreach’s own chat") : schedule.Project == "side" ? T("In a side chat")
            : string.Join(" · ", new[] { account, Path.GetFileName(schedule.Project), schedule.ChatTitle }.Where(t => t.Length > 0));
        var active = schedule.Active;
        item.Next = schedule.Paused ? T("Paused") : active?.State == ScheduleRunState.Queued ? T("Starts in a moment") : active != null ? T("Running now")
            : schedules.Next(schedule) is { } next ? T("Next: {0}", OverlayViewModel.When(next, now)) : T("Next: on another day");
        var ended = schedule.Runs.Where(r => r.Ended != null).Reverse().ToList();
        item.Last = ended.Count == 0 ? T("It has not run yet.") : T("Last: {0}, {1}", OverlayViewModel.When(ended[0].Due, now), StateName(ended[0].State));
        item.IsLate = schedule.Asking != null;
        item.Problem = schedule.Asking is { } late ? T("It was due {0} and did not run. Run it now, or skip it?", OverlayViewModel.When(late.Due, now))
            : schedule.PausedBecause.Length > 0 ? T(schedule.PausedBecause) + (ended.FirstOrDefault(r => r.State == ScheduleRunState.Failed)?.Problem is { Length: > 0 } why ? " " + Core.Localization.UserErrors.Explain(why) : "") : "";
        item.CanRun = active == null;
        var runs = ended.Take(ShownRuns).Select(r => new ScheduleRunItem(
            OverlayViewModel.When(r.Due, now) + " · " + StateName(r.State) + (r.Count > 1 ? $" × {r.Count}" : "") + (r.ByUser ? " · " + T("started by you") : ""),
            r.Problem.Length > 0 && r.Problem != "Stopped" ? Core.Localization.UserErrors.Explain(T(r.Problem)) : r.Result.Length > 300 ? r.Result[..300] + "…" : r.Result, r.State == ScheduleRunState.Failed)).ToList();
        if (!runs.SequenceEqual(item.Runs)) item.Runs = runs;
    }

    private static string StateName(ScheduleRunState state) => state switch
    {
        ScheduleRunState.Completed => T("Done"), ScheduleRunState.Failed => T("Failed"), ScheduleRunState.Stopped => T("Stopped"), ScheduleRunState.Skipped => T("Skipped"), _ => T("Not certain")
    };

    internal static string Timing(TaskSchedule schedule)
    {
        var time = schedule.Time.ToString("t", OverlayViewModel.Culture);
        return schedule.Kind switch
        {
            ScheduleKind.Daily => T("Every day at {0}", time),
            ScheduleKind.Weekly => T("{0} at {1}", string.Join(", ", schedule.Days.OrderBy(d => ((int)d + 6) % 7).Select(d => OverlayViewModel.Culture.DateTimeFormat.GetAbbreviatedDayName(d))), time),
            ScheduleKind.Interval when schedule.EveryMinutes % 1440 == 0 => T("Every {0} days", schedule.EveryMinutes / 1440),
            ScheduleKind.Interval when schedule.EveryMinutes % 60 == 0 => T("Every {0} h", schedule.EveryMinutes / 60),
            ScheduleKind.Interval => T("Every {0} min", schedule.EveryMinutes),
            _ => T("Once a day after Skyreach starts")
        };
    }

    private void Tell(string? problem)
    {
        ShowSchedules();
        if (problem != null) ScheduleStatus = T(problem);
    }

    [RelayCommand] private void RunSchedule(ScheduleItem item) => Tell(_host.Agents.RunSchedule(item.Id));
    [RelayCommand] private void SkipSchedule(ScheduleItem item) => Tell(_host.Agents.Schedules.Skip(item.Id));
    [RelayCommand] private void PauseSchedule(ScheduleItem item) => Tell(_host.Agents.Schedules.SetPaused(item.Id, !item.IsPaused));
    [RelayCommand] private void AskDeleteSchedule(ScheduleItem item) => item.ConfirmsDelete = !item.ConfirmsDelete;
    [RelayCommand] private void DeleteSchedule(ScheduleItem item) => Tell(_host.Agents.Schedules.Delete(item.Id));

    [RelayCommand]
    private void EditSchedule(ScheduleItem item) => item.Editor = item.Editor == null && Source.Find(item.Id) is { } schedule ? new ScheduleEditor(schedule) { SingleAgent = !MultipleAgents } : null;

    [RelayCommand]
    private void SaveSchedule(ScheduleItem item)
    {
        if (item.Editor is not { } editor || editor.Read() is not { } changed) return;
        if (_host.Agents.Schedules.Save(changed, editor.Instructions, out _, basedOn: editor.Schedule.Instructions) is { } problem)
        {
            editor.Error = T(problem);
            return;
        }
        item.Editor = null;
        ShowSchedules();
    }

    /// <summary>In the program that the user has for Markdown files. Skyreach takes over what is saved there within seconds.</summary>
    [RelayCommand]
    private void OpenScheduleFile(ScheduleItem item)
    {
        // Looking for it writes it again if it is gone.
        if (_host.Agents.Schedules.Find(item.Id) is not { } schedule) return;
        var path = _host.Agents.Schedules.PathOf(schedule);
        try { _host.Platform.Desktop.OpenUrl(path); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            Log.Warning($"No program opened {schedule.File} ({error.GetType().Name}).");
            _host.Platform.Desktop.RevealFile(path);
        }
    }

    [RelayCommand] private void OpenScheduleFolder() => _host.Platform.Desktop.OpenFolder(_host.Agents.Schedules.Folder);
}
